using System.Threading.Channels;
using Fdc3.Core.Diagnostics;
using Fdc3.Core.Protocol;
using Microsoft.Extensions.Logging;

namespace Fdc3.Core.Connection;

/// <summary>
/// One response frame an agent sent BACK to the bridge, in reply to a bridge-initiated request
/// (a fan-out <c>findIntent</c> or a forwarded <c>raiseIntent</c>). Detached from the wire frame
/// so it can outlive it: <see cref="Payload"/> is a cloned <c>JsonElement</c>, safe to hand to a
/// waiting task after the receive loop has disposed the original document. <see cref="IsError"/>
/// distinguishes a <c>bridgeError</c>-shaped reply (the FDC3 error literal is in
/// <see cref="Payload"/>'s <c>error</c>) from a success payload.
///
/// <c>ErrorDetail</c> is the peer's <c>meta.errorDetails[0]</c> AS RECEIVED and is therefore
/// UNTRUSTED text — a non-conforming agent may put anything there. It is for our log and for the
/// <c>errorDetail</c> of our own remote-intent response; the value that goes back onto a bridging
/// frame is always a <see cref="Fdc3.Core.Protocol.ResponseErrorDetail"/> derived from the peer's
/// <c>payload.error</c>, so a peer's malformed field cannot become ours.
/// </summary>
public sealed record AgentResponseFrame(string Type, System.Text.Json.JsonElement Payload, bool IsError, string? ErrorDetail);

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
    private readonly Fdc3Diagnostics? _diagnostics;
    private readonly Lock _gate = new();
    private readonly Task _pump;

    /// <summary>The queue's capacity, kept so "is this peer still not draining?" is answerable.</summary>
    private readonly int _queueDepth;

    private AgentConnectionState _state = AgentConnectionState.Connecting;
    private DateTimeOffset _lastSeen;
    private DateTimeOffset? _degradedSince;
    private int _disposed;

    // Responses the bridge is still waiting on from THIS agent, keyed by the requestUuid the
    // bridge minted when it sent the request. A handler returns true once it has consumed the
    // TERMINAL response (a findIntent answer; a raise's result or error), which unregisters it —
    // a two-phase raise leaves it registered across the intermediate resolution.
    //
    // Guarded by its OWN lock rather than a ConcurrentDictionary: the get+invoke+remove in
    // TryRouteResponse must be atomic with respect to FailAllPending's drain, or a teardown racing
    // a genuine reply could invoke the same handler twice — relaying both the real answer AND a
    // spurious AgentDisconnected to the origin, and dropping the true result. Handlers are fast
    // (a TrySend / a TrySetResult with async continuations) and never re-enter this lock, so
    // invoking them under it is safe.
    private readonly Dictionary<string, Func<AgentResponseFrame, bool>> _awaiting = new(StringComparer.Ordinal);
    private readonly Lock _awaitingGate = new();

    public AgentSession(IAgentChannel channel, Fdc3BridgeOptions options, TimeProvider time, ILogger log, Fdc3Diagnostics? diagnostics = null)
    {
        _channel = channel;
        _time = time;
        _log = log;
        _diagnostics = diagnostics;
        SessionId = Guid.NewGuid().ToString();
        _lastSeen = time.GetUtcNow();
        StateEnteredAt = _lastSeen;

        Quota = new AgentQuota(options.MaxInFlightRequestsPerAgent, options.MaxRequestsPerSecondPerAgent, time);

        _queueDepth = options.OutboundQueueDepth;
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
    /// This session's admission control (in-flight and rate ceilings). Owned by the session
    /// rather than by the router, because the thing being bounded is one agent's share of the
    /// bridge and the session IS the agent for as long as it is connected — which also means the
    /// capacity is returned by the same teardown that returns everything else it held.
    /// </summary>
    public AgentQuota Quota { get; }

    /// <summary>
    /// The request ids this session currently has in flight, so a repeated one is not dispatched
    /// twice. Session-scoped for the same reason <see cref="Quota"/> is, and bounded by it — see
    /// <see cref="AgentRequestLedger"/> for the spec sentence that fixes the window at "in flight".
    /// </summary>
    public AgentRequestLedger Requests { get; } = new();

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
            //
            // But it is proof the peer is TALKING, not proof it is LISTENING, and those are the
            // two independent ways a session degrades. An agent that floods us while never
            // draining its socket would otherwise flip itself back to Active on every frame it
            // sent, resetting the degraded grace forever: bounded in memory, but permanently in
            // the population and permanently a bogus errorSource for every other agent's
            // discovery. So recovery also requires that the queue is no longer AT its bound.
            //
            // Be precise about what that does and does not prove, because the weaker reading is
            // the tempting one: it says the queue is not currently full, NOT that the far end is
            // reading. Bridging affords no heartbeat, and on a real socket the pump drains into
            // the kernel send buffer whether or not the peer ever calls receive — so a peer whose
            // bytes the OS accepts but whose process never reads them will flap between Degraded
            // and Active until sustained load pins the queue full and holds it there. That
            // residual is honest and recorded (ARCHITECTURE.md); there is no signal available at
            // this layer that would close it.
            if (_state == AgentConnectionState.Degraded && _outbound.Reader.Count < _queueDepth)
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
    ///
    /// The demotion happens HERE rather than at the call sites, and that placement is the
    /// isolation guarantee's teeth. A refused enqueue means the same thing whoever asked — a
    /// peer that is not draining its socket — and there are four askers (the connection
    /// broadcast, a fanned-out discovery, a forwarded raise, a response to the origin). Leaving
    /// the verdict to each of them meant only the first one drew it, so an agent that kept
    /// talking while never reading stayed <see cref="AgentConnectionState.Active"/> for as long
    /// as it liked: still in every fan-out, still costing a queued frame per question, and
    /// caught only by the silence TTL it was busy refreshing.
    /// </summary>
    public bool TrySend<T>(T message)
    {
        // Every false return is counted, whichever of the two causes produced it: the bound
        // holding is the isolation guarantee working, and the only way to know what that
        // guarantee cost is to count the frames it discarded.
        if (State is AgentConnectionState.Closed or AgentConnectionState.Rejected)
        {
            _diagnostics?.OutboundDropped(AssignedName ?? UnnamedAgent);
            return false;
        }
        if (_outbound.Writer.TryWrite(BridgingFrameCodec.Encode(message))) return true;
        _diagnostics?.OutboundDropped(AssignedName ?? UnnamedAgent);
        DemoteOnRefusal();
        return false;
    }

    /// <summary>
    /// The liveness verdict a refused enqueue carries. Only from <see cref="AgentConnectionState.Active"/>:
    /// a session already <see cref="AgentConnectionState.Degraded"/> keeps its
    /// <see cref="DegradedSince"/>, so the grace clock that eventually closes it is not reset by
    /// every further refusal, and a draining or terminal session is leaving under someone else's
    /// decision. Test-and-set under the one lock, because fan-out and the receive loop race here.
    /// </summary>
    /// <summary>
    /// Sweep-side recovery for an overflow-degraded session whose queue has since emptied. True
    /// only when this call performed the transition, so the sweep can log it once.
    ///
    /// Separate from <see cref="MarkSeen"/> because the two answer different questions: MarkSeen
    /// recovers an agent that spoke, this recovers one that had nothing to say. The caller is
    /// responsible for establishing that the session degraded from overflow rather than silence
    /// (it checks <see cref="LastSeen"/> against the TTL) — this method only knows about the queue.
    /// </summary>
    internal bool TryRecoverDrainedQueue()
    {
        lock (_gate)
        {
            if (_state != AgentConnectionState.Degraded || _outbound.Reader.Count > 0) return false;
            _state = AgentConnectionState.Active;
            StateEnteredAt = _time.GetUtcNow();
            _degradedSince = null;
            return true;
        }
    }

    private void DemoteOnRefusal()
    {
        lock (_gate)
        {
            if (_state != AgentConnectionState.Active) return;
            _state = AgentConnectionState.Degraded;
            StateEnteredAt = _time.GetUtcNow();
            _degradedSince = StateEnteredAt;
        }
    }

    /// <summary>
    /// The agent-name tag for a session that has no assigned name yet (pre-handshake). A
    /// constant rather than an omitted tag, so the time series stays shaped the same way and a
    /// dashboard does not silently lose the pre-Active drops.
    /// </summary>
    internal const string UnnamedAgent = "(unnamed)";

    /// <summary>
    /// Register interest in the responses to a bridge-initiated request. <paramref name="onResponse"/>
    /// is invoked for each correlated response frame the agent sends back and returns true when it
    /// has consumed the terminal one (so the registration is removed). Returns a disposer that
    /// unregisters early — used to clean up on a per-agent deadline so a silent agent cannot leak an
    /// entry. Registration then send, never the reverse: a fast agent could otherwise answer before
    /// the waiter exists.
    /// </summary>
    public IDisposable AwaitResponses(string requestUuid, Func<AgentResponseFrame, bool> onResponse)
    {
        lock (_awaitingGate) _awaiting[requestUuid] = onResponse;
        return new Unregister(this, requestUuid);
    }

    /// <summary>
    /// Route an agent's response frame to a waiting bridge request. Returns true if a waiter
    /// consumed it (or is still expecting more on the same uuid) — i.e. it was a genuine reply,
    /// not a stray. The frame is already detached (<see cref="AgentResponseFrame"/>), so the
    /// handler may hand it to another thread.
    /// </summary>
    public bool TryRouteResponse(string requestUuid, AgentResponseFrame frame)
    {
        lock (_awaitingGate)
        {
            if (!_awaiting.TryGetValue(requestUuid, out var handler)) return false;
            if (handler(frame)) _awaiting.Remove(requestUuid);
            return true;
        }
    }

    /// <summary>
    /// Fail every bridge request still awaiting this agent — the outward face of bulk eviction. A
    /// dropped socket is a stronger signal than any per-agent deadline, so a fan-out or a forwarded
    /// raise waiting on this agent fails immediately with <c>AgentDisconnected</c> rather than
    /// stalling out its budget. Called from teardown, after the session leaves the tables.
    /// </summary>
    public void FailAllPending()
    {
        var disconnected = new AgentResponseFrame(
            string.Empty,
            System.Text.Json.JsonSerializer.SerializeToElement(new ErrorResponsePayload { Error = BridgingError.AgentDisconnected }, Fdc3Json.Options),
            IsError: true,
            ErrorDetail: "agent disconnected");
        // Under the same lock as TryRouteResponse: a genuine in-flight response cannot slip in and
        // invoke a handler that this drain is also invoking. Clear before invoking so a handler
        // (which never touches this map) cannot see a half-drained state.
        lock (_awaitingGate)
        {
            var handlers = _awaiting.Values.ToList();
            _awaiting.Clear();
            foreach (var handler in handlers) handler(disconnected);
        }
    }

    private sealed class Unregister(AgentSession session, string key) : IDisposable
    {
        public void Dispose()
        {
            lock (session._awaitingGate) session._awaiting.Remove(key);
        }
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
        // Return the admission capacity before anything else: background tasks admitted on this
        // session may still be unwinding, and their leases will be disposed after this point.
        // ReleaseAll makes those late disposals no-ops (see AgentQuota's generation counter), so
        // the counter cannot be driven negative by a teardown racing a request's finally.
        Quota.ReleaseAll();
        Requests.ReleaseAll();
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
