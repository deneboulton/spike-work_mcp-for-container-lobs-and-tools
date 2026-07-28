using System.Diagnostics;
using System.Text.Json;
using Mcp.Core.Bridge;
using Mcp.Core.Diagnostics;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using Microsoft.Extensions.Logging.Abstractions;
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
