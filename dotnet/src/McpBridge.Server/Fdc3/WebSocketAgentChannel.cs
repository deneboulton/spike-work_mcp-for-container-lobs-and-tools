using System.Net.WebSockets;
using System.Text;
using Fdc3.Core.Connection;

namespace McpBridge.Server.Fdc3;

/// <summary>
/// <see cref="IAgentChannel"/> over a real WebSocket — the only place in the FDC3 stack that
/// knows what a WebSocket is.
///
/// There is deliberately no send lock here. The session upstream guarantees a single writer
/// (one pump task draining a bounded channel), so a lock would be a second, redundant answer
/// to a question already settled — and a misleading one, since it would suggest concurrent
/// senders are supported.
/// </summary>
internal sealed class WebSocketAgentChannel(WebSocket socket) : IAgentChannel
{
    public bool IsOpen => socket.State == WebSocketState.Open;

    public async ValueTask SendAsync(ReadOnlyMemory<byte> utf8, CancellationToken ct) =>
        await socket.SendAsync(utf8, WebSocketMessageType.Text, endOfMessage: true, ct).ConfigureAwait(false);

    public async ValueTask CloseAsync(AgentCloseReason reason, string description, CancellationToken ct)
    {
        if (socket.State is not (WebSocketState.Open or WebSocketState.CloseReceived)) return;
        try
        {
            await socket.CloseAsync(ToStatus(reason), Truncate(description), ct).ConfigureAwait(false);
        }
        catch (WebSocketException)
        {
            // The peer went first. Nothing left to say.
        }
    }

    /// <summary>
    /// Our close reasons in RFC 6455 terms. The mapping is here rather than in Core because
    /// close codes are a WebSocket concept and the bridging protocols are explicitly defined
    /// to be transport-swappable.
    /// </summary>
    private static WebSocketCloseStatus ToStatus(AgentCloseReason reason) => reason switch
    {
        AgentCloseReason.FrameTooLarge => WebSocketCloseStatus.MessageTooBig,
        AgentCloseReason.ProtocolError => WebSocketCloseStatus.ProtocolError,
        AgentCloseReason.Unauthorized => WebSocketCloseStatus.PolicyViolation,
        AgentCloseReason.Unresponsive => WebSocketCloseStatus.EndpointUnavailable,
        _ => WebSocketCloseStatus.NormalClosure,
    };

    /// <summary>
    /// RFC 6455 caps the close reason at 123 UTF-8 <em>bytes</em>, and overrunning it throws.
    /// Counting chars would be a latent bug: the description can carry an authenticator's
    /// failure message, which is a pluggable seam and may well be non-ASCII, where one char
    /// is up to four bytes. Trim by encoded length, and never split a surrogate pair.
    /// </summary>
    private static string Truncate(string description)
    {
        const int MaxBytes = 120; // a little under the RFC's 123, so the cut is never marginal
        if (Encoding.UTF8.GetByteCount(description) <= MaxBytes) return description;

        var chars = description.AsSpan();
        var take = chars.Length;
        while (take > 0 && Encoding.UTF8.GetByteCount(chars[..take]) > MaxBytes) take--;
        // Don't leave a lone high surrogate behind — that would re-encode as U+FFFD.
        if (take > 0 && char.IsHighSurrogate(chars[take - 1])) take--;
        return new string(chars[..take]);
    }
}
