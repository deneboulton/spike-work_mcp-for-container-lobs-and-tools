using System.Diagnostics;
using System.Text.Json;
using Fdc3.Core.Connection;
using Fdc3.Core.Diagnostics;
using Fdc3.Core.Protocol;
using Microsoft.Extensions.Logging;
using Platform.Core.Diagnostics;

namespace Fdc3.Core.Intents;

// ============================================================================
// PeerIntentBroker — talking to OTHER connected agents, with no opinion about who asked.
//
// Two entry points need this machinery and they have different origins: an agent-originated
// request arrives on a socket (IntentRequestRouter) and a container-originated one arrives on
// the platform bus (RemoteIntentGateway). Before this seam existed the fan-out and the forwarded
// raise were written against an AgentSession as "the asker", which is exactly why the container
// could not be one. Nothing here knows what an origin IS: a fan-out takes a PeerAsk (whose name
// to stamp, which session — if any — to skip) and a raise takes an IRaiseRelay (where the
// two-phase answer goes). The agent path's relay writes frames to its socket; the container
// path's accumulates both phases into one bus response.
//
// The wire is unchanged by the extraction: the frames this class sends to peers are the same
// bytes IntentRequestRouter sent before it.
// ============================================================================

/// <summary>
/// Who is asking, in the terms the peer machinery needs: the agent name to stamp on
/// <c>meta.source</c> (the anti-impersonation rule in wire form — a peer cannot forge who asked),
/// the app that asked as the origin disclosed it, and the session to exclude from a fan-out.
/// </summary>
/// <param name="Peers">The connected-agent set, passed per call so the registry can own the
/// router without a DI cycle.</param>
/// <param name="AskerAgentName">The ORIGINATING agent's assigned name — the container's own
/// name when the container is asking.</param>
/// <param name="ExcludeSessionId">The asker's own session, so an agent is never asked its own
/// question. Null when the asker holds no socket (the container).</param>
/// <param name="AskerApp">The originating APP, when the origin said which one: carried through
/// onto the forwarded <c>meta.source</c> beside the bridge's own agent stamp. The spec forwards
/// the source and adds to it — "the `desktopAgent` properties of the `meta.source` field MUST be
/// provided, and should be overwritten by the Bridge" (agent-bridging/spec.md) — and of the
/// exchanges this bridge forwards, every one except <c>findIntent</c> types that source as an
/// <c>AppIdentifier</c> (<c>findInstances</c> and <c>getAppMetadata</c> also keep the wide
/// form, but those are refused here, never forwarded), so an agent-only stamp is a frame a
/// strict peer rejects. Null when the origin sent no app identity,
/// which only a non-conformant origin does.</param>
public readonly record struct PeerAsk(IAgentPeers Peers, string AskerAgentName, string? ExcludeSessionId, AppIdentifier? AskerApp = null);

/// <summary>
/// Where a forwarded raise's two-phase answer goes. Implementations must tolerate being called
/// from a pool thread and must never block: the peer's receive loop is on the other side of it.
/// </summary>
public interface IRaiseRelay
{
    /// <summary>Phase 1 — the peer's <c>raiseIntentResponse</c> payload, verbatim.</summary>
    void Resolution(JsonElement payload, DesktopAgentIdentifier source);

    /// <summary>Phase 2 — the peer's <c>raiseIntentResultResponse</c> payload, verbatim. Terminal.</summary>
    void Result(JsonElement payload, DesktopAgentIdentifier source);

    /// <summary>
    /// Terminal failure. <paramref name="afterResolution"/> distinguishes the error spaces: before
    /// a resolution the failure belongs to phase 1 (a <c>ResolveError</c>), after it to phase 2
    /// (a <c>ResultError</c>).
    ///
    /// The two arguments are two different audiences and only one of them is addressable on a
    /// bridging socket: <paramref name="fdc3Error"/> is the closed-vocabulary literal a client
    /// branches on, <paramref name="detail"/> is the human explanation for a log or for our own
    /// remote-intent response. An implementation must never widen the second into the first.
    /// </summary>
    void Failed(ResponseErrorDetail fdc3Error, string detail, bool afterResolution, DesktopAgentIdentifier source);
}

/// <summary>The outbound half of the intent surface: ask peers, forward a raise to one.</summary>
public interface IPeerIntentBroker
{
    /// <summary>
    /// Ask every peer the same request in parallel, each within
    /// <see cref="Fdc3BridgeOptions.PeerRequestTimeoutMs"/>, accumulating provenance into
    /// <paramref name="collation"/>. <paramref name="onSuccess"/> consumes a peer's payload
    /// ALONGSIDE the identity of the peer that sent it — see <see cref="PeerIntentBroker.Stamp"/>
    /// for why the answering agent must be threaded through rather than inferred — and returns
    /// false if the payload could not be understood (which makes that peer an error source).
    ///
    /// <paramref name="destination"/> narrows the fan-out to exactly one agent, which is the
    /// bridge's <c>meta.destination</c> branch: "forward it to the specified destination agent,
    /// annotate the request as requiring only a response from the specified agent, await the
    /// response or the specified timeout" (<c>agent-bridging/spec.md:887</c>). Null takes the
    /// <c>else</c> arm — every peer. Everything else about the exchange is unchanged — the same
    /// deadline, the same collation trio — because a single-destination request is the same machinery
    /// over a one-element target set, and a caller that has to distinguish "the one agent I asked
    /// timed out" from "everyone timed out" reads <c>errorSources</c> either way.
    ///
    /// Deliberately NOT optional: an origin that cannot express a destination should say so at the
    /// call site rather than by omitting an argument, because the two are the spec's two branches and
    /// silently defaulting into one of them is how the field came to be ignored in the first place.
    ///
    /// <paramref name="parent"/> IS optional, and for the opposite reason: it is the container's
    /// trace context when the ask arrived on the bus carrying one, and the fan-out span is the
    /// first span the bridge records for a container-origin discovery — so without it that
    /// discovery would start a second, unrelated trace at the bridge's door. A socket-origin ask
    /// already runs under the bridge's own raise span and leaves it default.
    /// </summary>
    Task FanOutAsync<TPayload>(
        string requestType,
        TPayload payload,
        PeerAsk ask,
        IntentCollation collation,
        Func<AgentResponseFrame, DesktopAgentIdentifier, bool> onSuccess,
        AgentSession? destination,
        CancellationToken ct,
        ActivityContext parent = default);

    /// <summary>
    /// Forward a pre-targeted raise down <paramref name="target"/>'s socket and relay its
    /// two-phase answer. Returns when the raise has settled (result, error, or the forward
    /// budget).
    /// </summary>
    Task ForwardRaiseAsync(
        AgentSession target,
        RaiseIntentRequestPayload payload,
        PeerAsk ask,
        IRaiseRelay relay,
        CancellationToken ct);
}

/// <summary>
/// Accumulates the spec's partial-result trio (<c>sources</c> / <c>errorSources</c> /
/// <c>errorDetails</c>) under a lock, since peers answer in parallel.
///
/// <c>errorDetails</c> is a list of <see cref="ResponseErrorDetail"/> and not of strings, which
/// is what stops a collation site from doing the natural thing and appending its own account of
/// what went wrong: the spec says these items are <c>ErrorMessages</c> — the closed error
/// vocabulary — and pairs them positionally with <see cref="ErrorSources"/>, so the array is a
/// machine-readable per-agent verdict, not a place to write.
/// </summary>
public sealed class IntentCollation
{
    public readonly object Gate = new();
    public readonly List<DesktopAgentIdentifier> Sources = [];
    public readonly List<DesktopAgentIdentifier> ErrorSources = [];
    public readonly List<ResponseErrorDetail> ErrorDetails = [];

    /// <summary>A single-source collation for a purely-local answer (the container alone).</summary>
    public static IntentCollation Container(string containerName)
    {
        var c = new IntentCollation();
        c.Sources.Add(new DesktopAgentIdentifier { DesktopAgent = containerName });
        return c;
    }

    public IReadOnlyList<DesktopAgentIdentifier>? SourcesOrNull => Sources.Count > 0 ? Sources : null;
    public IReadOnlyList<DesktopAgentIdentifier>? ErrorSourcesOrNull => ErrorSources.Count > 0 ? ErrorSources : null;
    public IReadOnlyList<ResponseErrorDetail>? ErrorDetailsOrNull => ErrorDetails.Count > 0 ? ErrorDetails : null;
}

/// <inheritdoc cref="IPeerIntentBroker"/>
public sealed class PeerIntentBroker(
    Fdc3BridgeOptions options,
    TimeProvider time,
    ILogger<PeerIntentBroker> log,
    Fdc3Diagnostics? diagnostics = null) : IPeerIntentBroker
{
    /// <summary>
    /// The origin, derived rather than passed: a container-origin ask holds no socket, so it has
    /// no session to exclude. Deriving it keeps the seam's signature free of a telemetry-only
    /// parameter that both call sites would have to remember to set correctly.
    /// </summary>
    private static string DirectionOf(PeerAsk ask) =>
        ask.ExcludeSessionId is null ? IntentDirections.Container : IntentDirections.Socket;

    /// <summary>The <see cref="DiagnosticTags.Operation"/> value for one of the three request types.</summary>
    private static string OperationOf(string requestType) => requestType switch
    {
        IntentMessageTypes.FindIntentRequest => IntentOperations.FindIntent,
        IntentMessageTypes.FindIntentsByContextRequest => IntentOperations.FindIntentsByContext,
        _ => IntentOperations.RaiseIntent,
    };

    public async Task FanOutAsync<TPayload>(
        string requestType,
        TPayload payload,
        PeerAsk ask,
        IntentCollation collation,
        Func<AgentResponseFrame, DesktopAgentIdentifier, bool> onSuccess,
        AgentSession? destination,
        CancellationToken ct,
        ActivityContext parent = default)
    {
        // A container-origin ask holds no session, so it excludes nothing — and no session id is
        // ever the empty string, so the sentinel cannot accidentally skip a real agent.
        //
        // The single-destination branch does NOT apply the asker exclusion, and that is the spec's
        // letter rather than an oversight: the exclusion clause lives only in the fan-out branch
        // ("forward it to all other Desktop Agents (not including the source)"), so an agent that
        // names itself as its own destination is asked, and answers about its own apps. Refusing it
        // instead would need an error member the closed vocabulary does not have.
        IReadOnlyList<AgentSession> targets = destination is not null
            ? [destination]
            : ask.Peers.ActivePeersExcept(ask.ExcludeSessionId ?? string.Empty);
        if (targets.Count == 0) return;
        var deadline = TimeSpan.FromMilliseconds(options.PeerRequestTimeoutMs);
        var operation = OperationOf(requestType);
        var direction = DirectionOf(ask);

        // The fan-out is measured at BOTH grains on purpose. The span and the collation
        // histogram record what the asking client waited for; the per-peer histogram inside
        // AskPeerAsync records who made it wait. Only the second can answer "which hop spent the
        // budget", and only the first is what a caller experienced — reporting one without the
        // other leaves the obvious follow-up question unanswerable.
        using var activity = diagnostics?.StartActivity(Fdc3Diagnostics.FanOutActivityName, ActivityKind.Client, parent);
        activity?.SetTag(DiagnosticTags.Direction, direction);
        activity?.SetTag(DiagnosticTags.Operation, operation);
        activity?.SetTag("mcpbridge.fdc3.peer_count", targets.Count);
        var started = time.GetTimestamp();

        await Task.WhenAll(targets.Select(async peer =>
        {
            var agentName = peer.AssignedName!;
            var agentId = Agent(agentName);
            var (resp, sent) = await AskPeerAsync(peer, requestType, payload!, ask, deadline, operation, ct).ConfigureAwait(false);
            lock (collation.Gate)
            {
                if (resp is null || resp.IsError || !onSuccess(resp, agentId))
                {
                    collation.ErrorSources.Add(agentId);
                    // What goes on the wire is a verdict from the spec's own vocabulary, one per
                    // error source, and the three ways a peer can fail a fan-out are three
                    // different members of it:
                    //
                    //   no frame at all  → BridgingError.ResponseToBridgeTimedOut. Exactly the
                    //     case agent-bridging/ref/findIntent.md names: "an agent that was
                    //     connected times out… the appropriate error… should be added to
                    //     `meta.errorDetails`". (A full send queue lands here too — the asking
                    //     client's experience is identical, and the queue depth is the operator's
                    //     fact, recorded on the peer_failed counter instead.)
                    //   an error frame  → the peer's OWN literal, sanitised. It knows why its
                    //     handler failed and we do not; re-deriving one here would overwrite the
                    //     only agent's opinion that is worth anything.
                    //   an unreadable success payload → BridgingError.MalformedMessage. The
                    //     peer answered and we could not bind it, which is a protocol fault, not
                    //     a resolution outcome.
                    //
                    // The peer's prose — the half that actually explains — is logged here rather
                    // than relayed, because there is no conformant field on a bridging response
                    // to carry it and a bridge that invents one stops being usable by agents that
                    // validate.
                    var verdict = resp is null
                        ? BridgingError.ResponseToBridgeTimedOut
                        : resp.IsError
                            ? ErrorLiteralOf(resp)
                            : BridgingError.MalformedMessage;
                    collation.ErrorDetails.Add(verdict);
                    // The wire literal and the log line answer different questions, and a
                    // queue-full peer is where they come apart: `ResponseToBridgeTimedOut` is
                    // right on the wire (the asking client's experience is exactly a peer that
                    // did not answer, and spec.md's timeout rule covers an agent that "stops
                    // responding, but doesn't fully disconnect"), but telling an operator a
                    // deadline elapsed when no request ever left the bridge sends them to look
                    // at the peer's latency instead of at its socket.
                    log.LogWarning("fdc3 peer `{Agent}` failed {Operation} as `{Verdict}`: {Detail}",
                        agentName, operation, verdict,
                        resp?.ErrorDetail ?? (sent ? "no response before the peer deadline" : "send queue full; request never sent"));

                    // A peer that answered but unusably is a different fault from one that never
                    // answered, and only the first is the peer's protocol bug rather than its
                    // latency. AskPeerAsync already counted the non-answers it saw.
                    if (resp is not null)
                    {
                        diagnostics?.PeerFailed(agentName, operation,
                            resp.IsError ? PeerFailureReasons.Error : PeerFailureReasons.Malformed);
                    }
                }
                else
                {
                    collation.Sources.Add(agentId);
                }
            }
        })).ConfigureAwait(false);

        diagnostics?.FanOutCollated(direction, operation, time.GetElapsedTime(started).TotalMilliseconds);
    }

    /// <summary>
    /// Stamp the answering agent onto a peer's <see cref="AppMetadata"/>. This is the BRIDGE's job,
    /// not the peer's, and the spec says so twice: <c>agent-bridging/ref/findIntent.md</c> notes of
    /// an agent's local response that "the <c>AppMetadata</c> elements in the <c>AppIntent</c> do
    /// not have a <c>desktopAgent</c> field yet, and the <c>meta</c> element does not contain a
    /// <c>sources</c> element, both of which the bridge will add", and its collated example
    /// annotates every element <c>//desktopAgent added by DAB</c>.
    ///
    /// It matters far more than bookkeeping: <c>desktopAgent</c> is the third addressing level, so
    /// a candidate that reaches a caller without one is indistinguishable from a LOCAL app. The
    /// caller's follow-up raise then resolves against its own agent — silently delivering to a
    /// same-appId local app if one exists. Our own reference agent happens to self-stamp, which is
    /// precisely why this cannot be left to peers: a conforming third-party agent owes us nothing
    /// of the sort, and the spec's own worked example shows agents that do not.
    ///
    /// A value the peer DID set is preserved: an agent fronting apps on behalf of a further agent
    /// knows an origin the bridge cannot see, and overwriting it would flatten that chain.
    /// </summary>
    public static IReadOnlyList<AppMetadata> Stamp(IEnumerable<AppMetadata> apps, DesktopAgentIdentifier agent) =>
        apps.Select(a => a.DesktopAgent is null ? a with { DesktopAgent = agent.DesktopAgent } : a).ToList();

    /// <summary>
    /// What one peer did with one bridge-initiated request. <c>Response</c> is null unless the peer
    /// answered; <c>Sent</c> distinguishes the two ways that happens, because they are opposite
    /// operational facts wearing the same null: <c>Sent = true</c> means the peer held the whole
    /// budget and said nothing, <c>Sent = false</c> means its queue was full and the request never
    /// left the bridge. Collapsing them is how a log line comes to report a deadline that never
    /// ran — the wire literal may legitimately be the same, the diagnosis never is.
    /// </summary>
    private readonly record struct PeerAskResult(AgentResponseFrame? Response, bool Sent);

    /// <summary>Send one request to one peer and await its single response.</summary>
    private async Task<PeerAskResult> AskPeerAsync<TPayload>(
        AgentSession peer, string requestType, TPayload payload, PeerAsk ask, TimeSpan deadline, string operation, CancellationToken ct)
    {
        var uuid = Guid.NewGuid().ToString();
        var agentName = peer.AssignedName!;
        var tcs = new TaskCompletionSource<AgentResponseFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = peer.AwaitResponses(uuid, resp => { tcs.TrySetResult(resp); return true; });

        if (!peer.TrySend(BridgeRequest(requestType, payload, uuid, ask)))
        {
            // Queue full — an errorSource, not a stall. Deliberately NOT recorded as a latency:
            // nothing was ever asked, so a zero here would drag the peer's distribution down and
            // hide the very slowness that filled its queue.
            diagnostics?.PeerFailed(agentName, operation, PeerFailureReasons.QueueFull);
            return new PeerAskResult(null, Sent: false);
        }
        // The clock starts at the send, not at registration: what we want to attribute to this
        // peer is the time it held the budget, which begins when the request is on its way.
        var started = time.GetTimestamp();
        try
        {
            var response = await tcs.Task.WaitAsync(deadline, time, ct).ConfigureAwait(false);
            diagnostics?.PeerAnswered(agentName, operation, time.GetElapsedTime(started).TotalMilliseconds);
            return new PeerAskResult(response, Sent: true);
        }
        catch (TimeoutException)
        {
            // A peer that spent the whole budget and said nothing IS the answer to "which hop
            // spent it", so its non-answer is recorded as a full-budget observation as well as a
            // counted failure — otherwise the histogram would make the silent peer look fastest.
            diagnostics?.PeerAnswered(agentName, operation, time.GetElapsedTime(started).TotalMilliseconds);
            diagnostics?.PeerFailed(agentName, operation, PeerFailureReasons.Timeout);
            return new PeerAskResult(null, Sent: true);
        }
    }

    public async Task ForwardRaiseAsync(
        AgentSession target,
        RaiseIntentRequestPayload payload,
        PeerAsk ask,
        IRaiseRelay relay,
        CancellationToken ct)
    {
        var fwdUuid = Guid.NewGuid().ToString();
        var agentName = target.AssignedName!;
        var targetAgent = Agent(agentName);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // The hop into another agent is a span of its own, nested under whatever the origin
        // started (the socket-origin raise, or the container's remote-raise). That nesting IS the
        // forwarded-raise chain as a trace — for the part of it that lives in this process.
        using var activity = diagnostics?.StartActivity(Fdc3Diagnostics.ForwardActivityName, ActivityKind.Client);
        activity?.SetTag(DiagnosticTags.Agent, agentName);
        activity?.SetTag(DiagnosticTags.Direction, DirectionOf(ask));
        activity?.SetTag(DiagnosticTags.Operation, IntentOperations.RaiseIntent);
        var started = time.GetTimestamp();

        // Two racers write here: the peer's receive loop (the response callback) and this method's
        // own deadline. Both are interlocked, because the window is small but the consequences are
        // not — a stale `resolutionSeen` types a failure into the wrong FDC3 error space, and a
        // second terminal call puts an extra bridgeErrorResponse on a requestUuid the origin has
        // already settled. `settled` is the latch: exactly one of result / error / timeout wins.
        var resolutionSeen = 0;
        var settled = 0;
        bool Settle() => Interlocked.Exchange(ref settled, 1) == 0;
        bool AfterResolution() => Volatile.Read(ref resolutionSeen) != 0;

        using var registration = target.AwaitResponses(fwdUuid, resp =>
        {
            if (resp.IsError)
            {
                // Carry the peer's FDC3 error literal through rather than re-deriving one: the
                // remote agent knows why its own handler failed and we do not.
                if (Settle()) relay.Failed(ErrorLiteralOf(resp), resp.ErrorDetail ?? "remote agent error", AfterResolution(), targetAgent);
                done.TrySetResult();
                return true;
            }
            // Both success arms are BOUND before they are relayed, never passed through on the
            // strength of their `type` alone. spec.md:861 makes this the bridge's job in the
            // broadest terms — "It is the Bridge's responsibility to validate all messages that
            // flow to and from Desktop Agents" — and :863 says what to do when one fails: "Where
            // responses to requests from other agents are malformed, the bridge MUST send a bridge
            // error response message with `BridgingError.MalformedMessage` to the sender and record
            // `BridgingError.MalformedMessage` as the error response from the responder".
            //
            // The fan-out path already did this through its onSuccess bind. Relaying here instead
            // meant a target agent's malformed payload was handed to the ORIGIN, so the peer that
            // broke the protocol was diagnosed at the innocent agent — which is precisely the
            // shape of failure a bridge exists to absorb.
            if (resp.Type == IntentMessageTypes.RaiseIntentResponse)
            {
                if (!Binds<RaiseIntentSuccessResponsePayload>(resp.Payload))
                {
                    if (Settle()) relay.Failed(BridgingError.MalformedMessage, "the target agent's intentResolution did not bind", afterResolution: false, targetAgent);
                    done.TrySetResult();
                    return true;
                }
                Volatile.Write(ref resolutionSeen, 1);
                relay.Resolution(resp.Payload, targetAgent);
                return false; // keep waiting for the result
            }
            if (resp.Type == IntentMessageTypes.RaiseIntentResultResponse)
            {
                // AfterResolution() rather than a literal false: a malformed RESULT arriving after
                // a good resolution is a second-phase failure, and the origin's error space
                // depends on which phase it is being told about.
                if (!Binds<RaiseIntentResultSuccessResponsePayload>(resp.Payload))
                {
                    if (Settle()) relay.Failed(BridgingError.MalformedMessage, "the target agent's intentResult did not bind", AfterResolution(), targetAgent);
                    done.TrySetResult();
                    return true;
                }
                if (Settle()) relay.Result(resp.Payload, targetAgent);
                done.TrySetResult();
                return true;
            }
            return false;
        });

        // `meta.destination` rides along, rebuilt from the target the raise names. The raise
        // exchange is the one whose meta REQUIRES it — raiseIntentAgentRequest.schema.json:
        // `required: ["requestUuid","timestamp","destination","source"]` — and the spec's own
        // example forwards it untouched ("duplicates the app argument so that the message is
        // routed like any other", agent-bridging/ref/raiseIntent.md). Stamped with the target's
        // ASSIGNED name rather than copied from the origin's frame, for the same reason source is:
        // routing facts on a forwarded frame are the bridge's to state.
        var destination = new BridgeParticipantIdentifier
        {
            AppId = payload.App.AppId,
            InstanceId = payload.App.InstanceId,
            DesktopAgent = agentName,
        };
        if (!target.TrySend(BridgeRequest(IntentMessageTypes.RaiseIntentRequest, payload, fwdUuid, ask, destination)))
        {
            diagnostics?.PeerFailed(agentName, IntentOperations.RaiseIntent, PeerFailureReasons.QueueFull);
            activity?.SetStatus(ActivityStatusCode.Error, "target agent queue full");
            if (Settle()) relay.Failed(ResolveError.IntentDeliveryFailed, "target agent queue full", afterResolution: false, targetAgent);
            return;
        }
        try
        {
            await done.Task.WaitAsync(TimeSpan.FromMilliseconds(options.ForwardRaiseTimeoutMs), time, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            log.LogWarning("fdc3 forwarded raise to `{Agent}` timed out after {Timeout}ms", target.AssignedName, options.ForwardRaiseTimeoutMs);
            diagnostics?.PeerFailed(agentName, IntentOperations.RaiseIntent, PeerFailureReasons.Timeout);
            activity?.SetStatus(ActivityStatusCode.Error, "the target agent did not respond in time");
            if (Settle()) relay.Failed(BridgingError.ResponseToBridgeTimedOut, "the target agent did not respond in time", AfterResolution(), targetAgent);
        }
        catch (OperationCanceledException) { /* shutdown */ }
        finally
        {
            // The forwarded leg is a per-peer answer like any other: it is exactly the hop whose
            // share of a multi-hop budget we want attributable to the agent that spent it.
            diagnostics?.PeerAnswered(agentName, IntentOperations.RaiseIntent, time.GetElapsedTime(started).TotalMilliseconds);
        }
    }

    private BridgeRequestMessage BridgeRequest<TPayload>(
        string type, TPayload payload, string requestUuid, PeerAsk ask, BridgeParticipantIdentifier? destination = null) => new()
    {
        Type = type,
        Payload = JsonSerializer.SerializeToElement(payload, Fdc3Json.Options),
        // A bridgeRequest's meta.source is REQUIRED and its `desktopAgent` is stamped by the bridge
        // with the ORIGINATING agent — the anti-impersonation rule in wire form (a peer cannot
        // forge who asked). The app half is the origin's own claim, forwarded as the spec says
        // ("Augment request messages with `meta.source.desktopAgent` information" — augment, not
        // replace): it is what a peer sees as the asking app, and what the schemas type the field
        // as on every forwarded exchange but findIntent.
        Meta = new BridgeRequestMeta
        {
            RequestUuid = requestUuid,
            Timestamp = time.GetUtcNow(),
            Source = ask.AskerApp is { } app
                ? new BridgeParticipantIdentifier { AppId = app.AppId, InstanceId = app.InstanceId, DesktopAgent = ask.AskerAgentName }
                : BridgeParticipantIdentifier.ForAgent(ask.AskerAgentName),
            Destination = destination,
        },
    };

    internal static DesktopAgentIdentifier Agent(string name) => new() { DesktopAgent = name };

    /// <summary>
    /// A peer's own <c>payload.error</c>, sanitised. Carried through rather than re-derived — the
    /// remote agent knows why its handler failed — but never relayed unchecked: a peer that sends
    /// a non-member would otherwise make OUR response non-conformant, and the defect would have
    /// moved one hop rather than been contained.
    /// </summary>
    private static ResponseErrorDetail ErrorLiteralOf(AgentResponseFrame resp) =>
        ResponseErrorDetail.FromPeer(
            resp.Payload.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String ? e.GetString() : null,
            ResolveError.IntentDeliveryFailed);

    /// <summary>
    /// Would this payload bind to the shape its message type promises? A validity question only —
    /// the bound value is discarded, because the relay forwards the peer's original
    /// <see cref="JsonElement"/> and re-serialising our own record would silently drop any field
    /// the peer sent that our record does not model.
    ///
    /// The defensive bind itself is <see cref="Fdc3Json.TryBind{T}"/>, which is where the reason
    /// a raw <c>Deserialize</c> is wrong on this wire is written down. This wrapper exists only to
    /// express the discard: callers here want the verdict, not the value.
    /// </summary>
    private static bool Binds<T>(JsonElement payload) where T : class =>
        Fdc3Json.TryBind<T>(payload, out _);
}
