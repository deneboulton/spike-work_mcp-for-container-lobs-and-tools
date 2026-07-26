namespace Fdc3.Core.Connection;

/// <summary>
/// Why the bridge is closing a socket. Maps onto WebSocket close codes at the composition
/// root; kept as our own enum so nothing in this library depends on
/// <c>System.Net.WebSockets</c> — the spec itself notes the protocols were "divided into
/// parts so that the protocol definitions might be reused to implement a bridge over an
/// alternative connection in future".
/// </summary>
public enum AgentCloseReason
{
    /// <summary>Orderly: drain complete, or the bridge is shutting down.</summary>
    Normal,
    /// <summary>The peer is not speaking this protocol — bad frame, wrong step, junk bytes.</summary>
    ProtocolError,
    /// <summary>A frame exceeded the byte budget.</summary>
    FrameTooLarge,
    /// <summary>Authentication failed, or the requested name could not be granted.</summary>
    Unauthorized,
    /// <summary>The peer stopped reading (outbound queue overflowed) or stopped talking (TTL).</summary>
    Unresponsive,
}

/// <summary>
/// One agent's transport, reduced to what the connection state machine actually needs: send
/// bytes, close, and say whether it is still open.
///
/// This seam exists so the state machine — handshake ordering, name assignment, fan-out,
/// teardown, backpressure — is testable without a WebSocket, a Kestrel host, or a clock. The
/// nasty cases are all in the state machine, so the state machine is the thing that must be
/// cheap to drive; the real implementation over <c>System.Net.WebSockets</c> lives at the
/// composition root and has nothing in it worth a test.
///
/// Implementations do NOT need to be safe for concurrent <see cref="SendAsync"/>: the session
/// guarantees exactly one writer (see <see cref="AgentSession"/>).
/// </summary>
public interface IAgentChannel
{
    bool IsOpen { get; }

    ValueTask SendAsync(ReadOnlyMemory<byte> utf8, CancellationToken ct);

    ValueTask CloseAsync(AgentCloseReason reason, string description, CancellationToken ct);
}
