using System.Text.Json;
using McpBridge.Core.Bus;
using McpBridge.Core.Protocol;
using Microsoft.Extensions.Logging.Abstractions;

namespace McpBridge.Core.Tests;

public static class TestHelpers
{
    public static BusHub NewHub() => new(NullLogger<BusHub>.Instance);

    public static async Task<BusConnection> ConnectAsync(BusHub hub, string appId, BusConnectionOptions? options = null)
    {
        var connection = new BusConnection(
            appId,
            new LocalHubTransport(hub),
            NullLogger<BusConnection>.Instance,
            options ?? new BusConnectionOptions
            {
                DefaultRequestTimeout = TimeSpan.FromMilliseconds(500),
                ReconnectBase = TimeSpan.FromMilliseconds(1),
                ReconnectCap = TimeSpan.FromMilliseconds(5),
            });
        await connection.StartAsync(CancellationToken.None);
        return connection;
    }

    public static JsonElement JsonOf(string json) => JsonDocument.Parse(json).RootElement.Clone();

    /// <summary>Poll until a condition holds — routing is async, assertions must wait.</summary>
    public static async Task Eventually(Func<bool> condition, int timeoutMs = 2_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (condition()) return;
            await Task.Delay(10);
        }
        Assert.Fail($"condition not met within {timeoutMs}ms");
    }

    public static CapabilityRegistration FxTraderRegistration(string instanceId = "inst-1", string appId = "fx-trader") => new()
    {
        AppId = appId,
        InstanceId = instanceId,
        AppTitle = "FX Trader",
        Tools =
        [
            new ToolDefinition
            {
                Name = "create-fx-order",
                Description = "Populate the FX order ticket",
                InputSchema = JsonOf("""
                    { "type": "object",
                      "properties": { "pair": { "type": "string" }, "side": { "enum": ["BUY", "SELL"] }, "notional": { "type": "number" } },
                      "required": ["pair", "side", "notional"],
                      "additionalProperties": false }
                    """),
                TimeoutMs = 1_000,
                Binding = new ToolBinding { Type = "intent", Intent = "CreateFxOrder", ContextType = "demo.fx.order" },
            },
            new ToolDefinition
            {
                Name = "get-fx-quote",
                Description = "Indicative quote",
                InputSchema = JsonOf("""{ "type": "object", "properties": { "pair": { "type": "string" } }, "required": ["pair"] }"""),
                Binding = new ToolBinding { Type = "request", Topic = "platform/tools/fx-trader/get-fx-quote" },
            },
        ],
        Resources =
        [
            new ResourceDefinition
            {
                Uri = "fx://blotter",
                Name = "FX blotter",
                MimeType = "application/json",
                Binding = new ResourceBinding { Type = "channel", ChannelId = "fx.blotter" },
            },
        ],
    };

    /// <summary>The demo order template: fx://orders/{orderId} with an orderId completion.</summary>
    public static ResourceTemplateDefinition TraderOrderTemplate(string appId = "fx-trader") => new()
    {
        UriTemplate = "fx://orders/{orderId}",
        Name = "FX order",
        Title = "FX order detail",
        Description = "One Desk 7 order by id.",
        MimeType = "application/json",
        ReadTopic = $"platform/templates/{appId}/FX order/read",
        Completions = [new ResourceTemplateCompletion { Variable = "orderId", Topic = $"platform/templates/{appId}/FX order/complete/orderId" }],
    };

    public static CapabilityRegistration FxTraderRegistrationWithTemplate(string instanceId = "inst-1", string appId = "fx-trader") =>
        FxTraderRegistration(instanceId, appId) with { ResourceTemplates = [TraderOrderTemplate(appId)] };
}
