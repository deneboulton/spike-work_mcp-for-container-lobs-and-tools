using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mcp.Core.Diagnostics;
using ModelContextProtocol.Protocol;
using Platform.Core.Diagnostics;

namespace Platform.Server.Tests;

// ============================================================================
// The spans an operator actually receives.
//
// WHY THIS SUITE EXISTS. The bridge's instruments were unit-tested for what they RECORD —
// McpDiagnosticsTests attaches its own listener and asserts the span is created with the
// right name and tags. Every one of those tests passed while the shipped process exported
// no spans at all, because a listener supplied by a test is not the pipeline an operator
// runs. The gap was invisible from inside: creation and export are different questions,
// and only the second one is what `Telemetry:ConsoleTraces` promises.
//
// So these tests assert on the OUTCOME — was the span recorded, and did the switch that
// claims to print it print it — against the real composition root with telemetry on, which
// is the only configuration where the answer can differ from the unit suites'.
// ============================================================================

/// <summary>
/// Telemetry as an operator sees it: the bridge's spans reach exporters, the documented
/// console switch prints them, and an upstream that asked not to be traced still gets its way.
/// </summary>
public sealed class TelemetryTests
{
    /// <summary>Host settings with the telemetry pipeline actually built (BridgeHost turns it off by default).</summary>
    private static Dictionary<string, string?> Settings(bool consoleTraces = false) => new(StringComparer.Ordinal)
    {
        ["Bridge:AppTtlMs"] = "300000",
        ["Bridge:DefaultToolTimeoutMs"] = "5000",
        ["Telemetry:Enabled"] = "true",
        ["Telemetry:ConsoleTraces"] = consoleTraces ? "true" : "false",
    };

    /// <summary>
    /// A listener that watches without voting. It samples <see cref="ActivitySamplingResult.PropagationData"/>,
    /// which creates the <see cref="Activity"/> object but does not mark it recorded — so the
    /// `Recorded` flag these tests assert on is the SDK sampler's verdict alone. A listener that
    /// asked for `AllDataAndRecorded` would record every span itself and quietly prove nothing.
    /// </summary>
    private static ActivityListener Observer(List<Activity> stopped) => new()
    {
        ShouldListenTo = source => source.Name == BridgeDiagnostics.ActivitySourceName,
        Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.PropagationData,
        ActivityStopped = activity => { lock (stopped) stopped.Add(activity); },
    };

    private static async Task<FakeApp> DeskAsync(BridgeHost host)
    {
        var app = await FakeApp.ConnectAsync(host, "fx-trader");
        app.ServeIntent(Registrations.CreateOrderIntent, _ => new { orderId = "ORD-1", status = "PENDING_APPROVAL" });
        await app.RegisterAsync(Registrations.For(app, tools: [Registrations.OrderTool()]));
        return app;
    }

    private static CallToolRequestParams OrderCall(string? traceparent = null)
    {
        var call = new CallToolRequestParams
        {
            Name = Registrations.CreateOrderTool,
            Arguments = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
            {
                ["pair"] = McpHarness.Json("\"EURUSD\""),
                ["side"] = McpHarness.Json("\"BUY\""),
                ["notional"] = McpHarness.Json("1000000"),
            },
        };
        if (traceparent is not null) call.Meta = new JsonObject { ["traceparent"] = traceparent };
        return call;
    }

    private static Activity? ToolCallSpan(List<Activity> stopped)
    {
        lock (stopped)
        {
            return stopped.FirstOrDefault(a => a.OperationName == McpDiagnostics.ToolCallActivityName);
        }
    }

    [Fact]
    public async Task The_bridges_spans_are_recorded_even_though_asp_net_wraps_every_call_in_an_unsampled_activity()
    {
        using var host = BridgeHost.Create(Settings());
        var stopped = new List<Activity>();
        using var observer = Observer(stopped);
        ActivitySource.AddActivityListener(observer);

        await using var app = await DeskAsync(host);
        await using var client = await McpHarness.ConnectClientAsync(host);
        var result = await client.CallToolAsync(OrderCall());
        Assert.NotEqual(true, result.IsError);

        var span = ToolCallSpan(stopped);
        Assert.NotNull(span);

        // The shape that made this worth a test: our span's parent is ASP.NET's request
        // activity, which nothing samples. Under the SDK's DEFAULT ParentBased sampler an
        // unsampled parent vetoes its children, so this assertion failed for every span the
        // bridge produced — while the unit suites, which bring their own recording listener,
        // stayed green. Program.cs states a sampler that treats an unsampled LOCAL parent as
        // the hosting artefact it is.
        Assert.True(span.Recorded, "the tool-call span was created but not recorded, so no exporter will ever see it");
        Assert.Equal("Microsoft.AspNetCore.Hosting.HttpRequestIn", span.Parent?.OperationName);
        Assert.False(span.Parent!.Recorded);
    }

    [Fact]
    public async Task Turning_console_traces_on_prints_the_span_it_promises()
    {
        using var host = BridgeHost.Create(Settings(consoleTraces: true));
        await using var app = await DeskAsync(host);

        // docs/PRODUCTION-READINESS.md sells this switch as the zero-infrastructure way to read
        // the bridge's own timings, so the switch itself is the contract, not just the pipeline
        // behind it. Console capture is safe here because this assembly disables test
        // parallelisation (see AssemblyInfo.cs) — one host at a time, one console at a time.
        var original = Console.Out;
        var captured = new StringWriter();
        try
        {
            Console.SetOut(captured);
            await using var client = await McpHarness.ConnectClientAsync(host);
            await client.CallToolAsync(OrderCall());
        }
        finally
        {
            Console.SetOut(original);
        }

        var printed = captured.ToString();
        Assert.Contains(McpDiagnostics.ToolCallActivityName, printed, StringComparison.Ordinal);
        Assert.Contains("Activity.TraceId", printed, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_upstream_that_asked_not_to_be_traced_is_obeyed()
    {
        using var host = BridgeHost.Create(Settings());
        var stopped = new List<Activity>();
        using var observer = Observer(stopped);
        ActivitySource.AddActivityListener(observer);

        await using var app = await DeskAsync(host);
        await using var client = await McpHarness.ConnectClientAsync(host);

        // The same W3C context as the trace-joining tests, with the sampled flag CLEARED (`-00`).
        // This is the half of the sampler that is a deliberate restraint rather than a fix: a
        // remote caller that says "do not trace this" is a decision by somebody, unlike ASP.NET's
        // ambient activity, so the bridge does not overrule it and records nothing for the call.
        // Without this arm, "make our spans record" would have quietly become "always record".
        await client.CallToolAsync(OrderCall("00-0af7651916cd43dd8448eb211c80319c-00f067aa0ba902b7-00"));

        var span = ToolCallSpan(stopped);
        Assert.NotNull(span);
        Assert.False(span.Recorded, "the upstream cleared the sampled flag, so this call should not have been recorded");
    }

    /// <summary>
    /// The whole chain, through the real host: the caller's <c>traceparent</c> in <c>_meta</c>
    /// parents the tool-call span, the dispatch span sits under that, and the envelope the app
    /// receives on the bus names the dispatch span as ITS parent — so a span the app started
    /// from it would be the caller's great-grandchild, in one trace, with no id rewritten on the
    /// way. Asserted on the envelope the fake desk actually received, because "the bridge
    /// stamped something" and "the app can join the trace" are different claims.
    /// </summary>
    [Fact]
    public async Task A_callers_trace_reaches_the_desk_on_the_bus_envelope_as_a_child_of_the_dispatch_span()
    {
        using var host = BridgeHost.Create(Settings());
        var stopped = new List<Activity>();
        using var observer = Observer(stopped);
        ActivitySource.AddActivityListener(observer);

        await using var app = await DeskAsync(host);
        await using var client = await McpHarness.ConnectModernClientAsync(host);

        const string traceId = "4bf92f3577b34da6a3ce929d0e0e4736";
        const string callerSpan = "00f067aa0ba902b7";
        var result = await client.CallToolAsync(OrderCall($"00-{traceId}-{callerSpan}-01"));
        Assert.NotEqual(true, result.IsError);

        Activity toolCall, dispatch;
        lock (stopped)
        {
            toolCall = Assert.Single(stopped, a => a.OperationName == McpDiagnostics.ToolCallActivityName && a.TraceId.ToHexString() == traceId);
            dispatch = Assert.Single(stopped, a => a.OperationName == BridgeDiagnostics.DispatchActivityName && a.TraceId.ToHexString() == traceId);
        }
        Assert.Equal(callerSpan, toolCall.ParentSpanId.ToHexString());
        Assert.Equal(toolCall.SpanId, dispatch.ParentSpanId);

        var received = app.LastIntentRequest;
        Assert.NotNull(received);
        var carried = TraceContext.Of(received);
        Assert.Equal(traceId, carried.TraceId.ToHexString());
        Assert.Equal(dispatch.SpanId, carried.SpanId);
        Assert.Equal(ActivityTraceFlags.Recorded, carried.TraceFlags);
    }
}
