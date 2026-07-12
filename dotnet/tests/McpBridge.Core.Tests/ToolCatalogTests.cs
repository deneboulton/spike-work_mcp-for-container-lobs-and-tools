using System.Text.Json;
using McpBridge.Core.Bridge;
using McpBridge.Core.Bus;
using McpBridge.Core.Protocol;
using McpBridge.Core.Registry;
using Microsoft.Extensions.Logging.Abstractions;
using static McpBridge.Core.Tests.TestHelpers;

namespace McpBridge.Core.Tests;

public class ToolCatalogTests
{
    private static readonly BridgeOptions Options = new() { DefaultToolTimeoutMs = 500 };

    private static (CapabilityRegistry registry, Func<BusConnection, ToolCatalog> catalogFor) Fixture()
    {
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        return (registry, bus => new ToolCatalog(registry, bus, Options, NullLogger<ToolCatalog>.Instance));
    }

    private static Dictionary<string, JsonElement> Args(string json) =>
        JsonDocument.Parse(json).RootElement.EnumerateObject()
            .ToDictionary(p => p.Name, p => p.Value.Clone());

    [Fact]
    public async Task Lists_registered_tools_with_their_schemas()
    {
        var hub = NewHub();
        await using var bus = await ConnectAsync(hub, "mcp-bridge");
        var (registry, catalogFor) = Fixture();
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
        var (registry, catalogFor) = Fixture();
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
        var (registry, catalogFor) = Fixture();
        registry.Register(FxTraderRegistration(), "s1");

        var outcome = await catalogFor(bridgeBus).CallAsync(
            "create-fx-order",
            Args("""{ "pair": "EURUSD", "side": "LONG", "notional": "big" }"""),
            CancellationToken.None);

        Assert.True(outcome.IsError);
        Assert.Contains("schema", outcome.Text);
    }

    [Fact]
    public async Task Calling_a_tool_whose_app_never_answers_reports_a_timeout()
    {
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        var (registry, catalogFor) = Fixture();
        registry.Register(FxTraderRegistration(), "s1"); // registered but no live handler

        var outcome = await catalogFor(bridgeBus).CallAsync(
            "create-fx-order",
            Args("""{ "pair": "EURUSD", "side": "BUY", "notional": 5 }"""),
            CancellationToken.None);

        Assert.True(outcome.IsError);
        Assert.Contains("did not answer", outcome.Text);
    }

    [Fact]
    public async Task Unknown_tools_report_a_useful_error()
    {
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        var (_, catalogFor) = Fixture();

        var outcome = await catalogFor(bridgeBus).CallAsync("nope", null, CancellationToken.None);
        Assert.True(outcome.IsError);
        Assert.Contains("unknown tool", outcome.Text);
    }

    [Fact]
    public async Task Multi_provider_tools_gain_targetAppId_and_require_disambiguation()
    {
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        await using var salesBus = await ConnectAsync(hub, "fx-sales");
        var (registry, catalogFor) = Fixture();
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
        var (registry, catalogFor) = Fixture();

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
        var (registry, catalogFor) = Fixture();
        registry.Register(FxTraderRegistration(), "s1");

        appBus.HandleRequests("platform/tools/fx-trader/get-fx-quote", (env, _) =>
            ValueTask.FromResult<object?>(new { pair = "EURUSD", bid = 1.0841, ask = 1.0843 }));

        var outcome = await catalogFor(bridgeBus).CallAsync(
            "get-fx-quote", Args("""{ "pair": "EURUSD" }"""), CancellationToken.None);

        Assert.False(outcome.IsError);
        Assert.Equal(1.0841, outcome.Structured!.Value.GetProperty("bid").GetDouble());
    }
}
