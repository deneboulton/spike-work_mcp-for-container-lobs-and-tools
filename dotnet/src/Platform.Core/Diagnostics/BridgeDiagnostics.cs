using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace Platform.Core.Diagnostics;

// ============================================================================
// BridgeDiagnostics — one Meter, one ActivitySource, owned here in the neutral core.
//
// WHY THIS LIVES IN Platform.Core AND TAKES NO OpenTelemetry DEPENDENCY.
// `Meter` and `ActivitySource` are BCL types: they are a *publication* API, not an
// export pipeline. Instrumenting against them costs nothing while nobody is listening
// and binds this assembly to no vendor. The OpenTelemetry SDK — the thing that
// subscribes, aggregates and exports — is wired exactly once, in the composition root,
// by NAME (see MeterName / ActivitySourceName). That is the same posture that keeps
// Platform.Core free of the MCP SDK: the core states facts about itself, a layer above
// decides who hears them.
//
// It is neutral by the usual placement test — would a non-MCP front end still need it?
// Both front ends dispatch through the same resolver and the same IInvocationDispatcher,
// so both need those numbers, and a per-surface Meter would let the two drift into
// differently-named instruments for the same event. One instance, injected, is also what
// makes the instruments testable: a MeterListener can filter on THIS object's instruments
// instead of on a process-global static that every other test is also writing to.
//
// NAMING. `mcpbridge.*` is a REPO-LOCAL namespace, deliberately not a claim of
// conformance to any OpenTelemetry semantic convention — none of these events (a
// forwarded FDC3 raise, a per-peer answer) has one. Durations are recorded in
// milliseconds with the unit stated on the instrument, so a backend renders them
// correctly without anyone having to know what our numbers mean.
// ============================================================================

/// <summary>
/// Tag keys, in one place so an instrument recorded from the FDC3 surface and one recorded
/// from the MCP surface can be sliced by the same dimension name. A tag key that exists
/// twice with two spellings is a metric that cannot be joined, and the compiler cannot
/// catch a mistyped string literal — so there are no string literals at the call sites.
/// </summary>
public static class DiagnosticTags
{
    /// <summary>The capability (tool / intent) name a call names.</summary>
    public const string Capability = "mcpbridge.capability";

    /// <summary>How something ended. Vocabulary is per-instrument and documented on it.</summary>
    public const string Outcome = "mcpbridge.outcome";

    /// <summary>The app a call was routed to.</summary>
    public const string TargetAppId = "mcpbridge.target.app_id";

    /// <summary>"app-direct" or "kernel" — which dispatcher delivered.</summary>
    public const string Topology = "mcpbridge.topology";

    /// <summary>"intent" or "request" — the tool binding being delivered.</summary>
    public const string Binding = "mcpbridge.binding";

    /// <summary>A connected FDC3 Desktop Agent's bridge-assigned name.</summary>
    public const string Agent = "mcpbridge.agent";

    /// <summary>Which side originated the work: "socket" (an agent asked) or "container" (the kernel asked).</summary>
    public const string Direction = "mcpbridge.direction";

    /// <summary>The intent-surface operation: findIntent / findIntentsByContext / raiseIntent.</summary>
    public const string Operation = "mcpbridge.operation";

    /// <summary>Why a connection was refused, or why a peer failed. Vocabulary on the instrument.</summary>
    public const string Reason = "mcpbridge.reason";

    /// <summary>The MCP tool name a tools/call named.</summary>
    public const string Tool = "mcpbridge.tool";
}

/// <summary>
/// Outcome tag values shared by more than one instrument. Anything genuinely local to a
/// single instrument is a literal next to that instrument instead.
/// </summary>
public static class DiagnosticOutcomes
{
    public const string Ok = "ok";
    public const string Error = "error";
    public const string Timeout = "timeout";

    /// <summary>
    /// The caller withdrew: an MCP <c>tasks/cancel</c>, a client that disconnected mid-call, or
    /// host shutdown tripping the token. Distinct from <see cref="Error"/> because nothing is
    /// wrong — folding a cancel into the error bucket makes an error-rate alert unusable for any
    /// client that routinely cancels long-running work, which is precisely what a human-gated
    /// approval flow does. Distinct from <see cref="Timeout"/> too: we gave up vs. they did.
    /// </summary>
    public const string Cancelled = "cancelled";
}

/// <summary>
/// The bridge's single <see cref="Meter"/> and <see cref="ActivitySource"/>, plus the
/// protocol-neutral instruments (routing and dispatch). Surface-specific instruments are
/// created on <see cref="Meter"/> by the surfaces' own diagnostics types, so everything the
/// process publishes arrives under one meter name and one source name.
///
/// Registered as a singleton and disposed by the container: a <see cref="Meter"/> owns its
/// instruments' registration with the runtime's listener infrastructure, and an
/// <see cref="ActivitySource"/> owns its listener subscription, so both are ours to close.
/// </summary>
public sealed class BridgeDiagnostics : IDisposable
{
    /// <summary>The meter name the composition root subscribes to. Nothing else publishes under it.</summary>
    public const string MeterName = "OpenFin.McpBridge";

    /// <summary>The activity source name the composition root subscribes to.</summary>
    public const string ActivitySourceName = "OpenFin.McpBridge";

    /// <summary>The span a call's time in the container occupies (see <c>IInvocationDispatcher</c>).</summary>
    public const string DispatchActivityName = "mcpbridge.dispatch";

    /// <summary>
    /// The one stream on this type whose tag set carries a caller-supplied value: the capability
    /// name is recorded verbatim, INCLUDING one that matched nothing (see
    /// <see cref="RecordResolution"/> for why that is deliberate). Named as a constant so the
    /// deployment layer can put an explicit cardinality budget on it without this assembly
    /// learning what a view is.
    /// </summary>
    public const string ResolutionCountMetricName = "mcpbridge.resolution.count";

    public BridgeDiagnostics()
    {
        Meter = new Meter(MeterName);
        ActivitySource = new ActivitySource(ActivitySourceName);

        ResolutionCount = Meter.CreateCounter<long>(
            ResolutionCountMetricName,
            unit: "{resolution}",
            description: "Provider-resolution verdicts, tagged by capability and outcome.");

        DispatchDuration = Meter.CreateHistogram<double>(
            "mcpbridge.dispatch.duration",
            unit: "ms",
            description: "Time from handing an invocation to the dispatcher until the container answered.");

        DispatchActive = Meter.CreateUpDownCounter<long>(
            "mcpbridge.dispatch.active",
            unit: "{dispatch}",
            description: "Invocations currently in flight in the container.");
    }

    public Meter Meter { get; }
    public ActivitySource ActivitySource { get; }

    /// <summary>
    /// One per <c>IProviderResolver.Resolve</c>. Outcome is the resolver's verdict —
    /// "resolved", "ambiguous", "not_found", "target_not_found", "validation_failed" — which is
    /// the difference between "nobody can do this" and "several can and nobody said which",
    /// and those want different operational reactions.
    /// </summary>
    public Counter<long> ResolutionCount { get; }

    /// <summary>
    /// The headline latency: how long the container took to answer, by topology, binding and
    /// target app. Outcome distinguishes "ok" from "error" and "timeout" so a p99 is not
    /// silently flattered by fast failures.
    /// </summary>
    public Histogram<double> DispatchDuration { get; }

    /// <summary>Concurrency, not throughput: how many calls the container is holding right now.</summary>
    public UpDownCounter<long> DispatchActive { get; }

    /// <summary>
    /// Record a resolution verdict. Taking the verdict as a string (rather than switching on
    /// the resolution type here) keeps this type free of the routing vocabulary; the resolver
    /// owns the mapping, and <see cref="ResolutionOutcomes"/> holds the vocabulary.
    ///
    /// <para>SHORTCUT, tracked in docs/PRODUCTION-READINESS.md: <paramref name="capability"/> is
    /// the name the CALLER asked for, recorded verbatim even when it matched nothing — which is
    /// what makes "clients keep asking for a tool that does not exist" visible, and also makes
    /// this tag unbounded-cardinality from an untrusted source. The composition root now states a
    /// budget for this stream (<c>Telemetry:MetricCardinalityLimit</c>), which bounds the damage
    /// but does not stop the series being minted — the remaining half is to fold a name that
    /// resolved to nothing into a single bucket here, keeping the verbatim name on the span and
    /// in the log. That half is still open, and it is a change to what the bridge RECORDS rather
    /// than to how a deployment collects it, which is why it belongs in this assembly.</para>
    /// </summary>
    public void RecordResolution(string capability, string outcome) =>
        ResolutionCount.Add(1,
            new KeyValuePair<string, object?>(DiagnosticTags.Capability, capability),
            new KeyValuePair<string, object?>(DiagnosticTags.Outcome, outcome));

    /// <summary>
    /// Start the dispatch span. Null when nobody is listening — which is the normal state, and
    /// why every call site is written as <c>using var _ = diagnostics?.StartDispatch(...)</c>.
    ///
    /// <see cref="ActivityKind.Client"/> because from the bridge's point of view the container
    /// IS a remote service: we send a request out and wait — and, as with any client span, its
    /// context leaves with the request: the bus connection stamps it as the envelope's
    /// <c>traceparent</c> (<see cref="TraceContext.Current"/>), so the container's own spans
    /// can sit beneath this one. The FDC3 socket is where propagation stops — see
    /// ARCHITECTURE.md "Why the trace stops at the FDC3 boundary".
    /// </summary>
    public Activity? StartDispatch(string topology, string binding, string targetAppId)
    {
        var activity = ActivitySource.StartActivity(DispatchActivityName, ActivityKind.Client);
        if (activity is null) return null;
        activity.SetTag(DiagnosticTags.Topology, topology);
        activity.SetTag(DiagnosticTags.Binding, binding);
        activity.SetTag(DiagnosticTags.TargetAppId, targetAppId);
        return activity;
    }

    /// <summary>
    /// Close out one dispatch: stamp the span's status and record the duration. Called from a
    /// <c>finally</c>, so it must never throw and must tolerate a null activity.
    /// </summary>
    public void RecordDispatch(Activity? activity, string topology, string binding, string targetAppId, string outcome, double elapsedMs)
    {
        activity?.SetTag(DiagnosticTags.Outcome, outcome);
        // A cancelled span is left Unset rather than Error: the work did not fail, it was
        // withdrawn, and a trace backend's error highlighting should not light up for it.
        activity?.SetStatus(outcome switch
        {
            DiagnosticOutcomes.Ok => ActivityStatusCode.Ok,
            DiagnosticOutcomes.Cancelled => ActivityStatusCode.Unset,
            _ => ActivityStatusCode.Error,
        });
        DispatchDuration.Record(elapsedMs,
            new KeyValuePair<string, object?>(DiagnosticTags.Topology, topology),
            new KeyValuePair<string, object?>(DiagnosticTags.Binding, binding),
            new KeyValuePair<string, object?>(DiagnosticTags.TargetAppId, targetAppId),
            new KeyValuePair<string, object?>(DiagnosticTags.Outcome, outcome));
    }

    public void Dispose()
    {
        Meter.Dispose();
        ActivitySource.Dispose();
    }
}

/// <summary>The <see cref="DiagnosticTags.Outcome"/> vocabulary for <c>mcpbridge.resolution.count</c>.</summary>
public static class ResolutionOutcomes
{
    public const string Resolved = "resolved";
    public const string Ambiguous = "ambiguous";
    public const string NotFound = "not_found";
    public const string TargetNotFound = "target_not_found";
    public const string ValidationFailed = "validation_failed";
}
