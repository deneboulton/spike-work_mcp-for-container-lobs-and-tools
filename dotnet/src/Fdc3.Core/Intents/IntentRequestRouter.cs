using System.Text.Json;
using Fdc3.Core.Connection;
using Fdc3.Core.Protocol;
using Microsoft.Extensions.Logging;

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
//   router without a DI cycle.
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
    Fdc3BridgeOptions options,
    TimeProvider time,
    ILogger<IntentRequestRouter> log) : IIntentRequestRouter
{
    public bool Handles(string type) => IntentMessageTypes.IsRequest(type);

    public ValueTask HandleAsync(AgentSession session, BridgingFrame frame, IAgentPeers peers, CancellationToken ct)
    {
        // Everything is parsed and cloned out of the frame HERE, synchronously — the frame's
        // JsonDocument dies when DeliverAsync returns, and every handler below runs on a
        // background task that outlives it.
        var requestUuid = RequestUuidOf(frame);
        switch (frame.Type)
        {
            case IntentMessageTypes.FindIntentRequest:
            {
                var payload = frame.Payload.Deserialize<FindIntentRequestPayload>(Fdc3Json.Options);
                if (requestUuid is null || payload is null)
                {
                    log.LogWarning("fdc3 session {Session} sent a malformed findIntentRequest", session.SessionId);
                    if (requestUuid is not null) SendError(session, IntentMessageTypes.FindIntentResponse, BridgingError.MalformedMessage, requestUuid, "malformed findIntentRequest");
                    break;
                }
                var intent = payload.Intent;
                var context = payload.Context?.Clone();
                var resultType = payload.ResultType;
                Background(session, IntentMessageTypes.FindIntentResponse, requestUuid, ctk => RunFindIntentAsync(session, requestUuid, intent, context, resultType, peers, ctk), ct);
                break;
            }
            case IntentMessageTypes.FindIntentsByContextRequest:
            {
                var payload = frame.Payload.Deserialize<FindIntentsByContextRequestPayload>(Fdc3Json.Options);
                if (requestUuid is null || payload is null)
                {
                    log.LogWarning("fdc3 session {Session} sent a malformed findIntentsByContextRequest", session.SessionId);
                    if (requestUuid is not null) SendError(session, IntentMessageTypes.FindIntentsByContextResponse, BridgingError.MalformedMessage, requestUuid, "malformed findIntentsByContextRequest");
                    break;
                }
                var context = payload.Context.Clone();
                var resultType = payload.ResultType;
                Background(session, IntentMessageTypes.FindIntentsByContextResponse, requestUuid, ctk => RunFindIntentsByContextAsync(session, requestUuid, context, resultType, peers, ctk), ct);
                break;
            }
            case IntentMessageTypes.RaiseIntentRequest:
                RunRaiseIntent(session, frame, requestUuid, peers, ct);
                break;
        }
        return ValueTask.CompletedTask;
    }

    /// <summary>Run one handler on a background task with a uniform failure backstop.</summary>
    private void Background(AgentSession session, string responseType, string requestUuid, Func<CancellationToken, Task> run, CancellationToken ct) =>
        _ = Task.Run(async () =>
        {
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
        }, ct);

    // --- discovery: local + fan-out ------------------------------------------

    private async Task RunFindIntentAsync(AgentSession session, string requestUuid, string intent, JsonElement? context, string? resultType, IAgentPeers peers, CancellationToken ct)
    {
        // Local: the container's own apps.
        var local = catalog.FindIntent(intent, context, resultType);
        var apps = new List<AppMetadata>(local?.Apps ?? []);
        var collation = new Collation(options.ContainerAgentName);
        if (local is not null) collation.Sources.Add(Agent(options.ContainerAgentName));

        // Fan out to every OTHER agent, in parallel, each on its own deadline.
        var find = new FindIntentRequestPayload { Intent = intent, Context = context, ResultType = resultType };
        await FanOutAsync(session, peers, IntentMessageTypes.FindIntentRequest, find, collation, resp =>
        {
            var body = resp.Payload.Deserialize<FindIntentSuccessResponsePayload>(Fdc3Json.Options);
            if (body?.AppIntent.Apps is { } peerApps) apps.AddRange(peerApps);
            return body is not null;
        }, ct).ConfigureAwait(false);

        if (apps.Count == 0 && collation.ErrorSources.Count == 0)
        {
            SendError(session, IntentMessageTypes.FindIntentResponse, ResolveError.NoAppsFound, requestUuid, $"no app registers intent '{intent}'");
            return;
        }
        SendCollated(session, IntentMessageTypes.FindIntentResponse,
            new FindIntentSuccessResponsePayload { AppIntent = new AppIntent { Intent = new IntentMetadata { Name = intent }, Apps = apps } },
            requestUuid, collation);
    }

    private async Task RunFindIntentsByContextAsync(AgentSession session, string requestUuid, JsonElement context, string? resultType, IAgentPeers peers, CancellationToken ct)
    {
        // Merge AppIntents by intent name across container + every peer.
        var byIntent = new Dictionary<string, List<AppMetadata>>(StringComparer.Ordinal);
        void Merge(IEnumerable<AppIntent> appIntents)
        {
            foreach (var ai in appIntents)
            {
                if (!byIntent.TryGetValue(ai.Intent.Name, out var list)) byIntent[ai.Intent.Name] = list = [];
                list.AddRange(ai.Apps);
            }
        }

        var local = catalog.FindIntentsByContext(context, resultType);
        Merge(local);
        var collation = new Collation(options.ContainerAgentName);
        if (local.Count > 0) collation.Sources.Add(Agent(options.ContainerAgentName));

        var find = new FindIntentsByContextRequestPayload { Context = context, ResultType = resultType };
        await FanOutAsync(session, peers, IntentMessageTypes.FindIntentsByContextRequest, find, collation, resp =>
        {
            var body = resp.Payload.Deserialize<FindIntentsByContextSuccessResponsePayload>(Fdc3Json.Options);
            if (body is not null) Merge(body.AppIntents);
            return body is not null;
        }, ct).ConfigureAwait(false);

        var appIntents = byIntent
            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => new AppIntent { Intent = new IntentMetadata { Name = kv.Key }, Apps = kv.Value })
            .ToList();
        SendCollated(session, IntentMessageTypes.FindIntentsByContextResponse,
            new FindIntentsByContextSuccessResponsePayload { AppIntents = appIntents }, requestUuid, collation);
    }

    /// <summary>
    /// Ask every peer the same request in parallel, each within <see cref="Fdc3BridgeOptions.PeerRequestTimeoutMs"/>.
    /// A peer that answers feeds <paramref name="onSuccess"/> and joins <c>sources</c>; one that
    /// times out, errors, or has a full queue joins <c>errorSources</c> — discovery is never
    /// blocked on the slowest peer, and the caller learns "we could not ask everyone" vs "no apps".
    /// </summary>
    private async Task FanOutAsync<TPayload>(AgentSession asker, IAgentPeers peers, string requestType, TPayload payload, Collation collation, Func<AgentResponseFrame, bool> onSuccess, CancellationToken ct)
    {
        var targets = peers.ActivePeersExcept(asker.SessionId);
        if (targets.Count == 0) return;
        var deadline = TimeSpan.FromMilliseconds(options.PeerRequestTimeoutMs);
        var askerName = asker.AssignedName ?? "unknown";

        await Task.WhenAll(targets.Select(async peer =>
        {
            var agentId = Agent(peer.AssignedName!);
            var resp = await AskPeerAsync(peer, requestType, payload!, askerName, deadline, ct).ConfigureAwait(false);
            lock (collation.Gate)
            {
                if (resp is null || resp.IsError || !onSuccess(resp))
                {
                    collation.ErrorSources.Add(agentId);
                    collation.ErrorDetails.Add(resp?.ErrorDetail ?? "no response before the peer deadline");
                }
                else
                {
                    collation.Sources.Add(agentId);
                }
            }
        })).ConfigureAwait(false);
    }

    /// <summary>Send one request to one peer and await its single response (null on timeout / full queue).</summary>
    private async Task<AgentResponseFrame?> AskPeerAsync<TPayload>(AgentSession peer, string requestType, TPayload payload, string askerName, TimeSpan deadline, CancellationToken ct)
    {
        var uuid = Guid.NewGuid().ToString();
        var tcs = new TaskCompletionSource<AgentResponseFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = peer.AwaitResponses(uuid, resp => { tcs.TrySetResult(resp); return true; });

        if (!peer.TrySend(BridgeRequest(requestType, payload, uuid, askerName)))
        {
            return null; // queue full — an errorSource, not a stall
        }
        try
        {
            return await tcs.Task.WaitAsync(deadline, time, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return null;
        }
    }

    // --- raiseIntent: local or forwarded -------------------------------------

    private void RunRaiseIntent(AgentSession session, BridgingFrame frame, string? requestUuid, IAgentPeers peers, CancellationToken ct)
    {
        var payload = frame.Payload.Deserialize<RaiseIntentRequestPayload>(Fdc3Json.Options);
        if (requestUuid is null || payload is null || string.IsNullOrEmpty(payload.App.AppId))
        {
            log.LogWarning("fdc3 session {Session} sent a malformed raiseIntentRequest", session.SessionId);
            SendError(session, IntentMessageTypes.RaiseIntentResponse, BridgingError.MalformedMessage, requestUuid ?? "unknown", "malformed raiseIntentRequest (missing app target?)");
            return;
        }

        var context = payload.Context.Clone();
        var app = payload.App;
        var targetAgent = app.DesktopAgent;

        // Remote target: a raise pre-targeted at another connected agent is forwarded to it.
        if (targetAgent is not null && !string.Equals(targetAgent, options.ContainerAgentName, StringComparison.Ordinal))
        {
            var target = peers.ByAssignedName(targetAgent);
            if (target is null)
            {
                SendError(session, IntentMessageTypes.RaiseIntentResponse, ResolveError.DesktopAgentNotFound, requestUuid, $"no connected agent '{targetAgent}'");
                return;
            }
            // Trivial loop guard: an agent raising at itself through the bridge is nonsensical, and
            // is the one cycle a single-bridge star can form by construction. Richer loop protection
            // lands with the container-initiated (kernel) path, where a raise can resolve back.
            if (target.SessionId == session.SessionId)
            {
                SendError(session, IntentMessageTypes.RaiseIntentResponse, ResolveError.TargetAppUnavailable, requestUuid, "an agent cannot raise at itself through the bridge");
                return;
            }
            _ = Task.Run(() => ForwardRaiseAsync(session, requestUuid, target, new RaiseIntentRequestPayload { Intent = payload.Intent, Context = context, App = app }, ct), ct);
            return;
        }

        // Local (container) target: the batch-2 path, unchanged.
        _ = Task.Run(() => RunLocalRaiseAsync(session, requestUuid, payload.Intent, context, app, ct), ct);
    }

    /// <summary>Forward a raise to the owning agent and relay its two-phase answer back to the origin.</summary>
    private async Task ForwardRaiseAsync(AgentSession origin, string originUuid, AgentSession target, RaiseIntentRequestPayload payload, CancellationToken ct)
    {
        var fwdUuid = Guid.NewGuid().ToString();
        var targetAgent = Agent(target.AssignedName!);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resolutionSeen = false;

        using var registration = target.AwaitResponses(fwdUuid, resp =>
        {
            if (resp.IsError)
            {
                // Before a resolution the failure is phase-1 (raiseIntentResponse); after it,
                // phase-2 (raiseIntentResultResponse). Carry the peer's FDC3 error literal through.
                var type = resolutionSeen ? IntentMessageTypes.RaiseIntentResultResponse : IntentMessageTypes.RaiseIntentResponse;
                SendError(origin, type, ErrorLiteralOf(resp), originUuid, resp.ErrorDetail ?? "remote agent error", targetAgent);
                done.TrySetResult();
                return true;
            }
            if (resp.Type == IntentMessageTypes.RaiseIntentResponse)
            {
                resolutionSeen = true;
                SendRaw(origin, IntentMessageTypes.RaiseIntentResponse, resp.Payload, originUuid, targetAgent);
                return false; // keep waiting for the result
            }
            if (resp.Type == IntentMessageTypes.RaiseIntentResultResponse)
            {
                SendRaw(origin, IntentMessageTypes.RaiseIntentResultResponse, resp.Payload, originUuid, targetAgent);
                done.TrySetResult();
                return true;
            }
            return false;
        });

        if (!target.TrySend(BridgeRequest(IntentMessageTypes.RaiseIntentRequest, payload, fwdUuid, origin.AssignedName ?? "unknown")))
        {
            SendError(origin, IntentMessageTypes.RaiseIntentResponse, ResolveError.IntentDeliveryFailed, originUuid, "target agent queue full", targetAgent);
            return;
        }
        try
        {
            await done.Task.WaitAsync(TimeSpan.FromMilliseconds(options.ForwardRaiseTimeoutMs), time, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            var type = resolutionSeen ? IntentMessageTypes.RaiseIntentResultResponse : IntentMessageTypes.RaiseIntentResponse;
            SendError(origin, type, BridgingError.ResponseToBridgeTimedOut, originUuid, "the target agent did not respond in time", targetAgent);
        }
        catch (OperationCanceledException) { /* shutdown */ }
    }

    private async Task RunLocalRaiseAsync(AgentSession session, string requestUuid, string intent, JsonElement context, AppIdentifier app, CancellationToken ct)
    {
        try
        {
            var outcome = await catalog.RaiseAsync(intent, context, app, ct).ConfigureAwait(false);
            switch (outcome)
            {
                case RaiseOutcome.Failed failed:
                    SendError(session, IntentMessageTypes.RaiseIntentResponse, failed.Fdc3Error, requestUuid, failed.Detail);
                    return;
                case RaiseOutcome.Accepted accepted:
                    if (accepted.EarlyResolution is not null) SendResolution(session, requestUuid, accepted.EarlyResolution);
                    try
                    {
                        var result = await accepted.Result.ConfigureAwait(false);
                        if (accepted.EarlyResolution is null) SendResolution(session, requestUuid, result.Resolution);
                        SendResult(session, requestUuid, result.Result);
                    }
                    catch (Fdc3IntentException ex)
                    {
                        var type = accepted.EarlyResolution is null ? IntentMessageTypes.RaiseIntentResponse : IntentMessageTypes.RaiseIntentResultResponse;
                        SendError(session, type, ex.Fdc3Error, requestUuid, ex.Message);
                    }
                    return;
            }
        }
        catch (OperationCanceledException) { /* shutdown */ }
        catch (Exception ex)
        {
            log.LogError(ex, "fdc3 local raise of '{Intent}' on session {Session} failed", intent, session.SessionId);
            SendError(session, IntentMessageTypes.RaiseIntentResponse, ResolveError.IntentDeliveryFailed, requestUuid, "internal error");
        }
    }

    // --- sending -------------------------------------------------------------

    private void SendResolution(AgentSession session, string requestUuid, IntentResolution resolution) =>
        SendCollated(session, IntentMessageTypes.RaiseIntentResponse,
            new RaiseIntentSuccessResponsePayload { IntentResolution = resolution }, requestUuid, Collation.Container(options.ContainerAgentName));

    private void SendResult(AgentSession session, string requestUuid, IntentResult result) =>
        SendCollated(session, IntentMessageTypes.RaiseIntentResultResponse,
            new RaiseIntentResultSuccessResponsePayload { IntentResult = result }, requestUuid, Collation.Container(options.ContainerAgentName));

    /// <summary>Send a bridge success response, stamping <c>meta.sources</c> from the collation.</summary>
    private void SendCollated<T>(AgentSession session, string type, T payload, string requestUuid, Collation collation) =>
        session.TrySend(new BridgeResponseMessage
        {
            Type = type,
            Payload = JsonSerializer.SerializeToElement(payload, Fdc3Json.Options),
            Meta = new BridgeResponseMeta
            {
                RequestUuid = requestUuid,
                ResponseUuid = Guid.NewGuid().ToString(),
                Timestamp = time.GetUtcNow(),
                Sources = collation.Sources.Count > 0 ? collation.Sources : null,
                ErrorSources = collation.ErrorSources.Count > 0 ? collation.ErrorSources : null,
                ErrorDetails = collation.ErrorDetails.Count > 0 ? collation.ErrorDetails : null,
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

    private void SendError(AgentSession session, string type, string fdc3Error, string requestUuid, string detail, DesktopAgentIdentifier? source = null) =>
        session.TrySend(new BridgeErrorResponseMessage
        {
            Type = type,
            Payload = new ErrorResponsePayload { Error = fdc3Error },
            Meta = new BridgeErrorResponseMeta
            {
                RequestUuid = requestUuid,
                ResponseUuid = Guid.NewGuid().ToString(),
                Timestamp = time.GetUtcNow(),
                ErrorSources = [source ?? Agent(options.ContainerAgentName)],
                ErrorDetails = [detail],
            },
        });

    // --- helpers -------------------------------------------------------------

    private BridgeRequestMessage BridgeRequest<TPayload>(string type, TPayload payload, string requestUuid, string sourceAgent) => new()
    {
        Type = type,
        Payload = JsonSerializer.SerializeToElement(payload, Fdc3Json.Options),
        // A bridgeRequest's meta.source is REQUIRED and stamped by the bridge with the ORIGINATING
        // agent — the anti-impersonation rule in wire form (a peer cannot forge who asked).
        Meta = new BridgeRequestMeta
        {
            RequestUuid = requestUuid,
            Timestamp = time.GetUtcNow(),
            Source = BridgeParticipantIdentifier.ForAgent(sourceAgent),
        },
    };

    private static DesktopAgentIdentifier Agent(string name) => new() { DesktopAgent = name };

    private static string ErrorLiteralOf(AgentResponseFrame resp) =>
        resp.Payload.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String && e.GetString() is { } literal
            ? literal
            : ResolveError.IntentDeliveryFailed;

    private static string? RequestUuidOf(BridgingFrame frame) =>
        frame.Meta.TryGetProperty("requestUuid", out var u) && u.ValueKind == JsonValueKind.String && u.GetString() is { Length: > 0 } uuid
            ? uuid
            : null;

    /// <summary>Accumulates the collation trio (sources / errorSources / errorDetails) under a lock, since peers answer in parallel.</summary>
    private sealed class Collation(string containerName)
    {
        public readonly object Gate = new();
        public readonly List<DesktopAgentIdentifier> Sources = [];
        public readonly List<DesktopAgentIdentifier> ErrorSources = [];
        public readonly List<string> ErrorDetails = [];
        public string ContainerName => containerName;

        /// <summary>A single-source collation for a purely-local answer (the container alone).</summary>
        public static Collation Container(string containerName)
        {
            var c = new Collation(containerName);
            c.Sources.Add(new DesktopAgentIdentifier { DesktopAgent = containerName });
            return c;
        }
    }
}
