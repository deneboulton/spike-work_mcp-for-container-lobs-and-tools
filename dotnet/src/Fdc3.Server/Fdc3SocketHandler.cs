using System.Net.WebSockets;
using Fdc3.Core.Connection;

namespace Fdc3.Server;

/// <summary>
/// Adapts one accepted <c>/fdc3</c> WebSocket to an <see cref="IAgentSessionRegistry"/>
/// session: accept (which sends <c>hello</c>), pump received frames in, and guarantee the
/// teardown on the way out.
///
/// The <c>finally</c> is the load-bearing part. A socket dropping is the strongest liveness
/// signal the bridge ever gets — stronger than any timer — and entering the closed state is
/// bulk: the agent's whole population leaves at once and every remaining agent is told. None
/// of that may depend on the socket closing *politely*, so it hangs off the loop exiting for
/// any reason at all.
/// </summary>
public sealed class Fdc3SocketHandler(
    IAgentSessionRegistry registry,
    IAgentChannelFactory channels,
    Fdc3BridgeOptions options,
    ILogger<Fdc3SocketHandler> log)
{
    /// <summary>
    /// The transport-level accumulation ceiling: one byte past the configured frame limit, so
    /// an oversized frame still reaches the codec and comes back with a reason instead of being
    /// severed here and reported as a mystery. It tracks the option rather than the default,
    /// because a ceiling that ignores configuration is a bound in only one direction — raise
    /// the limit and legitimate frames die at the transport; lower it and an unauthenticated
    /// socket can still buffer the old default before anything notices.
    /// </summary>
    private int MaxAccumulatedBytes => options.MaxFrameBytes + 1;

    public async Task HandleAsync(WebSocket socket, CancellationToken ct)
    {
        var session = await registry.AcceptAsync(channels.Create(socket), ct).ConfigureAwait(false);
        var closeReason = AgentCloseReason.Normal;
        var closeDescription = "bye";
        try
        {
            await ReceiveLoopAsync(socket, session, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            closeDescription = "bridge shutting down";
        }
        catch (WebSocketException ex)
        {
            closeReason = AgentCloseReason.Unresponsive;
            closeDescription = "socket error";
            log.LogInformation("fdc3 session {Session} dropped: {Error}", session.SessionId, ex.Message);
        }
        finally
        {
            await registry.RemoveAsync(session, closeReason, closeDescription, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task ReceiveLoopAsync(WebSocket socket, AgentSession session, CancellationToken ct)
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
                // Bail out mid-message rather than after: the point of the ceiling is to cap
                // what one peer can make us hold, so waiting for the last continuation frame of
                // a deliberately enormous message would defeat it.
                if (message.Length > MaxAccumulatedBytes)
                {
                    await registry.RemoveAsync(session, AgentCloseReason.FrameTooLarge, "frame too large", CancellationToken.None)
                        .ConfigureAwait(false);
                    return;
                }
            } while (!result.EndOfMessage);

            var outcome = await registry
                .DeliverAsync(session, message.GetBuffer().AsMemory(0, (int)message.Length), ct)
                .ConfigureAwait(false);
            if (outcome == AgentFrameOutcome.Closed) return;
        }
    }

}
