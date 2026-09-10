using System.Diagnostics;
using System.Text.Json;
using Fdc3.Core.Connection;
using Fdc3.Core.Diagnostics;
using Fdc3.Core.Protocol;
using Microsoft.Extensions.Logging;
using Platform.Core.Diagnostics;

namespace Fdc3.Core.Intents;

// ============================================================================
// RemoteIntentGateway — the container as the asker (Stage 5 batch 3c).
//
// The mirror image of IntentRequestRouter: same peer machinery (IPeerIntentBroker), different
// origin. An agent-origin request arrives on a socket and is answered on that socket; a
// container-origin one arrives on the platform bus from the kernel's interop broker and is
// answered on that bus request. Nothing about "who may answer" or "how a peer is asked" differs,
// which is the point of extracting the broker rather than writing this direction twice.
//
// This class does NOT consult the container's own IntentCatalog, and that is deliberate: the
// kernel already holds the container's registry and merges its own answer with this one. Asking
// the bridge for container apps as well would list every desk twice in the merged AppIntent.
// ============================================================================

/// <summary>Answers the container's remote-intent requests. Free of bus/topic vocabulary — that is the coordinator's job.</summary>
public interface IRemoteIntentGateway
{
    // `trace` on each of the three: the container's context when the request's bus envelope
    // carried a `traceparent`, so the spans these produce (a fan-out, a raise and its forward)
    // continue the desk's trace rather than beginning one at the bridge. The same shape as
    // `IToolCatalog.CallAsync` on the MCP side, and default for the same reason — a request
    // without context is the ordinary case, and it must read exactly as it did before.
    Task<RemoteFindIntentResponse> FindIntentAsync(RemoteFindIntentRequest request, CancellationToken ct, ActivityContext trace = default);
    Task<RemoteFindIntentsByContextResponse> FindIntentsByContextAsync(RemoteFindIntentsByContextRequest request, CancellationToken ct, ActivityContext trace = default);
    Task<RemoteRaiseIntentResponse> RaiseIntentAsync(RemoteRaiseIntentRequest request, CancellationToken ct, ActivityContext trace = default);

    /// <summary>
    /// A container holder driving a result channel a remote agent created. Synchronous because the
    /// work is bookkeeping plus a fire-and-forget relay down the creator's socket — there is nothing
    /// to await, and the ack says whether the bridge still knows the channel.
    /// </summary>
    RemoteChannelEventAck ChannelEvent(RemoteChannelEventRequest request);
}

/// <inheritdoc cref="IRemoteIntentGateway"/>
public sealed class RemoteIntentGateway(
    IPeerIntentBroker peers,
    IAgentPeers agents,
    IRaiseLoopGuard loopGuard,
    ContextSchemaCatalog contexts,
    Fdc3BridgeOptions options,
    TimeProvider time,
    ILogger<RemoteIntentGateway> log,
    Fdc3Diagnostics? diagnostics = null,
    IResultChannelRegistry? resultChannels = null) : IRemoteIntentGateway
{
    public RemoteChannelEventAck ChannelEvent(RemoteChannelEventRequest request)
    {
        if (resultChannels is null)
        {
            return RemoteChannelEventAck.Refused("this bridge does not track result channels");
        }
        log.LogDebug("fdc3 container channel `{Event}` on {Channel}@{Agent}", request.Event, request.ChannelId, request.DesktopAgent);
        return resultChannels.RouteFromContainer(request);
    }


    public async Task<RemoteFindIntentResponse> FindIntentAsync(RemoteFindIntentRequest request, CancellationToken ct, ActivityContext trace = default)
    {
        using var inFlight = diagnostics?.TrackRequest(IntentDirections.Container, IntentOperations.FindIntent);
        var apps = new List<AppMetadata>();
        var collation = new IntentCollation();
        var payload = new FindIntentRequestPayload
        {
            Intent = request.Intent,
            Context = request.Context,
            ResultType = request.ResultType,
        };

        await peers.FanOutAsync(IntentMessageTypes.FindIntentRequest, payload, Ask(request.Source), collation, (resp, agent) =>
        {
            if (!Fdc3Json.TryBind<FindIntentSuccessResponsePayload>(resp.Payload, out var body)) return false;
            if (body.AppIntent.Apps is { } peerApps) apps.AddRange(PeerIntentBroker.Stamp(peerApps, agent));
            return true;
            // Always every peer: `fdc3.remote.findIntent` is OUR shape, and it carries no
            // single-agent target — a container app narrows its discovery by asking the kernel, which
            // merges this fan-out with its own registry. The socket-origin path is where a caller can
            // name one agent, because that is where the spec's `meta.destination` exists.
        }, destination: null, ct, trace).ConfigureAwait(false);

        return new RemoteFindIntentResponse
        {
            AppIntent = new AppIntent { Intent = new IntentMetadata { Name = request.Intent }, Apps = apps },
            Sources = collation.SourcesOrNull,
            ErrorSources = collation.ErrorSourcesOrNull,
            ErrorDetails = collation.ErrorDetailsOrNull,
        };
    }

    public async Task<RemoteFindIntentsByContextResponse> FindIntentsByContextAsync(RemoteFindIntentsByContextRequest request, CancellationToken ct, ActivityContext trace = default)
    {
        using var inFlight = diagnostics?.TrackRequest(IntentDirections.Container, IntentOperations.FindIntentsByContext);
        // Merge each peer's AppIntents by intent name, exactly as the agent-origin path does —
        // one AppIntent per intent, whichever agents contributed to it.
        var byIntent = new Dictionary<string, List<AppMetadata>>(StringComparer.Ordinal);
        var collation = new IntentCollation();
        var payload = new FindIntentsByContextRequestPayload { Context = request.Context, ResultType = request.ResultType };

        await peers.FanOutAsync(IntentMessageTypes.FindIntentsByContextRequest, payload, Ask(request.Source), collation, (resp, agent) =>
        {
            if (!Fdc3Json.TryBind<FindIntentsByContextSuccessResponsePayload>(resp.Payload, out var body)) return false;
            foreach (var ai in body.AppIntents)
            {
                if (!byIntent.TryGetValue(ai.Intent.Name, out var list)) byIntent[ai.Intent.Name] = list = [];
                list.AddRange(PeerIntentBroker.Stamp(ai.Apps, agent));
            }
            return true;
        }, destination: null, ct, trace).ConfigureAwait(false);

        return new RemoteFindIntentsByContextResponse
        {
            AppIntents = [.. byIntent
                .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .Select(kv => new AppIntent { Intent = new IntentMetadata { Name = kv.Key }, Apps = kv.Value })],
            Sources = collation.SourcesOrNull,
            ErrorSources = collation.ErrorSourcesOrNull,
            ErrorDetails = collation.ErrorDetailsOrNull,
        };
    }

    /// <summary>
    /// Measured around the rules rather than inside them: a raise refused by the hop limit or the
    /// loop guard is still a raise the container asked for and did not get, and an error rate that
    /// only counted the ones that reached a socket would look implausibly healthy under exactly
    /// the runaway conditions those guards exist for.
    /// </summary>
    public async Task<RemoteRaiseIntentResponse> RaiseIntentAsync(RemoteRaiseIntentRequest request, CancellationToken ct, ActivityContext trace = default)
    {
        using var inFlight = diagnostics?.TrackRequest(IntentDirections.Container, IntentOperations.RaiseIntent);
        using var activity = diagnostics?.StartActivity(Fdc3Diagnostics.RaiseActivityName, ActivityKind.Server, trace);
        activity?.SetTag(DiagnosticTags.Direction, IntentDirections.Container);
        activity?.SetTag(DiagnosticTags.Agent, request.App.DesktopAgent ?? options.ContainerAgentName);
        var agent = request.App.DesktopAgent ?? options.ContainerAgentName;
        var started = time.GetTimestamp();
        // try/finally, not straight-line, and for the same reason the socket-origin sibling
        // (IntentRequestRouter.MeasureRaiseAsync) uses one: ForwardRaiseAsync only converts
        // TimeoutException and OperationCanceledException into an error response, so anything
        // else propagates. A raise that definitively failed must not be the one raise the
        // histogram never hears about — that under-reports exactly what an operator alerts on.
        var outcome = DiagnosticOutcomes.Error;
        string? detail = null;
        try
        {
            var response = await RaiseIntentCoreAsync(request, ct).ConfigureAwait(false);
            outcome = response.Error is null ? DiagnosticOutcomes.Ok : DiagnosticOutcomes.Error;
            detail = response.ErrorDetail;
            return response;
        }
        catch (OperationCanceledException)
        {
            outcome = DiagnosticOutcomes.Cancelled;
            throw;
        }
        finally
        {
            activity?.SetTag(DiagnosticTags.Outcome, outcome);
            activity?.SetStatus(outcome switch
            {
                DiagnosticOutcomes.Ok => ActivityStatusCode.Ok,
                DiagnosticOutcomes.Cancelled => ActivityStatusCode.Unset,
                _ => ActivityStatusCode.Error,
            }, detail);
            diagnostics?.RaiseSettled(
                IntentDirections.Container,
                agent,
                outcome,
                time.GetElapsedTime(started).TotalMilliseconds);
        }
    }

    private async Task<RemoteRaiseIntentResponse> RaiseIntentCoreAsync(RemoteRaiseIntentRequest request, CancellationToken ct)
    {
        var targetAgent = request.App.DesktopAgent;

        // The standard-context gate, on the container-origin half. A desk's raise is checked by
        // the same rule an external agent's is — the container is not a privileged origin here,
        // and the reason is the one this direction makes obvious: whatever the container sends
        // is about to leave this desktop for an agent that will judge it against the standard.
        // Catching a malformed `fdc3.instrument` at the desk that built it is a better error
        // than a peer's refusal relayed back two hops later.
        if (contexts.Validate(request.Context) is { } malformed)
        {
            return RemoteRaiseIntentResponse.Failed(ResolveError.MalformedContext, malformed, RemoteRaisePhase.Resolution);
        }

        // Self-target: refused, not routed. The container's own apps are reachable natively — a
        // raise that left the container only to come back would be a round trip whose only effect
        // is latency, and the mirror of the guard the agent-origin path already applies to an
        // agent raising at itself.
        if (string.IsNullOrEmpty(targetAgent) || string.Equals(targetAgent, options.ContainerAgentName, StringComparison.Ordinal))
        {
            return RemoteRaiseIntentResponse.Failed(
                ResolveError.TargetAppUnavailable,
                $"a remote raise must target another agent; '{targetAgent ?? "(none)"}' is this container",
                RemoteRaisePhase.Resolution);
        }

        // Chain length, and a cycle already visible in the route. See RemoteRaiseIntentRequest's
        // docs for why a route can never cross the socket — this bounds what we CAN see.
        var route = request.Route ?? [];
        if (route.Count >= options.MaxRemoteHops)
        {
            log.LogWarning("fdc3 remote raise of '{Intent}' refused: hop limit {Limit} reached ({Route})",
                request.Intent, options.MaxRemoteHops, string.Join(" → ", route));
            return RemoteRaiseIntentResponse.Failed(
                ResolveError.IntentDeliveryFailed,
                $"remote raise hop limit ({options.MaxRemoteHops}) reached",
                RemoteRaisePhase.Resolution);
        }
        if (route.Contains(targetAgent, StringComparer.Ordinal))
        {
            return RemoteRaiseIntentResponse.Failed(
                ResolveError.IntentDeliveryFailed,
                $"'{targetAgent}' is already on this raise's route — refusing to close the loop",
                RemoteRaisePhase.Resolution);
        }

        // The cycle the route cannot see: this app is currently HANDLING a raise that came from
        // the very agent it now wants to raise at.
        if (loopGuard.WouldReenter(request.Source?.AppId, targetAgent))
        {
            log.LogWarning("fdc3 remote raise from '{App}' at '{Agent}' refused: it would re-enter that agent's in-flight raise",
                request.Source?.AppId, targetAgent);
            return RemoteRaiseIntentResponse.Failed(
                ResolveError.IntentDeliveryFailed,
                $"'{request.Source?.AppId}' is already handling a raise from '{targetAgent}' — refusing to close the loop",
                RemoteRaisePhase.Resolution);
        }

        var target = agents.ByAssignedName(targetAgent);
        if (target is null)
        {
            return RemoteRaiseIntentResponse.Failed(
                ResolveError.DesktopAgentNotFound,
                $"no connected agent '{targetAgent}'",
                RemoteRaisePhase.Resolution,
                PeerIntentBroker.Agent(targetAgent));
        }

        var relay = new CollectingRelay();
        var forward = new RaiseIntentRequestPayload { Intent = request.Intent, Context = request.Context, App = request.App };
        await peers.ForwardRaiseAsync(target, forward, Ask(request.Source), relay, ct).ConfigureAwait(false);
        var response = relay.Settle(PeerIntentBroker.Agent(targetAgent));

        // The Channel arm, and the one moment this bridge sees both ends of the handover: the peer
        // that created the channel, and the container about to hold it. Recorded BEFORE the response
        // settles, for the same reason the socket-origin relay records before its frame goes out — a
        // holder that takes the channel and listens immediately would otherwise race the bookkeeping.
        // The creator is recorded as the APP phase 1 named, so the frames later attributed to it
        // carry the app identity their schemas require.
        if (response.Result?.Channel is { } channel && resultChannels is not null)
        {
            var key = resultChannels.RecordAgentCreated(channel.Id, response.Source?.DesktopAgent ?? targetAgent, response.Resolution?.Source);
            resultChannels.BindContainerHolder(key, request.Source);
        }
        return response;
    }

    /// <summary>
    /// The container is the asker: its own agent name is stamped, the container app that asked
    /// rides along as the forwarded <c>meta.source</c>'s app half, and it excludes no session.
    /// </summary>
    private PeerAsk Ask(AppIdentifier? sourceApp) => new(agents, options.ContainerAgentName, ExcludeSessionId: null, sourceApp);

    /// <summary>
    /// The container-origin relay: it does not forward each phase as it arrives (there is no
    /// socket to forward to) but ACCUMULATES both into the single bus response — the collapse
    /// documented on <see cref="RemoteRaiseIntentResponse"/>.
    /// </summary>
    private sealed class CollectingRelay : IRaiseRelay
    {
        private readonly Lock _gate = new();
        private IntentResolution? _resolution;
        private IntentResult? _result;
        private ResponseErrorDetail? _error;
        private string? _detail;
        private string? _phase;
        private DesktopAgentIdentifier? _source;

        public void Resolution(JsonElement payload, DesktopAgentIdentifier source)
        {
            Fdc3Json.TryBind<RaiseIntentSuccessResponsePayload>(payload, out var body);
            lock (_gate)
            {
                _resolution = body?.IntentResolution;
                _source = source;
            }
        }

        public void Result(JsonElement payload, DesktopAgentIdentifier source)
        {
            Fdc3Json.TryBind<RaiseIntentResultSuccessResponsePayload>(payload, out var body);
            lock (_gate)
            {
                // A peer that answers with an unreadable result payload has still HANDLED the
                // intent; the void arm is the honest reading, not a fabricated error.
                _result = body?.IntentResult ?? IntentResult.Void;
                _source = source;
            }
        }

        public void Failed(ResponseErrorDetail fdc3Error, string detail, bool afterResolution, DesktopAgentIdentifier source)
        {
            lock (_gate)
            {
                _error = fdc3Error;
                _detail = detail;
                _phase = afterResolution ? RemoteRaisePhase.Result : RemoteRaisePhase.Resolution;
                _source = source;
            }
        }

        /// <summary>
        /// The settled answer. A forward that returned with neither result nor error settled is a
        /// silent peer that the broker's own budget did not catch — reported as a timeout rather
        /// than as a success with nothing in it.
        /// </summary>
        public RemoteRaiseIntentResponse Settle(DesktopAgentIdentifier fallbackSource)
        {
            lock (_gate)
            {
                if (_error is not null)
                {
                    return RemoteRaiseIntentResponse.Failed(_error, _detail ?? "remote agent error", _phase ?? RemoteRaisePhase.Resolution, _source ?? fallbackSource);
                }
                if (_result is null)
                {
                    return RemoteRaiseIntentResponse.Failed(
                        BridgingError.ResponseToBridgeTimedOut,
                        "the target agent did not complete the raise",
                        _resolution is null ? RemoteRaisePhase.Resolution : RemoteRaisePhase.Result,
                        _source ?? fallbackSource);
                }
                return new RemoteRaiseIntentResponse
                {
                    Resolution = _resolution,
                    Result = _result,
                    Source = _source ?? fallbackSource,
                };
            }
        }
    }
}
