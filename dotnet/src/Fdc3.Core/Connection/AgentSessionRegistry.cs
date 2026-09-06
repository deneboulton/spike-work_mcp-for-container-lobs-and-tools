using System.Collections.Concurrent;
using System.Text.Json;
using Fdc3.Core.Diagnostics;
using Fdc3.Core.Intents;
using Fdc3.Core.Protocol;
using Microsoft.Extensions.Logging;

namespace Fdc3.Core.Connection;

/// <summary>What the registry did with one inbound frame.</summary>
public enum AgentFrameOutcome
{
    /// <summary>Understood and acted on.</summary>
    Accepted,
    /// <summary>Well-formed but not part of the connection layer — recorded as liveness, otherwise dropped.</summary>
    Ignored,
    /// <summary>The session is gone. The transport loop must stop reading.</summary>
    Closed,
}

/// <summary>A connected agent as the outside world (health endpoints, logs) sees it.</summary>
public sealed record ConnectedAgent(string SessionId, string Name, AgentConnectionState State, DateTimeOffset LastSeen);

/// <summary>
/// The set of connected agents, as the intent router needs to see them for the outbound
/// direction: fan a <c>findIntent</c> out to every OTHER agent, or forward a targeted raise to a
/// named one. Passed to the router per-call (rather than injected) so the registry can depend on
/// the router without a DI cycle. Only Active/Degraded agents are returned — a draining or
/// pre-Active socket is not a routing target.
/// </summary>
public interface IAgentPeers
{
    /// <summary>Every participating agent except the one identified by <paramref name="sessionId"/> (the asker).</summary>
    IReadOnlyList<AgentSession> ActivePeersExcept(string sessionId);

    /// <summary>The participating agent the bridge assigned <paramref name="desktopAgent"/>, or null.</summary>
    AgentSession? ByAssignedName(string desktopAgent);
}

/// <summary>
/// The bridge role of FDC3 Desktop Agent Bridging: accept sockets, name the agents on them,
/// tell everyone who is here, and tear it all down cleanly when one leaves.
/// </summary>
public interface IAgentSessionRegistry
{
    /// <summary>Step 2: take the socket and send <c>hello</c>. The bridge speaks first.</summary>
    ValueTask<AgentSession> AcceptAsync(IAgentChannel channel, CancellationToken ct);

    /// <summary>Feed one received frame through the state machine.</summary>
    ValueTask<AgentFrameOutcome> DeliverAsync(AgentSession session, ReadOnlyMemory<byte> frame, CancellationToken ct);

    /// <summary>Terminal teardown for one session, including the departure fan-out.</summary>
    ValueTask RemoveAsync(AgentSession session, AgentCloseReason reason, string description, CancellationToken ct);

    /// <summary>Advance every time-dependent transition. Called on a timer; deterministic under a fake clock.</summary>
    ValueTask SweepAsync(CancellationToken ct);

    /// <summary>Host shutdown: drain every agent concurrently, then close.</summary>
    ValueTask DrainAllAsync(CancellationToken ct);

    IReadOnlyList<ConnectedAgent> Connected { get; }
}

/// <summary>
/// The Bridge Connection Protocol, implemented.
///
/// Three spec obligations shape this class more than anything else:
///
///   THE BRIDGE SPEAKS FIRST (step 2). <see cref="AcceptAsync"/> sends <c>hello</c> on
///   accept. A client that waits to be asked is the correct client.
///
///   THE BRIDGE NAMES THE AGENT (step 4). "The bridge is ultimately responsible for assigning
///   each Desktop Agent a name... Desktop Agents MUST accept the name they are assigned by
///   the bridge." A collision is resolved by derivation, not by merging two sockets under one
///   identity — see <see cref="AgentNames.Assign"/>.
///
///   DEPARTURES ARE PUBLIC (steps 6 and 7). <c>connectedAgentsUpdate</c> goes "to all
///   connected sockets", on join and on leave alike. Agent liveness is not a private fact
///   between one socket and the bridge.
///
/// And one more, about ordering: "the Desktop Agent Bridge must process steps 3-6 of the
/// connection protocol... as a single atomic unit, allowing no overlap with the processing of
/// other messages from connected agents (as they might modify the state information it is
/// processing during those steps)." Hence <see cref="_connectionGate"/> — two agents dialling
/// in simultaneously must not interleave name assignment and channel-state merging, or two
/// sockets can be handed the same name by two racing lookups.
/// </summary>
public sealed class AgentSessionRegistry : IAgentSessionRegistry, IAgentPeers, IAsyncDisposable
{
    private readonly Fdc3BridgeOptions _options;
    private readonly IAgentAuthenticator _auth;
    private readonly TimeProvider _time;
    private readonly ILogger<AgentSessionRegistry> _log;

    // The intent surface, optional by design: null leaves the registry a pure connection layer
    // (which is what the batch-1 tests exercise and what a connection-only deployment wants). When
    // present, Active agents' intent-surface frames are delegated to it rather than dropped.
    private readonly IIntentRequestRouter? _intents;

    // PrivateChannel traffic for result channels. Optional for the same reason the router is, and
    // held HERE rather than behind the router because the connection layer owns the two facts it
    // needs: which frames arrive on an Active socket, and when that socket goes away. A result
    // channel whose holder's agent vanishes must be released by the same teardown that releases
    // everything else the session held — see RemoveAsync.
    private readonly IResultChannelRegistry? _resultChannels;

    // Optional for the same reason the router is: the connection layer must stand up without it,
    // and every test that constructs a registry would otherwise have to supply telemetry it does
    // not assert on.
    private readonly Fdc3Diagnostics? _diagnostics;

    // The vendored bridging schemas, applied to every inbound frame one of two ways, per
    // Fdc3BridgeOptions.InboundSchemaCheck: "warn" reports OFF the receive loop through the
    // reporter (see InboundSchemaReporter for why not inline) and gates nothing; "refuse" takes
    // the verdict synchronously and acts on it (see SchemaRefusals). Exactly one of these two
    // fields is set, or neither when the check is off or no catalog was supplied — the
    // connection layer stands up without one, as every optional collaborator here does.
    private readonly InboundSchemaReporter? _schemaReporter;
    private readonly BridgingSchemaCatalog? _schemaGate;

    private readonly ConcurrentDictionary<string, AgentSession> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, AgentSession> _byName = new(StringComparer.Ordinal);
    private readonly ChannelsState.Snapshot _channels = new();
    private readonly SemaphoreSlim _connectionGate = new(1, 1);

    public AgentSessionRegistry(
        Fdc3BridgeOptions options,
        IAgentAuthenticator auth,
        TimeProvider time,
        ILogger<AgentSessionRegistry> log,
        IIntentRequestRouter? intents = null,
        Fdc3Diagnostics? diagnostics = null,
        IResultChannelRegistry? resultChannels = null,
        BridgingSchemaCatalog? bridgingSchemas = null)
    {
        _options = options;
        _auth = auth;
        _time = time;
        _log = log;
        _intents = intents;
        _diagnostics = diagnostics;
        _resultChannels = resultChannels;
        switch (options.InboundSchemaCheck)
        {
            case "warn" when bridgingSchemas is not null:
                _schemaReporter = new InboundSchemaReporter(bridgingSchemas, diagnostics, log);
                break;
            case "refuse" when bridgingSchemas is not null:
                _schemaGate = bridgingSchemas;
                break;
        }
    }

    public IReadOnlyList<ConnectedAgent> Connected =>
        _sessions.Values
            .Where(s => s.AssignedName is not null)
            .Select(s => new ConnectedAgent(s.SessionId, s.AssignedName!, s.State, s.LastSeen))
            .OrderBy(a => a.Name, StringComparer.Ordinal)
            .ToList();

    public ValueTask<AgentSession> AcceptAsync(IAgentChannel channel, CancellationToken ct)
    {
        var session = new AgentSession(channel, _options, _time, _log, _diagnostics);
        _sessions[session.SessionId] = session;

        session.TrySend(new HelloMessage
        {
            Payload = new HelloPayload
            {
                DesktopAgentBridgeVersion = _options.BridgeVersion,
                SupportedFdc3Versions = _options.SupportedFdc3Versions,
                AuthRequired = _auth.AuthRequired,
                AuthToken = _auth.BridgeAuthToken,
            },
            Meta = new HelloMeta { Timestamp = _time.GetUtcNow() },
        });

        _log.LogInformation("fdc3 socket {Session} accepted; hello sent (authRequired={AuthRequired})",
            session.SessionId, _auth.AuthRequired);
        return ValueTask.FromResult(session);
    }

    public async ValueTask<AgentFrameOutcome> DeliverAsync(AgentSession session, ReadOnlyMemory<byte> frame, CancellationToken ct)
    {
        var decoded = BridgingFrameCodec.Decode(frame.Span, _options.MaxFrameBytes);
        if (!decoded.IsOk)
        {
            // BridgingError.MalformedMessage is the spec's own member for exactly this
            // ("unparseable frame" is protocol-level, not intent-level). We close rather than
            // answer: before the handshake there is no correlation to answer on, and a peer
            // that cannot frame a message is not one to keep a slot open for.
            _log.LogWarning("fdc3 session {Session} sent an undecodable frame ({Rejection}): {Reason}",
                session.SessionId, decoded.Rejection, decoded.Reason);
            var reason = decoded.Rejection == FrameRejection.TooLarge
                ? AgentCloseReason.FrameTooLarge
                : AgentCloseReason.ProtocolError;
            _diagnostics?.ConnectionRejected(decoded.Rejection == FrameRejection.TooLarge
                ? ConnectionRejectReasons.FrameTooLarge
                : ConnectionRejectReasons.ProtocolError);
            await RemoveAsync(session, reason, BridgingError.MalformedMessage.Value, ct).ConfigureAwait(false);
            return AgentFrameOutcome.Closed;
        }

        using var bridging = decoded.Frame!;
        session.MarkSeen();

        // The schema verdict, REPORTED and not acted on — and not even taken here. Everything below
        // still decides on the hand-written checks (a required member that will not bind is
        // MalformedMessage; a pre-handshake frame closes the socket), so this line changes no
        // outcome and, being a clone onto a queue, no timing either. It is the spec's "validate
        // all messages" MUST made visible: a warning naming the agent, the type and the first
        // violations, and a counter an operator can watch go flat before deciding that refusal is
        // safe for the agents actually on this desktop.
        _schemaReporter?.Report(session.SessionId, session.AssignedName ?? AgentSession.UnnamedAgent, bridging.Type, bridging.Document.RootElement);

        // The refusing posture: the same verdict, taken here and now, and acted on. Everything it
        // does is what the hand-written checks below would do for the malformation THEY can see —
        // a close before the handshake, MalformedMessage on the exchange's own response type after
        // it, a drop for a frame that has no response to refuse on — so switching the posture on
        // widens what counts as malformed and never changes what a refusal looks like.
        if (_schemaGate is not null
            && _schemaGate.Validate(bridging.Document.RootElement, FrameDirection.AgentToBridge) is { } violation)
        {
            return await RefuseAsync(session, bridging, violation, ct).ConfigureAwait(false);
        }

        switch (session.State)
        {
            case AgentConnectionState.Connecting:
                if (bridging.Type != ConnectionStepTypes.Handshake)
                {
                    _log.LogWarning("fdc3 session {Session} sent `{Type}` before handshaking", session.SessionId, bridging.Type);
                    _diagnostics?.ConnectionRejected(ConnectionRejectReasons.ProtocolError);
                    await RemoveAsync(session, AgentCloseReason.ProtocolError, "expected handshake", ct).ConfigureAwait(false);
                    return AgentFrameOutcome.Closed;
                }
                return await HandshakeAsync(session, bridging, ct).ConfigureAwait(false);

            case AgentConnectionState.Active or AgentConnectionState.Degraded:
                // A RESPONSE (findIntentResponse, raiseIntentResponse, …) is this agent replying to
                // a request the BRIDGE initiated — a fan-out or a forwarded raise — correlated by
                // requestUuid. Route it to the waiter on this session; it is never unsolicited.
                if (IntentMessageTypes.IsResponse(bridging.Type))
                {
                    RouteAgentResponse(session, bridging);
                    return AgentFrameOutcome.Accepted;
                }
                // A REQUEST (the agent initiating) goes to the intent surface when wired
                // (kernel/app-direct host). The frame is handed over intact — the router clones
                // anything it needs, since `bridging` is disposed when this method returns; `this`
                // is the peer set for the outbound fan-out/forward direction.
                if (_intents is not null && _intents.Handles(bridging.Type))
                {
                    await _intents.HandleAsync(session, bridging, this, ct).ConfigureAwait(false);
                    return AgentFrameOutcome.Accepted;
                }
                // PrivateChannel traffic for a result channel. It is deliberately NOT subject to the
                // per-agent quotas the intent surface draws: those exist to be answered with a
                // refusal an agent can retry, and every PrivateChannel exchange is "Request only"
                // (agent-bridging/spec.md) — there is no response frame to refuse on, so shedding
                // would be an invisible data loss instead of back-pressure. What bounds this traffic
                // instead is the thing it is fanned out to: the outbound queue depth per session,
                // which already demotes a peer that stops reading.
                if (_resultChannels is not null && PrivateChannelMessageTypes.Is(bridging.Type))
                {
                    return _resultChannels.Route(session, bridging)
                        ? AgentFrameOutcome.Accepted
                        : AgentFrameOutcome.Ignored;
                }
                // An exchange we do not implement but which the spec gives a RESPONSE — `open`,
                // `findInstances`, `getAppMetadata`. The caller is waiting for a frame, so silence
                // costs it a full timeout to learn something we knew immediately. See
                // UnsupportedExchanges for why these are refused rather than built, and why one
                // literal is legal across all three.
                if (UnsupportedExchanges.TryResponseType(bridging.Type, out var responseType))
                {
                    // With no requestUuid there is no correlation to answer on — the same wall the
                    // quota refusal hits, and the same honest outcome.
                    var requestUuid = bridging.Meta.ValueKind == JsonValueKind.Object
                        && bridging.Meta.TryGetProperty("requestUuid", out var u)
                        && u.ValueKind == JsonValueKind.String ? u.GetString() : null;
                    if (requestUuid is not { Length: > 0 })
                    {
                        _log.LogDebug("fdc3 session {Session} sent `{Type}` with no requestUuid; dropped", session.SessionId, bridging.Type);
                        return AgentFrameOutcome.Ignored;
                    }
                    _log.LogInformation(
                        "fdc3 session {Session} sent `{Type}`; refusing with `ResolverUnavailable` — this bridge implements intent exchanges only",
                        session.SessionId, bridging.Type);
                    session.TrySend(UnsupportedExchanges.Refusal(responseType, requestUuid, _options.ContainerAgentName, _time.GetUtcNow()));
                    return AgentFrameOutcome.Accepted;
                }
                // Anything else is well-formed but outside what we implement, AND is a "Request only"
                // exchange with no response frame defined (broadcast, user and app channels, the two
                // PrivateChannel event messages). Dropping it silently is conformant — there is
                // nothing to answer with, and no caller waiting — and is not a reason to kill an
                // otherwise healthy agent. docs/FDC3-COVERAGE.md advertises no such support.
                _log.LogDebug("fdc3 session {Session} sent `{Type}`, which this bridge does not handle",
                    session.SessionId, bridging.Type);
                return AgentFrameOutcome.Ignored;

            default:
                await RemoveAsync(session, AgentCloseReason.ProtocolError, "frame received in a terminal state", ct)
                    .ConfigureAwait(false);
                return AgentFrameOutcome.Closed;
        }
    }

    /// <summary>
    /// Steps 3–6, run as one atomic unit under <see cref="_connectionGate"/>: judge the
    /// credentials, decide the name, merge the channel state, announce to everyone.
    /// </summary>
    private async ValueTask<AgentFrameOutcome> HandshakeAsync(AgentSession session, BridgingFrame frame, CancellationToken ct)
    {
        var handshake = frame.Bind<HandshakeMessage>();
        if (handshake is null)
        {
            _log.LogWarning("fdc3 session {Session} sent a handshake that does not match the schema", session.SessionId);
            _diagnostics?.ConnectionRejected(ConnectionRejectReasons.MalformedHandshake);
            await RemoveAsync(session, AgentCloseReason.ProtocolError, BridgingError.MalformedMessage.Value, ct).ConfigureAwait(false);
            return AgentFrameOutcome.Closed;
        }

        session.Transition(AgentConnectionState.Authenticating);
        session.Metadata = handshake.Payload.ImplementationMetadata;

        var auth = await _auth.AuthenticateAsync(handshake.Payload.AuthToken, ct).ConfigureAwait(false);
        if (!auth.Succeeded)
        {
            _diagnostics?.ConnectionRejected(ConnectionRejectReasons.AuthFailed);
            await RejectAsync(session, handshake.Meta.RequestUuid, auth.FailureMessage ?? "authentication failed", ct)
                .ConfigureAwait(false);
            return AgentFrameOutcome.Closed;
        }

        string? name;
        await _connectionGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            name = AgentNames.Assign(
                handshake.Payload.RequestedName,
                candidate => _byName.ContainsKey(candidate)
                             || string.Equals(candidate, _options.ContainerAgentName, StringComparison.Ordinal),
                deriveOnCollision: _options.DuplicateNamePolicy == "derive");

            if (name is not null)
            {
                session.AssignedName = name;
                _byName[name] = session;
                session.Transition(AgentConnectionState.Active);

                // Step 5: merge before announcing, because step 6 publishes the merged result.
                _channels.Merge(handshake.Payload.ChannelsState);

                session.WasAnnounced = true;
                Broadcast(new ConnectedAgentsUpdateMessage
                {
                    Payload = new ConnectedAgentsUpdatePayload
                    {
                        AddAgent = name,
                        AllAgents = AllAgentsMetadata(),
                        // "The updated state of channels that should be adopted by the agents.
                        //  Should only be set when an agent is connecting to the bridge."
                        ChannelsState = _channels.IsEmpty ? null : _channels.ToPayload(),
                    },
                    Meta = new ConnectionResponseMeta
                    {
                        // "For a new connection, should be the same as the handshake requestUuid."
                        // That is how the joining agent recognises this broadcast as the answer
                        // to its handshake — and how it learns the name it has been given.
                        RequestUuid = handshake.Meta.RequestUuid,
                        ResponseUuid = Guid.NewGuid().ToString(),
                        Timestamp = _time.GetUtcNow(),
                    },
                });
            }
        }
        finally
        {
            _connectionGate.Release();
        }

        if (name is null)
        {
            // Refused, not merged. Handing a second claimant a live name would let any local
            // process evict a healthy peer just by asking politely — the same reasoning that
            // makes a reconnect a fresh session rather than a resumption.
            //
            // Deliberately outside the gate: RejectAsync tears the session down, and teardown
            // takes this same gate. It happens not to deadlock today only because an
            // unannounced session skips the departure broadcast, which is far too subtle a
            // thing to rely on.
            _log.LogWarning("fdc3 session {Session} refused: name `{Requested}` is already assigned",
                session.SessionId, handshake.Payload.RequestedName);
            _diagnostics?.ConnectionRejected(ConnectionRejectReasons.DuplicateName);
            await RejectAsync(session, handshake.Meta.RequestUuid, "the requested agent name is unavailable", ct)
                .ConfigureAwait(false);
            return AgentFrameOutcome.Closed;
        }

        // Counted here, after the announcement, because "accepted" means joined-and-announced —
        // the same moment the population becomes visible to every other agent.
        _diagnostics?.ConnectionAccepted();
        _diagnostics?.AgentJoined();
        _log.LogInformation("fdc3 agent `{Name}` connected on session {Session} (requested `{Requested}`, provider {Provider})",
            name, session.SessionId, handshake.Payload.RequestedName, handshake.Payload.ImplementationMetadata.Provider);
        return AgentFrameOutcome.Accepted;
    }

    /// <summary>
    /// Step 4's failure branch: "the bridge should respond with the below authentication failed
    /// message and the socket should be disconnected by the bridge". Note the ordering — the
    /// frame is queued, then the teardown drains it, so the agent learns why before the socket
    /// dies. A close without the message would be indistinguishable from a crash.
    /// </summary>
    private async ValueTask RejectAsync(AgentSession session, string requestUuid, string message, CancellationToken ct)
    {
        session.TrySend(new AuthenticationFailedMessage
        {
            Payload = new AuthenticationFailedPayload { Message = message },
            Meta = new ConnectionResponseMeta
            {
                RequestUuid = requestUuid,
                ResponseUuid = Guid.NewGuid().ToString(),
                Timestamp = _time.GetUtcNow(),
            },
        });
        session.Transition(AgentConnectionState.Rejected);
        await RemoveAsync(session, AgentCloseReason.Unauthorized, message, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Tear a session down and, if it had joined, announce its departure to everyone else.
    ///
    /// Deliberately NOT cancellable, despite the parameter the interface carries for its
    /// callers' convenience: the first act here is to remove the session from the lookups, so
    /// every await after that point is running against state no one else can see. Abandoning
    /// midway cannot save work — it can only strand the registry with an agent that has left
    /// the tables but was never announced as gone, which no later event repairs. Bounds come
    /// from timeouts instead, which fail in a direction that still finishes the teardown.
    /// </summary>
    public async ValueTask RemoveAsync(AgentSession session, AgentCloseReason reason, string description, CancellationToken ct)
    {
        _ = ct;
        if (!_sessions.TryRemove(session.SessionId, out _)) return;

        var wasRejected = session.State == AgentConnectionState.Rejected;
        var name = session.AssignedName;
        if (name is not null) _byName.TryRemove(name, out _);

        // Bulk eviction's outward face: any fan-out or forwarded raise still awaiting this agent
        // fails now with AgentDisconnected, rather than stalling out its per-agent deadline.
        session.FailAllPending();

        // …and the same for anything it created or held on the channel plane. A result channel is
        // the one thing here with a lifetime longer than a request, so this is where it would leak:
        // a stream whose consumer's socket is gone keeps a container producer running for nobody.
        // The socket closing is the signal, which makes teardown deterministic rather than a
        // timeout on silence.
        _resultChannels?.DropSession(session);

        // Flush anything already queued (an authenticationFailed, a farewell) so a graceful
        // peer still receives it.
        await session.DrainAsync(TimeSpan.FromMilliseconds(_options.DrainTimeoutMs), CancellationToken.None).ConfigureAwait(false);

        // Rejected and Closed are both terminal but they are not the same fact: a rejected
        // agent never joined, so it has no departure to announce. Draining must not erase that.
        session.Transition(wasRejected ? AgentConnectionState.Rejected : AgentConnectionState.Closed);

        // Stop the writer BEFORE touching the transport. A drain that timed out leaves the send
        // pump parked inside WebSocket.SendAsync — which is exactly what a peer that has stopped
        // reading produces — and CloseAsync queues behind that same frame-send lock, so closing
        // first would block here indefinitely and take the departure broadcast, this request,
        // and (through DrainAllAsync) host shutdown with it. Disposal cancels the session token,
        // which aborts the parked send and lets the close proceed.
        await session.DisposeAsync().ConfigureAwait(false);
        try
        {
            // Bounded, because the close handshake is itself a network operation: a peer that
            // is wedged at the TCP level (not merely slow) can leave CloseAsync waiting on an
            // ACK that will never come. A timeout here fails in the only safe direction — we
            // abandon the polite close and carry on to the departure broadcast, which is the
            // part other agents actually depend on.
            using var closeBudget = new CancellationTokenSource(TimeSpan.FromMilliseconds(_options.DrainTimeoutMs));
            await session.CloseChannelAsync(reason, description, closeBudget.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.LogDebug("fdc3 session {Session} close failed (already gone): {Error}", session.SessionId, ex.Message);
        }

        if (!session.WasAnnounced)
        {
            _log.LogInformation("fdc3 session {Session} ended before joining ({Reason})", session.SessionId, reason);
            return;
        }

        // Symmetrical with AgentJoined, which is raised at the announcement: the connected
        // up-down counter tracks the ANNOUNCED population, so a session that never joined must
        // not decrement it — that is how such a counter drifts negative over a long run.
        _diagnostics?.AgentLeft(reason);

        // Step 7. Bulk departure: the agent and everything it fronted leave together, and
        // every remaining agent is told in the same breath. Uncancellable for the reason in
        // the method doc — the session is already out of the tables, so the only way to be
        // wrong here is to skip the announcement.
        await _connectionGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            if (_byName.IsEmpty)
            {
                // "if the last agent disconnects the bridge SHOULD discard its internal
                //  `channelState`, instead of issuing the update."
                _channels.Discard();
                _log.LogInformation("fdc3 agent `{Name}` disconnected; no agents remain, channel state discarded", name);
                return;
            }

            // "For a new connection, should be the same as the handshake requestUuid. Should be
            //  the same as the responseUuid for a disconnection." — a departure answers no
            //  request, so the two uuids are one value.
            var uuid = Guid.NewGuid().ToString();
            Broadcast(new ConnectedAgentsUpdateMessage
            {
                Payload = new ConnectedAgentsUpdatePayload
                {
                    RemoveAgent = name,
                    AllAgents = AllAgentsMetadata(),
                    // "If any agents remain connected, then the `channelState` does not change
                    //  and can be omitted."
                },
                Meta = new ConnectionResponseMeta
                {
                    RequestUuid = uuid,
                    ResponseUuid = uuid,
                    Timestamp = _time.GetUtcNow(),
                },
            });
            _log.LogInformation("fdc3 agent `{Name}` disconnected ({Reason}); {Remaining} remain", name, reason, _byName.Count);
        }
        finally
        {
            _connectionGate.Release();
        }
    }

    public async ValueTask SweepAsync(CancellationToken ct)
    {
        var now = _time.GetUtcNow();
        var handshakeDeadline = TimeSpan.FromMilliseconds(_options.HandshakeTimeoutMs);
        var ttl = TimeSpan.FromMilliseconds(_options.AgentTtlMs);
        var grace = TimeSpan.FromMilliseconds(_options.DegradedGraceMs);

        foreach (var session in _sessions.Values)
        {
            switch (session.State)
            {
                case AgentConnectionState.Connecting or AgentConnectionState.Authenticating
                    when now - session.StateEnteredAt >= handshakeDeadline:
                    // An accepted socket that never handshakes is a slot held by anyone able to
                    // open a TCP connection. The spec bounds neither step, so we do.
                    _log.LogWarning("fdc3 session {Session} did not complete the handshake in time", session.SessionId);
                    _diagnostics?.ConnectionRejected(ConnectionRejectReasons.HandshakeTimeout);
                    session.Transition(AgentConnectionState.Rejected);
                    await RemoveAsync(session, AgentCloseReason.ProtocolError, "handshake timeout", ct).ConfigureAwait(false);
                    break;

                case AgentConnectionState.Active or AgentConnectionState.Degraded when !session.ChannelOpen:
                    // A closed socket is a far stronger liveness signal than any timer, so it
                    // short-circuits the grace period entirely.
                    await RemoveAsync(session, AgentCloseReason.Unresponsive, "socket closed", ct).ConfigureAwait(false);
                    break;

                case AgentConnectionState.Active when now - session.LastSeen >= ttl:
                    // Silent past its TTL: possibly a half-open socket the OS will never report.
                    // Degraded, not closed — being a few seconds late to notice a death is
                    // cheaper than flapping a live agent's whole population out of discovery.
                    _log.LogInformation("fdc3 agent `{Name}` is silent past its TTL; degraded", session.AssignedName);
                    session.Transition(AgentConnectionState.Degraded);
                    break;

                case AgentConnectionState.Degraded when session.ChannelOpen
                        && now - session.LastSeen < ttl
                        && session.TryRecoverDrainedQueue():
                    // The counterpart to MarkSeen's recovery, for the agent that has nothing to
                    // say. A transient overrun degrades a perfectly healthy agent; if it then goes
                    // quiet — which idle is, not dead — no inbound frame ever arrives to recover
                    // it, and the grace below would close it 30s later for the crime of being
                    // briefly outrun by a fan-out storm.
                    //
                    // `LastSeen` inside the TTL is what makes this safe to do without tracking WHY
                    // the session degraded: an agent degraded by SILENCE is past its TTL by
                    // definition (that is the case above), so it can never match here and a
                    // half-open socket still dies on schedule. Only an overflow-degraded session
                    // that has been heard from recently can recover, and only once its queue is
                    // actually empty.
                    _log.LogInformation("fdc3 agent `{Name}` drained its send queue; recovered", session.AssignedName);
                    break;

                case AgentConnectionState.Degraded when session.DegradedSince is { } since && now - since >= grace:
                    _log.LogWarning("fdc3 agent `{Name}` stayed degraded past the grace period; closing", session.AssignedName);
                    await RemoveAsync(session, AgentCloseReason.Unresponsive, "unresponsive", ct).ConfigureAwait(false);
                    break;
            }
        }
    }

    public async ValueTask DrainAllAsync(CancellationToken ct)
    {
        // Concurrently: shutdown's budget is per agent, not per agent times the count, or a
        // desktop with several agents would take seconds to close.
        await Task.WhenAll(_sessions.Values
            .Select(s => RemoveAsync(s, AgentCloseReason.Normal, "bridge shutting down", ct).AsTask()))
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Fan-out to every session that has been named. Deliberately best-effort per recipient:
    /// a rejected enqueue degrades THAT agent and the loop continues, because one wedged
    /// consumer must not cost every other agent its view of the desktop.
    /// </summary>
    private void Broadcast(ConnectedAgentsUpdateMessage update)
    {
        foreach (var session in _byName.Values)
        {
            // Read the state BEFORE the attempt: a refused enqueue is what demotes the session
            // (see AgentSession.TrySend), so asking afterwards would always find it Degraded and
            // turn the first refusal into a close. What separates "slow" from "gone" is whether
            // it was ALREADY degraded when this frame was refused.
            if (session.TrySend(update)) continue;

            // NOTE what this loop deliberately does NOT do: close the agent. A refused enqueue
            // demotes it (AgentSession.TrySend) and the sweep's grace period is the SINGLE closer.
            //
            // An earlier shape closed here when the session was already Degraded — "refused twice
            // means gone". That was defensible only while a queue overflow could be reached from
            // this loop alone, so the two refusals were separated by however far apart joins and
            // leaves happen. Once every send path draws the same verdict, the two collapse into
            // the same instant: one fan-out storm briefly overruns a HEALTHY agent's queue, a
            // third agent happens to join while it is still full, and the agent is torn down
            // having had none of its grace. A closer that fires in microseconds is not a grace
            // period, and evicting a live agent's whole population is the worse failure.
            //
            // The demotion is the operator-facing half kept here, because the connection fan-out
            // is where an overflowing agent is most worth naming in a log.
            _log.LogWarning("fdc3 agent `{Name}` overflowed its send queue; degraded", session.AssignedName);
        }
    }

    // --- IAgentPeers (the outbound direction) -------------------------------

    public IReadOnlyList<AgentSession> ActivePeersExcept(string sessionId) =>
        _sessions.Values
            .Where(s => s.SessionId != sessionId
                        && s.AssignedName is not null
                        && s.State is AgentConnectionState.Active or AgentConnectionState.Degraded)
            .ToList();

    public AgentSession? ByAssignedName(string desktopAgent) =>
        _byName.TryGetValue(desktopAgent, out var session)
        && session.State is AgentConnectionState.Active or AgentConnectionState.Degraded
            ? session
            : null;

    /// <summary>
    /// Detach one agent response frame and hand it to the waiting bridge request on this session.
    /// The frame's document dies when <see cref="DeliverAsync"/> returns, so the payload is cloned;
    /// an error reply is told apart from a success payload by its <c>error</c> string member.
    /// </summary>
    private void RouteAgentResponse(AgentSession session, BridgingFrame frame)
    {
        if (!frame.Meta.TryGetProperty("requestUuid", out var uuidEl)
            || uuidEl.ValueKind != JsonValueKind.String
            || uuidEl.GetString() is not { Length: > 0 } uuid)
        {
            _log.LogWarning("fdc3 session {Session} sent a `{Type}` response with no requestUuid", session.SessionId, frame.Type);
            return;
        }

        var isError = frame.Payload.TryGetProperty("error", out var errEl) && errEl.ValueKind == JsonValueKind.String;
        string? detail = null;
        if (isError
            && frame.Meta.TryGetProperty("errorDetails", out var details)
            && details.ValueKind == JsonValueKind.Array
            && details.GetArrayLength() > 0
            // The element's KIND is checked, not just the array's. `GetString()` throws on any
            // other ValueKind, and this is peer-controlled text on a non-conforming agent's frame
            // — `"errorDetails": [42]` from a connected peer would otherwise escape the receive
            // loop as an unhandled InvalidOperationException. It costs that peer its own socket
            // rather than the bridge, but a field documented as untrusted has to be read like it.
            && details[0].ValueKind == JsonValueKind.String)
        {
            detail = details[0].GetString();
        }
        else if (isError
            && frame.Payload.TryGetProperty("error", out var literal)
            && literal.ValueKind == JsonValueKind.String)
        {
            // The CONFORMANT case, and therefore the usual one: `agentErrorResponse.schema.json`
            // gives an agent's error response no `errorDetails` at all (its meta is closed to
            // requestUuid / responseUuid / timestamp), so the only word a conforming peer gets to
            // say is `payload.error`. The branch above survives for the log's sake on a peer that
            // sends the bridge-side member anyway; it must not be the only way a peer's verdict
            // reaches the log.
            detail = literal.GetString();
        }

        var response = new AgentResponseFrame(frame.Type, frame.Payload.Clone(), isError, detail);
        if (!session.TryRouteResponse(uuid, response))
        {
            // A response with no waiter: a late reply after a deadline, or a duplicate. Harmless,
            // but worth a debug line when chasing a collation that came back short.
            _log.LogDebug("fdc3 session {Session} sent a `{Type}` response for {Uuid} with no waiter", session.SessionId, frame.Type, uuid);
        }
    }

    private List<DesktopAgentImplementationMetadata> AllAgentsMetadata() =>
        _byName.Values
            .Where(s => s.Metadata is not null && s.AssignedName is not null)
            .Select(s => DesktopAgentImplementationMetadata.From(s.Metadata!, s.AssignedName!))
            .OrderBy(m => m.DesktopAgent, StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// Act on a schema violation under the refusing posture. Responses are the one kind of frame
    /// deliberately passed through: they answer a request the bridge made, and the waiter that
    /// made it already applies bind-or-MalformedMessage to what comes back — refusing here would
    /// only turn a named verdict into a silent timeout.
    /// </summary>
    private async ValueTask<AgentFrameOutcome> RefuseAsync(AgentSession session, BridgingFrame bridging, string violation, CancellationToken ct)
    {
        var agent = session.AssignedName ?? AgentSession.UnnamedAgent;
        var known = _schemaGate!.Defines(bridging.Type, FrameDirection.AgentToBridge);
        _diagnostics?.InboundSchemaViolation(known ? bridging.Type : "unknown");

        if (IntentMessageTypes.IsResponse(bridging.Type) && session.State is AgentConnectionState.Active or AgentConnectionState.Degraded)
        {
            _log.LogWarning("fdc3 session {Session} (`{Agent}`) sent a `{Type}` that violates its bridging schema; routed to its waiter, which judges it: {Detail}",
                session.SessionId, agent, bridging.Type, violation);
            RouteAgentResponse(session, bridging);
            return AgentFrameOutcome.Accepted;
        }

        if (session.State == AgentConnectionState.Connecting)
        {
            // Pre-handshake there is nothing to correlate a refusal to, and a peer whose very first
            // frame is malformed is not one to keep a slot open for — the same treatment an
            // unbindable handshake gets, so the close-code table in the wire doc stays one table.
            _log.LogWarning("fdc3 session {Session} sent a `{Type}` that violates its bridging schema before handshaking; closing: {Detail}",
                session.SessionId, bridging.Type, violation);
            _diagnostics?.ConnectionRejected(ConnectionRejectReasons.ProtocolError);
            await RemoveAsync(session, AgentCloseReason.ProtocolError, BridgingError.MalformedMessage.Value, ct).ConfigureAwait(false);
            return AgentFrameOutcome.Closed;
        }

        var requestUuid = bridging.Meta.ValueKind == JsonValueKind.Object
            && bridging.Meta.TryGetProperty("requestUuid", out var uuid)
            && uuid.ValueKind == JsonValueKind.String
            ? uuid.GetString()
            : null;
        if (SchemaRefusals.TryRefusalType(bridging.Type, out var refusalType) && requestUuid is not null)
        {
            // A Request/Response exchange is refused on its response type; a Request-only one on
            // the generic error shape carrying its own type — both per spec.md "Handling
            // Malformed Messages", and SchemaRefusals says which is which.
            _log.LogWarning("fdc3 session {Session} (`{Agent}`) sent a `{Type}` that violates its bridging schema; refused `MalformedMessage` on {RefusalType} {RequestUuid}: {Detail}",
                session.SessionId, agent, bridging.Type, refusalType, requestUuid, violation);
            session.TrySend(SchemaRefusals.MalformedMessage(refusalType, requestUuid, _options.ContainerAgentName, _time.GetUtcNow()));
            return AgentFrameOutcome.Accepted;
        }

        // A request with no requestUuid (nothing to correlate to — "Desktop Agent Bridge
        // implementations should consider request messages that omit `meta.requestUuid` … to be
        // invalid and should discard them"), or a type the protocol does not define: dropped, and
        // said so.
        _log.LogWarning("fdc3 session {Session} (`{Agent}`) sent a `{Type}` that violates its bridging schema; dropped (no requestUuid to answer on, or not a bridging request): {Detail}",
            session.SessionId, agent, bridging.Type, violation);
        return AgentFrameOutcome.Ignored;
    }

    public async ValueTask DisposeAsync()
    {
        await DrainAllAsync(CancellationToken.None).ConfigureAwait(false);
        if (_schemaReporter is not null) await _schemaReporter.DisposeAsync().ConfigureAwait(false);
        _connectionGate.Dispose();
    }
}
