using System.Diagnostics;
using System.Text.Json;
using Fdc3.Core.Connection;
using Fdc3.Core.Diagnostics;
using Fdc3.Core.Protocol;
using Microsoft.Extensions.Logging;
using Platform.Core.Diagnostics;

namespace Fdc3.Core.Intents;

// ============================================================================
// IntentRequestRouter — the wire face of the intent surface, both directions.
//
// AgentSessionRegistry hands any intent-typed REQUEST frame from an Active agent here (a
// RESPONSE frame is a reply to something the bridge itself sent — the registry routes those to
// the waiting fan-out/forward instead). This class binds the FDC3 request, and answers it two
// ways depending on the target:
//
//   LOCAL (container apps): findIntent/raiseIntent resolve against the container's own registry
//   via IntentCatalog — the "outside → in" path (batch 2).
//
//   FAN-OUT / FORWARD (other connected agents): discovery fans findIntent out to every OTHER
//   agent and collates (meta.sources / errorSources); a raise pre-targeted at a remote agent is
//   forwarded down that agent's socket and its two-phase answer relayed back — the "inside → out"
//   path (batch 3). The peer set arrives per-call as `IAgentPeers` so the registry can own this
//   router without a DI cycle, and the peer machinery itself lives behind IPeerIntentBroker,
//   which the CONTAINER-origin entry point (RemoteIntentGateway) shares — this class owns the
//   socket-origin half only, and neither direction has a private copy of the fan-out.
//
//   *** FDC3 Desktop Agent Bridging has NO addIntentListener message. ***
//   An agent never declares its apps to the bridge; the ONLY discovery mechanism the spec
//   defines is findIntent fan-out, collated by the bridge. So remote apps are never registered
//   into CapabilityRegistry (and so never reach the MCP surface — that exclusion is structural,
//   not a filter). If fan-out latency ever bites, the fix is a bridge-side CACHE keyed on
//   connectedAgentsUpdate — NOT a wire extension. This seam is deliberately swappable.
//
// Slow work never holds the receive loop: every handler runs on a background task, and anything
// it needs from the frame (the context especially) is cloned out first — the frame's JsonDocument
// dies when DeliverAsync returns.
// ============================================================================

/// <summary>Handles the intent-surface request frames an Active agent sends.</summary>
public interface IIntentRequestRouter
{
    /// <summary>True if <paramref name="type"/> is an intent-surface request this router answers.</summary>
    bool Handles(string type);

    /// <summary>
    /// Bind and answer one intent-surface frame. <paramref name="peers"/> is the set of other
    /// connected agents, for the outbound fan-out/forward direction. Returns once the request has
    /// been accepted (a background task owns any slow work), never blocking on a slow peer.
    /// </summary>
    ValueTask HandleAsync(AgentSession session, BridgingFrame frame, IAgentPeers peers, CancellationToken ct);
}

public sealed class IntentRequestRouter(
    IIntentCatalog catalog,
    IPeerIntentBroker peerBroker,
    IRaiseLoopGuard loopGuard,
    ContextSchemaCatalog contexts,
    Fdc3BridgeOptions options,
    TimeProvider time,
    ILogger<IntentRequestRouter> log,
    Fdc3Diagnostics? diagnostics = null,
    IResultChannelRegistry? resultChannels = null) : IIntentRequestRouter
{
    /// <summary>
    /// Captured from the primary constructor so the nested <see cref="SocketRelay"/> can reach it: a
    /// primary-constructor parameter is in scope for instance members but not through a
    /// <c>router.</c> qualifier from a nested type.
    /// </summary>
    private readonly IResultChannelRegistry? _resultChannels = resultChannels;

    public bool Handles(string type) => IntentMessageTypes.IsRequest(type);

    public ValueTask HandleAsync(AgentSession session, BridgingFrame frame, IAgentPeers peers, CancellationToken ct)
    {
        // Everything is parsed and cloned out of the frame HERE, synchronously — the frame's
        // JsonDocument dies when DeliverAsync returns, and every handler below runs on a
        // background task that outlives it.
        var requestUuid = RequestUuidOf(frame);
        var destination = DestinationAgentOf(frame);

        // ADMISSION, before any work is scheduled. See the note on Admit for why both per-agent
        // quotas are drawn here rather than at frame delivery.
        var rejection = session.Quota.TryAdmit(out var lease);
        if (rejection != QuotaRejection.None)
        {
            RejectForQuota(session, frame.Type, requestUuid, rejection);
            return ValueTask.CompletedTask;
        }

        // DUPLICATE SUPPRESSION, after admission and before any dispatch.
        //
        // Ordered after the quota deliberately: a duplicate is still a frame the agent sent, so it
        // should count against the rate ceiling — an agent flooding one repeated id is exactly the
        // shape the blunt control exists for. It also gives the ledger its size bound for free, since
        // an id is only ever recorded on an admitted request.
        //
        // NOTHING IS SENT BACK. The FDC3 vocabulary has no member meaning "duplicate request", and
        // there is no need to reach for a near-miss: the FIRST request is still running under this
        // very id and its answer will arrive on it. One id, one answer, which is what the id means.
        // Sending a second frame here would put two responses on one correlation — the confusion the
        // id exists to prevent — and would race the genuine answer.
        var scope = lease!;
        if (requestUuid is not null)
        {
            if (!session.Requests.TryBegin(requestUuid, out var registration))
            {
                lease!.Dispose();
                diagnostics?.RequestRejected(OperationOf(frame.Type), RequestRejectReasons.DuplicateRequestUuid);
                log.LogWarning(
                    "fdc3 agent `{Name}` (session {Session}) re-sent requestUuid {RequestUuid} while the first `{Type}` was still in flight; not dispatched again (the original answers on that id)",
                    session.AssignedName ?? "unnamed", session.SessionId, requestUuid, frame.Type);
                return ValueTask.CompletedTask;
            }
            scope = new RequestScope(lease!, registration!);
        }

        // The scope is this method's until a branch hands it to a background task; anything that
        // returns without scheduling work must give the slot straight back, or a stream of
        // malformed frames would drain an agent's own capacity with no request to show for it.
        var handedOff = false;
        try
        {
            switch (frame.Type)
            {
                case IntentMessageTypes.FindIntentRequest:
                {
                    if (requestUuid is null || !Fdc3Json.TryBind<FindIntentRequestPayload>(frame.Payload, out var payload))
                    {
                        log.LogWarning("fdc3 session {Session} sent a malformed findIntentRequest", session.SessionId);
                        if (requestUuid is not null) SendError(session, IntentMessageTypes.FindIntentResponse, BridgingError.MalformedMessage, requestUuid, "malformed findIntentRequest");
                        break;
                    }
                    var intent = payload.Intent;
                    var context = payload.Context?.Clone();
                    var resultType = payload.ResultType;
                    var askerApp = AppSourceOf(frame);
                    Background(session, IntentMessageTypes.FindIntentResponse, IntentOperations.FindIntent, requestUuid, ctk => RunFindIntentAsync(session, requestUuid, intent, context, resultType, peers, destination, askerApp, ctk), scope, ct);
                    handedOff = true;
                    break;
                }
                case IntentMessageTypes.FindIntentsByContextRequest:
                {
                    if (requestUuid is null || !Fdc3Json.TryBind<FindIntentsByContextRequestPayload>(frame.Payload, out var payload))
                    {
                        log.LogWarning("fdc3 session {Session} sent a malformed findIntentsByContextRequest", session.SessionId);
                        if (requestUuid is not null) SendError(session, IntentMessageTypes.FindIntentsByContextResponse, BridgingError.MalformedMessage, requestUuid, "malformed findIntentsByContextRequest");
                        break;
                    }
                    var context = payload.Context.Clone();
                    var resultType = payload.ResultType;
                    var askerApp = AppSourceOf(frame);
                    Background(session, IntentMessageTypes.FindIntentsByContextResponse, IntentOperations.FindIntentsByContext, requestUuid, ctk => RunFindIntentsByContextAsync(session, requestUuid, context, resultType, peers, destination, askerApp, ctk), scope, ct);
                    handedOff = true;
                    break;
                }
                case IntentMessageTypes.RaiseIntentRequest:
                    // RunRaiseIntent owns the lease from here, including its own early returns:
                    // its two spawning branches and its three refusals are all inside it.
                    RunRaiseIntent(session, frame, requestUuid, peers, destination, scope, ct);
                    handedOff = true;
                    break;
            }
        }
        finally
        {
            if (!handedOff) scope.Dispose();
        }
        return ValueTask.CompletedTask;
    }

    // ------------------------------------------------------------------------
    // WHERE THE PER-AGENT QUOTAS SIT, AND WHY.
    //
    // Both ceilings — max in-flight and requests/sec — are drawn at this one point: the entry to
    // a socket-origin REQUEST. The obvious alternative for the rate ceiling is earlier, at frame
    // delivery (AgentSessionRegistry.DeliverAsync), on the reasoning that blunt abuse control
    // should not care whether the abuse is intent-shaped. Two facts decide against it.
    //
    //   Everything else that arrives on an Active agent's socket is either a RESPONSE to a
    //   request the bridge itself made, or a type this bridge does not implement. Throttling the
    //   first is self-harm: a peer answering our fan-out is doing exactly what we asked, and
    //   dropping its answer converts a healthy peer into an errorSource. The second is already
    //   free — it is dropped after MarkSeen without allocating anything. So a frame-level ceiling
    //   would protect nothing that this one does not, and would break the one case that matters.
    //
    //   A quota rejection has to be ANSWERED, and only here is there enough to answer with. The
    //   conformant refusal is a bridgeErrorResponse whose `type` matches the request's and whose
    //   `meta.requestUuid` quotes it; at the frame layer the only remedy available is closing the
    //   socket, which is the wrong verdict entirely — a quota says "later", not "never again".
    //
    // The frame layer keeps the controls whose remedy IS a close: an undecodable or oversized
    // frame, and a non-handshake frame before the handshake. Those bound MEMORY and admit no
    // retry. These bound CAPACITY and are meant to be retried.
    //
    // Scoping: the quota lives on AgentSession (per socket, released by its teardown) rather than
    // on this singleton router keyed by agent name — see AgentQuota for why a reconnect must not
    // inherit or reset an allowance.
    // ------------------------------------------------------------------------

    /// <summary>
    /// Refuse a request that hit a per-agent ceiling.
    ///
    /// **The error literal, and the honest deviation it represents.** FDC3's error vocabulary
    /// (<c>api/common.schema.json#/$defs/ErrorMessages</c>, flattened into
    /// <see cref="ResponseErrorDetail"/>) has no member meaning "rate limited" or "too many
    /// requests" — the closed union was read member by member before this line was written. Of
    /// the candidates, <c>ResolveError.ResolverUnavailable</c> is the only one whose normative
    /// definition actually describes what happened: *"Returned if the FDC3 desktop agent
    /// implementation is not currently able to handle the request."* (v2.2.3,
    /// <c>website/docs/api/ref/Errors.md</c>). "Not currently able" is precisely a quota — the
    /// request is refused now and would succeed later, which is the retryability the design's
    /// limits table asks for.
    ///
    /// The rejected alternatives, for the next reader: <c>ResolverTimeout</c> is specified for
    /// "a timeout [that] cancels an intent resolution that required user interaction", and the
    /// same paragraph explicitly redirects the non-UI case here — *"Please use
    /// `ResolverUnavailable` instead for situations where a resolver UI or similar fails."*
    /// <c>IntentDeliveryFailed</c> is about a target that could not be reached ("could not be
    /// delivered to the selected application or instance"), which presumes we tried and we did
    /// not. The <c>BridgingError</c> members all describe the bridge's own transport
    /// (<c>AgentDisconnected</c>, <c>NotConnectedToBridge</c>, <c>ResponseToBridgeTimedOut</c>,
    /// <c>MalformedMessage</c>), none of which happened.
    ///
    /// The imprecision that remains is real and is recorded in docs/FDC3-COVERAGE.md: an agent
    /// cannot tell a quota rejection from the bridge's internal-error path, which uses the same
    /// literal. The human sentence that WOULD distinguish them ("agent X exceeded its in-flight
    /// ceiling of N") goes to the log and nowhere near the wire — a bridging frame's error fields
    /// are typed as the closed union, and inventing a member or bolting on a non-spec field is
    /// what breaks every agent that validates its frames.
    /// </summary>
    private void RejectForQuota(AgentSession session, string requestType, string? requestUuid, QuotaRejection rejection)
    {
        var operation = OperationOf(requestType);
        var reason = rejection == QuotaRejection.Rate ? RequestRejectReasons.RateLimit : RequestRejectReasons.InFlightLimit;
        diagnostics?.RequestRejected(operation, reason);

        var limit = rejection == QuotaRejection.Rate
            ? $"{options.MaxRequestsPerSecondPerAgent} request(s)/second"
            : $"{options.MaxInFlightRequestsPerAgent} in-flight request(s)";
        log.LogWarning("fdc3 agent `{Name}` (session {Session}) exceeded its quota of {Limit}; refusing {Type}",
            session.AssignedName ?? "unnamed", session.SessionId, limit, requestType);

        // No requestUuid means no correlation to answer on. Dropping is the only honest outcome —
        // and the frame was already counted, so the shedding is still visible.
        if (requestUuid is null) return;
        SendError(session, IntentMessageTypes.ResponseFor(requestType), ResolveError.ResolverUnavailable, requestUuid,
            $"per-agent quota exceeded ({limit})");
    }

    private static string OperationOf(string requestType) => requestType switch
    {
        IntentMessageTypes.FindIntentRequest => IntentOperations.FindIntent,
        IntentMessageTypes.FindIntentsByContextRequest => IntentOperations.FindIntentsByContext,
        _ => IntentOperations.RaiseIntent,
    };

    /// <summary>
    /// One request's two admissions — its quota slot and its request-id claim — released together.
    /// They are bundled rather than tracked separately because they have exactly one lifetime
    /// between them: every path that returns a slot must also free the id, or an agent that sent a
    /// malformed frame could never use that id again on a session it still holds.
    /// </summary>
    private sealed class RequestScope(IDisposable lease, IDisposable request) : IDisposable
    {
        public void Dispose()
        {
            // The id is released even if returning the quota slot throws: a leaked slot shrinks an
            // agent's capacity, but a leaked id is permanently unusable, and the second is worse.
            try { lease.Dispose(); }
            finally { request.Dispose(); }
        }
    }

    /// <summary>
    /// Run one handler on a background task with a uniform failure backstop — and with the
    /// in-flight counter and the quota lease scoped to exactly that task. Both belong HERE rather
    /// than in each handler because this is the only place that owns the whole lifetime of one
    /// socket-origin request, including the failure paths.
    /// </summary>
    private void Background(AgentSession session, string responseType, string operation, string requestUuid, Func<CancellationToken, Task> run, IDisposable lease, CancellationToken ct) =>
        // Scheduled on CancellationToken.None, not on `ct`: a Task.Run whose token is already
        // cancelled never invokes its delegate, which would strand the quota slot this request is
        // holding. The body observes `ct` for the actual shutdown behaviour, so nothing is lost.
        _ = Task.Run(async () =>
        {
            using var slot = lease;
            using var inFlight = diagnostics?.TrackRequest(IntentDirections.Socket, operation);
            try
            {
                await run(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { /* shutdown */ }
            catch (Exception ex)
            {
                log.LogError(ex, "fdc3 {Type} on session {Session} failed", responseType, session.SessionId);
                SendError(session, responseType, ResolveError.ResolverUnavailable, requestUuid, "internal error");
            }
        }, CancellationToken.None);

    // --- discovery: local + fan-out ------------------------------------------

    // ------------------------------------------------------------------------
    // WHO ANSWERS A DISCOVERY REQUEST — the bridge's forwarding rule, both branches.
    //
    // agent-bridging/spec.md:887 gives the bridge two branches for a request, and which one runs
    // is decided by ONE field:
    //
    //   - if the message includes a `meta.destination` field,
    //     - forward it to the specified destination agent,
    //     - annotate the request as requiring only a response from the specified agent,
    //     - await the response or the specified timeout.
    //   - else
    //     - forward it to all other Desktop Agents (not including the source), ...
    //
    // For a raise the two branches usually agree, because :531 makes the sending agent copy its
    // `app` argument into `meta.destination` — so reading either field lands on the same agent.
    // Discovery has no `payload.app` at ALL, which makes `meta.destination` the ONLY way to express
    // "ask just this one agent". Fanning such a request out is not a smaller conformance point than
    // it looks: the caller asked one agent and gets an answer collated from every agent, so the
    // apps it must choose between are not the ones it scoped its question to.
    //
    // The container is an agent like any other here (it holds `Fdc3BridgeOptions.ContainerAgentName`),
    // so a destination naming it means "the container's own registry, and no peer" — the mirror of a
    // destination naming a peer, which means that peer and NOT the local registry.
    // ------------------------------------------------------------------------

    /// <summary>
    /// Which agents answer one discovery request. <paramref name="AskContainer"/> consults the
    /// container's own registry; <paramref name="Peer"/> is the single destination agent, or null
    /// for "every peer" when <paramref name="AskPeers"/> is set.
    /// </summary>
    private readonly record struct DiscoveryRoute(bool AskContainer, bool AskPeers, AgentSession? Peer);

    /// <summary>
    /// Resolve <c>meta.destination</c> into a route, or answer the request and return null.
    ///
    /// The one refusal here is a destination naming an agent that is not connected, which is
    /// <c>ResolveError.DesktopAgentNotFound</c> — "Returned if a specified target Desktop Agent is
    /// not currently connected to the Desktop Agent Bridge" (<c>api/ref/Errors.md</c>) — the same
    /// literal the pre-targeted raise path already answers for the same condition, so a client sees
    /// one verdict for one fact rather than two shapes of "who?".
    /// </summary>
    private DiscoveryRoute? RouteDiscovery(AgentSession session, string responseType, string requestUuid, string? destination, IAgentPeers peers)
    {
        if (destination is null) return new DiscoveryRoute(AskContainer: true, AskPeers: true, Peer: null);
        if (string.Equals(destination, options.ContainerAgentName, StringComparison.Ordinal))
        {
            return new DiscoveryRoute(AskContainer: true, AskPeers: false, Peer: null);
        }
        var peer = peers.ByAssignedName(destination);
        if (peer is null)
        {
            SendError(session, responseType, ResolveError.DesktopAgentNotFound, requestUuid, $"no connected agent '{destination}'");
            return null;
        }
        return new DiscoveryRoute(AskContainer: false, AskPeers: true, Peer: peer);
    }

    private async Task RunFindIntentAsync(AgentSession session, string requestUuid, string intent, JsonElement? context, string? resultType, IAgentPeers peers, string? destination, AppIdentifier? askerApp, CancellationToken ct)
    {
        if (RouteDiscovery(session, IntentMessageTypes.FindIntentResponse, requestUuid, destination, peers) is not { } route) return;

        // Local: the container's own apps.
        var local = route.AskContainer ? catalog.FindIntent(intent, context, resultType) : null;
        var apps = new List<AppMetadata>(local?.Apps ?? []);
        var collation = new IntentCollation();
        if (local is not null) collation.Sources.Add(Agent(options.ContainerAgentName));

        // Fan out to every OTHER agent — or to the single destination agent — in parallel, each on
        // its own deadline.
        var find = new FindIntentRequestPayload { Intent = intent, Context = context, ResultType = resultType };
        if (route.AskPeers)
        {
            await peerBroker.FanOutAsync(IntentMessageTypes.FindIntentRequest, find, Ask(session, peers, askerApp), collation, (resp, agent) =>
            {
                // A peer whose answer does not bind is not consumed (false), so it collates as an
                // errorSource like any other unusable reply — one malformed peer never costs the
                // others their contribution.
                if (!Fdc3Json.TryBind<FindIntentSuccessResponsePayload>(resp.Payload, out var body)) return false;
                if (body.AppIntent.Apps is { } peerApps) apps.AddRange(PeerIntentBroker.Stamp(peerApps, agent));
                return true;
            }, route.Peer, ct).ConfigureAwait(false);
        }

        // findIntent's failure rule: "This includes the case where no apps are found that resolve the
        // intent, when the ResolveError.NoAppsFound message should be used" (spec/fdc3/v2.2.3/website/
        // docs/api/ref/DesktopAgent.md, findIntent; link markup removed). Only when everyone asked
        // answered: with a failing peer the honest answer is the partial one, an empty success
        // carrying errorSources, because that peer might have had the app.
        if (apps.Count == 0 && collation.ErrorSources.Count == 0)
        {
            SendError(session, IntentMessageTypes.FindIntentResponse, ResolveError.NoAppsFound, requestUuid, $"no app registers intent '{intent}'");
            return;
        }
        SendCollated(session, IntentMessageTypes.FindIntentResponse,
            new FindIntentSuccessResponsePayload { AppIntent = new AppIntent { Intent = new IntentMetadata { Name = intent }, Apps = apps } },
            requestUuid, collation);
    }

    private async Task RunFindIntentsByContextAsync(AgentSession session, string requestUuid, JsonElement context, string? resultType, IAgentPeers peers, string? destination, AppIdentifier? askerApp, CancellationToken ct)
    {
        if (RouteDiscovery(session, IntentMessageTypes.FindIntentsByContextResponse, requestUuid, destination, peers) is not { } route) return;

        // Merge AppIntents by intent name across container + every peer.
        var byIntent = new Dictionary<string, List<AppMetadata>>(StringComparer.Ordinal);
        // `agent` is null for the container's own answer (IntentCatalog already stamps it) and the
        // answering peer for a fanned-out one, which the bridge — not the peer — must stamp.
        void Merge(IEnumerable<AppIntent> appIntents, DesktopAgentIdentifier? agent)
        {
            foreach (var ai in appIntents)
            {
                if (!byIntent.TryGetValue(ai.Intent.Name, out var list)) byIntent[ai.Intent.Name] = list = [];
                list.AddRange(agent is { } a ? PeerIntentBroker.Stamp(ai.Apps, a) : ai.Apps);
            }
        }

        var local = route.AskContainer ? catalog.FindIntentsByContext(context, resultType) : [];
        Merge(local, agent: null);
        var collation = new IntentCollation();
        if (local.Count > 0) collation.Sources.Add(Agent(options.ContainerAgentName));

        var find = new FindIntentsByContextRequestPayload { Context = context, ResultType = resultType };
        if (route.AskPeers)
        {
            await peerBroker.FanOutAsync(IntentMessageTypes.FindIntentsByContextRequest, find, Ask(session, peers, askerApp), collation, (resp, agent) =>
            {
                // Same contract as findIntent's collation above: an unbindable peer answer is not
                // consumed, so it becomes an errorSource rather than an exception out of the fan-out.
                if (!Fdc3Json.TryBind<FindIntentsByContextSuccessResponsePayload>(resp.Payload, out var body)) return false;
                Merge(body.AppIntents, agent);
                return true;
            }, route.Peer, ct).ConfigureAwait(false);
        }

        var appIntents = byIntent
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => new AppIntent { Intent = new IntentMetadata { Name = kv.Key }, Apps = kv.Value })
            .ToList();
        // findIntentsByContext's failure rule: "This includes the case where no intents with
        // associated apps are found, when the `ResolveError.NoAppsFound` message should be used"
        // (spec/fdc3/v2.2.3/website/docs/api/ref/DesktopAgent.md, findIntentsByContext). The same
        // condition as findIntent: NoAppsFound only when nothing was found AND everyone asked
        // answered. With a failing peer the honest answer is the partial one (an empty list plus
        // errorSources), because that peer might have had the app.
        if (appIntents.Count == 0 && collation.ErrorSources.Count == 0)
        {
            SendError(session, IntentMessageTypes.FindIntentsByContextResponse, ResolveError.NoAppsFound, requestUuid,
                "no app registers an intent for this context");
            return;
        }
        SendCollated(session, IntentMessageTypes.FindIntentsByContextResponse,
            new FindIntentsByContextSuccessResponsePayload { AppIntents = appIntents }, requestUuid, collation);
    }

    /// <summary>
    /// This session as an asker: its assigned name is stamped on peer requests, the app it
    /// disclosed in <c>meta.source</c> is forwarded beside that stamp, and it is excluded from its
    /// own fan-out.
    /// </summary>
    private static PeerAsk Ask(AgentSession asker, IAgentPeers peers, AppIdentifier? askerApp) =>
        new(peers, asker.AssignedName ?? "unknown", asker.SessionId, askerApp);

    // --- raiseIntent: local or forwarded -------------------------------------

    private void RunRaiseIntent(AgentSession session, BridgingFrame frame, string? requestUuid, IAgentPeers peers, string? destination, IDisposable lease, CancellationToken ct)
    {
        // The lease is released by whichever exit this method takes: each refusal disposes it
        // before returning, and each spawning branch hands it to MeasureRaiseAsync's finally.
        // VALIDATION IS THE BRIDGE'S JOB, AND THE RAISE SCHEMA ASKS FOR MORE THAN THE ENVELOPE DOES.
        //
        // `agent-bridging/spec.md:861`: *"It is the Bridge's responsibility to validate all messages
        // that flow to and from Desktop Agents. When a request message is malformed the bridge MUST
        // send a bridge error response message with `BridgingError.MalformedMessage` error to the
        // sender."* So "malformed" is whatever THIS message's schema says, not whatever the generic
        // envelope says — and `bridging/raiseIntentAgentRequest.schema.json` gives its meta
        // `required: ["requestUuid", "timestamp", "destination", "source"]`, tightening the generic
        // `agentRequest` meta's `["requestUuid", "timestamp"]`.
        //
        // We used to accept a raise with neither, on the reasoning that we could route from
        // `payload.app.desktopAgent` and did not need `source` to function. That reasoning answers
        // the wrong question: the bridge validates because the STANDARD says it must, not because
        // it personally needs the field. Accepting these was a MUST violation dressed up as
        // tolerance — and the tolerant direction is the harmful one for an integrator, because a
        // client built against it emits frames a conforming bridge rejects, and nothing here would
        // ever have told them.
        //
        // Presence is what is checked, not shape. `source` is a `oneOf [AppIdentifier,
        // DesktopAgentIdentifier]`, so an agent-only source is legitimate; and `:531` makes
        // `destination.desktopAgent` a SHOULD rather than a MUST, so a destination without one is
        // honoured (it falls through to the container branch) rather than refused.
        var hasSource = HasMetaObject(frame, "source");
        var hasDestination = HasMetaObject(frame, "destination");
        if (requestUuid is null
            || !Fdc3Json.TryBind<RaiseIntentRequestPayload>(frame.Payload, out var payload)
            || string.IsNullOrEmpty(payload.App.AppId)
            || !hasSource
            || !hasDestination)
        {
            lease.Dispose();
            var missing = !hasSource && !hasDestination ? "meta.source and meta.destination"
                : !hasSource ? "meta.source"
                : !hasDestination ? "meta.destination"
                : "payload";
            log.LogWarning("fdc3 session {Session} sent a malformed raiseIntentRequest (missing {Missing})", session.SessionId, missing);
            SendError(session, IntentMessageTypes.RaiseIntentResponse, BridgingError.MalformedMessage, requestUuid ?? "unknown", $"malformed raiseIntentRequest (missing {missing})");
            return;
        }

        var context = payload.Context.Clone();
        var app = payload.App;
        // `meta.destination` FIRST, `payload.app.desktopAgent` as the fallback — the spec's routing
        // key, then the value a conformant agent copies it FROM. For a conformant raise the two
        // agree (:531 makes the sending agent copy its `app` argument into `meta.destination`), which
        // is exactly why reading only the fallback looked correct for so long. It comes apart when
        // an agent sets the routing key and leaves `desktopAgent` off the app identifier, which is
        // legal — `desktopAgent` is optional on `AppIdentifier` — and which we would otherwise
        // resolve against the CONTAINER's registry, silently raising at a local app of the same
        // appId rather than at the agent the caller addressed.
        var targetAgent = destination ?? app.DesktopAgent;
        // Who ASKED, as the origin agent disclosed it. `meta.source` is optional on an agentRequest
        // and only the bridge's stamp of the agent name is trusted, so this is used for one thing:
        // a result channel's holder identity, which the spec wants as a full AppIdentifier on every
        // message repeated to it. Absent, the holder is addressed by agent alone.
        var originApp = AppSourceOf(frame);

        // Remote target: a raise pre-targeted at another connected agent is forwarded to it.
        if (targetAgent is not null && !string.Equals(targetAgent, options.ContainerAgentName, StringComparison.Ordinal))
        {
            // The standard-context gate, applied HERE rather than before the branch above,
            // because the local branch gets the identical check inside IntentCatalog.RaiseAsync
            // alongside the target's registered inputSchema. This is the path that has nothing
            // else: a remote agent never declares its apps to a bridge (there is no bridging
            // addIntentListener), so the only contract available to judge the context against is
            // the standard's own — check it here or forward anything.
            if (contexts.Validate(context) is { } malformed)
            {
                lease.Dispose();
                SendError(session, IntentMessageTypes.RaiseIntentResponse, ResolveError.MalformedContext, requestUuid, malformed);
                return;
            }
            var target = peers.ByAssignedName(targetAgent);
            if (target is null)
            {
                lease.Dispose();
                SendError(session, IntentMessageTypes.RaiseIntentResponse, ResolveError.DesktopAgentNotFound, requestUuid, $"no connected agent '{targetAgent}'");
                return;
            }
            // An agent raising at itself through the bridge is nonsensical, and is the one cycle a
            // single-bridge star can form without the container being involved. The cycle that
            // needs the container — agent → container app → back at that agent — is IRaiseLoopGuard's,
            // registered around the local raise below.
            if (target.SessionId == session.SessionId)
            {
                lease.Dispose();
                SendError(session, IntentMessageTypes.RaiseIntentResponse, ResolveError.TargetAppUnavailable, requestUuid, "an agent cannot raise at itself through the bridge");
                return;
            }
            var relay = new SocketRelay(this, session, requestUuid, originApp);
            // `payload.app` on a bridged raise is an `AppDestination` — `desktopAgent` required
            // (raiseIntentAgentRequest.schema.json → common.schema.json#/$defs/AppDestination), and
            // what leaves this bridge names the agent the raise was RESOLVED to — the target's
            // assigned name — unconditionally. Routing reads `meta.destination` first (above), so an
            // origin may legally have named agent X there and left `desktopAgent` off its app, or
            // written a different name on it; either way the forwarded `app` and the forwarded
            // `meta.destination` must agree, and the resolved target is the one fact here the bridge
            // owns.
            var forwardApp = app with { DesktopAgent = targetAgent };
            var forward = new RaiseIntentRequestPayload { Intent = payload.Intent, Context = context, App = forwardApp };
            _ = Task.Run(() => MeasureRaiseAsync(targetAgent, relay, lease,
                () => peerBroker.ForwardRaiseAsync(target, forward, Ask(session, peers, originApp), relay, ct)), CancellationToken.None);
            return;
        }

        // Local (container) target: the batch-2 path, unchanged.
        var localRelay = new SocketRelay(this, session, requestUuid, originApp);
        _ = Task.Run(() => MeasureRaiseAsync(options.ContainerAgentName, localRelay, lease,
            () => RunLocalRaiseAsync(session, requestUuid, payload.Intent, context, app, originApp, localRelay, ct)), CancellationToken.None);
    }

    /// <summary>
    /// The socket-origin raise, measured: one in-flight slot, one span, one settled-duration
    /// observation. The span is the PARENT of whatever the broker starts for a forwarded leg, so
    /// a chain that leaves this process reads as nested spans right up to the socket — and stops
    /// there, deliberately, because no trace context rides an FDC3 bridging frame.
    ///
    /// The outcome comes from the relay rather than from whether this task threw: a raise that
    /// answers the origin with a <c>bridgeErrorResponse</c> completes normally here, and calling
    /// that "ok" would make the error rate permanently zero.
    /// </summary>
    private async Task MeasureRaiseAsync(string agent, SocketRelay relay, IDisposable lease, Func<Task> run)
    {
        using var slot = lease;
        using var inFlight = diagnostics?.TrackRequest(IntentDirections.Socket, IntentOperations.RaiseIntent);
        using var activity = diagnostics?.StartActivity(Fdc3Diagnostics.RaiseActivityName, ActivityKind.Server);
        activity?.SetTag(DiagnosticTags.Direction, IntentDirections.Socket);
        activity?.SetTag(DiagnosticTags.Agent, agent);
        var started = time.GetTimestamp();
        try
        {
            await run().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The uniform failure backstop this method used to lack. `Background` has had one since
            // 4a; a raise did not, because its two branches each answer on their own paths and it
            // LOOKED as though every exit was covered. An exception escaping the broker slipped
            // between them and cost the origin agent its response entirely — the one outcome a
            // request/response protocol must never produce — while the exception itself went
            // unobserved on a fire-and-forget task.
            log.LogError(ex, "fdc3 raise at `{Agent}` failed unexpectedly", agent);
        }
        finally
        {
            // Answered here rather than in the catch, because a raise can also finish WITHOUT
            // throwing and without answering: a cancelled run returns quietly on shutdown. Both are
            // the same fact to the agent waiting on the socket, so both are answered in one place.
            // The latch inside makes this a no-op on every ordinary path.
            relay.EnsureAnswered();
            var outcome = relay.Outcome;
            activity?.SetTag(DiagnosticTags.Outcome, outcome);
            activity?.SetStatus(outcome == DiagnosticOutcomes.Ok ? ActivityStatusCode.Ok : ActivityStatusCode.Error);
            diagnostics?.RaiseSettled(IntentDirections.Socket, agent, outcome, time.GetElapsedTime(started).TotalMilliseconds);
        }
    }

    /// <summary>
    /// Relay a forwarded raise's two phases straight back down the origin's socket, as they
    /// arrive. The agent-origin direction never collapses the two phases: the socket carries both
    /// messages the spec defines, and the origin agent's client is waiting for exactly that.
    /// </summary>
    private sealed class SocketRelay(IntentRequestRouter router, AgentSession origin, string originUuid, AppIdentifier? originApp) : IRaiseRelay
    {
        private int _failed;
        private int _resolved;
        private int _settled;

        /// <summary>
        /// What the origin was ultimately told, for the raise-duration tag. Read after the raise
        /// has settled, from a different thread than the one that wrote it (a peer's receive loop),
        /// hence the interlocked write and volatile read.
        /// </summary>
        public string Outcome => Volatile.Read(ref _failed) == 0 ? DiagnosticOutcomes.Ok : DiagnosticOutcomes.Error;

        /// <summary>Record a failure the LOCAL path sent itself, which never routes through <see cref="Failed"/>.</summary>
        public void MarkFailed() => Interlocked.Exchange(ref _failed, 1);

        /// <summary>
        /// Claim the right to send this raise's ONE terminal frame. Every path that answers the
        /// origin — both relayed arms, both local arms, and the backstop — goes through this latch,
        /// which is what lets the backstop be unconditional: it cannot double-answer a raise that
        /// already settled, so it needs no knowledge of which path ran.
        /// </summary>
        public bool TrySettle() => Interlocked.Exchange(ref _settled, 1) == 0;

        /// <summary>Phase 1 has gone out, so a later failure belongs to phase 2's error space.</summary>
        public void MarkResolved() => Volatile.Write(ref _resolved, 1);

        /// <summary>
        /// The backstop. If this raise never produced a terminal frame — an exception escaped, or a
        /// shutdown cancelled it — answer one now, so the agent fails fast instead of waiting out its
        /// own timeout on a request nobody will ever settle. A no-op when the raise answered
        /// normally, which is every ordinary path.
        ///
        /// <c>ResolverUnavailable</c> for the same reason the quota refusal uses it: it is the only
        /// member of the closed union meaning "not currently able to handle the request", and this IS
        /// that, from the caller's side. The phase follows <see cref="MarkResolved"/>, because an
        /// origin told who took its intent is waiting on a <c>raiseIntentResultResponse</c> and would
        /// not correlate a second phase-1 frame.
        /// </summary>
        public void EnsureAnswered()
        {
            if (!TrySettle()) return;
            MarkFailed();
            router.SendError(
                origin,
                Volatile.Read(ref _resolved) != 0
                    ? IntentMessageTypes.RaiseIntentResultResponse
                    : IntentMessageTypes.RaiseIntentResponse,
                ResolveError.ResolverUnavailable, originUuid, "the raise ended without an answer");
        }

        /// <summary>
        /// Phase 1's <c>intentResolution.source</c> — the app that took the intent, and therefore
        /// the creator of any channel phase 2 hands over. Kept so the channel is recorded against
        /// an app and not just an agent: every PrivateChannel frame the bridge later attributes to
        /// the creator is typed <c>AppRequestSource</c>, an app identity, and an agent-only source
        /// on those frames is what a strict holder rejects.
        /// </summary>
        private AppIdentifier? _creatorApp;

        public void Resolution(JsonElement payload, DesktopAgentIdentifier source)
        {
            if (Fdc3Json.TryBind<RaiseIntentSuccessResponsePayload>(payload, out var body))
            {
                Volatile.Write(ref _creatorApp, body.IntentResolution.Source);
            }
            MarkResolved();
            router.SendRaw(origin, IntentMessageTypes.RaiseIntentResponse, payload, originUuid, source);
        }

        public void Result(JsonElement payload, DesktopAgentIdentifier source)
        {
            // A forwarded result may carry the Channel arm, and this is the only moment the bridge
            // sees both ends of that handover: the peer that created the channel and the agent about
            // to receive it. Recording it BEFORE the frame goes out is what makes the holder's very
            // first PrivateChannel frame routable — a channel it learns of and immediately listens on
            // would otherwise race the bookkeeping.
            if (router._resultChannels is { } channels && ChannelIdOf(payload) is { } channelId)
            {
                // The key rather than the id: two agents may mint the same id, and binding the holder
                // by id alone is what used to attach it to whichever channel answered to that id last.
                var key = channels.RecordAgentCreated(channelId, source.DesktopAgent, Volatile.Read(ref _creatorApp));
                channels.BindHolder(key, origin, originApp);
            }
            TrySettle();
            router.SendRaw(origin, IntentMessageTypes.RaiseIntentResultResponse, payload, originUuid, source);
        }

        /// <summary>
        /// The channel id inside a relayed <c>raiseIntentResultResponse</c> payload
        /// (<c>{ intentResult: { channel: { id, type } } }</c>), or null for the Context/void arms.
        /// Read out of the peer's own JSON rather than a bound record: the relay forwards the peer's
        /// bytes verbatim, and inspecting them must not become a filter that could drop a member we
        /// do not model.
        /// </summary>
        private static string? ChannelIdOf(JsonElement payload) =>
            payload.ValueKind == JsonValueKind.Object
            && payload.TryGetProperty("intentResult", out var result)
            && result.ValueKind == JsonValueKind.Object
            && result.TryGetProperty("channel", out var channel)
            && channel.ValueKind == JsonValueKind.Object
            && channel.TryGetProperty("id", out var id)
            && id.ValueKind == JsonValueKind.String
                ? id.GetString()
                : null;

        public void Failed(ResponseErrorDetail fdc3Error, string detail, bool afterResolution, DesktopAgentIdentifier source)
        {
            MarkFailed();
            TrySettle();
            router.SendError(
                origin,
                afterResolution ? IntentMessageTypes.RaiseIntentResultResponse : IntentMessageTypes.RaiseIntentResponse,
                fdc3Error, originUuid, detail, source);
        }
    }

    private async Task RunLocalRaiseAsync(AgentSession session, string requestUuid, string intent, JsonElement context, AppIdentifier app, AppIdentifier? originApp, SocketRelay relay, CancellationToken ct)
    {
        // Register the inbound leg for as long as the container is handling it: while this raise
        // is in flight, the app answering it may not raise back at the agent that sent it. This is
        // the only vantage point from which that cycle is visible — see IRaiseLoopGuard.
        using var inbound = loopGuard.EnterInboundRaise(session.AssignedName ?? "unknown", app.AppId);
        try
        {
            var outcome = await catalog.RaiseAsync(intent, context, app, ct).ConfigureAwait(false);
            switch (outcome)
            {
                case RaiseOutcome.Failed failed:
                    relay.MarkFailed();
                    relay.TrySettle();
                    SendError(session, IntentMessageTypes.RaiseIntentResponse, failed.Fdc3Error, requestUuid, failed.Detail);
                    return;
                case RaiseOutcome.Accepted accepted:
                    // The local path sends its own frames rather than going through the relay, so it
                    // must claim the same latch the relay's arms do — otherwise the backstop in
                    // MeasureRaiseAsync could not tell an answered raise from an abandoned one.
                    if (accepted.EarlyResolution is not null)
                    {
                        relay.MarkResolved();
                        SendResolution(session, requestUuid, accepted.EarlyResolution);
                    }
                    try
                    {
                        var result = await accepted.Result.ConfigureAwait(false);
                        if (accepted.EarlyResolution is null)
                        {
                            relay.MarkResolved();
                            SendResolution(session, requestUuid, result.Resolution);
                        }
                        // Bind the holder before the frame leaves, for the same reason the forwarded
                        // relay does: the channel id is only useful to this agent once the bridge can
                        // resolve it back to the container app that created it.
                        if (result.Result.Channel is { } minted)
                        {
                            // This branch is the CONTAINER's own raise, so the channel `IntentCatalog`
                            // just minted is the container's by construction — which is what makes the
                            // key reconstructible here rather than carried on the spec-shaped result.
                            _resultChannels?.BindHolder(
                                new ResultChannelKey(options.ContainerAgentName, minted.Id), session, originApp);
                        }
                        relay.TrySettle();
                        SendResult(session, requestUuid, result.Result);
                    }
                    catch (Fdc3IntentException ex)
                    {
                        relay.MarkFailed();
                        relay.TrySettle();
                        var type = accepted.EarlyResolution is null ? IntentMessageTypes.RaiseIntentResponse : IntentMessageTypes.RaiseIntentResultResponse;
                        SendError(session, type, ex.Fdc3Error, requestUuid, ex.Message);
                    }
                    return;
            }
        }
        catch (OperationCanceledException)
        {
            // Shutdown. Deliberately NOT swallowed silently any more: the raise is over and nobody
            // was told, so leaving `Outcome` at "ok" would record a success for a raise that never
            // answered and make the error rate quietly wrong. The frame itself is the backstop's job
            // — MeasureRaiseAsync's finally answers whatever this leaves unsettled.
            relay.MarkFailed();
        }
        catch (Exception ex)
        {
            log.LogError(ex, "fdc3 local raise of '{Intent}' on session {Session} failed", intent, session.SessionId);
            relay.MarkFailed();
            relay.TrySettle();
            SendError(session, IntentMessageTypes.RaiseIntentResponse, ResolveError.IntentDeliveryFailed, requestUuid, "internal error");
        }
    }

    // --- sending -------------------------------------------------------------

    private void SendResolution(AgentSession session, string requestUuid, IntentResolution resolution) =>
        SendCollated(session, IntentMessageTypes.RaiseIntentResponse,
            new RaiseIntentSuccessResponsePayload { IntentResolution = resolution }, requestUuid, IntentCollation.Container(options.ContainerAgentName));

    private void SendResult(AgentSession session, string requestUuid, IntentResult result) =>
        SendCollated(session, IntentMessageTypes.RaiseIntentResultResponse,
            new RaiseIntentResultSuccessResponsePayload { IntentResult = result }, requestUuid, IntentCollation.Container(options.ContainerAgentName));

    /// <summary>Send a bridge success response, stamping <c>meta.sources</c> from the collation.</summary>
    private void SendCollated<T>(AgentSession session, string type, T payload, string requestUuid, IntentCollation collation) =>
        session.TrySend(new BridgeResponseMessage
        {
            Type = type,
            Payload = JsonSerializer.SerializeToElement(payload, Fdc3Json.Options),
            Meta = new BridgeResponseMeta
            {
                RequestUuid = requestUuid,
                ResponseUuid = Guid.NewGuid().ToString(),
                Timestamp = time.GetUtcNow(),
                Sources = collation.SourcesOrNull,
                ErrorSources = collation.ErrorSourcesOrNull,
                ErrorDetails = collation.ErrorDetailsOrNull,
            },
        });

    /// <summary>Re-emit a peer's response payload verbatim to the origin (a forwarded raise's relay).</summary>
    private void SendRaw(AgentSession session, string type, JsonElement payload, string requestUuid, DesktopAgentIdentifier source) =>
        session.TrySend(new BridgeResponseMessage
        {
            Type = type,
            Payload = payload,
            Meta = new BridgeResponseMeta
            {
                RequestUuid = requestUuid,
                ResponseUuid = Guid.NewGuid().ToString(),
                Timestamp = time.GetUtcNow(),
                Sources = [source],
            },
        });

    /// <summary>
    /// The total-failure response, and the one place the two halves of "what went wrong" part
    /// company.
    ///
    /// <paramref name="fdc3Error"/> is the machine's half and it appears TWICE on the wire, in
    /// <c>payload.error</c> and as the single item of <c>meta.errorDetails</c> — not a
    /// duplication we chose but the shape the spec defines: <c>errorDetails</c> is positionally
    /// paired with <c>errorSources</c> ("Should be the same length… and ordered the same"), and a
    /// bridgeErrorResponse has exactly one error source, so the per-source verdict for that one
    /// source is necessarily the same literal the payload already carries.
    ///
    /// <paramref name="detail"/> is the human's half — "no app registers intent 'X'", the useful
    /// part — and it goes to the LOG. There is no conformant field for it on this frame: both
    /// candidates are typed <c>ErrorMessages</c>, and writing a sentence into either is what an
    /// agent that validates its frames rejects.
    /// </summary>
    private void SendError(AgentSession session, string type, ResponseErrorDetail fdc3Error, string requestUuid, string detail, DesktopAgentIdentifier? source = null)
    {
        var errorSource = source ?? Agent(options.ContainerAgentName);
        log.LogInformation("fdc3 answering {Type} {RequestUuid} with `{Error}` (source `{Source}`): {Detail}",
            type, requestUuid, fdc3Error, errorSource.DesktopAgent, detail);
        session.TrySend(new BridgeErrorResponseMessage
        {
            Type = type,
            Payload = new ErrorResponsePayload { Error = fdc3Error },
            Meta = new BridgeErrorResponseMeta
            {
                RequestUuid = requestUuid,
                ResponseUuid = Guid.NewGuid().ToString(),
                Timestamp = time.GetUtcNow(),
                ErrorSources = [errorSource],
                ErrorDetails = [fdc3Error],
            },
        });
    }

    // --- helpers -------------------------------------------------------------

    private static DesktopAgentIdentifier Agent(string name) => new() { DesktopAgent = name };

    /// <summary>
    /// <c>meta.source</c> read as an APP identifier, or null when the agent sent none or sent the
    /// agent-only form. <c>RequestSource</c> is a <c>oneOf [AppIdentifier, DesktopAgentIdentifier]</c>
    /// (<c>bridging/common.schema.json</c>), so "no appId" is a legitimate value and not a
    /// malformation — a Desktop Agent may ask on its own behalf.
    /// </summary>
    private static AppIdentifier? AppSourceOf(BridgingFrame frame) =>
        frame.Meta.TryGetProperty("source", out var source)
        && source.ValueKind == JsonValueKind.Object
        && source.TryGetProperty("appId", out var appId)
        && appId.ValueKind == JsonValueKind.String
        && appId.GetString() is { Length: > 0 } id
            ? new AppIdentifier
            {
                AppId = id,
                InstanceId = source.TryGetProperty("instanceId", out var inst) && inst.ValueKind == JsonValueKind.String
                    ? inst.GetString()
                    : null,
            }
            : null;

    /// <summary>
    /// The agent named by <c>meta.destination</c>, or null when the frame carries none.
    ///
    /// <c>destination</c> is a <c>oneOf [AppIdentifier, DesktopAgentIdentifier]</c>
    /// (<c>bridging/common.schema.json</c>), and only one member of it is a routing key — so a
    /// destination that names an app but no agent reads as ABSENT here rather than as a malformation.
    /// The spec says why: "If the target is provided in the FDC3 API call, but without a
    /// `meta.destination.desktopAgent` value, the Desktop Agent should assume that the call relates
    /// to a local application and does not need to send it to the bridge" (:531). A frame like that
    /// reached us anyway, and the honest reading of it is the one the sender was told to take —
    /// local — which is precisely what falling through to the container branch does.
    ///
    /// Read out of the raw meta rather than a bound record for the reason every read on this wire is:
    /// binding it would drop members we do not model, and this one only ever needs one field.
    /// </summary>
    private static string? DestinationAgentOf(BridgingFrame frame) =>
        frame.Meta.ValueKind == JsonValueKind.Object
        && frame.Meta.TryGetProperty("destination", out var dest)
        && dest.ValueKind == JsonValueKind.Object
        && dest.TryGetProperty("desktopAgent", out var agent)
        && agent.ValueKind == JsonValueKind.String
        && agent.GetString() is { Length: > 0 } name
            ? name
            : null;

    /// <summary>
    /// Is <paramref name="member"/> present on <c>meta</c> as an object? The presence test behind the
    /// raise schema's <c>meta.required</c>, kept deliberately shallow: the members it guards are
    /// <c>oneOf</c> unions whose arms differ, so validating deeper here would reject shapes the
    /// standard permits.
    /// </summary>
    private static bool HasMetaObject(BridgingFrame frame, string member) =>
        frame.Meta.ValueKind == JsonValueKind.Object
        && frame.Meta.TryGetProperty(member, out var value)
        && value.ValueKind == JsonValueKind.Object;

    private static string? RequestUuidOf(BridgingFrame frame) =>
        frame.Meta.TryGetProperty("requestUuid", out var u) && u.ValueKind == JsonValueKind.String && u.GetString() is { Length: > 0 } uuid
            ? uuid
            : null;

}
