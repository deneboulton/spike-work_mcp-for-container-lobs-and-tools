using System.Collections.Concurrent;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;
using Microsoft.Extensions.DependencyInjection;
using Platform.Core.Protocol;
using Platform.Core.Registry;

namespace Platform.Server.Tests;

// ============================================================================
// The same assembled host, driven by a client on the OTHER protocol revision.
//
// WHY A SECOND CONFIGURATION RATHER THAN A SECOND SUITE. The bridge serves both revisions on
// one endpoint (HttpServerSessionMode.StatefulForInitializeClients), and the whole risk of
// that arrangement is that the two halves diverge without anyone noticing: a change made for
// modern clients quietly breaks the sessions, or a session-only assumption survives into a
// path a modern client reaches. So McpToolTests/McpResourceTests/McpInteractionTests pin a
// 2025-11-25 client and this file pins a 2026-07-28 one, and every behaviour that is supposed
// to be identical is asserted twice against the same composition root.
//
// WHAT IS ACTUALLY DIFFERENT for a modern client, and therefore what this file is really for:
//   * no session — "clients using the `2026-07-28` or later revisions are served per request
//     with no session ID minted or echoed" — so nothing unsolicited can reach it, and the
//     bridge must not accrue session-shaped state on its behalf;
//   * elicitation is a retry, not a callback (SEP-2322);
//   * tasks are an opt-in extension it can actually declare (SEP-2663), which the legacy era
//     has no way to express at all;
//   * resources/subscribe and logging/setLevel do not exist for it (SEP-2575).
// ============================================================================

/// <summary>
/// The MCP surface as a <b>2026-07-28</b> client sees it: stateless, one request at a time,
/// with every round trip it needs expressed as a result rather than as a callback.
/// </summary>
public sealed class McpModernEraTests
{
    private static readonly JsonElement Pending = McpHarness.Json("""{ "orderId": "ORD-1", "status": "PENDING_APPROVAL" }""");
    private static readonly JsonElement Filled = McpHarness.Json("""{ "orderId": "ORD-1", "status": "FILLED" }""");

    private static Dictionary<string, object?> OrderArgs() => new()
    {
        ["pair"] = "EURUSD",
        ["side"] = "BUY",
        ["notional"] = 1_000_000,
    };

    /// <summary>
    /// The same order arguments as a <see cref="CallToolRequestParams"/>. The task client
    /// extensions take the params object rather than a name and a loose dictionary, so the two
    /// eras' call sites differ in shape even where they mean the same thing.
    /// </summary>
    private static CallToolRequestParams OrderCall() => new()
    {
        Name = Registrations.CreateOrderTool,
        Arguments = OrderArgs().ToDictionary(
            kv => kv.Key,
            kv => McpHarness.Json(JsonSerializer.Serialize(kv.Value)),
            StringComparer.Ordinal),
    };

    /// <summary>
    /// A list call whose whole RESULT is returned rather than just its items. The client's typed
    /// helpers hand back the tools/resources themselves, which is all any other test here wants —
    /// but the caching hints live on the result envelope, so reading them takes the raw request.
    /// </summary>
    private static ValueTask<TResult> Raw<TParams, TResult>(McpClient client, string method)
        where TParams : new()
        where TResult : notnull =>
        client.SendRequestAsync<TParams, TResult>(method, new TParams(), McpJsonUtilities.DefaultOptions);

    /// <summary>Which desk actually got the raise — the only witness to routing (see McpInteractionTests).</summary>
    private sealed class DispatchLog
    {
        private int _trader;
        private int _sales;
        public void RecordTrader() => Interlocked.Increment(ref _trader);
        public void RecordSales() => Interlocked.Increment(ref _sales);
        public int Trader => Volatile.Read(ref _trader);
        public int Sales => Volatile.Read(ref _sales);
    }

    // ---- tools -----------------------------------------------------------------

    [Fact]
    public async Task Tools_list_advertises_the_same_live_registration_and_is_ordered_deterministically()
    {
        using var host = BridgeHost.Create(McpHarness.Settings());
        await using var app = await FakeApp.ConnectAsync(host, "fx-trader");
        // Registered in REVERSE name order deliberately: the registry keeps what it was given, so
        // a handler that forwarded it verbatim would satisfy the ordering assertion below by
        // accident if the desk happened to register alphabetically.
        await app.RegisterAsync(Registrations.For(
            app,
            tools: [Registrations.QuoteToolFor(app.AppId), Registrations.OrderTool(withOutputSchema: true)],
            title: "FX Trader"));

        await using var client = await McpHarness.ConnectModernClientAsync(host);
        var tools = await client.ListToolsAsync();

        // Same surface, same schemas, same annotations as the legacy era sees: a tool list is not
        // a per-connection thing any more ("List endpoints … no longer vary per-connection",
        // SEP-2567), and this is the assertion that says so.
        var order = Assert.Single(tools, t => t.Name == Registrations.CreateOrderTool).ProtocolTool;
        Assert.Equal("Create FX order", order.Title);
        Assert.True(order.InputSchema.GetProperty("properties").TryGetProperty("notional", out _));
        Assert.True(order.OutputSchema.HasValue);
        Assert.False(order.Annotations!.ReadOnlyHint);
        Assert.Equal("48x48", Assert.Single(Assert.Single(order.Icons!).Sizes!));

        // "Servers SHOULD return tools from `tools/list` in a deterministic order" (changelog.mdx).
        // The registry's own order is whatever the desks happened to register in, so an unsorted
        // list would pass this by luck about half the time — hence the explicit comparison.
        Assert.Equal(
            tools.Select(t => t.Name).OrderBy(n => n, StringComparer.Ordinal),
            tools.Select(t => t.Name));
    }

    [Fact]
    public async Task Every_cacheable_list_and_read_states_a_ttl_and_a_cache_scope()
    {
        using var host = BridgeHost.Create(McpHarness.Settings());
        await using var app = await FakeApp.ConnectAsync(host, "fx-trader");
        app.HostChannel(Registrations.BlotterChannel, () => new { orders = Array.Empty<object>() });
        await app.RegisterAsync(Registrations.For(
            app,
            tools: [Registrations.OrderTool()],
            resources: [Registrations.Blotter],
            templates: [Registrations.OrderTemplateFor("fx-trader")]));

        await using var client = await McpHarness.ConnectModernClientAsync(host);

        // "Servers MUST provide a `ttlMs` value that is `>= 0`" on all five cacheable results
        // (spec/mcp/2026-07-28 server/utilities/caching.mdx). Zero on every one of them, because
        // this surface is a live projection of which desk windows happen to be open: "If `ttlMs`
        // is `0`, the response SHOULD be considered immediately stale." Absent is NOT the same
        // answer — an absent field is a default the client infers, and the spec asks the server
        // to say it.
        foreach (var (what, result) in new (string, ICacheableResult)[]
        {
            ("tools/list", await Raw<ListToolsRequestParams, ListToolsResult>(client, RequestMethods.ToolsList)),
            ("resources/list", await Raw<ListResourcesRequestParams, ListResourcesResult>(client, RequestMethods.ResourcesList)),
            ("resources/templates/list", await Raw<ListResourceTemplatesRequestParams, ListResourceTemplatesResult>(client, RequestMethods.ResourcesTemplatesList)),
        })
        {
            Assert.Equal(TimeSpan.Zero, result.TimeToLive);
            // The lists are the same for everyone who can reach this bridge, so a shared cache
            // may serve them: "appropriate for lists of tools, prompts, and resource templates
            // that are identical for all users."
            Assert.Equal(CacheScope.Public, result.CacheScope);
            Assert.NotNull(what);
        }

        var read = await client.ReadResourceAsync(Registrations.BlotterUri);
        Assert.Equal(TimeSpan.Zero, read.TimeToLive);
        // But a read is one person's blotter, answered live by their desk: "Only the requesting
        // user's client may cache it."
        Assert.Equal(CacheScope.Private, read.CacheScope);
    }

    [Fact]
    public async Task The_tool_surface_a_modern_client_refetches_reflects_apps_opening_and_closing()
    {
        using var host = BridgeHost.Create(McpHarness.Settings());
        await using var trader = await FakeApp.ConnectAsync(host, "fx-trader");
        await trader.RegisterAsync(Registrations.For(trader, tools: [Registrations.OrderTool()]));

        await using var client = await McpHarness.ConnectModernClientAsync(host);
        Assert.Equal(Registrations.CreateOrderTool, Assert.Single(await client.ListToolsAsync()).Name);

        // The legacy twin of this test asserts on the tools/list_changed NOTIFICATION. A modern
        // client cannot receive one: it has no session and no open stream to push to, and
        // `subscriptions/listen` — the revision's replacement — is TASKS.md Stage 6 phase 2. So
        // what is pinned here is the half a modern client CAN observe today: the surface it
        // refetches is live, not a snapshot taken when it first connected. Until phase 2 lands,
        // that refetch has to be prompted by the client's own policy (ttlMs is 0, so it may
        // refetch whenever it likes) rather than by us telling it.
        await using var sales = await FakeApp.ConnectAsync(host, "fx-sales");
        await sales.RegisterAsync(Registrations.For(sales, tools: [Registrations.QuoteToolFor(sales.AppId)]));
        await McpHarness.WaitUntilAsync(async () => (await client.ListToolsAsync()).Count == 2, "the new app's tool to appear in a refetch");

        sales.Unregister();
        await McpHarness.WaitUntilAsync(
            async () => (await client.ListToolsAsync()).Count == 1,
            "the closed app's tool to disappear from a refetch");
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

        await using var client = await McpHarness.ConnectModernClientAsync(host);
        var result = await client.CallToolAsync(Registrations.CreateOrderTool, OrderArgs());

        Assert.NotEqual(true, result.IsError);
        Assert.NotNull(received);
        Assert.Equal("EURUSD", received!.Value.GetProperty("pair").GetString());
        Assert.Equal(Registrations.OrderContextType, received.Value.GetProperty("type").GetString());
        Assert.Equal("ORD-1", result.StructuredContent!.Value.GetProperty("orderId").GetString());
        Assert.Contains("PENDING_APPROVAL", McpHarness.TextOf(result), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_non_object_result_now_reaches_the_client_as_structured_content_too()
    {
        using var host = BridgeHost.Create(McpHarness.Settings());
        await using var app = await FakeApp.ConnectAsync(host, "fx-trader");
        app.ServeRequest(Registrations.QuoteTopicFor("fx-trader"), _ => McpHarness.Json("""[1.0842, 1.0844]"""));
        await app.RegisterAsync(Registrations.For(app, tools: [Registrations.QuoteToolFor("fx-trader")]));

        await using var client = await McpHarness.ConnectModernClientAsync(host);
        var result = await client.CallToolAsync(Registrations.QuoteTool, new Dictionary<string, object?> { ["pair"] = "EURUSD" });

        // The one place the two eras deliberately differ on the SAME desk answer. SEP-2106
        // loosened "`structuredContent` to allow any JSON value" (changelog.mdx), so the array a
        // pricer returns is passed through rather than degraded to text-only — which is exactly
        // what the legacy twin of this test asserts must NOT happen for a 2025-11-25 client,
        // whose schema still types the field as an object.
        Assert.NotEqual(true, result.IsError);
        Assert.Equal(JsonValueKind.Array, result.StructuredContent!.Value.ValueKind);
        Assert.Equal(1.0842, result.StructuredContent.Value[0].GetDouble(), 4);
        Assert.Contains("1.0842", McpHarness.TextOf(result), StringComparison.Ordinal);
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
            return Pending;
        });
        await app.RegisterAsync(Registrations.For(app, tools: [Registrations.OrderTool()]));

        await using var client = await McpHarness.ConnectModernClientAsync(host);
        var result = await client.CallToolAsync(Registrations.CreateOrderTool, new Dictionary<string, object?>
        {
            ["pair"] = "EURUSD",
            ["notional"] = "a million",
        });

        Assert.True(result.IsError);
        Assert.Contains("registered schema", McpHarness.TextOf(result), StringComparison.Ordinal);
        // Validation happens BEFORE dispatch on this era too. Worth re-asserting rather than
        // assuming: the modern path runs the same catalog but reaches it through a different
        // pipeline, and "a ticket must not appear on a human's desk because an agent sent
        // nonsense" is a claim about the deployed endpoint, not about the catalog.
        await McpHarness.StaysFalseAsync(() => Volatile.Read(ref invocations) > 0, "the app handler was invoked");
    }

    [Fact]
    public async Task Calling_a_tool_no_live_app_provides_is_an_error_naming_the_tool()
    {
        using var host = BridgeHost.Create(McpHarness.Settings());
        await using var app = await FakeApp.ConnectAsync(host, "fx-trader");
        await app.RegisterAsync(Registrations.For(app, tools: [Registrations.OrderTool()]));

        await using var client = await McpHarness.ConnectModernClientAsync(host);
        var result = await client.CallToolAsync("close-fx-position", new Dictionary<string, object?>());

        Assert.True(result.IsError);
        Assert.Contains("close-fx-position", McpHarness.TextOf(result), StringComparison.Ordinal);
    }

    // ---- resources -------------------------------------------------------------

    [Fact]
    public async Task A_channel_backed_resource_is_listed_and_read_from_the_apps_own_snapshot()
    {
        using var host = BridgeHost.Create(McpHarness.Settings());
        await using var app = await FakeApp.ConnectAsync(host, "fx-trader");
        app.HostChannel(Registrations.BlotterChannel, () => new { orders = new[] { new { orderId = "ORD-1", status = "FILLED" } } });
        await app.RegisterAsync(Registrations.For(app, tools: [Registrations.OrderTool()], resources: [Registrations.Blotter]));

        await using var client = await McpHarness.ConnectModernClientAsync(host);
        var listed = Assert.Single(await client.ListResourcesAsync());
        Assert.Equal(Registrations.BlotterUri, listed.Uri);

        var read = await client.ReadResourceAsync(Registrations.BlotterUri);
        var contents = Assert.IsType<TextResourceContents>(Assert.Single(read.Contents));
        // Still the app's own live snapshot, not a bridge-side replay — the same distinction the
        // legacy suite draws, restated because the read now runs with no session behind it.
        Assert.Contains("FILLED", contents.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_resource_template_is_read_and_completed_by_the_providing_app()
    {
        using var host = BridgeHost.Create(McpHarness.Settings());
        await using var app = await FakeApp.ConnectAsync(host, "fx-trader");
        string? readOrderId = null;
        app.ServeRequest(Registrations.ReadTopicFor("fx-trader"), payload =>
        {
            readOrderId = payload.GetProperty("variables").GetProperty("orderId").GetString();
            return new { orderId = readOrderId, pair = "EURUSD", status = "FILLED" };
        });
        app.ServeRequest(Registrations.CompleteTopicFor("fx-trader"), _ => new[] { "ORD-1", "ORD-2" });
        await app.RegisterAsync(Registrations.For(
            app,
            tools: [Registrations.OrderTool()],
            templates: [Registrations.OrderTemplateFor("fx-trader")]));

        await using var client = await McpHarness.ConnectModernClientAsync(host);
        var template = Assert.Single(await client.ListResourceTemplatesAsync());
        Assert.Equal(Registrations.OrderTemplate, template.UriTemplate);

        var read = await client.ReadResourceAsync("fx://orders/ORD-1");
        Assert.Contains("EURUSD", Assert.IsType<TextResourceContents>(Assert.Single(read.Contents)).Text, StringComparison.Ordinal);
        Assert.Equal("ORD-1", readOrderId);

        var completion = await client.CompleteAsync(
            new ResourceTemplateReference { Uri = Registrations.OrderTemplate }, "orderId", "ORD");
        Assert.Equal(["ORD-1", "ORD-2"], completion.Completion.Values);
    }

    [Fact(Skip = "Phase 2: subscriptions/listen. A 2026-07-28 client cannot subscribe today — " +
                 "SubscribeToResourceAsync fails at the transport with HTTP 404 carrying " +
                 "{\"error\":{\"code\":-32601,\"message\":\"Method 'resources/subscribe' is not available " +
                 "on protocol version '2026-07-28'\"}}, refused by the SDK before the bridge's handler " +
                 "runs, so the desk is never told it has a listener. Unskip once the surface serves " +
                 "WithSubscriptionsListenHandler and this asserts the listener count and the update.")]
    public async Task A_modern_client_can_subscribe_to_a_resource_and_receive_updates()
    {
        using var host = BridgeHost.Create(McpHarness.Settings());
        await using var app = await FakeApp.ConnectAsync(host, "fx-trader");
        app.HostChannel(Registrations.BlotterChannel, () => new { orders = Array.Empty<object>() });
        await app.RegisterAsync(Registrations.For(app, tools: [Registrations.OrderTool()], resources: [Registrations.Blotter]));

        await using var client = await McpHarness.ConnectModernClientAsync(host);
        var updates = new ConcurrentQueue<string>();
        await using var _ = client.RegisterNotificationHandler(
            NotificationMethods.ResourceUpdatedNotification,
            (notification, _) =>
            {
                if (notification.Params?["uri"]?.GetValue<string>() is { } uri) updates.Enqueue(uri);
                return ValueTask.CompletedTask;
            });

        await client.SubscribeToResourceAsync(Registrations.BlotterUri);
        // The two claims phase 2 has to make true, and the reason this test exists red rather than
        // absent: the app must learn there is demand (that is what starts a real producer), and
        // the client must actually get told when the data changes.
        await BridgeHost.WaitUntilAsync(() => app.Listeners(Registrations.BlotterChannel) == 1, "the app to be told it has one listener");
        app.PublishChannelData(Registrations.BlotterChannel, new { orders = new[] { new { orderId = "ORD-1", status = "FILLED" } } });
        await BridgeHost.WaitUntilAsync(() => updates.Count == 1, "a resource update to reach the modern client");
    }

    // ---- elicitation as a multi round-trip request ------------------------------

    /// <summary>
    /// One live desk and one CLOSED one that the launch directory says could handle the intent.
    /// In the kernel topology the kernel pushes that directory; here the test plays kernel, which
    /// is enough to make the resolver offer a launchable candidate and, once it is picked, ask for
    /// launch consent — the only flow that needs the bridge to remember an answer across rounds.
    /// </summary>
    private static async Task<(FakeApp Trader, DispatchLog Ran)> LiveTraderAndClosedSalesAsync(BridgeHost host)
    {
        var ran = new DispatchLog();
        var trader = await FakeApp.ConnectAsync(host, "fx-trader");
        trader.ServeIntent(Registrations.CreateOrderIntent, _ => { ran.RecordTrader(); return Pending; });
        await trader.RegisterAsync(Registrations.For(trader, tools: [Registrations.OrderTool()]));
        host.Services.GetRequiredService<ILaunchDirectory>().Set(
        [
            new LaunchableApp { AppId = "fx-sales", Title = "FX Sales", Intents = [Registrations.CreateOrderIntent] },
        ]);
        return (trader, ran);
    }

    [Fact]
    public async Task Picking_a_closed_desk_asks_for_launch_consent_in_a_second_round_without_asking_the_pick_again()
    {
        using var host = BridgeHost.Create(McpHarness.Settings());
        var (trader, ran) = await LiveTraderAndClosedSalesAsync(host);
        await using var _t = trader;

        var prompts = new List<string>();
        await using var client = await McpHarness.ConnectModernClientAsync(
            host,
            new ClientCapabilities { Elicitation = new ElicitationCapability() },
            new McpClientHandlers
            {
                ElicitationHandler = (request, _) =>
                {
                    lock (prompts) prompts.Add(request?.Message ?? "");
                    var isPick = request?.RequestedSchema?.Properties?.ContainsKey("target") == true;
                    return ValueTask.FromResult(isPick
                        ? new ElicitResult
                        {
                            Action = "accept",
                            Content = new Dictionary<string, JsonElement> { ["target"] = McpHarness.Json("\"fx-sales\"") },
                        }
                        : new ElicitResult { Action = "accept" });
                },
            });

        var result = await client.CallToolAsync(Registrations.CreateOrderTool, OrderArgs());

        // Two questions, in order, each asked exactly once. The second round's retry carries only
        // the consent — "Both the `inputRequests` and `requestState` fields affect only the
        // client's retry of the original request" (mrtr.mdx) — so the pick can only have survived
        // through the state the bridge handed back and the client echoed. A gate that lost it
        // would ask the pick again here (and, at the SDK's ten-round ceiling, fail the call).
        string[] asked;
        lock (prompts) asked = [.. prompts];
        Assert.Equal(2, asked.Length);
        Assert.Contains("Which should handle this call?", asked[0], StringComparison.Ordinal);
        Assert.Contains("'fx-sales' isn't running. Launch it", asked[1], StringComparison.Ordinal);

        // Consent given, the call was dispatched at the CLOSED desk. Nothing is listening there in
        // this topology (launch-on-intent is the kernel's), so the honest outcome is the raise
        // timing out at that desk — an error, not a re-ask, and never a ticket on the live desk
        // the user did not pick.
        Assert.Equal(true, result.IsError);
        Assert.Equal(0, ran.Trader);
    }

    private static async Task<(FakeApp Trader, FakeApp Sales, DispatchLog Ran)> TwoProvidersAsync(BridgeHost host)
    {
        var ran = new DispatchLog();
        var trader = await FakeApp.ConnectAsync(host, "fx-trader");
        trader.ServeIntent(Registrations.CreateOrderIntent, _ => { ran.RecordTrader(); return Pending; });
        await trader.RegisterAsync(Registrations.For(trader, tools: [Registrations.OrderTool()], title: "FX Trader"));

        var sales = await FakeApp.ConnectAsync(host, "fx-sales");
        sales.ServeIntent(Registrations.CreateOrderIntent, _ => { ran.RecordSales(); return Pending; });
        await sales.RegisterAsync(Registrations.For(sales, tools: [Registrations.OrderTool()], title: "FX Sales"));
        return (trader, sales, ran);
    }

    [Fact]
    public async Task An_ambiguous_call_asks_a_modern_client_to_pick_by_making_it_retry_and_routes_to_its_answer()
    {
        using var host = BridgeHost.Create(McpHarness.Settings());
        var (trader, sales, ran) = await TwoProvidersAsync(host);
        await using var _t = trader;
        await using var _s = sales;

        ElicitRequestParams? asked = null;
        var timesAsked = 0;
        await using var client = await McpHarness.ConnectModernClientAsync(
            host,
            new ClientCapabilities { Elicitation = new ElicitationCapability() },
            new McpClientHandlers
            {
                ElicitationHandler = (request, _) =>
                {
                    asked = request;
                    Interlocked.Increment(ref timesAsked);
                    return ValueTask.FromResult(new ElicitResult
                    {
                        Action = "accept",
                        Content = new Dictionary<string, JsonElement> { ["target"] = McpHarness.Json("\"fx-sales\"") },
                    });
                },
            });

        var result = await client.CallToolAsync(Registrations.CreateOrderTool, OrderArgs());

        // There was no elicitation/create on the wire at all here: the bridge answered
        // `input_required` and the CLIENT re-issued the same tools/call carrying the answer.
        // That the client's own ElicitationHandler still ran is the point — one handler shape
        // serves both eras, and an agent's elicitation UI does not have to know which it is on.
        Assert.NotNull(asked);
        var property = Assert.Single(asked!.RequestedSchema!.Properties);
        var select = Assert.IsType<ElicitRequestParams.TitledSingleSelectEnumSchema>(property.Value);
        Assert.Equal("App", select.Title);
        var options = Assert.IsAssignableFrom<IReadOnlyList<ElicitRequestParams.EnumSchemaOption>>(select.OneOf);
        Assert.Equal(["fx-sales", "fx-trader"], options.Select(o => o.Const));
        Assert.Equal([property.Key], asked.RequestedSchema.Required);

        Assert.NotEqual(true, result.IsError);
        // Routed, not merely recorded — and routed to the desk the user picked on the RETRY, which
        // re-resolved from scratch. One question, one round trip: a gate that failed to read its
        // own answer back would ask again and this would be 2 (and then, at the SDK's ten-round
        // ceiling, an error).
        Assert.Equal(1, timesAsked);
        Assert.Equal(1, ran.Sales);
        Assert.Equal(0, ran.Trader);
    }

    [Fact]
    public async Task Declining_the_pick_is_a_clean_error_and_nothing_is_dispatched()
    {
        using var host = BridgeHost.Create(McpHarness.Settings());
        var (trader, sales, ran) = await TwoProvidersAsync(host);
        await using var _t = trader;
        await using var _s = sales;

        await using var client = await McpHarness.ConnectModernClientAsync(
            host,
            new ClientCapabilities { Elicitation = new ElicitationCapability() },
            new McpClientHandlers
            {
                ElicitationHandler = (_, _) => ValueTask.FromResult(new ElicitResult { Action = "decline" }),
            });

        var result = await client.CallToolAsync(Registrations.CreateOrderTool, OrderArgs());

        // A decline has to survive the round trip as a decline. It comes back as an inputResponse
        // like any other answer, so the risk is the mirror image of the pick's: reading it as
        // "no answer yet" would ask again rather than stop.
        Assert.True(result.IsError);
        Assert.Contains("declined", McpHarness.TextOf(result), StringComparison.Ordinal);
        Assert.Equal(0, ran.Sales);
        Assert.Equal(0, ran.Trader);
    }

    [Fact]
    public async Task A_modern_client_that_cannot_elicit_gets_the_candidate_list_instead_of_a_retry()
    {
        using var host = BridgeHost.Create(McpHarness.Settings());
        var (trader, sales, ran) = await TwoProvidersAsync(host);
        await using var _t = trader;
        await using var _s = sales;

        // The capability check that matters most on this era. Every 2.x client will retry a
        // request, so "the client supports MRTR" says nothing about whether it can put a question
        // in front of a person — and a modern request carries its capabilities in `_meta` rather
        // than on a session, so the gate reads them somewhere new. Get either half wrong and this
        // client hangs on a dialog it cannot show instead of getting an answer it can act on.
        await using var client = await McpHarness.ConnectModernClientAsync(host);
        var result = await client.CallToolAsync(Registrations.CreateOrderTool, OrderArgs());

        Assert.True(result.IsError);
        var text = McpHarness.TextOf(result);
        Assert.Contains("fx-trader", text, StringComparison.Ordinal);
        Assert.Contains("fx-sales", text, StringComparison.Ordinal);
        Assert.Contains("targetAppId", text, StringComparison.Ordinal);
        Assert.Equal(0, ran.Sales);
        Assert.Equal(0, ran.Trader);
    }

    // ---- tasks (io.modelcontextprotocol/tasks) ----------------------------------

    /// <summary>A desk that answers "pending now, terminal result later", keyed by an order id it mints.</summary>
    private static async Task<FakeApp> DeferringDeskAsync(BridgeHost host, DispatchLog? ran = null)
    {
        var app = await FakeApp.ConnectAsync(host, "fx-trader");
        app.ServeIntent(Registrations.CreateOrderIntent, _ =>
        {
            ran?.RecordTrader();
            return new DeferredResultEnvelope { DeferralId = "ORD-1", Immediate = Pending };
        });
        await app.RegisterAsync(Registrations.For(app, tools: [Registrations.OrderTool(withOutputSchema: true)]));
        return app;
    }

    [Fact]
    public async Task A_non_task_augmented_call_gets_the_immediate_value_synchronously()
    {
        using var host = BridgeHost.Create(McpHarness.Settings());
        await using var app = await DeferringDeskAsync(host);
        await using var client = await McpHarness.ConnectModernClientAsync(host);

        var result = await client.CallToolAsync(Registrations.CreateOrderTool, OrderArgs());

        // THE compatibility invariant, restated on the era where opting in IS possible: not
        // declaring the extension must still get the pending value, now. This is the assertion
        // that would catch a server which started handing out task handles unsolicited — which
        // SEP-2663 permits and this bridge deliberately does not do.
        Assert.NotEqual(true, result.IsError);
        Assert.Equal("PENDING_APPROVAL", result.StructuredContent!.Value.GetProperty("status").GetString());
    }

    [Fact]
    public async Task A_task_augmented_call_stays_working_until_the_desk_completes_the_deferral()
    {
        using var host = BridgeHost.Create(McpHarness.Settings());
        await using var app = await DeferringDeskAsync(host);
        await using var client = await McpHarness.ConnectModernClientAsync(host);

        var created = await client.CallToolAsTaskAsync(OrderCall());

        // The immediate reply is a task handle rather than a result: the call is accepted and
        // outstanding, because a human still has to press Approve.
        Assert.True(created.IsTask);
        Assert.Equal(McpTaskStatus.Working, created.TaskCreated!.Status);
        // The handle must tell the client how to wait as well as what to wait for: the
        // extension's server steps say to "respond with `resultType: "task"` and a `Task` object
        // containing a unique `taskId`, initial status, `ttlMs`, and `pollIntervalMs`"
        // (spec/mcp/2026-07-28 docs/extensions/tasks/overview.mdx). A missing interval leaves
        // every client to guess a cadence against a human approval that takes minutes.
        Assert.True(created.TaskCreated.PollIntervalMs is > 0, "the task handle carries no pollIntervalMs");
        Assert.True(created.TaskCreated.TimeToLive is { } ttl && ttl > TimeSpan.Zero, "the task handle carries no ttlMs");
        Assert.IsType<WorkingTaskResult>(await client.GetTaskAsync(created.TaskCreated.TaskId));

        // The completion frame is best-effort and uncorrelated with anything the client can see,
        // so it is re-published until it lands rather than fired once into a race: the bridge
        // registers the deferral only after the desk's PENDING_APPROVAL reply gets back to it,
        // and a frame that arrives first is dropped by design.
        await McpHarness.WaitUntilAsync(async () =>
        {
            app.CompleteTask("ORD-1", Filled);
            return (await client.GetTaskAsync(created.TaskCreated.TaskId)).Status == McpTaskStatus.Completed;
        }, "the task to complete once the desk approved");

        // "When the status reaches `completed`, the `result` field contains what the original
        // request would have returned synchronously" (spec/mcp/2026-07-28
        // docs/extensions/tasks/overview.mdx). So the terminal answer went through the same
        // outputSchema validation and the same structured/text rendering as a synchronous one —
        // the FILLED status, not the pending one the desk answered with first.
        var completed = Assert.IsType<CompletedTaskResult>(await client.GetTaskAsync(created.TaskCreated.TaskId));
        var terminal = JsonSerializer.Deserialize<CallToolResult>(completed.Result, McpJsonUtilities.DefaultOptions)!;
        Assert.NotEqual(true, terminal.IsError);
        Assert.Equal("FILLED", terminal.StructuredContent!.Value.GetProperty("status").GetString());
    }

    [Fact]
    public async Task A_completion_frame_from_another_app_cannot_settle_a_desks_task()
    {
        using var host = BridgeHost.Create(McpHarness.Settings());
        var ran = new DispatchLog();
        await using var app = await DeferringDeskAsync(host, ran);
        // Connected to the same bus but providing nothing — the shape of any other window on the
        // desktop, which is exactly who must not be able to speak for the trader.
        await using var impostor = await FakeApp.ConnectAsync(host, "fx-sales");
        await using var client = await McpHarness.ConnectModernClientAsync(host);

        var created = await client.CallToolAsTaskAsync(OrderCall());
        // The task body has reached the desk, so its PENDING reply — and the deferral the bridge
        // registers on receiving it — are at most a bus hop behind. Without this wait the forged
        // frames below could all land before there was a deferral to forge against.
        await BridgeHost.WaitUntilAsync(() => ran.Trader >= 1, "the desk to receive the raise");

        // The resolved payload BECOMES the task result an agent trusts, so completing another
        // app's deferral is forging a fill. Published repeatedly across the window so that frames
        // keep landing after the deferral is registered — otherwise a pass would only prove the
        // frames were early, not that they were refused.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
        while (DateTime.UtcNow < deadline)
        {
            impostor.CompleteTask("ORD-1", Filled, claimedAppId: app.AppId);
            Assert.Equal(McpTaskStatus.Working, (await client.GetTaskAsync(created.TaskCreated!.TaskId)).Status);
            await Task.Delay(50);
        }

        // And the task was genuinely completable all along — otherwise "still working" would be
        // evidence of a broken deferral path rather than of a refused forgery.
        await McpHarness.WaitUntilAsync(async () =>
        {
            app.CompleteTask("ORD-1", Filled);
            return (await client.GetTaskAsync(created.TaskCreated!.TaskId)).Status == McpTaskStatus.Completed;
        }, "the desk's own completion to settle the task");
    }

    [Fact]
    public async Task A_cancelled_task_stays_cancelled_when_a_late_completion_arrives()
    {
        using var host = BridgeHost.Create(McpHarness.Settings());
        var ran = new DispatchLog();
        await using var app = await DeferringDeskAsync(host, ran);
        await using var client = await McpHarness.ConnectModernClientAsync(host);

        var created = await client.CallToolAsTaskAsync(OrderCall());
        // Cancel only once the desk has actually been raised. The task body runs in the background
        // where the client cannot see it; on a two-core runner a cancel issued straight after
        // CallToolAsTaskAsync can trip the token before the raise ever left the bridge, and then
        // every "late completion" below is dropped for want of a deferral — a pass that proves
        // nothing. Waiting on the raise makes the completions genuinely late.
        await BridgeHost.WaitUntilAsync(() => ran.Trader >= 1, "the desk to receive the raise");
        await client.CancelTaskAsync(created.TaskCreated!.TaskId);
        Assert.IsType<CancelledTaskResult>(await client.GetTaskAsync(created.TaskCreated.TaskId));

        // The human at the desk knows nothing about tasks/cancel and may still press Approve.
        // Their decision lands in the blotter, as it always did — but it must not resurrect a task
        // the agent already withdrew, or the agent's own record of what it did becomes a lie.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
        while (DateTime.UtcNow < deadline)
        {
            app.CompleteTask("ORD-1", Filled);
            Assert.Equal(McpTaskStatus.Cancelled, (await client.GetTaskAsync(created.TaskCreated.TaskId)).Status);
            await Task.Delay(50);
        }
    }

    // ---- sampling, and what a stateless endpoint cannot do ----------------------

    [Fact]
    public async Task A_desk_that_asks_with_only_a_modern_client_attached_gets_an_honest_refusal()
    {
        using var host = BridgeHost.Create(McpHarness.Settings());
        await using var app = await FakeApp.ConnectAsync(host, "fx-trader");
        await app.RegisterAsync(Registrations.For(app, tools: [Registrations.OrderTool()]));

        // Declares sampling and means it — its handler below would answer. It still cannot be
        // reached: a desk-initiated request has no client request in flight to ride, and a
        // stateless endpoint has no way to originate one ("Unsolicited server-to-client messages
        // and all server-to-client requests are unsupported"). Sampling therefore survives only
        // on sessions, and this is the honest bound on the demo's inverted arrow.
        var sampled = 0;
        await using var client = await McpHarness.ConnectModernClientAsync(
            host,
            new ClientCapabilities { Sampling = new SamplingCapability() },
            new McpClientHandlers
            {
                SamplingHandler = (_, _, _) =>
                {
                    Interlocked.Increment(ref sampled);
                    return ValueTask.FromResult(new CreateMessageResult
                    {
                        Content = [new TextContentBlock { Text = "never reached" }],
                        Model = "test-model",
                        Role = Role.Assistant,
                    });
                },
            });

        var refusal = await Assert.ThrowsAsync<PlatformBusException>(() => app.RequestSamplingAsync(
            [new SamplingChatMessage { Role = "user", Text = "Summarise this blotter" }]));

        // NO_HANDLER, not TIMEOUT: the desk renders this in its own UI, and "nobody can serve
        // this" is a different instruction to a human than "it is taking a while".
        Assert.Equal(ErrorCodes.NoHandler, refusal.Code);
        Assert.Contains("sampling", refusal.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, Volatile.Read(ref sampled));
    }

    [Fact]
    public async Task A_legacy_session_still_answers_sampling_while_a_modern_client_is_attached()
    {
        using var host = BridgeHost.Create(McpHarness.Settings());
        await using var app = await FakeApp.ConnectAsync(host, "fx-trader");
        await app.RegisterAsync(Registrations.For(app, tools: [Registrations.OrderTool()]));

        CreateMessageRequestParams? sampled = null;
        await using var legacy = await McpHarness.ConnectClientAsync(
            host,
            new ClientCapabilities { Sampling = new SamplingCapability() },
            new McpClientHandlers
            {
                SamplingHandler = (request, _, _) =>
                {
                    sampled = request;
                    return ValueTask.FromResult(new CreateMessageResult
                    {
                        Content = [new TextContentBlock { Text = "Two EURUSD orders, both pending." }],
                        Model = "test-model",
                        Role = Role.Assistant,
                        StopReason = "endTurn",
                    });
                },
            });

        // A modern client on the same endpoint, doing modern-client things, connecting and
        // calling AFTER the session that has to answer. Hybrid mode is the whole reason to assert
        // this: the two halves of the endpoint share one broker and one session registry, and
        // "sampling still works" is exactly the kind of claim that quietly stops being true when
        // a second population of clients arrives beside the first.
        await using var modern = await McpHarness.ConnectModernClientAsync(host);
        await modern.ListToolsAsync();
        await modern.ListToolsAsync();

        var completion = await app.RequestSamplingAsync(
            [new SamplingChatMessage { Role = "user", Text = "Summarise this blotter: ORD-1 EURUSD BUY" }]);

        Assert.NotNull(sampled);
        Assert.Equal("Two EURUSD orders, both pending.", completion.Text);
        Assert.Equal("test-model", completion.Model);
    }

    // ---- readiness -------------------------------------------------------------

    [Fact]
    public async Task A_modern_clients_calls_leave_no_session_behind_them()
    {
        using var host = BridgeHost.Create(McpHarness.Settings());
        await using var app = await FakeApp.ConnectAsync(host, "fx-trader");
        app.ServeIntent(Registrations.CreateOrderIntent, _ => Pending);
        app.HostChannel(Registrations.BlotterChannel, () => new { orders = Array.Empty<object>() });
        await app.RegisterAsync(Registrations.For(app, tools: [Registrations.OrderTool()], resources: [Registrations.Blotter]));

        await using var client = await McpHarness.ConnectModernClientAsync(host);
        await client.ListToolsAsync();
        await client.CallToolAsync(Registrations.CreateOrderTool, OrderArgs());
        await client.ReadResourceAsync(Registrations.BlotterUri);
        await client.ListResourcesAsync();

        // The bridge runs its session hook once per REQUEST for this client, and everything that
        // hook creates is keyed by a session id it does not have: the notification audience, the
        // per-session log level, the subscription owner, this count. Registering one anyway would
        // be invisible in every other test in this file and would show up in production as a
        // readiness number that only ever climbs — an operator's one honest answer to "is my agent
        // attached?" turned into a lie by the clients that are not.
        Assert.Equal(0, await McpHarness.McpSessionsAsync(host));
    }
}
