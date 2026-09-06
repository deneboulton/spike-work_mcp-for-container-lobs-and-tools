using System.Collections.Concurrent;
using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Platform.Core.Protocol;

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
/// ours, which is precisely the code no unit suite in this repo can reach — and precisely the
/// code the final 2026-07-28 revision reshapes (SEP-2322 turns both elicitation and sampling
/// into multi-round-trip requests, SEP-2663 moves tasks to an extension). These tests are what
/// that migration will be graded against.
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

        // "The user said no" is a legitimate, final answer to a tool call — not a failure to be
        // retried, and certainly not a reason to pick a desk on the user's behalf.
        Assert.True(result.IsError);
        Assert.Contains("declined", McpHarness.TextOf(result), StringComparison.Ordinal);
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
        // sees exactly what it saw before tasks existed — the pending value, now, and no task.
        Assert.NotEqual(true, result.IsError);
        Assert.Null(result.Task);
        Assert.Equal("PENDING_APPROVAL", result.StructuredContent!.Value.GetProperty("status").GetString());
    }

    [Fact]
    public async Task A_task_augmented_call_stays_working_until_the_desk_completes_the_deferral()
    {
        using var host = BridgeHost.Create(McpHarness.Settings());
        await using var app = await DeferringDeskAsync(host);
        await using var client = await McpHarness.ConnectClientAsync(host);

        var created = await client.CallToolAsTaskAsync(
            Registrations.CreateOrderTool, OrderArgs(), new McpTaskMetadata { TimeToLive = TimeSpan.FromMinutes(5) });

        // The immediate reply is the task itself: the call is accepted and outstanding, because
        // a human still has to press Approve. The tool surface here is fully dynamic, so this
        // lifecycle is driven by hand (McpTaskExecutor) — the SDK's automatic augmentation only
        // fires for statically registered tools and would have ignored the metadata entirely.
        Assert.Equal(McpTaskStatus.Working, created.Status);
        Assert.Equal(McpTaskStatus.Working, (await client.GetTaskAsync(created.TaskId)).Status);

        // The completion frame is best-effort and uncorrelated with anything the client can see,
        // so it is re-published until it lands rather than fired once into a race: the bridge
        // registers the deferral only after the desk's PENDING_APPROVAL reply gets back to it,
        // and a frame that arrives first is dropped by design.
        await McpHarness.WaitUntilAsync(async () =>
        {
            app.CompleteTask("ORD-1", Filled);
            return (await client.GetTaskAsync(created.TaskId)).Status == McpTaskStatus.Completed;
        }, "the task to complete once the desk approved");

        var payload = await client.GetTaskResultAsync(created.TaskId);
        var terminal = JsonSerializer.Deserialize<CallToolResult>(payload, McpJsonUtilities.DefaultOptions)!;
        // tasks/result carries a whole CallToolResult, so the terminal answer went through the
        // same outputSchema validation and the same structured/text rendering as a synchronous
        // one — a client must not have to treat a task's result as a lesser kind of result.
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
        await using var client = await McpHarness.ConnectClientAsync(host);

        var created = await client.CallToolAsTaskAsync(
            Registrations.CreateOrderTool, OrderArgs(), new McpTaskMetadata { TimeToLive = TimeSpan.FromMinutes(5) });
        // The task body has reached the desk, so its PENDING reply — and the deferral the bridge
        // registers on receiving it — are at most a bus hop behind. Without this wait the forged
        // frames below could all land before there was a deferral to forge against.
        await BridgeHost.WaitUntilAsync(() => ran.Trader >= 1, "the desk to receive the raise");

        // The resolved payload BECOMES the task result an agent trusts, so completing another
        // app's deferral is forging a fill. Published repeatedly across the window so that
        // frames keep landing after the deferral is registered — otherwise a pass would only
        // prove the frames were early, not that they were refused.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
        while (DateTime.UtcNow < deadline)
        {
            impostor.CompleteTask("ORD-1", Filled, claimedAppId: app.AppId);
            Assert.Equal(McpTaskStatus.Working, (await client.GetTaskAsync(created.TaskId)).Status);
            await Task.Delay(50);
        }

        // And the task was genuinely completable all along — otherwise "still working" would be
        // evidence of a broken deferral path rather than of a refused forgery.
        await McpHarness.WaitUntilAsync(async () =>
        {
            app.CompleteTask("ORD-1", Filled);
            return (await client.GetTaskAsync(created.TaskId)).Status == McpTaskStatus.Completed;
        }, "the desk's own completion to settle the task");
    }

    [Fact]
    public async Task A_cancelled_task_stays_cancelled_when_a_late_completion_arrives()
    {
        using var host = BridgeHost.Create(McpHarness.Settings());
        var ran = new DispatchLog();
        await using var app = await DeferringDeskAsync(host, ran);
        await using var client = await McpHarness.ConnectClientAsync(host);

        var created = await client.CallToolAsTaskAsync(
            Registrations.CreateOrderTool, OrderArgs(), new McpTaskMetadata { TimeToLive = TimeSpan.FromMinutes(5) });
        // Cancel only once the desk has actually been raised. The task body runs on a background
        // pump the client cannot see; on a two-core runner a cancel issued straight after
        // CallToolAsTaskAsync can trip the token before the raise ever left the bridge, and
        // then every "late completion" below is dropped for want of a deferral — a pass that
        // proves nothing. Waiting on the raise makes the completions genuinely late.
        await BridgeHost.WaitUntilAsync(() => ran.Trader >= 1, "the desk to receive the raise");
        var cancelled = await client.CancelTaskAsync(created.TaskId);
        Assert.Equal(McpTaskStatus.Cancelled, cancelled.Status);

        // The human at the desk knows nothing about tasks/cancel and may still press Approve.
        // Their decision lands in the blotter, as it always did — but it must not resurrect a
        // task the agent already withdrew, or the agent's own record of what it did becomes a lie.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(2);
        while (DateTime.UtcNow < deadline)
        {
            app.CompleteTask("ORD-1", Filled);
            Assert.Equal(McpTaskStatus.Cancelled, (await client.GetTaskAsync(created.TaskId)).Status);
            await Task.Delay(50);
        }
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
