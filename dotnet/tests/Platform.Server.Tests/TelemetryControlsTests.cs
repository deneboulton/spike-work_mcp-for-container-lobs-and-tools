using System.Diagnostics;
using Mcp.Core.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Platform.Core.Protocol;

namespace Platform.Server.Tests;

// ============================================================================
// The two telemetry controls a DEPLOYMENT owns, proven to be connected.
//
// WHY THIS SUITE IS SEPARATE FROM TelemetryTests. That suite asks what the bridge
// measures and whether an exporter receives it — facts about the bridge's behaviour.
// These two are facts about a deployment's collector, which is the line TelemetryOptions
// is drawn on: a cardinality budget and whether the HTTP layer is traced are choices an
// operator makes, and neither changes what the bridge does.
//
// Both are switches whose failure mode is silence. A cardinality limit that is
// configured but never reaches the stream it names looks exactly like a limit that was
// never needed, right up to the day a stream folds into `otel.metric.overflow` and the
// instrument stops answering its question. So each test drives the switch to a value
// whose effect is VISIBLE and asserts the effect, rather than asserting that the option
// bound — which would only prove the options binder works.
// ============================================================================

/// <summary>
/// The deployment-owned telemetry controls: the per-stream cardinality budget, and
/// ASP.NET request tracing.
/// </summary>
public sealed class TelemetryControlsTests
{
    /// <summary>
    /// The tag the OTel SDK stamps on the single data point every attribute set beyond the
    /// cardinality limit is folded into. Its presence IS the overflow — spec-defined, so
    /// asserting on the literal is asserting on the contract rather than on an implementation.
    /// </summary>
    private const string OverflowTag = "otel.metric.overflow";

    private static Dictionary<string, string?> Settings() => new(StringComparer.Ordinal)
    {
        ["Bridge:AppTtlMs"] = "300000",
        ["Bridge:DefaultToolTimeoutMs"] = "5000",
        ["Telemetry:Enabled"] = "true",
    };

    /// <summary>
    /// Did <paramref name="stream"/> fold anything into the overflow bucket? MetricPoint is a
    /// ref struct, so this walks the accessor by hand rather than composing LINQ over it.
    ///
    /// <para>Safe to read after the flush because there is exactly ONE flush per host here: the
    /// in-memory metric exporter reuses its <see cref="Metric"/> and point objects across
    /// collection cycles, so a second flush would leave this list holding duplicate references to
    /// mutated objects. Anything added to this suite that flushes twice must snapshot the values
    /// it cares about between flushes.</para>
    /// </summary>
    private static (bool Overflowed, int Points) Inspect(List<Metric> exported, string stream)
    {
        var overflowed = false;
        var points = 0;
        foreach (var metric in exported)
        {
            if (!string.Equals(metric.Name, stream, StringComparison.Ordinal)) continue;
            foreach (ref readonly var point in metric.GetMetricPoints())
            {
                points++;
                foreach (var tag in point.Tags)
                {
                    if (string.Equals(tag.Key, OverflowTag, StringComparison.Ordinal)) overflowed = true;
                }
            }
        }
        return (overflowed, points);
    }

    /// <summary>
    /// Drive six DISTINCT tool names through the bridge under the given limit and report whether
    /// the tool-call stream overflowed.
    ///
    /// <para>Six REGISTERED tools, and that is the point rather than a convenience. A name that
    /// resolves to nothing is recorded as one bucket however many there are, so unknown names
    /// mint a single series between them — the bound on `mcpbridge.mcp.tool` is what apps
    /// registered, plus that one bucket. The budget is still the backstop for that: a deployment with more desks and
    /// tools than its collector can afford is a real shape, and it is the only one left that
    /// can reach the limit.</para>
    /// </summary>
    private static async Task<(bool Overflowed, int Points)> ToolStreamAsync(string? cardinalityLimit)
    {
        var exported = new List<Metric>();
        var settings = Settings();
        if (cardinalityLimit is not null) settings["Telemetry:MetricCardinalityLimit"] = cardinalityLimit;

        using var host = BridgeHost.Create(
            settings,
            overrides: services => services.ConfigureOpenTelemetryMeterProvider(
                builder => builder.AddInMemoryExporter(exported)));

        await using var app = await FakeApp.ConnectAsync(host, "fx-probe");
        var tools = Enumerable.Range(0, 6).Select(i => ProbeTool(app, i)).ToList();
        foreach (var tool in tools)
        {
            app.ServeRequest(tool.Binding.Topic!, _ => new { ok = true });
        }
        await app.RegisterAsync(Registrations.For(app, tools: tools));

        await using var client = await McpHarness.ConnectClientAsync(host);
        foreach (var tool in tools)
        {
            await client.CallToolAsync(tool.Name, new Dictionary<string, object?>());
        }

        host.Services.GetRequiredService<MeterProvider>().ForceFlush();
        return Inspect(exported, McpDiagnostics.ToolCallsMetricName);
    }

    /// <summary>A request-bound tool with its own name and topic: the cheapest distinct series.</summary>
    private static ToolDefinition ProbeTool(FakeApp app, int i) => new()
    {
        Name = $"probe-{i}",
        Description = $"Probe tool {i}",
        InputSchema = McpHarness.Json("""{ "type": "object" }"""),
        Binding = new ToolBinding { Type = "request", Topic = $"platform/tools/{app.AppId}/probe-{i}" },
    };

    [Fact]
    public async Task A_stated_cardinality_limit_reaches_the_stream_it_names()
    {
        // The knob, turned to a value whose effect cannot be mistaken for the SDK's own default.
        var limited = await ToolStreamAsync("2");
        Assert.True(
            limited.Overflowed,
            "six distinct tool names under a limit of 2 should have folded into the overflow bucket — the configured limit never reached the stream");

        // The control arm, and the reason the first assertion means something: at the shipped
        // default the same six names are six ordinary series. Without it, a bug that clamped every
        // stream to nothing would pass the assertion above.
        //
        // The POINT COUNT is asserted, not just the absence of the fold, and that is deliberate:
        // adding a view REPLACES the instrument's default stream, so a view that suppressed the
        // stream outright would leave nothing to overflow and would satisfy a bare `Assert.False`
        // vacuously. Six ordinary series is the only reading that says the stream survived the
        // view intact.
        var unlimited = await ToolStreamAsync(cardinalityLimit: null);
        Assert.False(unlimited.Overflowed, "the default budget should comfortably hold six series");
        Assert.Equal(6, unlimited.Points);
    }

    /// <summary>
    /// The exporter's sink, with the writer and the reader sharing ONE lock.
    ///
    /// <para>This exists because the obvious version is subtly wrong. The in-memory exporter's
    /// <c>SimpleActivityExportProcessor</c> calls <c>Add</c> on the request thread and serialises
    /// on its own sync object, so a test that locks a bare <see cref="List{T}"/> in the reader
    /// excludes no writer at all — it only excludes other readers, of which there are none. Worse,
    /// the failure it would be guarding against is not the "collection was modified" exception a
    /// reader expects: a spread into an array is a pre-sized bulk copy rather than an enumeration,
    /// so a concurrent <c>Add</c> yields either an <see cref="ArgumentException"/> from a
    /// non-atomic read of the list's count, or a silently torn snapshot and no exception. The
    /// second is the one that would hurt — a missing span reads as a timeout, on the two-core CI
    /// runner rather than here.</para>
    ///
    /// <para>Taking the lock on BOTH sides removes the question. <c>AddInMemoryExporter</c> accepts
    /// any <see cref="ICollection{T}"/>, so this drops straight in; the members the exporter never
    /// calls throw rather than pretending to work.</para>
    /// </summary>
    private sealed class SpanSink : ICollection<Activity>
    {
        private readonly List<Activity> _items = [];

        public void Add(Activity item) { lock (_items) _items.Add(item); }

        public Activity[] Snapshot() { lock (_items) return [.. _items]; }

        public int Count { get { lock (_items) return _items.Count; } }

        public bool IsReadOnly => false;

        public void Clear() => throw new NotSupportedException();
        public bool Contains(Activity item) => throw new NotSupportedException();
        public void CopyTo(Activity[] array, int arrayIndex) => throw new NotSupportedException();
        public bool Remove(Activity item) => throw new NotSupportedException();
        public IEnumerator<Activity> GetEnumerator() => ((IEnumerable<Activity>)Snapshot()).GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => Snapshot().GetEnumerator();
    }

    /// <summary>
    /// Wait for a span to reach the exporter, flushing on each look.
    ///
    /// <para>A span is exported when it STOPS, and a request span stops in ASP.NET's context
    /// disposal — after the response the client has already read — so asserting straight after a
    /// call returns is a race, and one that passes alone and fails in a full run. This is the
    /// suite's standing rule (see <see cref="BridgeHost.WaitUntilAsync"/>): never a sleep sized to
    /// "long enough", always a bounded condition, so a pass means the span arrived and a failure
    /// names what did not.</para>
    /// </summary>
    private static async Task<Activity[]> AwaitSpanAsync(BridgeHost host, SpanSink exported, string operationName)
    {
        Activity[] snapshot = [];
        await BridgeHost.WaitUntilAsync(
            () =>
            {
                host.Services.GetRequiredService<TracerProvider>().ForceFlush();
                snapshot = exported.Snapshot();
                return Array.Exists(snapshot, a => a.OperationName == operationName);
            },
            $"a {operationName} span to reach the exporter");
        return snapshot;
    }

    [Fact]
    public async Task Asp_net_request_spans_are_off_until_a_deployment_asks_for_them()
    {
        var exported = new SpanSink();
        var host = BridgeHost.Create(
            Settings(),
            overrides: services => services.ConfigureOpenTelemetryTracerProvider(
                builder => builder.AddInMemoryExporter(exported)));
        try
        {
            await using var client = await McpHarness.ConnectClientAsync(host);
            await client.CallToolAsync("no-such-tool", new Dictionary<string, object?>());
        }
        finally
        {
            // Torn down BEFORE the assertion rather than after it, which is the whole trick of this
            // test. A negative asserted while requests may still be in flight is not evidence — it
            // would pass just as happily with the default flipped. Disposing the host ends every
            // request and disposes the TracerProvider, which flushes: whatever is in the sink now
            // is everything this configuration was ever going to export.
            host.Dispose();
        }

        var spans = exported.Snapshot();
        // The bridge's own span IS there, so an absent HTTP span is a decision rather than a dead
        // pipeline — the pair is what makes the negative mean something.
        Assert.Contains(spans, a => a.OperationName == McpDiagnostics.ToolCallActivityName);
        Assert.DoesNotContain(spans, a => a.OperationName == AspNetCoreRequestActivityName);
    }

    [Fact]
    public async Task Turning_asp_net_tracing_on_makes_the_request_span_the_recorded_parent_of_ours()
    {
        var exported = new SpanSink();
        var settings = Settings();
        settings["Telemetry:AspNetCoreInstrumentation"] = "true";

        using var host = BridgeHost.Create(
            settings,
            overrides: services => services.ConfigureOpenTelemetryTracerProvider(
                builder => builder.AddInMemoryExporter(exported)));

        await using var client = await McpHarness.ConnectClientAsync(host);
        await client.CallToolAsync("no-such-tool", new Dictionary<string, object?>());

        var spans = await AwaitSpanAsync(host, exported, AspNetCoreRequestActivityName);
        var toolCall = Array.Find(spans, a => a.OperationName == McpDiagnostics.ToolCallActivityName);
        Assert.NotNull(toolCall);

        // The point of the switch, and the half of the sampler story this arm pins: with ASP.NET
        // instrumented, the request activity that TelemetryTests observes going UNRECORDED is now
        // sampled, and our span is its recorded child. The stated sampler in Program.cs still
        // matters — it is what keeps this working in the DEFAULT configuration, where nothing
        // samples that parent — so the two suites together show it correct in both worlds.
        Assert.True(toolCall.Parent?.Recorded);
        Assert.Equal(AspNetCoreRequestActivityName, toolCall.Parent!.OperationName);
    }

    [Fact]
    public async Task Health_probes_stay_out_of_the_traces_even_when_http_is_traced()
    {
        var exported = new SpanSink();
        var settings = Settings();
        settings["Telemetry:AspNetCoreInstrumentation"] = "true";

        using var host = BridgeHost.Create(
            settings,
            overrides: services => services.ConfigureOpenTelemetryTracerProvider(
                builder => builder.AddInMemoryExporter(exported)));

        using var probe = host.CreateClient();
        // Every spelling ASP.NET routing accepts for these endpoints, asserted to be served rather
        // than assumed: routing matches the mapped path case-insensitively and ignores a trailing
        // slash, so a probe configured as `/readyz/` or `/Readyz` reaches the same handler. A
        // filter written as string equality would miss those two and let the one thing this
        // excludes back into every trace — silently, which is the part that matters.
        foreach (var spelling in new[] { "/healthz", "/readyz/", "/Readyz" })
        {
            var response = await probe.GetAsync(spelling);
            Assert.True(response.IsSuccessStatusCode, $"{spelling} should reach the probe endpoint");
        }

        // ORDER MATTERS HERE, and it is the difference between evidence and luck. ASP.NET stops
        // its request activity in context disposal, which can run after the client's await has
        // already returned — so asserting the probes' absence straight after them would be
        // asserting against a pipeline that had not finished, and would pass just as happily with
        // the filter deleted. Instead: make a REAL call, wait for its request span to arrive, and
        // judge the probes against that same established snapshot. A pipeline demonstrably past
        // the probes and still not carrying them has filtered them.
        await using var client = await McpHarness.ConnectClientAsync(host);
        await client.CallToolAsync("no-such-tool", new Dictionary<string, object?>());
        var spans = await AwaitSpanAsync(host, exported, AspNetCoreRequestActivityName);

        // A real deployment polls these on a timer forever. Left in, they would be the large
        // majority of every trace bill and every console-traces dump, and none of them describes
        // anything the bridge did for a caller. Every request shares one OperationName, so the
        // probes are told apart by DisplayName, which the instrumentation sets to "GET /healthz".
        Assert.DoesNotContain(spans, a => a.DisplayName.Contains("healthz", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(spans, a => a.DisplayName.Contains("readyz", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// ASP.NET Core's own request activity. Named by the hosting layer, not by us — the same
    /// literal <see cref="TelemetryTests"/> asserts our span's parent is.
    /// </summary>
    private const string AspNetCoreRequestActivityName = "Microsoft.AspNetCore.Hosting.HttpRequestIn";
}
