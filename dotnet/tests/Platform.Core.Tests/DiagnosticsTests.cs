using System.Diagnostics;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Platform.Core.Bridge;
using Platform.Core.Diagnostics;
using Platform.Core.Protocol;
using Platform.Core.Registry;
using static Platform.Core.Tests.TestHelpers;

namespace Platform.Core.Tests;

/// <summary>
/// Instrumentation is behaviour, so it is asserted rather than assumed — on the real code paths,
/// through the real instruments, with a listener rather than a mock. A test double for a
/// <c>Meter</c> would prove only that we call our own abstraction.
///
/// Each test builds its OWN <see cref="BridgeDiagnostics"/>, which is the practical dividend of
/// having made it an injected object rather than a static: a <see cref="MetricCollector{T}"/>
/// bound to this instance sees nothing from any other test, so the suite stays parallel-safe.
/// </summary>
public class DiagnosticsTests
{
    private static ResolvedInvocation Intent(string appId = "fx-sales") => new()
    {
        Binding = new ToolBinding { Type = "intent", Intent = "CreateFxOrder", ContextType = "demo.fx.order" },
        Arguments = JsonOf("""{ "pair": "EURUSD" }"""),
        TargetAppId = appId,
        TargetInstanceId = "sales-1",
        Timeout = TimeSpan.FromMilliseconds(500),
    };

    private static string? Tag(CollectedMeasurement<double> m, string key) => m.Tags[key] as string;

    private static string? Tag(CollectedMeasurement<long> m, string key) => m.Tags[key] as string;

    [Fact]
    public async Task A_successful_dispatch_records_its_duration_with_topology_binding_and_outcome()
    {
        using var diagnostics = new BridgeDiagnostics();
        using var durations = new MetricCollector<double>(diagnostics.DispatchDuration);
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        await using var appBus = await ConnectAsync(hub, "fx-sales");
        appBus.HandleRequests(Topics.Intent("CreateFxOrder"), (_, _) => ValueTask.FromResult<object?>(new { status = "QUOTED" }));

        var dispatcher = new DirectInvocationDispatcher(bridgeBus, diagnostics);
        await dispatcher.DispatchAsync(Intent(), progress: null, CancellationToken.None);

        var measurement = Assert.Single(durations.GetMeasurementSnapshot());
        Assert.True(measurement.Value >= 0);
        Assert.Equal("app-direct", Tag(measurement, DiagnosticTags.Topology));
        Assert.Equal("intent", Tag(measurement, DiagnosticTags.Binding));
        Assert.Equal("fx-sales", Tag(measurement, DiagnosticTags.TargetAppId));
        Assert.Equal(DiagnosticOutcomes.Ok, Tag(measurement, DiagnosticTags.Outcome));
    }

    [Fact]
    public async Task The_kernel_dispatcher_reports_under_its_own_topology_tag()
    {
        using var diagnostics = new BridgeDiagnostics();
        using var durations = new MetricCollector<double>(diagnostics.DispatchDuration);
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        await using var kernelBus = await ConnectAsync(hub, "platform-kernel");
        kernelBus.HandleRequests(Topics.KernelIngress, (_, _) => ValueTask.FromResult<object?>(new { status = "QUOTED" }));

        var dispatcher = new KernelIngressDispatcher(bridgeBus, diagnostics);
        await dispatcher.DispatchAsync(Intent(), progress: null, CancellationToken.None);

        // The whole point of tagging the topology: the same instrument answers "did the extra
        // kernel hop cost us anything?" without a second metric to correlate against.
        var measurement = Assert.Single(durations.GetMeasurementSnapshot());
        Assert.Equal("kernel", Tag(measurement, DiagnosticTags.Topology));
    }

    [Fact]
    public async Task A_dispatch_that_times_out_is_tagged_timeout_not_error()
    {
        using var diagnostics = new BridgeDiagnostics();
        using var durations = new MetricCollector<double>(diagnostics.DispatchDuration);
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        // No handler is registered for the intent topic, so the request runs out its deadline.
        var dispatcher = new DirectInvocationDispatcher(bridgeBus, diagnostics);
        var invocation = Intent() with { Timeout = TimeSpan.FromMilliseconds(50) };

        await Assert.ThrowsAsync<PlatformBusException>(() =>
            dispatcher.DispatchAsync(invocation, progress: null, CancellationToken.None));

        var measurement = Assert.Single(durations.GetMeasurementSnapshot());
        Assert.Equal(DiagnosticOutcomes.Timeout, Tag(measurement, DiagnosticTags.Outcome));
    }

    [Fact]
    public async Task A_cancelled_dispatch_is_tagged_cancelled_not_error()
    {
        using var diagnostics = new BridgeDiagnostics();
        using var durations = new MetricCollector<double>(diagnostics.DispatchDuration);
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        // No handler, so the call is still outstanding when the caller withdraws it.
        var dispatcher = new DirectInvocationDispatcher(bridgeBus, diagnostics);
        using var cts = new CancellationTokenSource();

        var call = dispatcher.DispatchAsync(Intent(), progress: null, cts.Token);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call);

        // The distinction an error-rate alert lives or dies on: an MCP tasks/cancel, a client
        // that hung up, and host shutdown all land here, and none of them means anything broke.
        var measurement = Assert.Single(durations.GetMeasurementSnapshot());
        Assert.Equal(DiagnosticOutcomes.Cancelled, Tag(measurement, DiagnosticTags.Outcome));
    }

    [Fact]
    public async Task The_in_flight_counter_returns_to_zero_after_a_failed_dispatch()
    {
        using var diagnostics = new BridgeDiagnostics();
        using var active = new MetricCollector<long>(diagnostics.DispatchActive);
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        var dispatcher = new DirectInvocationDispatcher(bridgeBus, diagnostics);

        await Assert.ThrowsAsync<PlatformBusException>(() =>
            dispatcher.DispatchAsync(Intent() with { Timeout = TimeSpan.FromMilliseconds(50) }, progress: null, CancellationToken.None));

        // A gauge that only counts up is worse than no gauge: it reports a permanently busy
        // bridge after the first failure.
        Assert.Equal(0, active.GetMeasurementSnapshot().Sum(m => m.Value));
    }

    [Fact]
    public async Task A_dispatch_opens_a_span_that_carries_the_target_and_the_outcome()
    {
        using var diagnostics = new BridgeDiagnostics();
        var finished = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => ReferenceEquals(source, diagnostics.ActivitySource),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => { lock (finished) finished.Add(activity); },
        };
        ActivitySource.AddActivityListener(listener);

        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        await using var appBus = await ConnectAsync(hub, "fx-sales");
        appBus.HandleRequests(Topics.Intent("CreateFxOrder"), (_, _) => ValueTask.FromResult<object?>(new { status = "QUOTED" }));

        await new DirectInvocationDispatcher(bridgeBus, diagnostics)
            .DispatchAsync(Intent(), progress: null, CancellationToken.None);

        var span = Assert.Single(finished, a => a.OperationName == BridgeDiagnostics.DispatchActivityName);
        Assert.Equal(ActivityKind.Client, span.Kind);
        Assert.Equal("fx-sales", span.GetTagItem(DiagnosticTags.TargetAppId));
        Assert.Equal(DiagnosticOutcomes.Ok, span.GetTagItem(DiagnosticTags.Outcome));
        Assert.Equal(ActivityStatusCode.Ok, span.Status);
    }

    /// <summary>
    /// The container leg joins the tree at the dispatch span: the envelope that leaves the bridge
    /// names that span as its parent, so whatever the kernel, router or app record under it
    /// slots in below <c>mcpbridge.dispatch</c> rather than starting a trace of its own. Both
    /// dispatchers, because both hand their envelope to the same connection and the assertion
    /// is that neither topology loses the context on the way to the bus.
    /// </summary>
    [Theory]
    [InlineData("app-direct")]
    [InlineData("kernel")]
    public async Task The_envelope_that_leaves_the_bridge_is_parented_to_the_dispatch_span(string topology)
    {
        using var diagnostics = new BridgeDiagnostics();
        var finished = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => ReferenceEquals(source, diagnostics.ActivitySource),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => { lock (finished) finished.Add(activity); },
        };
        ActivitySource.AddActivityListener(listener);

        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        await using var farSide = await ConnectAsync(hub, topology == "kernel" ? "platform-kernel" : "fx-sales");
        Envelope? received = null;
        farSide.HandleRequests(topology == "kernel" ? Topics.KernelIngress : Topics.Intent("CreateFxOrder"), (env, _) =>
        {
            received = env;
            return ValueTask.FromResult<object?>(new { status = "QUOTED" });
        });
        IInvocationDispatcher dispatcher = topology == "kernel"
            ? new KernelIngressDispatcher(bridgeBus, diagnostics)
            : new DirectInvocationDispatcher(bridgeBus, diagnostics);

        await dispatcher.DispatchAsync(Intent(), progress: null, CancellationToken.None);

        var span = Assert.Single(finished, a => a.OperationName == BridgeDiagnostics.DispatchActivityName);
        Assert.NotNull(received);
        var carried = TraceContext.Of(received);
        Assert.Equal(span.TraceId, carried.TraceId);
        Assert.Equal(span.SpanId, carried.SpanId);
    }

    [Fact]
    public void Every_resolution_verdict_is_counted_under_its_own_outcome()
    {
        using var diagnostics = new BridgeDiagnostics();
        using var verdicts = new MetricCollector<long>(diagnostics.ResolutionCount);
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        registry.Register(FxTraderRegistration("inst-t", "fx-trader"), "s1");
        registry.Register(FxTraderRegistration("inst-s", "fx-sales"), "s1");
        var resolver = new ProviderResolver(registry, new LaunchDirectory(), new BridgeOptions(), diagnostics);
        JsonObject Order() => new() { ["pair"] = "EURUSD", ["side"] = "BUY", ["notional"] = 1_000_000 };

        resolver.Resolve("create-fx-order", Order(), targetAppId: "fx-sales");
        resolver.Resolve("create-fx-order", Order(), targetAppId: null);
        resolver.Resolve("create-fx-order", Order(), targetAppId: "nobody");
        resolver.Resolve("create-fx-order", new JsonObject { ["side"] = "LONG" }, targetAppId: "fx-sales");
        resolver.Resolve("no_such_tool", Order(), targetAppId: null);

        var byOutcome = verdicts.GetMeasurementSnapshot()
            .GroupBy(m => Tag(m, DiagnosticTags.Outcome))
            .ToDictionary(g => g.Key!, g => g.Sum(m => m.Value));
        Assert.Equal(1, byOutcome[ResolutionOutcomes.Resolved]);
        Assert.Equal(1, byOutcome[ResolutionOutcomes.Ambiguous]);
        Assert.Equal(1, byOutcome[ResolutionOutcomes.TargetNotFound]);
        Assert.Equal(1, byOutcome[ResolutionOutcomes.ValidationFailed]);
        Assert.Equal(1, byOutcome[ResolutionOutcomes.NotFound]);
        // Every verdict that MATCHED a registered name keeps that name: ambiguous, target-not-found
        // and validation-failed are bounded by what apps registered, and "which tool is
        // ambiguous?" is exactly the question the tag exists to answer.
        Assert.All(
            verdicts.GetMeasurementSnapshot().Where(m => Tag(m, DiagnosticTags.Outcome) != ResolutionOutcomes.NotFound),
            m => Assert.Equal("create-fx-order", Tag(m, DiagnosticTags.Capability)));
    }

    [Fact]
    public void A_name_that_resolved_to_nothing_is_counted_under_one_bucket_rather_than_as_itself()
    {
        using var diagnostics = new BridgeDiagnostics();
        using var verdicts = new MetricCollector<long>(diagnostics.ResolutionCount);
        var resolver = new ProviderResolver(
            new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance), new LaunchDirectory(), new BridgeOptions(), diagnostics);

        // Three distinct names a typo loop or a scanner might send. Recorded verbatim, each
        // would mint its own series and spend the stream's cardinality budget on the caller's
        // inventiveness — and past the budget, the genuine series fold into overflow with them.
        foreach (var name in new[] { "no_such_tool", "creat-fx-order", "../../etc/passwd" })
        {
            resolver.Resolve(name, [], targetAppId: null);
        }

        var measurements = verdicts.GetMeasurementSnapshot();
        Assert.Equal(3, measurements.Count);
        Assert.All(measurements, m =>
        {
            Assert.Equal(ResolutionOutcomes.NotFound, Tag(m, DiagnosticTags.Outcome));
            Assert.Equal(DiagnosticBuckets.Unknown, Tag(m, DiagnosticTags.Capability));
        });
    }
}
