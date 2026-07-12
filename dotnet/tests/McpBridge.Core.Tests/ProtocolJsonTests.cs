using System.Text.Json;
using McpBridge.Core.Protocol;

namespace McpBridge.Core.Tests;

/// <summary>
/// Wire-compatibility tests: the .NET side must produce and consume exactly the JSON
/// the TypeScript side does (packages/interop/src/protocol). If these fail, the two
/// halves of the platform have drifted apart.
/// </summary>
public class ProtocolJsonTests
{
    [Fact]
    public void Envelope_serializes_to_the_ts_wire_shape()
    {
        var env = Envelope.Create(
            MessageKind.Request,
            Topics.Intent("CreateFxOrder"),
            new Participant("mcp-bridge", "instance-1"),
            new { hello = "world" },
            correlationId: "corr-1");

        var json = JsonSerializer.SerializeToElement(env, PlatformJson.Options);

        Assert.Equal(1, json.GetProperty("v").GetInt32());
        Assert.Equal("request", json.GetProperty("kind").GetString());
        Assert.Equal("platform/intents/CreateFxOrder", json.GetProperty("topic").GetString());
        Assert.Equal("corr-1", json.GetProperty("correlationId").GetString());
        Assert.Equal("mcp-bridge", json.GetProperty("source").GetProperty("appId").GetString());
        Assert.Equal("instance-1", json.GetProperty("source").GetProperty("instanceId").GetString());
        Assert.Equal("world", json.GetProperty("payload").GetProperty("hello").GetString());
        Assert.True(json.GetProperty("ts").GetInt64() > 0);
        Assert.False(string.IsNullOrEmpty(json.GetProperty("id").GetString()));
    }

    [Fact]
    public void Envelope_with_no_correlation_omits_the_field()
    {
        var env = Envelope.Create(MessageKind.Publish, Topics.Control, new Participant("a", "b"), new { });
        var json = JsonSerializer.Serialize(env, PlatformJson.Options);
        Assert.DoesNotContain("correlationId", json);
    }

    [Fact]
    public void Parses_an_envelope_as_produced_by_the_ts_side()
    {
        // Golden sample captured from packages/interop createEnvelope output.
        const string wire = """
        {
          "v": 1,
          "id": "5e0f7bb8-0f43-4b2f-9b9e-2f4f6a1c2d3e",
          "kind": "publish",
          "topic": "platform/control",
          "source": { "appId": "fx-trader", "instanceId": "abc-123" },
          "ts": 1760000000000,
          "payload": { "type": "heartbeat", "appId": "fx-trader", "instanceId": "abc-123", "seq": 7 }
        }
        """;

        var env = JsonSerializer.Deserialize<Envelope>(wire, PlatformJson.Options);

        Assert.NotNull(env);
        Assert.Equal(MessageKind.Publish, env.Kind);
        Assert.Equal("fx-trader", env.Source.AppId);
        Assert.Equal(ControlMessageTypes.Heartbeat, PayloadType.Of(env.Payload));
        var beat = PlatformJson.Deserialize<HeartbeatMessage>(env.Payload);
        Assert.NotNull(beat);
        Assert.Equal(7, beat.Seq);
    }

    [Fact]
    public void Parses_a_ts_capability_registration()
    {
        // Shape produced by @platform/platform sendRegistration().
        const string wire = """
        {
          "type": "capabilities.register",
          "registration": {
            "appId": "fx-trader",
            "instanceId": "abc-123",
            "appTitle": "FX Trader",
            "tools": [{
              "name": "create-fx-order",
              "description": "Populate the FX order ticket",
              "inputSchema": { "type": "object", "properties": { "pair": { "type": "string" } }, "required": ["pair"] },
              "timeoutMs": 10000,
              "binding": { "type": "intent", "intent": "CreateFxOrder", "contextType": "demo.fx.order" }
            }],
            "resources": [{
              "uri": "fx://blotter",
              "name": "FX blotter",
              "mimeType": "application/json",
              "binding": { "type": "channel", "channelId": "fx.blotter" }
            }]
          }
        }
        """;

        var msg = JsonSerializer.Deserialize<RegisterCapabilitiesMessage>(wire, PlatformJson.Options);

        Assert.NotNull(msg);
        var tool = Assert.Single(msg.Registration.Tools);
        Assert.Equal("create-fx-order", tool.Name);
        Assert.Equal("intent", tool.Binding.Type);
        Assert.Equal("CreateFxOrder", tool.Binding.Intent);
        Assert.Equal(10_000, tool.TimeoutMs);
        var resource = Assert.Single(msg.Registration.Resources);
        Assert.Equal("fx.blotter", resource.Binding.ChannelId);
    }

    [Fact]
    public void Kernel_ingress_serializes_to_the_ts_wire_shape()
    {
        var message = new KernelIngressMessage
        {
            Invocation = new Invocation
            {
                Type = "intent",
                Intent = "CreateFxOrder",
                ContextType = "demo.fx.order",
                Payload = JsonSerializer.SerializeToElement(new { pair = "EURUSD", side = "BUY" }),
                Target = new IntentTarget { AppId = "fx-sales" },
                TimeoutMs = 10_000,
            },
        };

        var json = JsonSerializer.SerializeToElement(message, PlatformJson.Options);

        // Must satisfy the zod discriminated union in protocol/kernel.ts: the
        // 'intent' variant carries no topic field (nulls are omitted, not written).
        Assert.Equal("kernel.ingress", json.GetProperty("type").GetString());
        var invocation = json.GetProperty("invocation");
        Assert.Equal("intent", invocation.GetProperty("type").GetString());
        Assert.Equal("CreateFxOrder", invocation.GetProperty("intent").GetString());
        Assert.Equal("demo.fx.order", invocation.GetProperty("contextType").GetString());
        Assert.Equal("EURUSD", invocation.GetProperty("payload").GetProperty("pair").GetString());
        Assert.Equal("fx-sales", invocation.GetProperty("target").GetProperty("appId").GetString());
        Assert.Equal(10_000, invocation.GetProperty("timeoutMs").GetInt32());
        Assert.False(invocation.TryGetProperty("topic", out _));
        Assert.False(invocation.GetProperty("target").TryGetProperty("instanceId", out _));
    }

    [Fact]
    public void Parses_a_ts_kernel_registry_push()
    {
        // Shape produced by AppDirectory.toKernelRegistryMessage() in @platform/kernel.
        const string wire = """
        {
          "type": "kernel.registry",
          "apps": [
            { "appId": "fx-sales", "title": "FX Sales", "intents": ["CreateFxOrder"] },
            { "appId": "fx-trader", "intents": ["CreateFxOrder", "ShowBlotter"] }
          ]
        }
        """;

        var msg = JsonSerializer.Deserialize<KernelRegistryMessage>(wire, PlatformJson.Options);

        Assert.NotNull(msg);
        Assert.Equal(2, msg.Apps.Count);
        Assert.Equal("FX Sales", msg.Apps[0].Title);
        Assert.Null(msg.Apps[1].Title);
        Assert.Equal(["CreateFxOrder", "ShowBlotter"], msg.Apps[1].Intents);
    }

    [Fact]
    public void Ws_frames_round_trip()
    {
        var env = Envelope.Create(MessageKind.Publish, "t/x", new Participant("a", "b"), new { n = 1 });
        var frame = new WsFrame { Type = WsFrameTypes.Env, Envelope = env };
        var json = JsonSerializer.Serialize(frame, PlatformJson.Options);
        var parsed = JsonSerializer.Deserialize<WsFrame>(json, PlatformJson.Options);
        Assert.NotNull(parsed?.Envelope);
        Assert.Equal("t/x", parsed.Envelope.Topic);
    }
}
