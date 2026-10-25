using System.ComponentModel.DataAnnotations;

namespace Platform.Server.Observability;

/// <summary>
/// How the bridge EXPORTS what it measures, bound from the "Telemetry" configuration section
/// and validated with <c>ValidateDataAnnotations().ValidateOnStart()</c> — the same posture as
/// <c>BridgeOptions</c> and <c>Fdc3BridgeOptions</c>.
///
/// <para>This record lives in the host, not in <c>Platform.Core</c>, and the split is the point:
/// the core owns the <c>Meter</c>, the <c>ActivitySource</c> and the instrument names and takes
/// no OpenTelemetry dependency at all; the host owns who subscribes to them and where the
/// numbers go. Nothing below is a fact about the bridge's behaviour — it is entirely a fact
/// about this deployment's collector.</para>
///
/// <para><b>Defaults assume a dev machine with nothing listening.</b> Metrics and traces are
/// collected in-process by default and exported nowhere, because the common case is a developer
/// running <c>npm run demo</c> who has no OTLP collector and should not pay for one — neither in
/// startup time, nor in a console full of failed-export noise. Turn on
/// <see cref="ConsoleMetrics"/> to read the numbers with no infrastructure at all, or
/// <see cref="Otlp"/> once a collector exists.</para>
/// </summary>
public sealed record TelemetryOptions
{
    public const string SectionName = "Telemetry";

    /// <summary>
    /// Whether the OpenTelemetry SDK is wired at all. Off means the instruments still exist and
    /// still cost nothing — a <c>Meter</c> with no listener does no work — so this switch removes
    /// the collection pipeline, not the instrumentation.
    /// </summary>
    public bool Enabled { get; init; } = true;

    /// <summary>
    /// <c>service.name</c> on every exported metric and span. What distinguishes this process
    /// from the apps and the kernel in a backend that sees more than one of them.
    /// </summary>
    [Required]
    public string ServiceName { get; init; } = "mcp-bridge";

    /// <summary>
    /// Periodically print the metric snapshot to the console. The zero-infrastructure way to see
    /// the numbers: no collector, no backend, no ports. Off by default because the dump is a
    /// screenful and this process's console is also the demo's narration.
    /// </summary>
    public bool ConsoleMetrics { get; init; }

    /// <summary>How often <see cref="ConsoleMetrics"/> prints. Only meaningful when it is on.</summary>
    [Range(1_000, 600_000)]
    public int ConsoleMetricIntervalMs { get; init; } = 15_000;

    /// <summary>
    /// Print every span to the console as it ends. Off by default and deliberately a SEPARATE
    /// switch from <see cref="ConsoleMetrics"/>: a span per tool call and per fanned-out
    /// discovery would drown the log the bridge's own narration lives in, so this is a
    /// deliberate act, not a side effect of wanting metrics.
    /// </summary>
    public bool ConsoleTraces { get; init; }

    /// <summary>
    /// The maximum number of distinct tag combinations the SDK will keep for each stream tagged
    /// by a name — the tool name, the capability name, the agent name. Beyond it, every further
    /// combination folds into one point tagged <c>otel.metric.overflow</c>.
    ///
    /// <para><b>Why this is stated rather than left to the SDK.</b> The default applies to every
    /// stream equally and silently, so the first sign of trouble is an instrument that has
    /// stopped answering its question: once enough series have been minted, GENUINE ones fold
    /// into the overflow bucket too, and a p99 that has quietly become a p99 of whatever fitted
    /// looks exactly like a healthy p99. Naming the budget makes it a number an operator chose
    /// and can raise, and makes the fold a thing they can see coming.</para>
    ///
    /// <para>The default is the SDK's own, so this option changes nothing until someone sets it —
    /// deliberately: the shipped behaviour should not move because a knob appeared. What the
    /// knob buys is that the budget is now per-stream and adjustable for the streams that need
    /// it, without touching the bounded ones. Which streams are affected, and why each carries
    /// an unbounded tag, is documented at each name constant in the core.</para>
    ///
    /// <para>Note what this is NOT: the thing that bounds the values. The core does that for the
    /// tool and capability names — a name that resolved to nothing is recorded as
    /// <c>(unknown)</c>, so a typo loop or a scanner mints one series, not one per attempt — and
    /// that is a change to what the bridge records rather than to how this deployment collects
    /// it. What is left for this budget is what no bucket can touch: more registrations than the
    /// collector affords, and the agent name, whose value set nothing bounds. See
    /// docs/PRODUCTION-READINESS.md.</para>
    /// </summary>
    [Range(1, 1_000_000)]
    public int MetricCardinalityLimit { get; init; } = 2000;

    /// <summary>
    /// Trace incoming HTTP requests with the OpenTelemetry ASP.NET Core instrumentation, so a
    /// tool call's span sits inside the request span that carried it, with route, status and
    /// method on the trace.
    ///
    /// <para><b>Off by default, and the reason is this bridge's shape rather than taste.</b> Two
    /// of its endpoints are long-lived by design: an MCP session's stream and the modern era's
    /// <c>subscriptions/listen</c> stream stay open for as long as the client is attached, so a
    /// request span over one of them stays open — and unexported — for hours, and reads in a
    /// backend as a stall rather than as a subscription. A deployment that wants HTTP-level
    /// traces should turn this on knowingly, with that in mind.</para>
    ///
    /// <para>The health endpoints (<c>/healthz</c>, <c>/readyz</c>) are filtered out when it is
    /// on: a deployment polls those forever, none of it describes anything the bridge did for a
    /// caller, and left in they would be the bulk of every trace bill.</para>
    ///
    /// <para>Turning this on does NOT make the stated sampler in Program.cs redundant. It changes
    /// the ASP.NET request activity from unsampled to sampled, which is one of the two worlds
    /// that sampler has to be right in; the other is this option's default.</para>
    /// </summary>
    public bool AspNetCoreInstrumentation { get; init; }

    /// <summary>
    /// Export metrics and traces over OTLP. Off by default because there is no collector on a
    /// developer's machine and an exporter aimed at a closed port spends every export interval
    /// failing — quietly, but for nothing.
    /// </summary>
    public bool Otlp { get; init; }

    /// <summary>
    /// The collector endpoint. Null (the default) means "use the exporter's own default", which
    /// is also what honours the standard <c>OTEL_EXPORTER_OTLP_*</c> environment variables — so a
    /// machine that already has a collector configured needs no entry here at all.
    ///
    /// <para>Annotated so a malformed endpoint is a legible ValidateOnStart failure at boot rather
    /// than a <c>UriFormatException</c> thrown from inside an exporter callback, which is the
    /// house rule for every other option here: a bad config section kills the process at startup,
    /// it does not surface later as a mysterious runtime fault.</para>
    /// </summary>
    [Url]
    public string? OtlpEndpoint { get; init; }
}
