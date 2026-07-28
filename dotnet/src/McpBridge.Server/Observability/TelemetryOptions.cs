using System.ComponentModel.DataAnnotations;

namespace McpBridge.Server.Observability;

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
