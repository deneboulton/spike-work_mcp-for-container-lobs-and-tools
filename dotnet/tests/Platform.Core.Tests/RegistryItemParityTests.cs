using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Platform.Core.Protocol;
using Platform.Core.Registry;
using static Platform.Core.Tests.TestHelpers;

namespace Platform.Core.Tests;

/// <summary>
/// The bridge's per-item checks against the shared wire schema (<c>capabilities.ts</c>). Every
/// message shape exists twice, and the two must agree on what a valid item is: the container's
/// provider parses each item with the zod schema, while an app-direct registration reaches only
/// these checks, so a rule the bridge does not apply is an item that app-direct accepts and the
/// container refuses. Each case below is a rule zod enforces; each must be refused here PER ITEM,
/// never by an exception that fails the whole registration (the other items stay accepted).
///
/// <para>Items arrive as JSON because that is how the hard cases arrive: a C# initializer cannot
/// express a JSON <c>null</c> in a required member, and a peer can send one.</para>
/// </summary>
public class RegistryItemParityTests
{
    private const string GoodTool = """
        { "name": "good", "description": "d", "inputSchema": { "type": "object" },
          "binding": { "type": "request", "topic": "platform/tools/fx-trader/good" } }
        """;

    private static CapabilityRegistry NewRegistry() => new(NullLogger<CapabilityRegistry>.Instance);

    private static T Item<T>(string json) => JsonSerializer.Deserialize<T>(json, PlatformJson.Options)!;

    [Theory]
    // timeoutMs: z.number().int().positive().max(120_000)
    [InlineData("""{ "name": "t", "description": "d", "inputSchema": { "type": "object" }, "timeoutMs": 0, "binding": { "type": "request", "topic": "x" } }""", "timeoutMs")]
    [InlineData("""{ "name": "t", "description": "d", "inputSchema": { "type": "object" }, "timeoutMs": -5, "binding": { "type": "request", "topic": "x" } }""", "timeoutMs")]
    [InlineData("""{ "name": "t", "description": "d", "inputSchema": { "type": "object" }, "timeoutMs": 120001, "binding": { "type": "request", "topic": "x" } }""", "timeoutMs")]
    // title: z.string().min(1).optional()
    [InlineData("""{ "name": "t", "title": "", "description": "d", "inputSchema": { "type": "object" }, "binding": { "type": "request", "topic": "x" } }""", "title")]
    // icons: z.array(IconSchema), src: z.string().min(1)
    [InlineData("""{ "name": "t", "description": "d", "inputSchema": { "type": "object" }, "icons": [ { "src": "" } ], "binding": { "type": "request", "topic": "x" } }""", "icon")]
    // outputSchema: JsonSchemaSchema (an object)
    [InlineData("""{ "name": "t", "description": "d", "inputSchema": { "type": "object" }, "outputSchema": "object", "binding": { "type": "request", "topic": "x" } }""", "outputSchema")]
    // resultChannelId: z.string().min(1).optional()
    [InlineData("""{ "name": "t", "description": "d", "inputSchema": { "type": "object" }, "binding": { "type": "intent", "intent": "I", "contextType": "c", "resultType": "channel", "resultChannelId": "" } }""", "resultChannelId")]
    // JSON null in a required member: refused, never thrown
    [InlineData("""{ "name": null, "description": "d", "inputSchema": { "type": "object" }, "binding": { "type": "request", "topic": "x" } }""", "name")]
    [InlineData("""{ "name": "t", "description": "d", "inputSchema": { "type": "object" }, "binding": null }""", "binding")]
    public void A_tool_the_shared_schema_refuses_is_refused_alone(string toolJson, string errorMentions)
    {
        var registration = FxTraderRegistration() with { Tools = [Item<ToolDefinition>(GoodTool), Item<ToolDefinition>(toolJson)] };

        var ack = NewRegistry().Register(registration, "s1");

        Assert.True(ack.Tools[0].Accepted);
        Assert.False(ack.Tools[1].Accepted);
        Assert.Contains(errorMentions, ack.Tools[1].Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void The_largest_timeout_the_schema_allows_is_accepted()
    {
        var tool = Item<ToolDefinition>("""{ "name": "t", "description": "d", "inputSchema": { "type": "object" }, "timeoutMs": 120000, "binding": { "type": "request", "topic": "x" } }""");

        var ack = NewRegistry().Register(FxTraderRegistration() with { Tools = [tool] }, "s1");

        Assert.True(Assert.Single(ack.Tools).Accepted);
    }

    [Theory]
    [InlineData("""{ "uri": "app://a", "name": "a", "binding": null }""", "binding")]
    [InlineData("""{ "uri": "app://a", "name": null, "binding": { "type": "channel", "channelId": "c" } }""", "name")]
    [InlineData("""{ "uri": "app://a", "name": "a", "icons": [ { "src": "" } ], "binding": { "type": "channel", "channelId": "c" } }""", "icon")]
    public void A_resource_the_shared_schema_refuses_is_refused_alone(string resourceJson, string errorMentions)
    {
        var registration = FxTraderRegistration() with
        {
            Resources = [.. FxTraderRegistration().Resources, Item<ResourceDefinition>(resourceJson)],
        };

        var ack = NewRegistry().Register(registration, "s1");

        Assert.True(ack.Resources[0].Accepted);
        Assert.False(ack.Resources[1].Accepted);
        Assert.Contains(errorMentions, ack.Resources[1].Error, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("""{ "uriTemplate": "app://o/{id}", "name": "o", "readTopic": "r", "timeoutMs": 0 }""")]
    [InlineData("""{ "uriTemplate": "app://o/{id}", "name": "o", "readTopic": "r", "title": "" }""")]
    [InlineData("""{ "uriTemplate": "app://o/{id}", "name": "o", "readTopic": "r", "completions": [ { "variable": "", "topic": "t" } ] }""")]
    [InlineData("""{ "uriTemplate": "app://o/{id}", "name": "o", "readTopic": "r", "completions": [ { "variable": "id", "topic": "" } ] }""")]
    public void A_template_the_shared_schema_refuses_is_stripped_and_the_rest_kept(string templateJson)
    {
        var registration = FxTraderRegistrationWithTemplate() with
        {
            ResourceTemplates = [TraderOrderTemplate(), Item<ResourceTemplateDefinition>(templateJson)],
        };

        var ack = NewRegistry().Register(registration, "s1");

        Assert.False(ack.Accepted);
        Assert.Equal("fx://orders/{orderId}", Assert.Single(Assert.Single(NewRegistryWith(registration).LiveByApp()).ResourceTemplates).UriTemplate);
    }

    [Theory]
    [InlineData("""{ "name": "v", "readTopic": "r", "timeoutMs": 200000 }""")]
    [InlineData("""{ "name": "v", "readTopic": "r", "title": "" }""")]
    public void A_view_the_shared_schema_refuses_is_dropped(string viewJson)
    {
        var registration = FxTraderRegistration() with { Views = [Item<ViewDefinition>(viewJson)] };

        var ack = NewRegistry().Register(registration, "s1");

        Assert.False(ack.Accepted);
        Assert.Empty(Assert.Single(NewRegistryWith(registration).LiveByApp()).Views);
    }

    /// <summary>
    /// A tool's result channel and a resource's channel must be different channels. Both
    /// publish an absolute <c>channel.listeners</c> count on the channel they name (the
    /// result-channel registry counts listening holders, the resource coordinator counts MCP
    /// subscribers), so one channel serving both would have each overwrite the other's count and
    /// start or stop the app's producer on the wrong demand.
    /// </summary>
    [Fact]
    public void A_result_channel_that_is_also_a_resources_channel_is_refused()
    {
        var tool = Item<ToolDefinition>("""
            { "name": "stream", "description": "d", "inputSchema": { "type": "object" },
              "binding": { "type": "intent", "intent": "I", "contextType": "c", "resultType": "channel", "resultChannelId": "fx.blotter" } }
            """);

        var ack = NewRegistry().Register(FxTraderRegistration() with { Tools = [tool] }, "s1");

        var result = Assert.Single(ack.Tools);
        Assert.False(result.Accepted);
        Assert.Contains("fx.blotter", result.Error, StringComparison.Ordinal);
    }

    /// <summary>
    /// A null ELEMENT or a null LIST is the same case one level up: refused per item (or read as an
    /// empty list), never an exception that fails the whole registration.
    /// </summary>
    [Fact]
    public void Null_elements_and_null_lists_are_refused_per_item()
    {
        var registration = Item<CapabilityRegistration>("""
            { "appId": "fx-trader", "instanceId": "inst-1",
              "tools": [ ${GoodTool}, null ],
              "resources": [ { "uri": "app://a", "name": "a", "binding": { "type": "channel", "channelId": "c" } }, null ],
              "resourceTemplates": [ null ],
              "views": null }
            """.Replace("${GoodTool}", GoodTool));

        var ack = NewRegistry().Register(registration, "s1");

        Assert.Equal([true, false], ack.Tools.Select(r => r.Accepted));
        Assert.Equal([true, false], ack.Resources.Select(r => r.Accepted));
        Assert.False(ack.Accepted);
    }

    /// <summary>
    /// The cross-item rule is judged against ACCEPTED resources: a resource refused for its own
    /// reasons does not also cost a tool whose result channel shares its channel id.
    /// </summary>
    [Fact]
    public void A_refused_resource_does_not_block_a_tool_on_the_same_channel()
    {
        var tool = Item<ToolDefinition>("""
            { "name": "stream", "description": "d", "inputSchema": { "type": "object" },
              "binding": { "type": "intent", "intent": "I", "contextType": "c", "resultType": "channel", "resultChannelId": "quotes" } }
            """);
        var refusedResource = Item<ResourceDefinition>("""{ "uri": "not a uri", "name": "q", "binding": { "type": "channel", "channelId": "quotes" } }""");

        var ack = NewRegistry().Register(FxTraderRegistration() with { Tools = [tool], Resources = [refusedResource] }, "s1");

        Assert.True(Assert.Single(ack.Tools).Accepted);
        Assert.False(Assert.Single(ack.Resources).Accepted);
    }

    private static CapabilityRegistry NewRegistryWith(CapabilityRegistration registration)
    {
        var registry = NewRegistry();
        registry.Register(registration, "s1");
        return registry;
    }
}
