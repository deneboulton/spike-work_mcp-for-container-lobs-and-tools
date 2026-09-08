using System.Collections.Concurrent;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Microsoft.Extensions.DependencyInjection;
using Platform.Core.Protocol;
using Platform.Core.Registry;

namespace Platform.Server.Tests;

/// <summary>
/// The parts of the MCP surface where the server does something other than answer: it narrates
/// (logging), it asks the human (elicitation), it holds a call open across a human decision
/// (tasks), and it turns the arrow around entirely (sampling).
///
/// Every one of these is capability-gated, and the gate is the behaviour: a client that did not
/// declare elicitation must get a deterministic, machine-readable refusal rather than a hung
/// call, and a desk with no sampling-capable client must get an honest error rather than a
/// timeout. Those degradations only exist at the seam between the SDK's view of a session and
/// ours, which is precisely the code no unit suite in this repo can reach.
///
/// <para>Every test here runs on a client pinned to <b>2025-11-25</b> — a real session, with the
/// server able to call back into it. That is what makes this file the compatibility half of the
/// gate: elicitation now travels as a multi-round-trip request internally (SEP-2322) and the SDK
/// resolves it back into a genuine <c>elicitation/create</c> for these clients, so every
/// assertion below is unchanged from before that migration and must stay so. What a modern
/// client sees instead is <see cref="McpModernEraTests"/>.</para>
/// </summary>
public sealed class McpInteractionTests
{
    private static readonly JsonElement Pending = McpHarness.Json("""{ "orderId": "ORD-1", "status": "PENDING_APPROVAL" }""");
    private static readonly JsonElement Filled = McpHarness.Json("""{ "orderId": "ORD-1", "status": "FILLED" }""");

    private static Dictionary<string, object?> OrderArgs(string? targetAppId = null)
    {
        var args = new Dictionary<string, object?>
        {
            ["pair"] = "EURUSD",
            ["side"] = "BUY",
            ["notional"] = 1_000_000,
        };
        if (targetAppId is not null) args["targetAppId"] = targetAppId;
        return args;
    }

    // ---- logging ---------------------------------------------------------------

    [Fact]
    public async Task The_logging_channel_is_quiet_until_a_client_turns_it_up()
    {
        using var host = BridgeHost.Create(McpHarness.Settings());
        await using var client = await McpHarness.ConnectClientAsync(host);
        var messages = new ConcurrentQueue<(string Logger, string Text)>();
        await using var _ = client.RegisterNotificationHandler(
            NotificationMethods.LoggingMessageNotification,
            (notification, _) =>
            {
                var logger = notification.Params?["logger"]?.GetValue<string>() ?? "";
                messages.Enqueue((logger, notification.Params?["data"]?.ToJsonString() ?? ""));
                return ValueTask.CompletedTask;
            });

        // A registration is an Info-level lifecycle event, and the default session level is
        // `warning` by design: an agent that never asked for the hop story must not have its
        // context filled with one. This is the half of the logging feature that is easiest to
        // regress, because the failure mode is "more information", which nobody reports.
        await using var quiet = await FakeApp.ConnectAsync(host, "fx-sales");
        await quiet.RegisterAsync(Registrations.For(quiet, tools: [Registrations.QuoteToolFor("fx-sales")]));
        await McpHarness.StaysFalseAsync(() => !messages.IsEmpty, "a notifications/message at the default level");

        await client.SetLoggingLevelAsync(LoggingLevel.Info);

        await using var loud = await FakeApp.ConnectAsync(host, "fx-trader");
        await loud.RegisterAsync(Registrations.For(loud, tools: [Registrations.OrderTool()]));
        await BridgeHost.WaitUntilAsync(
            () => messages.Any(m => m.Logger == "bridge.registry" && m.Text.Contains("fx-trader", StringComparison.Ordinal)),
            "a bridge.registry notifications/message naming the app that registered");
    }

    // ---- elicitation -----------------------------------------------------------

    /// <summary>
    /// Two desks providing the SAME tool name — the state that makes a call ambiguous, and the
    /// only reason the bridge ever needs to ask a human anything.
    /// </summary>
    /// <summary>
    /// One live desk and one CLOSED one the launch directory vouches for (the test plays kernel),
    /// so that a pick of the closed desk is followed by a launch-consent question — two rounds
    /// of the same call, which on a session the SDK turns into two `elicitation/create` requests.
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
    public async Task Picking_a_closed_desk_asks_for_launch_consent_as_a_second_elicitation_on_the_session()
    {
        using var host = BridgeHost.Create(McpHarness.Settings());
        var (trader, ran) = await LiveTraderAndClosedSalesAsync(host);
        await using var _t = trader;

        var prompts = new List<string>();
        await using var client = await McpHarness.ConnectClientAsync(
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

        // The same gate serves a session: each round the SDK resolves into one real
        // elicitation/create and re-runs the handler with the answer, and the answers already
        // given ride the bridge's own state between rounds. Two questions, in order, once each.
        string[] asked;
        lock (prompts) asked = [.. prompts];
        Assert.Equal(2, asked.Length);
        Assert.Contains("Which should handle this call?", asked[0], StringComparison.Ordinal);
        Assert.Contains("'fx-sales' isn't running. Launch it", asked[1], StringComparison.Ordinal);

        // Dispatched at the closed desk, where nothing listens in this topology: a timeout error,
        // not a re-ask, and never a ticket on the live desk the user did not pick.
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

    /// <summary>
    /// Which desk actually got the raise. The counters are the only witness to routing: a client
    /// sees one result either way, so "the right desk ran and the other did not" cannot be
    /// asserted from the MCP side at all.
    /// </summary>
    private sealed class DispatchLog
    {
        private int _trader;
        private int _sales;
        public void RecordTrader() => Interlocked.Increment(ref _trader);
        public void RecordSales() => Interlocked.Increment(ref _sales);
        public int Trader => Volatile.Read(ref _trader);
        public int Sales => Volatile.Read(ref _sales);
    }

    [Fact]
    public async Task An_ambiguous_call_asks_an_elicitation_capable_client_to_pick_and_routes_to_its_answer()
    {
        using var host = BridgeHost.Create(McpHarness.Settings());
        var (trader, sales, ran) = await TwoProvidersAsync(host);
        await using var _t = trader;
        await using var _s = sales;

        ElicitRequestParams? asked = null;
        await using var client = await McpHarness.ConnectClientAsync(
            host,
            new ClientCapabilities { Elicitation = new ElicitationCapability() },
            new McpClientHandlers
            {
                ElicitationHandler = (request, _) =>
                {
                    asked = request;
                    return ValueTask.FromResult(new ElicitResult
                    {
                        Action = "accept",
                        Content = new Dictionary<string, JsonElement> { ["target"] = McpHarness.Json("\"fx-sales\"") },
                    });
                },
            });

        var result = await client.CallToolAsync(Registrations.CreateOrderTool, OrderArgs());

        // The shape matters as much as the fact: SEP-1330's titled single-select is what makes a
        // client render a labelled dropdown rather than a free-text box, and `const` carries the
        // appId the bridge routes on while `title` carries the string a human reads. Get that
        // pairing wrong and the dialog looks right while routing to nothing.
        Assert.NotNull(asked);
        var schema = asked.RequestedSchema;
        Assert.NotNull(schema);
        var property = Assert.Single(schema.Properties);
        var select = Assert.IsType<ElicitRequestParams.TitledSingleSelectEnumSchema>(property.Value);
        Assert.Equal("App", select.Title);
        var options = Assert.IsAssignableFrom<IReadOnlyList<ElicitRequestParams.EnumSchemaOption>>(select.OneOf);
        Assert.Equal(["fx-sales", "fx-trader"], options.Select(o => o.Const));
        Assert.All(options, option => Assert.False(string.IsNullOrWhiteSpace(option.Title)));
        // Required, so "accept with nothing chosen" is not a representable answer.
        Assert.Equal([property.Key], schema.Required);

        Assert.NotEqual(true, result.IsError);
        // The answer was ROUTED, not merely recorded. The desk the user did not choose must not
        // have a ticket on it — that is the entire user-visible consequence of getting this wrong.
        Assert.Equal(1, ran.Sales);
        Assert.Equal(0, ran.Trader);
    }

    [Fact]
    public async Task A_client_that_cannot_elicit_gets_the_candidate_list_instead_of_a_dialog()
    {
        using var host = BridgeHost.Create(McpHarness.Settings());
        var (trader, sales, ran) = await TwoProvidersAsync(host);
        await using var _t = trader;
        await using var _s = sales;

        // No elicitation capability: the gate must self-gate BEFORE touching the wire, because
        // the SDK's ElicitAsync throws for an unsupporting client — so the degradation is not a
        // caught exception, it is a decision made from the declared capabilities.
        await using var client = await McpHarness.ConnectClientAsync(host);
        var result = await client.CallToolAsync(Registrations.CreateOrderTool, OrderArgs());

        Assert.True(result.IsError);
        var text = McpHarness.TextOf(result);
        Assert.Contains("fx-trader", text, StringComparison.Ordinal);
        Assert.Contains("fx-sales", text, StringComparison.Ordinal);
        // Deterministic and machine-readable: a headless agent has to be able to retry correctly
        // from the error alone, which means being told the argument name, not just the problem.
        Assert.Contains("targetAppId", text, StringComparison.Ordinal);
        Assert.Equal(0, ran.Sales);
        Assert.Equal(0, ran.Trader);
    }

    [Fact]
    public async Task Declining_the_pick_is_a_clean_error_and_nothing_is_dispatched()
    {
        using var host = BridgeHost.Create(McpHarness.Settings());
        var (trader, sales, ran) = await TwoProvidersAsync(host);
        await using var _t = trader;
        await using var _s = sales;

        await using var client = await McpHarness.ConnectClientAsync(
            host,
            new ClientCapabilities { Elicitation = new ElicitationCapability() },
            new McpClientHandlers
            {
                ElicitationHandler = (_, _) => ValueTask.FromResult(new ElicitResult { Action = "decline" }),
            });

        var result = await client.CallToolAsync(Registrations.CreateOrderTool, OrderArgs());

        // A decline is a final answer to this call — not a failure to retry blindly, and never a
        // reason to pick a desk on the user's behalf. What the bridge must NOT do is attribute it
        // to the person: a client with no way to render the question answers `decline` too, and
        // the wire cannot tell the two apart.
        Assert.True(result.IsError);
        var declineText = McpHarness.TextOf(result);
        Assert.Contains("declined", declineText, StringComparison.Ordinal);
        Assert.DoesNotContain("the user declined", declineText, StringComparison.Ordinal);
        Assert.Contains("targetAppId", declineText, StringComparison.Ordinal);
        Assert.Equal(0, ran.Sales);
        Assert.Equal(0, ran.Trader);
    }

    // ---- tasks -----------------------------------------------------------------

    /// <summary>
    /// A desk that answers "pending now, terminal result later", keyed by an order id it mints.
    /// <paramref name="ran"/> records each raise the desk receives — the only observable fact
    /// that the task body reached the desk at all, which the tests that race a cancel or a
    /// forgery against the deferral need before they can claim to have raced anything.
    /// </summary>
    private static async Task<FakeApp> DeferringDeskAsync(BridgeHost host, DispatchLog? ran = null)
    {
        var app = await FakeApp.ConnectAsync(host, "fx-trader");
        app.ServeIntent(Registrations.CreateOrderIntent, _ =>
        {
            ran?.RecordTrader();
            return new DeferredResultEnvelope
            {
                DeferralId = "ORD-1",
                Immediate = Pending,
            };
        });
        await app.RegisterAsync(Registrations.For(app, tools: [Registrations.OrderTool(withOutputSchema: true)]));
        return app;
    }

    [Fact]
    public async Task A_non_task_augmented_call_gets_the_immediate_value_synchronously()
    {
        using var host = BridgeHost.Create(McpHarness.Settings());
        await using var app = await DeferringDeskAsync(host);
        await using var client = await McpHarness.ConnectClientAsync(host);

        var result = await client.CallToolAsync(Registrations.CreateOrderTool, OrderArgs());

        // THE compatibility invariant of the whole tasks feature: a client that did not opt in
        // sees exactly what it saw before tasks existed — the pending value, now. On a session
        // that is EVERY call, because the tasks extension is declared per request under a
        // 2026-07-28 `_meta` and a 2025-11-25 client has nowhere to declare it: asking this
        // client's CallToolAsTaskAsync for a task gets an ordinary synchronous result back
        // (IsTask false), which is why the task lifecycle tests live in the modern-era file.
        Assert.NotEqual(true, result.IsError);
        Assert.Equal("PENDING_APPROVAL", result.StructuredContent!.Value.GetProperty("status").GetString());
    }

    // ---- sampling --------------------------------------------------------------

    [Fact]
    public async Task A_desk_can_reach_the_connected_clients_model_through_the_bridge()
    {
        using var host = BridgeHost.Create(McpHarness.Settings());
        await using var app = await FakeApp.ConnectAsync(host, "fx-trader");
        await app.RegisterAsync(Registrations.For(app, tools: [Registrations.OrderTool()]));

        CreateMessageRequestParams? sampled = null;
        await using var client = await McpHarness.ConnectClientAsync(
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

        var completion = await app.RequestSamplingAsync(
            [new SamplingChatMessage { Role = "user", Text = "Summarise this blotter: ORD-1 EURUSD BUY" }],
            systemPrompt: "You are an FX desk assistant.");

        // The arrow inverted: the request originated in a desk window, crossed the bus, and was
        // answered by the AGENT's model. Nothing else in this bridge flows that way, and the
        // whole path exists only in the assembled host — there is no unit that can hold both ends.
        Assert.NotNull(sampled);
        Assert.Contains("ORD-1", string.Concat(sampled!.Messages.SelectMany(m => m.Content.OfType<TextContentBlock>()).Select(b => b.Text)), StringComparison.Ordinal);
        Assert.Equal("You are an FX desk assistant.", sampled.SystemPrompt);
        Assert.Equal("Two EURUSD orders, both pending.", completion.Text);
        Assert.Equal("test-model", completion.Model);
    }

    [Fact]
    public async Task A_desk_that_asks_with_no_sampling_capable_client_gets_an_honest_refusal()
    {
        using var host = BridgeHost.Create(McpHarness.Settings());
        await using var app = await FakeApp.ConnectAsync(host, "fx-trader");
        await app.RegisterAsync(Registrations.For(app, tools: [Registrations.OrderTool()]));

        // Connected, but not sampling-capable — the interesting case, and the one a "is anyone
        // there?" check would get wrong. There IS a session; it just has no model to offer.
        await using var client = await McpHarness.ConnectClientAsync(host);

        var refusal = await Assert.ThrowsAsync<PlatformBusException>(() => app.RequestSamplingAsync(
            [new SamplingChatMessage { Role = "user", Text = "Summarise this blotter" }]));

        // NO_HANDLER, not TIMEOUT: the desk renders this in its own UI, and "nobody can serve
        // this" is a different instruction to a human than "it is taking a while".
        Assert.Equal(ErrorCodes.NoHandler, refusal.Code);
        Assert.Contains("sampling", refusal.Message, StringComparison.OrdinalIgnoreCase);
    }

    // ---- readiness -------------------------------------------------------------

    [Fact]
    public async Task Readyz_counts_the_mcp_sessions_that_are_actually_connected()
    {
        using var host = BridgeHost.Create(McpHarness.Settings());
        Assert.Equal(0, await McpHarness.McpSessionsAsync(host));

        await using var client = await McpHarness.ConnectClientAsync(host);
        // The one operational fact about this surface an operator cannot get anywhere else: the
        // route is mapped whether or not anyone dialled in, so "is my agent attached?" is only
        // answerable from the session count. (The `mcpLimits` keys beside it are ReadinessTests'.)
        Assert.Equal(1, await McpHarness.McpSessionsAsync(host));
    }
}
