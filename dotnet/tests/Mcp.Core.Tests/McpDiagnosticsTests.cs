using System.Diagnostics;
using System.Text.Json;
using Mcp.Core.Bridge;
using Mcp.Core.Diagnostics;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Testing;
using Platform.Core.Bridge;
using Platform.Core.Bus;
using Platform.Core.Diagnostics;
using Platform.Core.Protocol;
using Platform.Core.Registry;
using static Platform.Core.Tests.TestHelpers;

namespace Mcp.Core.Tests;

/// <summary>
/// The MCP surface's instruments. Deliberately a short suite: the MCP side terminates in this
/// process, so what has to be proved is that a call is counted, timed, and tagged with the
/// outcome an operator would slice by — and, crucially, that a call which fails BEFORE dispatch
/// is still counted, because those are the ones a dispatch-only metric would hide.
/// </summary>
public class McpDiagnosticsTests
{
    private static readonly BridgeOptions Options = new() { DefaultToolTimeoutMs = 500 };

    private static ToolCatalog CatalogFor(BusConnection bus, CapabilityRegistry registry, McpDiagnostics diagnostics) =>
        new(new ProviderResolver(registry, new LaunchDirectory(), Options),
            new DirectInvocationDispatcher(bus),
            Options,
            NullLogger<ToolCatalog>.Instance,
            deferrals: null,
            diagnostics);

    private static Dictionary<string, JsonElement> Args(string json) =>
        JsonDocument.Parse(json).RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());

    private static string? Tag<T>(CollectedMeasurement<T> m, string key) where T : struct => m.Tags[key] as string;

    [Fact]
    public async Task A_successful_tool_call_is_counted_and_timed_under_its_tool_name()
    {
        using var platform = new BridgeDiagnostics();
        var diagnostics = new McpDiagnostics(platform);
        using var calls = new MetricCollector<long>(diagnostics.ToolCalls);
        using var durations = new MetricCollector<double>(diagnostics.ToolCallDuration);

        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        await using var appBus = await ConnectAsync(hub, "fx-trader");
        appBus.HandleRequests(Topics.Intent("CreateFxOrder"), (_, _) => ValueTask.FromResult<object?>(new { orderId = "ORD-1" }));
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        registry.Register(FxTraderRegistration(), "s1");

        var outcome = await CatalogFor(bridgeBus, registry, diagnostics).CallAsync(
            "create-fx-order",
            Args("""{ "pair": "EURUSD", "side": "BUY", "notional": 1000000 }"""),
            progress: null, NullInteractionGate.Instance, CancellationToken.None);

        Assert.False(outcome.IsError);
        var call = Assert.Single(calls.GetMeasurementSnapshot());
        Assert.Equal("create-fx-order", Tag(call, DiagnosticTags.Tool));
        Assert.Equal(DiagnosticOutcomes.Ok, Tag(call, DiagnosticTags.Outcome));
        Assert.Single(durations.GetMeasurementSnapshot());
    }

    [Fact]
    public async Task A_call_that_never_reaches_a_provider_is_still_counted_as_an_error()
    {
        using var platform = new BridgeDiagnostics();
        var diagnostics = new McpDiagnostics(platform);
        using var calls = new MetricCollector<long>(diagnostics.ToolCalls);

        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);

        var outcome = await CatalogFor(bridgeBus, registry, diagnostics).CallAsync(
            "no-such-tool", Args("{}"), progress: null, NullInteractionGate.Instance, CancellationToken.None);

        Assert.True(outcome.IsError);
        // An unknown or ambiguous tool never dispatches, so mcpbridge.dispatch.duration says
        // nothing about it. If this counter did not fire, an agent hammering a tool that does not
        // exist would be invisible in every metric the bridge publishes.
        var call = Assert.Single(calls.GetMeasurementSnapshot());
        Assert.Equal(DiagnosticOutcomes.Error, Tag(call, DiagnosticTags.Outcome));
    }

    [Fact]
    public async Task An_unknown_tool_is_counted_under_one_bucket_while_its_span_and_its_log_keep_the_name()
    {
        using var platform = new BridgeDiagnostics();
        var diagnostics = new McpDiagnostics(platform);
        using var calls = new MetricCollector<long>(diagnostics.ToolCalls);
        using var durations = new MetricCollector<double>(diagnostics.ToolCallDuration);
        var finished = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => ReferenceEquals(source, platform.ActivitySource),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => { lock (finished) finished.Add(activity); },
        };
        ActivitySource.AddActivityListener(listener);
        var log = new FakeLogger<ToolCatalog>();

        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        var catalog = new ToolCatalog(
            new ProviderResolver(new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance), new LaunchDirectory(), Options),
            new DirectInvocationDispatcher(bridgeBus), Options, log, deferrals: null, diagnostics);

        await catalog.CallAsync("no-such-tool", Args("{}"), progress: null, NullInteractionGate.Instance, CancellationToken.None);

        // Both metric streams fold the name into the bucket: one series however many names a
        // caller invents, so a scanner cannot spend the budget the genuine tools need.
        Assert.Equal(DiagnosticBuckets.Unknown, Tag(Assert.Single(calls.GetMeasurementSnapshot()), DiagnosticTags.Tool));
        Assert.Equal(DiagnosticBuckets.Unknown, Tag(Assert.Single(durations.GetMeasurementSnapshot()), DiagnosticTags.Tool));

        // ...and the two places where an unbounded string costs nothing still carry it, which is
        // what keeps "which tool name do clients keep getting wrong?" answerable.
        var span = Assert.Single(finished, a => a.OperationName == McpDiagnostics.ToolCallActivityName);
        Assert.Equal("no-such-tool", span.GetTagItem(DiagnosticTags.Tool));
        var record = Assert.Single(log.Collector.GetSnapshot());
        Assert.Equal(LogLevel.Warning, record.Level);
        Assert.Contains(record.StructuredState!, kv => kv.Key == "Tool" && kv.Value == "no-such-tool");
    }

    [Fact]
    public async Task A_registered_tool_that_fails_before_dispatch_keeps_its_own_name_on_the_metric()
    {
        using var platform = new BridgeDiagnostics();
        var diagnostics = new McpDiagnostics(platform);
        using var calls = new MetricCollector<long>(diagnostics.ToolCalls);

        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        registry.Register(FxTraderRegistration(), "s1");

        // A schema rejection is an error outcome that never dispatches — the same shape, as far
        // as the error tag can tell, as an unknown tool. The name matched something registered,
        // so it is bounded by what apps registered and must not be bucketed: "which tool keeps
        // being called with bad arguments?" is a question this tag is meant to answer.
        var outcome = await CatalogFor(bridgeBus, registry, diagnostics).CallAsync(
            "create-fx-order", Args("""{ "side": "LONG" }"""), progress: null, NullInteractionGate.Instance, CancellationToken.None);

        Assert.True(outcome.IsError);
        var call = Assert.Single(calls.GetMeasurementSnapshot());
        Assert.Equal("create-fx-order", Tag(call, DiagnosticTags.Tool));
        Assert.Equal(DiagnosticOutcomes.Error, Tag(call, DiagnosticTags.Outcome));
    }

    [Fact]
    public async Task A_tool_call_opens_a_server_span_naming_the_tool_and_the_app_that_answered()
    {
        using var platform = new BridgeDiagnostics();
        var diagnostics = new McpDiagnostics(platform);
        var finished = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == BridgeDiagnostics.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => { lock (finished) finished.Add(activity); },
        };
        ActivitySource.AddActivityListener(listener);

        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        await using var appBus = await ConnectAsync(hub, "fx-trader");
        appBus.HandleRequests(Topics.Intent("CreateFxOrder"), (_, _) => ValueTask.FromResult<object?>(new { orderId = "ORD-1" }));
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        registry.Register(FxTraderRegistration(), "s1");

        await CatalogFor(bridgeBus, registry, diagnostics).CallAsync(
            "create-fx-order",
            Args("""{ "pair": "EURUSD", "side": "BUY", "notional": 1000000 }"""),
            progress: null, NullInteractionGate.Instance, CancellationToken.None);

        var span = Assert.Single(finished, a => a.OperationName == McpDiagnostics.ToolCallActivityName);
        Assert.Equal(ActivityKind.Server, span.Kind);
        Assert.Equal("create-fx-order", span.GetTagItem(DiagnosticTags.Tool));
        Assert.Equal("fx-trader", span.GetTagItem(DiagnosticTags.TargetAppId));
    }
}
