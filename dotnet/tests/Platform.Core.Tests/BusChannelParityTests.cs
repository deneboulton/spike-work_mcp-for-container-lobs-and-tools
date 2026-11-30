using System.Text.Json;
using Platform.Core.Protocol;

namespace Platform.Core.Tests;

/// <summary>
/// Golden-JSON parity for the bus channel (<c>platform-bus</c>): these fixtures are byte-for-byte
/// the ones asserted in TS by packages/interop/test/busChannel.test.ts against the zod schemas in
/// busChannel.ts. If either side drifts, one of the two suites fails.
/// </summary>
public class BusChannelParityTests
{
    private const string EnvelopeJson = """
        {
          "v": 1,
          "id": "e-1",
          "kind": "publish",
          "topic": "platform/control",
          "source": { "appId": "fx-trader", "instanceId": "i-1" },
          "ts": 1,
          "payload": { "type": "heartbeat" }
        }
        """;

    private static T Parse<T>(string json) =>
        PlatformJson.Deserialize<T>(JsonDocument.Parse(json).RootElement)!;

    [Fact]
    public void Names_the_channel_and_its_three_actions()
    {
        Assert.Equal("platform-bus", BusChannelActions.ChannelName);
        Assert.Equal("sub", BusChannelActions.Sub);
        Assert.Equal("unsub", BusChannelActions.Unsub);
        Assert.Equal("env", BusChannelActions.Env);
    }

    [Fact]
    public void Connect_payload_with_and_without_a_key()
    {
        Assert.Equal("k3y", Parse<BusConnectPayload>("""{ "key": "k3y" }""").Key);
        Assert.Null(Parse<BusConnectPayload>("{}").Key);

        Assert.Equal("""{"key":"k3y"}""", JsonSerializer.Serialize(new BusConnectPayload { Key = "k3y" }, PlatformJson.Options));
        Assert.Equal("{}", JsonSerializer.Serialize(new BusConnectPayload(), PlatformJson.Options));
    }

    [Fact]
    public void Sub_payload_round_trips()
    {
        var topics = Parse<BusTopics>("""{ "topics": ["platform/control", "platform/replies/i-1"] }""");
        Assert.Equal(["platform/control", "platform/replies/i-1"], topics.Topics);
        Assert.Equal(
            """{"topics":["platform/control"]}""",
            JsonSerializer.Serialize(new BusTopics { Topics = ["platform/control"] }, PlatformJson.Options));
    }

    [Fact]
    public void Client_send_and_hub_delivery_with_its_sender()
    {
        var send = Parse<BusSend>($$"""{ "envelope": {{EnvelopeJson}} }""");
        Assert.Equal("e-1", send.Envelope.Id);

        var delivery = Parse<BusDelivery>($$"""{ "envelope": {{EnvelopeJson}}, "sender": { "uuid": "interop-router", "name": "fx-trader" } }""");
        Assert.Equal(new BusSender("interop-router", "fx-trader"), delivery.Sender);

        var full = Parse<BusDelivery>($$"""{ "envelope": {{EnvelopeJson}}, "sender": { "uuid": "interop-router", "name": "interop-router", "entityType": "window", "role": "router" } }""");
        Assert.Equal(new BusSender("interop-router", "interop-router") { EntityType = "window", Role = "router" }, full.Sender);
        Assert.Equal(
            """{"uuid":"a","name":"b","entityType":"view","role":"bridge"}""",
            JsonSerializer.Serialize(new BusSender("a", "b") { EntityType = "view", Role = "bridge" }, PlatformJson.Options));
        Assert.Equal("""{"uuid":"a","name":"b"}""", JsonSerializer.Serialize(new BusSender("a", "b"), PlatformJson.Options));
        Assert.Equal("fx-trader", delivery.Envelope.Source.AppId);

        var json = JsonSerializer.SerializeToElement(new BusSend { Envelope = send.Envelope }, PlatformJson.Options);
        Assert.Equal("platform/control", json.GetProperty("envelope").GetProperty("topic").GetString());
        Assert.False(json.TryGetProperty("type", out _));
    }

    [Fact]
    public void A_refusal_round_trips_through_the_text_the_runtime_carries_wherever_it_is_embedded()
    {
        var text = BusRefusal.Encode(ErrorCodes.Unauthorized, "subscribe to platform/replies/i-1 refused");
        Assert.Equal("UNAUTHORIZED: subscribe to platform/replies/i-1 refused", text);

        Assert.True(BusRefusal.TryDecode(text, out var code, out var message));
        Assert.Equal("UNAUTHORIZED", code);
        Assert.Equal("subscribe to platform/replies/i-1 refused", message);

        // The .NET adapter prefixes its own words on a dispatch nack; the code is found anyway.
        Assert.True(BusRefusal.TryDecode($"SendActionAsync exception: {text}", out code, out message));
        Assert.Equal("UNAUTHORIZED", code);
        Assert.Equal("subscribe to platform/replies/i-1 refused", message);

        Assert.False(BusRefusal.TryDecode("No channel found for channelName: platform-bus", out _, out _));

        // Every code the hub can throw is recovered, INTERNAL included.
        Assert.True(BusRefusal.TryDecode(BusRefusal.Encode(ErrorCodes.Internal, "hub fault"), out code, out message));
        Assert.Equal("INTERNAL", code);
        Assert.Equal("hub fault", message);
        Assert.True(BusRefusal.TryDecode(BusRefusal.Encode(ErrorCodes.ProtocolError, "malformed env payload"), out code, out _));
        Assert.Equal("PROTOCOL_ERROR", code);
    }
}
