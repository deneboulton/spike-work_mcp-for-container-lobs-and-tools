using System.Threading.Channels;
using Fdc3.Core.Protocol;
using Microsoft.Extensions.Logging;

namespace Fdc3.Core.Connection;

/// <summary>
/// The connection state machine's states. Treating a connection as a state machine — rather
/// than as a bag of booleans checked ad hoc — is what makes drain, degradation and mid-flight
/// failure tractable, because each state carries explicit obligations for the agent's app
/// population and its in-flight work.
///
/// <code>
///   Connecting --handshake--> Authenticating --assigned--> Active &lt;-&gt; Degraded
///        |                          |                        |          |
///        +--> Rejected &lt;------------+                        +-> Draining -> Closed
/// </code>
///
/// <see cref="Rejected"/> is reachable only from the two pre-Active states, and it is a
/// different fact from <see cref="Closed"/>: a rejected agent never joined, so no
/// <c>connectedAgentsUpdate</c> announced it and none must announce its departure.
/// </summary>
public enum AgentConnectionState
{
    /// <summary>Socket accepted, <c>hello</c> sent, waiting for <c>handshake</c>.</summary>
    Connecting,
    /// <summary>Handshake received; credentials and name are being judged.</summary>
    Authenticating,
    /// <summary>Named, announced to every agent, and participating.</summary>
    Active,
    /// <summary>Silent past its TTL or backed up on its send queue — possibly gone, not yet declared so.</summary>
    Degraded,
    /// <summary>No new work accepted; queued frames flushing within a bounded budget.</summary>
    Draining,
    /// <summary>Terminal. Population evicted, departure broadcast.</summary>
    Closed,
    /// <summary>Terminal, and never joined: auth failed, name refused, or the protocol was violated before Active.</summary>
    Rejected,
}

/// <summary>
/// One connected Desktop Agent: its state, its identity as assigned by the bridge, and its
/// single serialized outbound writer.
///
/// **Why the queue is bounded.** Frames are handed to a bounded
/// <see cref="System.Threading.Channels.Channel"/> and drained by one pump task, which gives
/// two properties at once. Serialization: a fan-out and a direct reply can race into
/// <see cref="TrySend"/> from different threads, and interleaved partial frames on a
/// multiplexed socket would be a correctness bug rather than a performance one. Backpressure:
/// an agent that stops reading its socket costs us <c>OutboundQueueDepth</c> frames and not
/// one more — <see cref="TrySend"/> returns false instead of blocking a fan-out or growing
/// the heap on a hostile peer's behalf. The rejection is the signal that moves the session to
/// <see cref="AgentConnectionState.Degraded"/>; sustained rejection closes it.
///
/// The session owns the pump and the queue, hence <see cref="IAsyncDisposable"/>. It does not
/// own the channel's lifetime beyond closing it — the transport is the composition root's.
/// </summary>
public sealed class AgentSession : IAsyncDisposable
{
    private readonly IAgentChannel _channel;
    private readonly Channel<ReadOnlyMemory<byte>> _outbound;
    private readonly CancellationTokenSource _cts = new();
    private readonly TimeProvider _time;
    private readonly ILogger _log;
    private readonly Lock _gate = new();
    private readonly Task _pump;

    private AgentConnectionState _state = AgentConnectionState.Connecting;
    private DateTimeOffset _lastSeen;
    private DateTimeOffset? _degradedSince;
    private int _disposed;

    public AgentSession(IAgentChannel channel, Fdc3BridgeOptions options, TimeProvider time, ILogger log)
    {
        _channel = channel;
        _time = time;
        _log = log;
        SessionId = Guid.NewGuid().ToString();
        _lastSeen = time.GetUtcNow();
        StateEnteredAt = _lastSeen;

        _outbound = Channel.CreateBounded<ReadOnlyMemory<byte>>(new BoundedChannelOptions(options.OutboundQueueDepth)
        {
            // Wait, combined with a non-blocking TryWrite at the call site: the producer never
            // parks, and "the queue is full" surfaces as a verdict the state machine can act on
            // rather than as a dropped frame (DropOldest/DropWrite would silently corrupt a
            // multiplexed conversation) or a stalled fan-out (a blocking write would let one
            // slow agent hold up everyone else's delivery).
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
        });

        _pump = Task.Run(PumpAsync);
    }

    /// <summary>Our handle for this socket. Not the agent's name — that does not exist until step 6.</summary>
    public string SessionId { get; }

    /// <summary>
    /// The name the BRIDGE assigned, available only from <see cref="AgentConnectionState.Active"/>
    /// onwards. Never the name the agent requested.
    /// </summary>
    public string? AssignedName { get; internal set; }

    /// <summary>The agent's own <c>implementationMetadata</c> from the handshake, once it has arrived.</summary>
    public BaseImplementationMetadata? Metadata { get; internal set; }


    /// <summary>When the session entered its current state. Drives the handshake deadline and the degraded grace.</summary>
    public DateTimeOffset StateEnteredAt { get; private set; }

    /// <summary>Last inbound frame. Drives the TTL that separates a quiet agent from a half-open socket.</summary>
    public DateTimeOffset LastSeen { get { lock (_gate) return _lastSeen; } }

    public DateTimeOffset? DegradedSince { get { lock (_gate) return _degradedSince; } }

    public AgentConnectionState State { get { lock (_gate) return _state; } }

    /// <summary>True once the agent has been announced — i.e. a departure must be announced too.</summary>
    public bool WasAnnounced { get; internal set; }

    internal void Transition(AgentConnectionState next)
    {
        lock (_gate)
        {
            if (_state == next) return;
            _state = next;
            StateEnteredAt = _time.GetUtcNow();
            _degradedSince = next == AgentConnectionState.Degraded ? StateEnteredAt : null;
        }
    }

    internal void MarkSeen()
    {
        lock (_gate)
        {
            _lastSeen = _time.GetUtcNow();
            // Any inbound frame is proof of life, so recovery from Degraded is automatic and
            // does not wait for the sweep: "recovered" is an observation, not a decision.
            if (_state == AgentConnectionState.Degraded)
            {
                _state = AgentConnectionState.Active;
                StateEnteredAt = _lastSeen;
                _degradedSince = null;
            }
        }
    }

    /// <summary>
    /// Queue one message for this agent. False means the queue is full — the caller treats
    /// that as a liveness signal, never as a reason to retry. Fan-out uses this and keeps
    /// going: one wedged agent must not cost the others their update.
    /// </summary>
    public bool TrySend<T>(T message)
    {
        if (State is AgentConnectionState.Closed or AgentConnectionState.Rejected) return false;
        return _outbound.Writer.TryWrite(BridgingFrameCodec.Encode(message));
    }

    /// <summary>Whether the transport still believes it is connected. A cheap first liveness check.</summary>
    internal bool ChannelOpen => _channel.IsOpen;

    internal ValueTask CloseChannelAsync(AgentCloseReason reason, string description, CancellationToken ct) =>
        _channel.CloseAsync(reason, description, ct);

    private async Task PumpAsync()
    {
        try
        {
            await foreach (var frame in _outbound.Reader.ReadAllAsync(_cts.Token).ConfigureAwait(false))
            {
                await _channel.SendAsync(frame, _cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Session disposed or drained; the socket close is the caller's job.
        }
        catch (Exception ex)
        {
            // A send failure IS a liveness verdict — this is the half-open socket finally
            // reporting itself. Complete the queue so nothing else accumulates behind a
            // transport that has already gone.
            _log.LogInformation("fdc3 session {Session} send failed: {Error}", SessionId, ex.Message);
            _outbound.Writer.TryComplete(ex);
        }
    }

    /// <summary>
    /// Stop accepting new frames and let the queued ones flush inside <paramref name="budget"/>.
    /// Draining exists so shutdown is not a failure event: an agent that is told the bridge is
    /// going should not have to infer it from a dead socket.
    /// </summary>
    internal async Task DrainAsync(TimeSpan budget, CancellationToken ct)
    {
        Transition(AgentConnectionState.Draining);
        _outbound.Writer.TryComplete();
        // A zero budget means "close now, whatever is queued is forfeit" — the honest option
        // when the reason we are closing IS that the peer stopped reading.
        if (budget <= TimeSpan.Zero || _pump.IsCompleted) return;
        try
        {
            await _pump.WaitAsync(budget, _time, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _log.LogInformation("fdc3 session {Session} drain budget elapsed with frames still queued", SessionId);
        }
        catch (OperationCanceledException)
        {
            // Shutdown token tripped; fall through to the close below.
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _outbound.Writer.TryComplete();
        await _cts.CancelAsync().ConfigureAwait(false);
        try
        {
            await _pump.ConfigureAwait(false);
        }
        catch
        {
            // The pump's failure was already logged where it happened; disposal must not throw.
        }
        _cts.Dispose();
    }
}
