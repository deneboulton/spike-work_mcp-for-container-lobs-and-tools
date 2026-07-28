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
/// Who is asking, in the only two terms the peer machinery needs: the agent name to stamp on
/// <c>meta.source</c> (the anti-impersonation rule in wire form — a peer cannot forge who asked)
/// and the session to exclude from a fan-out.
/// </summary>
/// <param name="Peers">The connected-agent set, passed per call so the registry can own the
/// router without a DI cycle.</param>
/// <param name="AskerAgentName">The ORIGINATING agent's assigned name — the container's own
/// name when the container is asking.</param>
/// <param name="ExcludeSessionId">The asker's own session, so an agent is never asked its own
/// question. Null when the asker holds no socket (the container).</param>
public readonly record struct PeerAsk(IAgentPeers Peers, string AskerAgentName, string? ExcludeSessionId);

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
    /// </summary>
    void Failed(string fdc3Error, string detail, bool afterResolution, DesktopAgentIdentifier source);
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
    /// </summary>
    Task FanOutAsync<TPayload>(
        string requestType,
        TPayload payload,
        PeerAsk ask,
        IntentCollation collation,
        Func<AgentResponseFrame, DesktopAgentIdentifier, bool> onSuccess,
        CancellationToken ct);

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
/// </summary>
public sealed class IntentCollation
{
    public readonly object Gate = new();
    public readonly List<DesktopAgentIdentifier> Sources = [];
    public readonly List<DesktopAgentIdentifier> ErrorSources = [];
    public readonly List<string> ErrorDetails = [];

    /// <summary>A single-source collation for a purely-local answer (the container alone).</summary>
    public static IntentCollation Container(string containerName)
    {
        var c = new IntentCollation();
        c.Sources.Add(new DesktopAgentIdentifier { DesktopAgent = containerName });
        return c;
    }

    public IReadOnlyList<DesktopAgentIdentifier>? SourcesOrNull => Sources.Count > 0 ? Sources : null;
    public IReadOnlyList<DesktopAgentIdentifier>? ErrorSourcesOrNull => ErrorSources.Count > 0 ? ErrorSources : null;
    public IReadOnlyList<string>? ErrorDetailsOrNull => ErrorDetails.Count > 0 ? ErrorDetails : null;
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
        CancellationToken ct)
    {
        // A container-origin ask holds no session, so it excludes nothing — and no session id is
        // ever the empty string, so the sentinel cannot accidentally skip a real agent.
        var targets = ask.Peers.ActivePeersExcept(ask.ExcludeSessionId ?? string.Empty);
        if (targets.Count == 0) return;
        var deadline = TimeSpan.FromMilliseconds(options.PeerRequestTimeoutMs);
        var operation = OperationOf(requestType);
        var direction = DirectionOf(ask);

        // The fan-out is measured at BOTH grains on purpose. The span and the collation
        // histogram record what the asking client waited for; the per-peer histogram inside
        // AskPeerAsync records who made it wait. Only the second can answer "which hop spent the
        // budget", and only the first is what a caller experienced — reporting one without the
        // other leaves the obvious follow-up question unanswerable.
        using var activity = diagnostics?.StartActivity(Fdc3Diagnostics.FanOutActivityName, ActivityKind.Client);
        activity?.SetTag(DiagnosticTags.Direction, direction);
        activity?.SetTag(DiagnosticTags.Operation, operation);
        activity?.SetTag("mcpbridge.fdc3.peer_count", targets.Count);
        var started = time.GetTimestamp();

        await Task.WhenAll(targets.Select(async peer =>
        {
            var agentName = peer.AssignedName!;
            var agentId = Agent(agentName);
            var resp = await AskPeerAsync(peer, requestType, payload!, ask.AskerAgentName, deadline, operation, ct).ConfigureAwait(false);
            lock (collation.Gate)
            {
                if (resp is null || resp.IsError || !onSuccess(resp, agentId))
                {
                    collation.ErrorSources.Add(agentId);
                    collation.ErrorDetails.Add(resp?.ErrorDetail ?? "no response before the peer deadline");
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

    /// <summary>Send one request to one peer and await its single response (null on timeout / full queue).</summary>
    private async Task<AgentResponseFrame?> AskPeerAsync<TPayload>(
        AgentSession peer, string requestType, TPayload payload, string askerName, TimeSpan deadline, string operation, CancellationToken ct)
    {
        var uuid = Guid.NewGuid().ToString();
        var agentName = peer.AssignedName!;
        var tcs = new TaskCompletionSource<AgentResponseFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = peer.AwaitResponses(uuid, resp => { tcs.TrySetResult(resp); return true; });

        if (!peer.TrySend(BridgeRequest(requestType, payload, uuid, askerName)))
        {
            // Queue full — an errorSource, not a stall. Deliberately NOT recorded as a latency:
            // nothing was ever asked, so a zero here would drag the peer's distribution down and
            // hide the very slowness that filled its queue.
            diagnostics?.PeerFailed(agentName, operation, PeerFailureReasons.QueueFull);
            return null;
        }
        // The clock starts at the send, not at registration: what we want to attribute to this
        // peer is the time it held the budget, which begins when the request is on its way.
        var started = time.GetTimestamp();
        try
        {
            var response = await tcs.Task.WaitAsync(deadline, time, ct).ConfigureAwait(false);
            diagnostics?.PeerAnswered(agentName, operation, time.GetElapsedTime(started).TotalMilliseconds);
            return response;
        }
        catch (TimeoutException)
        {
            // A peer that spent the whole budget and said nothing IS the answer to "which hop
            // spent it", so its non-answer is recorded as a full-budget observation as well as a
            // counted failure — otherwise the histogram would make the silent peer look fastest.
            diagnostics?.PeerAnswered(agentName, operation, time.GetElapsedTime(started).TotalMilliseconds);
            diagnostics?.PeerFailed(agentName, operation, PeerFailureReasons.Timeout);
            return null;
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
            if (resp.Type == IntentMessageTypes.RaiseIntentResponse)
            {
                Volatile.Write(ref resolutionSeen, 1);
                relay.Resolution(resp.Payload, targetAgent);
                return false; // keep waiting for the result
            }
            if (resp.Type == IntentMessageTypes.RaiseIntentResultResponse)
            {
                if (Settle()) relay.Result(resp.Payload, targetAgent);
                done.TrySetResult();
                return true;
            }
            return false;
        });

        if (!target.TrySend(BridgeRequest(IntentMessageTypes.RaiseIntentRequest, payload, fwdUuid, ask.AskerAgentName)))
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

    internal static DesktopAgentIdentifier Agent(string name) => new() { DesktopAgent = name };

    private static string ErrorLiteralOf(AgentResponseFrame resp) =>
        resp.Payload.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String && e.GetString() is { } literal
            ? literal
            : ResolveError.IntentDeliveryFailed;
}
