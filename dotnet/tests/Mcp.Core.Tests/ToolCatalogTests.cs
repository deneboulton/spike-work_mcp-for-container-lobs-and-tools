using System.Text.Json;
using Mcp.Core.Bridge;
using Microsoft.Extensions.Logging.Abstractions;
using Platform.Core.Bridge;
using Platform.Core.Bus;
using Platform.Core.Protocol;
using Platform.Core.Registry;
using static Platform.Core.Tests.TestHelpers;

namespace Mcp.Core.Tests;

public class ToolCatalogTests
{
    private static readonly BridgeOptions Options = new() { DefaultToolTimeoutMs = 500 };

    private static (CapabilityRegistry registry, LaunchDirectory launchables, Func<BusConnection, ToolCatalog> catalogFor) Fixture()
    {
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        var launchables = new LaunchDirectory();
        return (registry, launchables, bus => new ToolCatalog(new ProviderResolver(registry, launchables, Options), new DirectInvocationDispatcher(bus), Options, NullLogger<ToolCatalog>.Instance));
    }

    private static Dictionary<string, JsonElement> Args(string json) =>
        JsonDocument.Parse(json).RootElement.EnumerateObject()
            .ToDictionary(p => p.Name, p => p.Value.Clone());

    [Fact]
    public async Task Lists_registered_tools_with_their_schemas()
    {
        var hub = NewHub();
        await using var bus = await ConnectAsync(hub, "mcp-bridge");
        var (registry, _, catalogFor) = Fixture();
        registry.Register(FxTraderRegistration(), "s1");

        var tools = catalogFor(bus).List();

        Assert.Equal(["create-fx-order", "get-fx-quote"], tools.Select(t => t.Name));
        Assert.Equal("object", tools[0].InputSchema.GetProperty("type").GetString());
    }

    [Fact]
    public async Task Intent_bound_call_raises_the_intent_and_returns_the_resolution()
    {
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        await using var appBus = await ConnectAsync(hub, "fx-trader");
        var (registry, _, catalogFor) = Fixture();
        registry.Register(FxTraderRegistration(), "s1");

        Envelope? received = null;
        appBus.HandleRequests(Topics.Intent("CreateFxOrder"), (env, _) =>
        {
            received = env;
            return ValueTask.FromResult<object?>(new { orderId = "ORD-1", status = "PENDING_APPROVAL" });
        });

        var outcome = await catalogFor(bridgeBus).CallAsync(
            "create-fx-order",
            Args("""{ "pair": "EURUSD", "side": "BUY", "notional": 1000000 }"""),
            progress: null, NullInteractionGate.Instance,
            CancellationToken.None);

        Assert.False(outcome.IsError);
        Assert.Equal("ORD-1", outcome.Structured!.Value.GetProperty("orderId").GetString());

        // The intent payload carried an FDC3-style context stamped with the registered type.
        var raise = PlatformJson.Deserialize<IntentRaiseMessage>(received!.Payload)!;
        Assert.Equal("CreateFxOrder", raise.Intent);
        Assert.Equal("demo.fx.order", raise.Context.GetProperty("type").GetString());
        Assert.Equal("EURUSD", raise.Context.GetProperty("pair").GetString());
        Assert.Equal("fx-trader", raise.Target!.AppId);
    }

    [Fact]
    public async Task Arguments_are_validated_against_the_registered_schema_before_any_intent_fires()
    {
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        var (registry, _, catalogFor) = Fixture();
        registry.Register(FxTraderRegistration(), "s1");

        var outcome = await catalogFor(bridgeBus).CallAsync(
            "create-fx-order",
            Args("""{ "pair": "EURUSD", "side": "LONG", "notional": "big" }"""),
            progress: null, NullInteractionGate.Instance,
            CancellationToken.None);

        Assert.True(outcome.IsError);
        Assert.Contains("schema", outcome.Text);
    }

    [Fact]
    public async Task Calling_a_tool_whose_app_never_answers_reports_a_timeout()
    {
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        var (registry, _, catalogFor) = Fixture();
        registry.Register(FxTraderRegistration(), "s1"); // registered but no live handler

        var outcome = await catalogFor(bridgeBus).CallAsync(
            "create-fx-order",
            Args("""{ "pair": "EURUSD", "side": "BUY", "notional": 5 }"""),
            progress: null, NullInteractionGate.Instance,
            CancellationToken.None);

        Assert.True(outcome.IsError);
        Assert.Contains("did not answer", outcome.Text);
    }

    [Fact]
    public async Task Unknown_tools_report_a_useful_error()
    {
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        var (_, _, catalogFor) = Fixture();

        var outcome = await catalogFor(bridgeBus).CallAsync("nope", null, progress: null, NullInteractionGate.Instance, CancellationToken.None);
        Assert.True(outcome.IsError);
        Assert.Contains("unknown tool", outcome.Text);
    }

    [Fact]
    public async Task Multi_provider_tools_gain_targetAppId_and_require_disambiguation()
    {
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        await using var salesBus = await ConnectAsync(hub, "fx-sales");
        var (registry, _, catalogFor) = Fixture();
        registry.Register(FxTraderRegistration("inst-t", "fx-trader"), "s1");
        registry.Register(FxTraderRegistration("inst-s", "fx-sales") with { AppTitle = "FX Sales" }, "s1");
        var catalog = catalogFor(bridgeBus);

        // Listing: one tool, schema now offers targetAppId with both apps.
        var tool = catalog.List().Single(t => t.Name == "create-fx-order");
        var targetProp = tool.InputSchema.GetProperty("properties").GetProperty(ToolCatalog.TargetAppIdArg);
        Assert.Equal(
            ["fx-sales", "fx-trader"],
            targetProp.GetProperty("enum").EnumerateArray().Select(e => e.GetString()).Order());

        // Ambiguous call fails fast with candidates.
        var ambiguous = await catalog.CallAsync(
            "create-fx-order",
            Args("""{ "pair": "EURUSD", "side": "BUY", "notional": 5 }"""),
            progress: null, NullInteractionGate.Instance,
            CancellationToken.None);
        Assert.True(ambiguous.IsError);
        Assert.Contains("fx-sales", ambiguous.Text);
        Assert.Contains("targetAppId", ambiguous.Text);

        // Targeted call routes to the chosen app only.
        salesBus.HandleRequests(Topics.Intent("CreateFxOrder"), (env, _) =>
        {
            var raise = PlatformJson.Deserialize<IntentRaiseMessage>(env.Payload)!;
            return raise.Target?.AppId != "fx-sales"
                ? ValueTask.FromResult<object?>(IgnoreRequest.Instance)
                : ValueTask.FromResult<object?>(new { handledBy = "fx-sales" });
        });

        var targeted = await catalog.CallAsync(
            "create-fx-order",
            Args("""{ "pair": "EURUSD", "side": "BUY", "notional": 5, "targetAppId": "fx-sales" }"""),
            progress: null, NullInteractionGate.Instance,
            CancellationToken.None);
        Assert.False(targeted.IsError);
        Assert.Equal("fx-sales", targeted.Structured!.Value.GetProperty("handledBy").GetString());
    }

    [Fact]
    public async Task Responses_violating_the_registered_outputSchema_are_rejected_at_the_bridge()
    {
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        await using var appBus = await ConnectAsync(hub, "fx-trader");
        var (registry, _, catalogFor) = Fixture();

        var registration = FxTraderRegistration();
        registration = registration with
        {
            Tools =
            [
                registration.Tools[0] with
                {
                    OutputSchema = JsonOf("""
                        { "type": "object",
                          "properties": { "orderId": { "type": "string" }, "status": { "enum": ["PENDING_APPROVAL"] } },
                          "required": ["orderId", "status"] }
                        """),
                },
            ],
        };
        registry.Register(registration, "s1");

        // The app answers, but breaks its own declared contract.
        appBus.HandleRequests(Topics.Intent("CreateFxOrder"), (_, _) =>
            ValueTask.FromResult<object?>(new { orderId = 123, status = "WAT" }));

        var outcome = await catalogFor(bridgeBus).CallAsync(
            "create-fx-order",
            Args("""{ "pair": "EURUSD", "side": "BUY", "notional": 5 }"""),
            progress: null, NullInteractionGate.Instance,
            CancellationToken.None);

        Assert.True(outcome.IsError);
        Assert.Contains("outputSchema", outcome.Text);
    }

    [Fact]
    public async Task Request_bound_tools_round_trip_to_the_app_handler()
    {
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        await using var appBus = await ConnectAsync(hub, "fx-trader");
        var (registry, _, catalogFor) = Fixture();
        registry.Register(FxTraderRegistration(), "s1");

        appBus.HandleRequests("platform/tools/fx-trader/get-fx-quote", (env, _) =>
            ValueTask.FromResult<object?>(new { pair = "EURUSD", bid = 1.0841, ask = 1.0843 }));

        var outcome = await catalogFor(bridgeBus).CallAsync(
            "get-fx-quote", Args("""{ "pair": "EURUSD" }"""), progress: null, NullInteractionGate.Instance, CancellationToken.None);

        Assert.False(outcome.IsError);
        Assert.Equal(1.0841, outcome.Structured!.Value.GetProperty("bid").GetDouble());
    }

    // -------------------------------------------------- launchable (latent) targets

    private sealed class RecordingDispatcher : IInvocationDispatcher
    {
        public ResolvedInvocation? Last;
        public JsonElement Result = JsonDocument.Parse("""{ "status": "QUOTED" }""").RootElement;

        public Task<JsonElement> DispatchAsync(ResolvedInvocation invocation, IProgress<InvocationProgress>? progress, CancellationToken ct)
        {
            Last = invocation;
            return Task.FromResult(Result);
        }
    }

    [Fact]
    public void Launchable_apps_join_the_targetAppId_enum_of_a_live_tool()
    {
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        var launchables = new LaunchDirectory();
        var catalog = new ToolCatalog(new ProviderResolver(registry, launchables, Options), new RecordingDispatcher(), Options, NullLogger<ToolCatalog>.Instance);
        registry.Register(FxTraderRegistration("inst-t", "fx-trader"), "s1");
        launchables.Set([new LaunchableApp { AppId = "fx-sales", Title = "FX Sales", Intents = ["CreateFxOrder"] }]);

        var tool = catalog.List().Single(t => t.Name == "create-fx-order");

        var targetProp = tool.InputSchema.GetProperty("properties").GetProperty(ToolCatalog.TargetAppIdArg);
        Assert.Equal(
            ["fx-sales", "fx-trader"],
            targetProp.GetProperty("enum").EnumerateArray().Select(e => e.GetString()).Order());
        Assert.Contains("launched on demand", tool.Description);
        // But a launchable app never creates a tool of its own: no live provider, no
        // schema, no surface — only the declared intent's live tools gain the target.
        Assert.DoesNotContain(catalog.List(), t => t.Name != "create-fx-order" && t.Description.Contains("fx-sales"));
    }

    [Fact]
    public async Task Targeting_a_launchable_app_dispatches_with_no_instance_and_the_primary_contract()
    {
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        var launchables = new LaunchDirectory();
        var dispatcher = new RecordingDispatcher();
        var catalog = new ToolCatalog(new ProviderResolver(registry, launchables, Options), dispatcher, Options, NullLogger<ToolCatalog>.Instance);
        registry.Register(FxTraderRegistration("inst-t", "fx-trader"), "s1");
        launchables.Set([new LaunchableApp { AppId = "fx-sales", Intents = ["CreateFxOrder"] }]);

        var outcome = await catalog.CallAsync(
            "create-fx-order",
            Args("""{ "pair": "GBPUSD", "side": "SELL", "notional": 5, "targetAppId": "fx-sales" }"""),
            progress: null, NullInteractionGate.Instance,
            CancellationToken.None);

        Assert.False(outcome.IsError);
        Assert.Equal("fx-sales", dispatcher.Last!.TargetAppId);
        Assert.Null(dispatcher.Last.TargetInstanceId); // "not running — launch me"
        Assert.Equal("CreateFxOrder", dispatcher.Last.Binding.Intent); // borrowed from the live primary
        // Arguments were still validated against the live provider's schema first.
        Assert.Equal("GBPUSD", dispatcher.Last.Arguments.GetProperty("pair").GetString());
    }

    [Fact]
    public async Task Direct_topology_refuses_launch_targets_with_a_clear_error()
    {
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        var (registry, launchables, catalogFor) = Fixture();
        registry.Register(FxTraderRegistration("inst-t", "fx-trader"), "s1");
        launchables.Set([new LaunchableApp { AppId = "fx-sales", Intents = ["CreateFxOrder"] }]);

        var outcome = await catalogFor(bridgeBus).CallAsync(
            "create-fx-order",
            Args("""{ "pair": "GBPUSD", "side": "SELL", "notional": 5, "targetAppId": "fx-sales" }"""),
            progress: null, NullInteractionGate.Instance,
            CancellationToken.None);

        Assert.True(outcome.IsError);
        Assert.Contains("kernel topology", outcome.Text);
    }

    // ------------------------------------------------------ annotations + icons

    private sealed class CannedDispatcher(JsonElement result) : IInvocationDispatcher
    {
        public Task<JsonElement> DispatchAsync(ResolvedInvocation invocation, IProgress<InvocationProgress>? progress, CancellationToken ct) =>
            Task.FromResult(result);
    }

    private static CapabilityRegistration TraderWithAnnotationsAndIcons()
    {
        var reg = FxTraderRegistration("inst-t", "fx-trader");
        return reg with
        {
            Tools =
            [
                reg.Tools[0] with
                {
                    Annotations = new ToolAnnotations { ReadOnlyHint = false, DestructiveHint = false, IdempotentHint = false },
                    Icons = [new IconDefinition { Src = "trader-icon", MimeType = "image/svg+xml", Sizes = "48x48" }],
                },
                reg.Tools[1],
            ],
        };
    }

    [Fact]
    public void Annotations_and_icons_surface_on_the_built_tool()
    {
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        var launchables = new LaunchDirectory();
        var catalog = new ToolCatalog(new ProviderResolver(registry, launchables, Options), new RecordingDispatcher(), Options, NullLogger<ToolCatalog>.Instance);
        registry.Register(TraderWithAnnotationsAndIcons(), "s1");

        var tool = catalog.List().Single(t => t.Name == "create-fx-order");

        Assert.False(tool.Annotations!.ReadOnlyHint);
        Assert.False(tool.Annotations.IdempotentHint);
        var icon = Assert.Single(tool.Icons);
        Assert.Equal("trader-icon", icon.Src);
    }

    [Fact]
    public void Merged_tool_carries_primary_annotations_and_icons_from_live_and_launchable_desks()
    {
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        var launchables = new LaunchDirectory();
        var catalog = new ToolCatalog(new ProviderResolver(registry, launchables, Options), new RecordingDispatcher(), Options, NullLogger<ToolCatalog>.Instance);
        registry.Register(TraderWithAnnotationsAndIcons(), "s1");
        // fx-sales is only launchable (not running), yet its branding must still appear.
        launchables.Set([new LaunchableApp
        {
            AppId = "fx-sales",
            Intents = ["CreateFxOrder"],
            Icons = [new IconDefinition { Src = "sales-icon" }],
        }]);

        var tool = catalog.List().Single(t => t.Name == "create-fx-order");

        // Primary (fx-trader) owns the annotations; icons merge live + launchable.
        Assert.False(tool.Annotations!.ReadOnlyHint);
        Assert.Equal(["trader-icon", "sales-icon"], tool.Icons.Select(i => i.Src));
    }

    [Fact]
    public async Task A_handler_result_wrapper_surfaces_the_structured_result_and_resource_links()
    {
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        var launchables = new LaunchDirectory();
        // The app answered with a tool.result wrapper: structured payload + a blotter link.
        var wrapped = JsonOf("""
            {
              "type": "platform.toolResult",
              "structured": { "orderId": "ORD-1", "status": "PENDING_APPROVAL", "deskMessage": "ok" },
              "resourceLinks": [{ "uri": "fx://blotter", "name": "FX trade blotter", "mimeType": "application/json" }]
            }
            """);
        var catalog = new ToolCatalog(new ProviderResolver(registry, launchables, Options), new CannedDispatcher(wrapped), Options, NullLogger<ToolCatalog>.Instance);
        registry.Register(FxTraderRegistration(), "s1");

        var outcome = await catalog.CallAsync(
            "create-fx-order",
            Args("""{ "pair": "EURUSD", "side": "BUY", "notional": 5 }"""),
            progress: null, NullInteractionGate.Instance,
            CancellationToken.None);

        Assert.False(outcome.IsError);
        // structuredContent is the UNWRAPPED result, not the envelope.
        Assert.Equal("ORD-1", outcome.Structured!.Value.GetProperty("orderId").GetString());
        Assert.False(outcome.Structured.Value.TryGetProperty("resourceLinks", out _));
        var link = Assert.Single(outcome.ResourceLinks);
        Assert.Equal("fx://blotter", link.Uri);
        Assert.Equal("FX trade blotter", link.Name);
    }

    [Fact]
    public async Task A_wrapper_whose_structured_part_violates_the_outputSchema_is_rejected()
    {
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        var launchables = new LaunchDirectory();
        var registration = FxTraderRegistration();
        registration = registration with
        {
            Tools =
            [
                registration.Tools[0] with
                {
                    OutputSchema = JsonOf("""
                        { "type": "object", "properties": { "orderId": { "type": "string" } }, "required": ["orderId"] }
                        """),
                },
            ],
        };
        registry.Register(registration, "s1");
        // The wrapper's structured part is missing the required orderId — the bridge must
        // validate the STRUCTURED payload, not the envelope, and reject it.
        var wrapped = JsonOf("""
            { "type": "platform.toolResult", "structured": { "status": "PENDING_APPROVAL" },
              "resourceLinks": [{ "uri": "fx://blotter", "name": "blotter" }] }
            """);
        var catalog = new ToolCatalog(new ProviderResolver(registry, launchables, Options), new CannedDispatcher(wrapped), Options, NullLogger<ToolCatalog>.Instance);

        var outcome = await catalog.CallAsync(
            "create-fx-order",
            Args("""{ "pair": "EURUSD", "side": "BUY", "notional": 5 }"""),
            progress: null, NullInteractionGate.Instance,
            CancellationToken.None);

        Assert.True(outcome.IsError);
        Assert.Contains("outputSchema", outcome.Text);
    }

    [Fact]
    public async Task Unknown_targets_list_both_live_and_launchable_candidates()
    {
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        var launchables = new LaunchDirectory();
        var catalog = new ToolCatalog(new ProviderResolver(registry, launchables, Options), new RecordingDispatcher(), Options, NullLogger<ToolCatalog>.Instance);
        registry.Register(FxTraderRegistration("inst-t", "fx-trader"), "s1");
        launchables.Set([new LaunchableApp { AppId = "fx-sales", Intents = ["CreateFxOrder"] }]);

        var outcome = await catalog.CallAsync(
            "create-fx-order",
            Args("""{ "pair": "GBPUSD", "side": "SELL", "notional": 5, "targetAppId": "fx-mystery" }"""),
            progress: null, NullInteractionGate.Instance,
            CancellationToken.None);

        Assert.True(outcome.IsError);
        Assert.Contains("fx-trader (running)", outcome.Text);
        Assert.Contains("fx-sales (launchable)", outcome.Text);
    }

    // ------------------------------------------------------ deferred (task) results

    private static readonly JsonElement DeferredPendingApproval = JsonOf("""
        {
          "type": "platform.deferredResult",
          "deferralId": "ORD-1",
          "immediate": { "orderId": "ORD-1", "status": "PENDING_APPROVAL", "deskMessage": "populated" },
          "resourceLinks": [{ "uri": "fx://blotter", "name": "FX trade blotter", "mimeType": "application/json" }]
        }
        """);

    [Fact]
    public async Task Non_task_augmented_deferred_call_returns_the_immediate_value_synchronously()
    {
        // THE compatibility invariant: a client that did not opt into tasks must see today's
        // behaviour byte-for-byte — the immediate PENDING_APPROVAL plus the blotter link,
        // returned synchronously. The deferral is never registered; nothing is awaited.
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        var launchables = new LaunchDirectory();
        var deferrals = new DeferredInvocationRegistry();
        var catalog = new ToolCatalog(new ProviderResolver(registry, launchables, Options), new CannedDispatcher(DeferredPendingApproval), Options, NullLogger<ToolCatalog>.Instance, deferrals);
        registry.Register(FxTraderRegistration(), "s1");

        var outcome = await catalog.CallAsync(
            "create-fx-order",
            Args("""{ "pair": "EURUSD", "side": "BUY", "notional": 5 }"""),
            progress: null, NullInteractionGate.Instance, CancellationToken.None); // taskAugmented defaults false

        Assert.False(outcome.IsError);
        Assert.Equal("PENDING_APPROVAL", outcome.Structured!.Value.GetProperty("status").GetString());
        Assert.Equal("fx://blotter", Assert.Single(outcome.ResourceLinks).Uri);
    }

    [Fact]
    public async Task Task_augmented_deferred_call_awaits_and_returns_the_terminal_result()
    {
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        var launchables = new LaunchDirectory();
        var deferrals = new DeferredInvocationRegistry();
        var catalog = new ToolCatalog(new ProviderResolver(registry, launchables, Options), new CannedDispatcher(DeferredPendingApproval), Options, NullLogger<ToolCatalog>.Instance, deferrals);
        registry.Register(FxTraderRegistration(), "s1");

        var call = catalog.CallAsync(
            "create-fx-order",
            Args("""{ "pair": "EURUSD", "side": "BUY", "notional": 5 }"""),
            progress: null, NullInteractionGate.Instance, CancellationToken.None, taskAugmented: true);

        // The call is held open on the deferral (PENDING_APPROVAL is NOT the answer).
        var key = IDeferredInvocationRegistry.Key("fx-trader", "ORD-1");
        await Eventually(() => deferrals.TryResolve(key, JsonOf("""
            { "orderId": "ORD-1", "status": "FILLED", "deskMessage": "filled", "rate": 1.2345 }
            """)));

        var outcome = await call.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(outcome.IsError);
        Assert.Equal("FILLED", outcome.Structured!.Value.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Task_augmented_deferred_call_validates_the_terminal_against_the_outputSchema()
    {
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        var launchables = new LaunchDirectory();
        var deferrals = new DeferredInvocationRegistry();
        var registration = FxTraderRegistration();
        registration = registration with
        {
            Tools =
            [
                registration.Tools[0] with
                {
                    OutputSchema = JsonOf("""
                        { "type": "object", "properties": { "status": { "enum": ["FILLED", "REJECTED"] } }, "required": ["status"] }
                        """),
                },
                registration.Tools[1],
            ],
        };
        var catalog = new ToolCatalog(new ProviderResolver(registry, launchables, Options), new CannedDispatcher(DeferredPendingApproval), Options, NullLogger<ToolCatalog>.Instance, deferrals);
        registry.Register(registration, "s1");

        var call = catalog.CallAsync(
            "create-fx-order",
            Args("""{ "pair": "EURUSD", "side": "BUY", "notional": 5 }"""),
            progress: null, NullInteractionGate.Instance, CancellationToken.None, taskAugmented: true);

        // The trader's desk sends back a terminal result that violates the registered
        // outputSchema (a status the enum forbids) — the bridge must reject the TERMINAL,
        // just as it does the immediate/plain reply.
        var key = IDeferredInvocationRegistry.Key("fx-trader", "ORD-1");
        await Eventually(() => deferrals.TryResolve(key, JsonOf("""{ "status": "EXPLODED" }""")));

        var outcome = await call.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(outcome.IsError);
        Assert.Contains("outputSchema", outcome.Text);
    }

    [Fact]
    public async Task Task_augmented_deferred_call_fails_when_the_approval_window_lapses()
    {
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        var launchables = new LaunchDirectory();
        var deferrals = new DeferredInvocationRegistry();
        // A deliberately tiny approval window: nobody approves, so the task must fail.
        var options = Options with { TaskApprovalTimeoutMs = 1_000 };
        var catalog = new ToolCatalog(new ProviderResolver(registry, launchables, options), new CannedDispatcher(DeferredPendingApproval), options, NullLogger<ToolCatalog>.Instance, deferrals);
        registry.Register(FxTraderRegistration(), "s1");

        var outcome = await catalog.CallAsync(
            "create-fx-order",
            Args("""{ "pair": "EURUSD", "side": "BUY", "notional": 5 }"""),
            progress: null, NullInteractionGate.Instance, CancellationToken.None, taskAugmented: true);

        Assert.True(outcome.IsError);
        Assert.Contains("no decision arrived", outcome.Text);
        Assert.Equal("fx-trader", outcome.AnsweredBy);
    }

    [Fact]
    public async Task Task_augmented_deferred_call_propagates_cancellation_as_cancellation()
    {
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        var launchables = new LaunchDirectory();
        var deferrals = new DeferredInvocationRegistry();
        var catalog = new ToolCatalog(new ProviderResolver(registry, launchables, Options), new CannedDispatcher(DeferredPendingApproval), Options, NullLogger<ToolCatalog>.Instance, deferrals);
        registry.Register(FxTraderRegistration(), "s1");

        using var cts = new CancellationTokenSource();
        var call = catalog.CallAsync(
            "create-fx-order",
            Args("""{ "pair": "EURUSD", "side": "BUY", "notional": 5 }"""),
            progress: null, NullInteractionGate.Instance, cts.Token, taskAugmented: true);

        // A tasks/cancel trips the token: the wait must surface as an OperationCanceledException
        // (so the executor records Cancelled), NOT as a soft error outcome.
        cts.CancelAfter(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call.WaitAsync(TimeSpan.FromSeconds(2)));
    }
}
