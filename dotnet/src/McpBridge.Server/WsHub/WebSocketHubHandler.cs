using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Platform.Core.Bridge;
using Platform.Core.Bus;
using Platform.Core.Protocol;

namespace McpBridge.Server.WsHub;

/// <summary>
/// Adapts one WebSocket client (a frontend app in dev mode) to a <see cref="BusHub"/>
/// member: inbound frames are routed by the hub; outbound frames are serialized under
/// a per-socket send lock so concurrent routing never interleaves messages.
/// </summary>
public sealed class WebSocketHubHandler(BusHub hub, BridgeOptions options, ILogger<WebSocketHubHandler> log)
{
    public async Task HandleAsync(WebSocket socket, CancellationToken ct)
    {
        var member = new SocketMember(socket);
        hub.Attach(member);
        try
        {
            await ReceiveLoopAsync(socket, member, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // server shutting down
        }
        catch (WebSocketException ex)
        {
            log.LogInformation("ws member {MemberId} dropped: {Error}", member.MemberId, ex.Message);
        }
        finally
        {
            hub.Detach(member.MemberId);
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
            {
                try
                {
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None)
                        .ConfigureAwait(false);
                }
                catch
                {
                    // already gone
                }
            }
        }
    }

    private async Task ReceiveLoopAsync(WebSocket socket, SocketMember member, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        using var message = new MemoryStream();

        while (socket.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            message.SetLength(0);
            WebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(buffer, ct).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close) return;
                message.Write(buffer, 0, result.Count);
                // Checked MID-MESSAGE, not after: a peer that never sets EndOfMessage would
                // otherwise grow this stream without bound, which is the whole failure the
                // ceiling exists for. Bridge:HubMaxFrameBytes bounds THIS transport only — the
                // /fdc3 socket has its own (Fdc3BridgeOptions.MaxFrameBytes), and BridgeOptions
                // records why the two stay separate knobs.
                if (message.Length > options.HubMaxFrameBytes)
                {
                    log.LogWarning("ws member {MemberId} sent an oversized frame; closing", member.MemberId);
                    await socket.CloseAsync(WebSocketCloseStatus.MessageTooBig, "frame too large", ct).ConfigureAwait(false);
                    return;
                }
            } while (!result.EndOfMessage);

            WsFrame? frame;
            try
            {
                frame = JsonSerializer.Deserialize<WsFrame>(message.GetBuffer().AsSpan(0, (int)message.Length), PlatformJson.Options);
            }
            catch (JsonException ex)
            {
                log.LogWarning("dropping malformed ws frame from {MemberId}: {Error}", member.MemberId, ex.Message);
                continue;
            }
            if (frame is null) continue;

            await hub.HandleFrameAsync(member.MemberId, frame, ct).ConfigureAwait(false);
        }
    }

    private sealed class SocketMember(WebSocket socket) : IHubMember
    {
        // Deliberately never disposed: no code touches AvailableWaitHandle, so this
        // SemaphoreSlim owns no kernel handle and Dispose would reclaim nothing —
        // while racing any DeliverAsync still in flight when the socket drops. The
        // GC reclaims it with the member.
        private readonly SemaphoreSlim _sendLock = new(1, 1);

        public Guid MemberId { get; } = Guid.NewGuid();

        public async ValueTask DeliverAsync(WsFrame frame, CancellationToken ct)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(frame, PlatformJson.Options);
            await _sendLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct).ConfigureAwait(false);
            }
            finally
            {
                _sendLock.Release();
            }
        }
    }
}
