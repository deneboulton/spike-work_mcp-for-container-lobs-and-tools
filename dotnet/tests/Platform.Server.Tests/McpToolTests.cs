using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Mcp.Core.Diagnostics;
using ModelContextProtocol.Protocol;
using Platform.Core.Protocol;

namespace Platform.Server.Tests;

/// <summary>
/// The tool half of the MCP surface, as a client sees it: what <c>tools/list</c> advertises,
/// what <c>tools/call</c> returns, and — the half that is easy to get wrong and impossible to
/// see from inside — which of those calls ever reach the app at all.
///
/// Three of these tests assert a NEGATIVE about the app (its handler was not invoked). That is
/// the point: "the bridge validated the arguments" and "the bridge rejected the call" are the
/// same observation from the client's side, and only the app can tell them apart. A validation
/// that happened after dispatch would still return an error to the client and would still pass
/// every assertion that looked only at the result.
/// </summary>
public sealed class McpToolTests
{
    [Fact]
    public async Task Tools_list_advertises_a_live_registration_with_its_schemas_annotations_and_icons()
    {
        using var host = BridgeHost.Create(McpHarness.Settings());
        await using var app = await FakeApp.ConnectAsync(host, "fx-trader");
        await app.RegisterAsync(Registrations.For(
            app,
            tools: [Registrations.OrderTool(withOutputSchema: true), Registrations.QuoteToolFor(app.AppId)],
            title: "FX Trader"));

        await using var client = await McpHarness.ConnectClientAsync(host);
        var tools = await client.ListToolsAsync();

        // The surface is DYNAMIC — there is no attribute-discovered tool in this process, so
        // everything below arrived over the bus a moment ago and was projected on demand.
        var order = Assert.Single(tools, t => t.Name == Registrations.CreateOrderTool).ProtocolTool;
        Assert.Equal("Create FX order", order.Title);
        Assert.Equal("Populate the FX order ticket", order.Description);
        Assert.Equal(JsonValueKind.Object, order.InputSchema.ValueKind);
        Assert.True(order.InputSchema.GetProperty("properties").TryGetProperty("notional", out _));
        Assert.True(order.OutputSchema.HasValue);
        Assert.Contains(order.OutputSchema!.Value.GetProperty("required").EnumerateArray(), e => e.GetString() == "status");
        // Annotations are advisory hints the client uses to decide whether to auto-run; the
        // bridge branches on none of them, so the only way they can be wrong is by not arriving.
        Assert.False(order.Annotations!.ReadOnlyHint);
        Assert.False(order.Annotations.IdempotentHint);
        var icon = Assert.Single(order.Icons!);
        Assert.Equal("image/svg+xml", icon.MimeType);
        // Our wire carries one size descriptor; the SDK models sizes as a list, and the
        // promotion happens in exactly one place (McpSurfaceMap) — which a client can check.
        Assert.Equal("48x48", Assert.Single(icon.Sizes!));

        var quote = Assert.Single(tools, t => t.Name == Registrations.QuoteTool).ProtocolTool;
        Assert.True(quote.Annotations!.ReadOnlyHint);
        Assert.True(quote.Annotations.IdempotentHint);
    }

    [Fact]
    public async Task A_traceparent_in_meta_becomes_the_parent_of_the_tool_call_span_on_a_session_too()
    {
        using var host = BridgeHost.Create(McpHarness.Settings());
        await using var app = await FakeApp.ConnectAsync(host, "fx-trader");
        app.ServeIntent(Registrations.CreateOrderIntent, _ => new { orderId = "ORD-1", status = "PENDING_APPROVAL" });
        await app.RegisterAsync(Registrations.For(app, tools: [Registrations.OrderTool()]));
        await using var client = await McpHarness.ConnectClientAsync(host);

        var stopped = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == Platform.Core.Diagnostics.BridgeDiagnostics.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => { lock (stopped) stopped.Add(activity); },
        };
        ActivitySource.AddActivityListener(listener);

        // The trace-context keys are read whenever they are sent, on either revision — the
        // modern twin of this test proves the 2026-07-28 request; this proves the session. A
        // distinct trace id from the twin's, so two hosts in one run can never satisfy each
        // other's filter.
        const string traceId = "4bf92f3577b34da6a3ce929d0e0e4736";
        const string parentSpan = "00f067aa0ba902b7";
        var result = await client.CallToolAsync(new CallToolRequestParams
        {
            Name = Registrations.CreateOrderTool,
            Arguments = new Dictionary<string, JsonElement>
            {
                ["pair"] = McpHarness.Json("\"EURUSD\""),
                ["side"] = McpHarness.Json("\"BUY\""),
                ["notional"] = McpHarness.Json("1000000"),
            },
            Meta = new JsonObject { ["traceparent"] = $"00-{traceId}-{parentSpan}-01" },
        });
        Assert.NotEqual(true, result.IsError);

        Activity? span;
        lock (stopped)
        {
            span = stopped.FirstOrDefault(a => a.OperationName == McpDiagnostics.ToolCallActivityName && a.TraceId.ToHexString() == traceId);
        }
        Assert.NotNull(span);
        Assert.Equal(parentSpan, span.ParentSpanId.ToHexString());
    }

    [Fact]
    public async Task A_second_registration_and_an_unregister_each_fire_tools_list_changed()
    {
        using var host = BridgeHost.Create(McpHarness.Settings());
        await using var trader = await FakeApp.ConnectAsync(host, "fx-trader");
        await trader.RegisterAsync(Registrations.For(trader, tools: [Registrations.OrderTool()]));

        await using var client = await McpHarness.ConnectClientAsync(host);
        var listChanged = 0;
        await using var _ = client.RegisterNotificationHandler(
            NotificationMethods.ToolListChangedNotification,
            (_, _) => { Interlocked.Increment(ref listChanged); return ValueTask.CompletedTask; });

        // A registration the client did not ask about still has to reach it: the whole reason
        // the surface may change under an agent's feet is that the apps providing it are opened
        // and closed by a human, not by the agent.
        await using var sales = await FakeApp.ConnectAsync(host, "fx-sales");
        await sales.RegisterAsync(Registrations.For(sales, tools: [Registrations.QuoteToolFor(sales.AppId)]));
        await BridgeHost.WaitUntilAsync(() => Volatile.Read(ref listChanged) >= 1, "the first tools/list_changed");
        Assert.Equal(2, (await client.ListToolsAsync()).Count);

        sales.Unregister();
        await BridgeHost.WaitUntilAsync(() => Volatile.Read(ref listChanged) >= 2, "the second tools/list_changed");
        // The notification is only useful if the refetch it prompts actually differs.
        var after = await client.ListToolsAsync();
        Assert.Equal(Registrations.CreateOrderTool, Assert.Single(after).Name);
    }

    [Fact]
    public async Task An_intent_bound_call_reaches_the_app_and_returns_its_object_as_structured_content()
    {
        using var host = BridgeHost.Create(McpHarness.Settings());
        await using var app = await FakeApp.ConnectAsync(host, "fx-trader");
        JsonElement? received = null;
        app.ServeIntent(Registrations.CreateOrderIntent, context =>
        {
            received = context.Clone();
            return new { orderId = "ORD-1", status = "PENDING_APPROVAL" };
        });
        await app.RegisterAsync(Registrations.For(app, tools: [Registrations.OrderTool()]));

        await using var client = await McpHarness.ConnectClientAsync(host);
        var result = await client.CallToolAsync(Registrations.CreateOrderTool, new Dictionary<string, object?>
        {
            ["pair"] = "EURUSD",
            ["side"] = "BUY",
            ["notional"] = 1_000_000,
        });

        Assert.NotEqual(true, result.IsError);
        // The app got the arguments the CLIENT sent, stamped with the registered FDC3 context
        // type — the one field the bridge adds, and the one an app-side listener keys off.
        Assert.NotNull(received);
        Assert.Equal("EURUSD", received!.Value.GetProperty("pair").GetString());
        Assert.Equal("BUY", received.Value.GetProperty("side").GetString());
        Assert.Equal(1_000_000, received.Value.GetProperty("notional").GetInt32());
        Assert.Equal(Registrations.OrderContextType, received.Value.GetProperty("type").GetString());

        // Both renderings of the same answer: structuredContent for a client that can parse,
        // and a text block carrying the same JSON for one that cannot. An agent must never have
        // to choose which of the two to trust.
        Assert.Equal("ORD-1", result.StructuredContent!.Value.GetProperty("orderId").GetString());
        Assert.Equal("PENDING_APPROVAL", result.StructuredContent.Value.GetProperty("status").GetString());
        var text = McpHarness.TextOf(result);
        Assert.Contains("ORD-1", text, StringComparison.Ordinal);
        Assert.Contains("PENDING_APPROVAL", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Arguments_that_fail_the_registered_schema_are_refused_before_the_app_is_ever_asked()
    {
        using var host = BridgeHost.Create(McpHarness.Settings());
        await using var app = await FakeApp.ConnectAsync(host, "fx-trader");
        var invocations = 0;
        app.ServeIntent(Registrations.CreateOrderIntent, _ =>
        {
            Interlocked.Increment(ref invocations);
            return new { orderId = "ORD-1", status = "PENDING_APPROVAL" };
        });
        await app.RegisterAsync(Registrations.For(app, tools: [Registrations.OrderTool()]));

        await using var client = await McpHarness.ConnectClientAsync(host);
        // Wrong type AND a missing required member: the two failures an agent most often makes,
        // and the two the registered schema exists to catch on the bridge's side of the wire.
        var result = await client.CallToolAsync(Registrations.CreateOrderTool, new Dictionary<string, object?>
        {
            ["pair"] = "EURUSD",
            ["notional"] = "a million",
        });

        Assert.True(result.IsError);
        Assert.Contains("registered schema", McpHarness.TextOf(result), StringComparison.Ordinal);

        // The claim the result alone cannot make. A ticket must not appear on a human's desk
        // because an agent sent nonsense, so validation happens BEFORE dispatch — and the only
        // witness to that ordering is the app that was never asked. Given a bounded window in
        // case a dispatch is merely slow rather than absent.
        await McpHarness.StaysFalseAsync(() => Volatile.Read(ref invocations) > 0, "the app handler was invoked");
    }

    [Fact]
    public async Task A_result_violating_the_registered_output_schema_is_an_error_naming_the_app_that_answered()
    {
        using var host = BridgeHost.Create(McpHarness.Settings());
        await using var app = await FakeApp.ConnectAsync(host, "fx-trader");
        // Registered outputSchema requires orderId AND status; the desk answers with only one.
        app.ServeIntent(Registrations.CreateOrderIntent, _ => new { orderId = "ORD-1" });
        await app.RegisterAsync(Registrations.For(app, tools: [Registrations.OrderTool(withOutputSchema: true)]));

        await using var client = await McpHarness.ConnectClientAsync(host);
        var result = await client.CallToolAsync(Registrations.CreateOrderTool, new Dictionary<string, object?>
        {
            ["pair"] = "EURUSD",
            ["side"] = "SELL",
            ["notional"] = 250_000,
        });

        // Enforced at the BRIDGE, not left to the app, so structuredContent means the same thing
        // whichever desk answered — and the message names the desk, because in a merged tool
        // "which app broke its own contract" is the only actionable half of the report.
        Assert.True(result.IsError);
        var text = McpHarness.TextOf(result);
        Assert.Contains("fx-trader", text, StringComparison.Ordinal);
        Assert.Contains("outputSchema", text, StringComparison.Ordinal);
        Assert.Null(result.StructuredContent);
    }

    [Fact]
    public async Task Calling_a_tool_no_live_app_provides_is_an_error_naming_the_tool()
    {
        using var host = BridgeHost.Create(McpHarness.Settings());
        await using var app = await FakeApp.ConnectAsync(host, "fx-trader");
        await app.RegisterAsync(Registrations.For(app, tools: [Registrations.OrderTool()]));

        await using var client = await McpHarness.ConnectClientAsync(host);
        var result = await client.CallToolAsync("close-fx-position", new Dictionary<string, object?>());

        // Named, because on a surface that changes as windows open and close, "unknown tool" on
        // its own leaves an agent unable to tell a typo from an app that just closed.
        Assert.True(result.IsError);
        Assert.Contains("close-fx-position", McpHarness.TextOf(result), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_handler_may_attach_resource_links_without_polluting_structured_content()
    {
        using var host = BridgeHost.Create(McpHarness.Settings());
        await using var app = await FakeApp.ConnectAsync(host, "fx-trader");
        app.ServeIntent(Registrations.CreateOrderIntent, _ => new ToolResultEnvelope
        {
            Structured = McpHarness.Json("""{ "orderId": "ORD-7", "status": "PENDING_APPROVAL" }"""),
            ResourceLinks =
            [
                new ResourceLink
                {
                    Uri = Registrations.BlotterUri,
                    Name = "FX blotter",
                    Title = "Watch for the fill",
                    MimeType = "application/json",
                },
            ],
        });
        await app.RegisterAsync(Registrations.For(app, tools: [Registrations.OrderTool(withOutputSchema: true)]));

        await using var client = await McpHarness.ConnectClientAsync(host);
        var result = await client.CallToolAsync(Registrations.CreateOrderTool, new Dictionary<string, object?>
        {
            ["pair"] = "GBPUSD",
            ["side"] = "BUY",
            ["notional"] = 500_000,
        });

        Assert.NotEqual(true, result.IsError);
        var link = Assert.Single(result.Content.OfType<ResourceLinkBlock>());
        Assert.Equal(Registrations.BlotterUri, link.Uri);
        Assert.Equal("FX blotter", link.Name);
        Assert.Equal("Watch for the fill", link.Title);

        // The wrapper is unwrapped, not forwarded: structuredContent is the INNER object, which
        // is also what the registered outputSchema (additionalProperties:false, satisfied here)
        // was validated against. A wrapper that leaked would fail that schema — which is why the
        // links have to travel outside it in the first place.
        Assert.Equal("ORD-7", result.StructuredContent!.Value.GetProperty("orderId").GetString());
        Assert.False(result.StructuredContent.Value.TryGetProperty("resourceLinks", out _));
        Assert.False(result.StructuredContent.Value.TryGetProperty("type", out _));
    }

    [Fact]
    public async Task A_non_object_result_reaches_the_client_as_text_and_claims_no_structured_content()
    {
        using var host = BridgeHost.Create(McpHarness.Settings());
        await using var app = await FakeApp.ConnectAsync(host, "fx-trader");
        app.ServeRequest(Registrations.QuoteTopicFor("fx-trader"), _ => McpHarness.Json("""[1.0842, 1.0844]"""));
        await app.RegisterAsync(Registrations.For(app, tools: [Registrations.QuoteToolFor("fx-trader")]));

        await using var client = await McpHarness.ConnectClientAsync(host);
        var result = await client.CallToolAsync(Registrations.QuoteTool, new Dictionary<string, object?> { ["pair"] = "EURUSD" });

        // schema.ts types the field as an object — "An optional JSON object that represents the
        // structured result of the tool call" (spec/mcp/2025-11-25 schema.ts, CallToolResult) —
        // and strict clients reject anything else outright. An array answer therefore travels as
        // text and does not CLAIM to be structured. This regressed once; it is pinned here now.
        Assert.NotEqual(true, result.IsError);
        Assert.Null(result.StructuredContent);
        Assert.Contains("1.0842", McpHarness.TextOf(result), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_app_side_failure_reaches_the_client_with_its_code_and_message_intact()
    {
        using var host = BridgeHost.Create(McpHarness.Settings());
        await using var app = await FakeApp.ConnectAsync(host, "fx-trader");
        app.ServeIntent(Registrations.CreateOrderIntent, _ =>
            throw new PlatformBusException(ErrorCodes.HandlerError, "the ticket was rejected by risk"));
        await app.RegisterAsync(Registrations.For(app, tools: [Registrations.OrderTool()]));

        await using var client = await McpHarness.ConnectClientAsync(host);
        var result = await client.CallToolAsync(Registrations.CreateOrderTool, new Dictionary<string, object?>
        {
            ["pair"] = "USDJPY",
            ["side"] = "SELL",
            ["notional"] = 100_000,
        });

        // A structured bus error is passed through rather than flattened into "the tool failed":
        // the stable code is what an agent can branch on and the message is what a human reads,
        // and collapsing either into the other loses the half the reader needed.
        Assert.True(result.IsError);
        var text = McpHarness.TextOf(result);
        Assert.Contains(ErrorCodes.HandlerError, text, StringComparison.Ordinal);
        Assert.Contains("rejected by risk", text, StringComparison.Ordinal);
    }
}
