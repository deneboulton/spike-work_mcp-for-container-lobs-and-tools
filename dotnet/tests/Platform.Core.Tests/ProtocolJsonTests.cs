using System.Text.Json;
using Platform.Core.Protocol;

namespace Platform.Core.Tests;

/// <summary>
/// Cross-language wire-parity tests: the .NET side must produce and consume exactly the
/// JSON the TypeScript side does (packages/interop/src/protocol). If these fail, the two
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

    // ---- trace context on the envelope -------------------------------------------------
    //
    // The member is spelled exactly like the W3C header it carries, lower-case, in both
    // languages — so that a reader who knows `traceparent` from an HTTP request recognises it
    // here, and so that the TS zod twin (envelope.ts) and this record cannot disagree on a
    // casing the camelCase policy would otherwise have decided for us.

    [Fact]
    public void Envelope_carries_the_trace_context_under_the_w3c_header_name()
    {
        const string traceparent = "00-0af7651916cd43dd8448eb211c80319c-00f067aa0ba902b7-01";
        var env = Envelope.Create(
            MessageKind.Request,
            Topics.Intent("CreateFxOrder"),
            new Participant("mcp-bridge", "instance-1"),
            new { hello = "world" },
            correlationId: null,
            traceparent: traceparent);

        var json = JsonSerializer.SerializeToElement(env, PlatformJson.Options);

        Assert.Equal(traceparent, json.GetProperty("traceparent").GetString());
        Assert.Equal(traceparent, env.Traceparent);
    }

    [Fact]
    public void Envelope_with_no_trace_context_omits_the_field()
    {
        // Absent is the normal case: every producer that has no ambient span sends exactly the
        // envelope it sent before the field existed.
        var env = Envelope.Create(MessageKind.Publish, Topics.Control, new Participant("a", "b"), new { });
        var json = JsonSerializer.Serialize(env, PlatformJson.Options);
        Assert.DoesNotContain("traceparent", json);
        Assert.Null(env.Traceparent);
    }

    [Fact]
    public void Parses_a_ts_envelope_carrying_trace_context()
    {
        // Golden sample: packages/interop createEnvelope output with `traceparent` supplied.
        const string wire = """
        {
          "v": 1,
          "id": "5e0f7bb8-0f43-4b2f-9b9e-2f4f6a1c2d3e",
          "kind": "request",
          "topic": "platform/router/route",
          "source": { "appId": "platform-kernel", "instanceId": "kernel-1" },
          "ts": 1760000000000,
          "traceparent": "00-0af7651916cd43dd8448eb211c80319c-00f067aa0ba902b7-01",
          "payload": { "type": "router.route" }
        }
        """;

        var env = JsonSerializer.Deserialize<Envelope>(wire, PlatformJson.Options);

        Assert.NotNull(env);
        Assert.Equal("00-0af7651916cd43dd8448eb211c80319c-00f067aa0ba902b7-01", env.Traceparent);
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
    public void Parses_a_ts_registration_whose_intent_binding_declares_a_result_type()
    {
        // Shape @platform/platform emits when an intent tool spec carries `resultType`.
        const string wire = """
        {
          "type": "capabilities.register",
          "registration": {
            "appId": "fx-trader",
            "instanceId": "abc-123",
            "tools": [{
              "name": "create-fx-order",
              "description": "Populate the FX order ticket",
              "inputSchema": { "type": "object" },
              "binding": {
                "type": "intent",
                "intent": "CreateFxOrder",
                "contextType": "demo.fx.order",
                "resultType": "demo.fx.orderAck"
              }
            }, {
              "name": "set-status-banner",
              "description": "Show a banner",
              "inputSchema": { "type": "object" },
              "binding": { "type": "intent", "intent": "SetStatusBanner", "contextType": "gallery.banner" }
            }],
            "resources": []
          }
        }
        """;

        var msg = JsonSerializer.Deserialize<RegisterCapabilitiesMessage>(wire, PlatformJson.Options);

        Assert.NotNull(msg);
        // The declared output type, distinct from the input context type beside it.
        Assert.Equal("demo.fx.orderAck", msg.Registration.Tools[0].Binding.ResultType);
        Assert.Equal("demo.fx.order", msg.Registration.Tools[0].Binding.ContextType);
        // Absent stays null rather than defaulting to the context type — "we do not know what
        // this returns" is the state the FDC3 filter must be able to see.
        Assert.Null(msg.Registration.Tools[1].Binding.ResultType);
    }

    [Fact]
    public void An_intent_binding_result_type_serializes_to_the_ts_wire_shape()
    {
        var declared = new ToolBinding
        {
            Type = "intent",
            Intent = "CreateFxOrder",
            ContextType = "demo.fx.order",
            ResultType = "demo.fx.orderAck",
        };
        var undeclared = new ToolBinding { Type = "intent", Intent = "SetStatusBanner", ContextType = "gallery.banner" };

        var withResult = JsonSerializer.SerializeToElement(declared, PlatformJson.Options);
        var without = JsonSerializer.SerializeToElement(undeclared, PlatformJson.Options);

        Assert.Equal("demo.fx.orderAck", withResult.GetProperty("resultType").GetString());
        // Omitted, not written as null — the TS zod schema types it `.optional()`, and a JSON
        // null would fail it.
        Assert.False(without.TryGetProperty("resultType", out _));
    }

    [Fact]
    public void Parses_a_ts_registration_whose_intent_binding_declares_a_channel_result()
    {
        // Shape @platform/platform emits for `registerIntentTool({ resultType: 'channel<X>',
        // resultChannel: { channelId } })`. The pair travels together because the registry refuses
        // either half alone — see CapabilityRegistryTests.
        const string wire = """
        {
          "type": "capabilities.register",
          "registration": {
            "appId": "fx-trader",
            "instanceId": "abc-123",
            "tools": [{
              "name": "stream-fx-quotes",
              "description": "Stream live quotes for a pair",
              "inputSchema": { "type": "object" },
              "binding": {
                "type": "intent",
                "intent": "StreamFxQuotes",
                "contextType": "demo.fx.streamRequest",
                "resultType": "channel<demo.fx.quote>",
                "resultChannelId": "fx.quotes"
              }
            }],
            "resources": []
          }
        }
        """;

        var msg = JsonSerializer.Deserialize<RegisterCapabilitiesMessage>(wire, PlatformJson.Options);

        Assert.NotNull(msg);
        Assert.Equal("channel<demo.fx.quote>", msg.Registration.Tools[0].Binding.ResultType);
        Assert.Equal("fx.quotes", msg.Registration.Tools[0].Binding.ResultChannelId);
    }

    [Fact]
    public void A_channel_result_binding_serializes_to_the_ts_wire_shape()
    {
        var streaming = new ToolBinding
        {
            Type = "intent",
            Intent = "StreamFxQuotes",
            ContextType = "demo.fx.streamRequest",
            ResultType = "channel<demo.fx.quote>",
            ResultChannelId = "fx.quotes",
        };

        var json = JsonSerializer.SerializeToElement(streaming, PlatformJson.Options);

        Assert.Equal("channel<demo.fx.quote>", json.GetProperty("resultType").GetString());
        Assert.Equal("fx.quotes", json.GetProperty("resultChannelId").GetString());
        // …and an ordinary binding must not grow a null member the TS `.optional()` would reject.
        var ordinary = JsonSerializer.SerializeToElement(
            new ToolBinding { Type = "intent", Intent = "X", ContextType = "y" }, PlatformJson.Options);
        Assert.False(ordinary.TryGetProperty("resultChannelId", out _));
    }

    [Theory]
    [InlineData("channel", true)]
    [InlineData("channel<demo.fx.quote>", true)]
    [InlineData("channel<demo.fx.quote", false)]
    [InlineData("channels", false)]
    [InlineData("demo.fx.quote", false)]
    [InlineData(null, false)]
    public void The_channel_result_type_syntax_is_recognised_exactly_as_the_spec_spells_it(string? resultType, bool isChannel)
    {
        // "A channel may be requested by passing the string `"channel"` or a channel that returns a
        // specific type via the syntax `"channel<contextType>"`" (api/spec.md). An unterminated
        // `channel<` is a typo, not the syntax — accepting it would silently enrol the binding in
        // every widened channel search. Mirrors `isChannelResultType` in
        // packages/interop/src/protocol/capabilities.ts.
        Assert.Equal(isChannel, ResultTypes.IsChannel(resultType));
    }

    [Theory]
    [InlineData("channel<demo.fx.quote>", "demo.fx.quote")]
    [InlineData("channel", null)]
    [InlineData("channel<>", null)]
    [InlineData("demo.fx.quote", null)]
    public void The_inner_context_type_of_a_typed_channel_is_read_back_out(string resultType, string? inner)
    {
        // This is what the bridge stamps on a broadcast datum that carries no type of its own.
        Assert.Equal(inner, ResultTypes.ContextTypeOf(resultType));
    }

    [Fact]
    public void Parses_a_ts_registration_carrying_resource_templates()
    {
        // Shape @platform/platform emits when an app registers a resource template.
        const string wire = """
        {
          "type": "capabilities.register",
          "registration": {
            "appId": "fx-trader",
            "instanceId": "abc-123",
            "tools": [],
            "resources": [],
            "resourceTemplates": [{
              "uriTemplate": "fx://orders/{orderId}",
              "name": "FX order",
              "title": "FX order detail",
              "description": "One Desk 7 order by id.",
              "mimeType": "application/json",
              "icons": [{ "src": "data:image/svg+xml,<svg/>" }],
              "timeoutMs": 5000,
              "readTopic": "platform/templates/fx-trader/FX order/read",
              "completions": [{ "variable": "orderId", "topic": "platform/templates/fx-trader/FX order/complete/orderId" }]
            }]
          }
        }
        """;

        var msg = JsonSerializer.Deserialize<RegisterCapabilitiesMessage>(wire, PlatformJson.Options);

        Assert.NotNull(msg);
        var template = Assert.Single(msg.Registration.ResourceTemplates);
        Assert.Equal("fx://orders/{orderId}", template.UriTemplate);
        Assert.Equal("FX order", template.Name);
        Assert.Equal("platform/templates/fx-trader/FX order/read", template.ReadTopic);
        Assert.Equal(5_000, template.TimeoutMs);
        var completion = Assert.Single(template.Completions!);
        Assert.Equal("orderId", completion.Variable);
        Assert.Equal("data:image/svg+xml,<svg/>", Assert.Single(template.Icons!).Src);
    }

    [Fact]
    public void Resource_template_serializes_to_the_ts_wire_shape()
    {
        var template = new ResourceTemplateDefinition
        {
            UriTemplate = "fx://orders/{orderId}",
            Name = "FX order",
            MimeType = "application/json",
            ReadTopic = "platform/templates/fx-trader/FX order/read",
            Completions = [new ResourceTemplateCompletion { Variable = "orderId", Topic = "t/complete" }],
        };

        var json = JsonSerializer.SerializeToElement(template, PlatformJson.Options);

        // Must satisfy ResourceTemplateDefinitionSchema in protocol/capabilities.ts: camelCase
        // keys, a completions array, and null Title/TimeoutMs omitted (not written as null).
        Assert.Equal("fx://orders/{orderId}", json.GetProperty("uriTemplate").GetString());
        Assert.Equal("platform/templates/fx-trader/FX order/read", json.GetProperty("readTopic").GetString());
        Assert.Equal("orderId", json.GetProperty("completions")[0].GetProperty("variable").GetString());
        Assert.False(json.TryGetProperty("title", out _));
        Assert.False(json.TryGetProperty("timeoutMs", out _));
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
    public void Parses_a_ts_registration_carrying_tool_annotations_and_icons()
    {
        // Shape @platform/platform now emits when an app declares annotations/icons.
        const string wire = """
        {
          "type": "capabilities.register",
          "registration": {
            "appId": "fx-trader",
            "instanceId": "abc-123",
            "tools": [{
              "name": "get-fx-quote",
              "description": "Indicative quote",
              "inputSchema": { "type": "object" },
              "annotations": { "readOnlyHint": true, "idempotentHint": true },
              "icons": [{ "src": "data:image/svg+xml,<svg/>", "mimeType": "image/svg+xml", "sizes": "48x48" }],
              "binding": { "type": "request", "topic": "platform/tools/fx-trader/get-fx-quote" }
            }],
            "resources": [{
              "uri": "fx://blotter",
              "name": "FX blotter",
              "icons": [{ "src": "data:image/svg+xml,<svg/>" }],
              "binding": { "type": "channel", "channelId": "fx.blotter" }
            }]
          }
        }
        """;

        var msg = JsonSerializer.Deserialize<RegisterCapabilitiesMessage>(wire, PlatformJson.Options);

        Assert.NotNull(msg);
        var tool = Assert.Single(msg.Registration.Tools);
        Assert.True(tool.Annotations!.ReadOnlyHint);
        Assert.True(tool.Annotations.IdempotentHint);
        Assert.Null(tool.Annotations.DestructiveHint); // absent hint stays unknown, not false
        var icon = Assert.Single(tool.Icons!);
        Assert.Equal("data:image/svg+xml,<svg/>", icon.Src);
        Assert.Equal("48x48", icon.Sizes);
        var resource = Assert.Single(msg.Registration.Resources);
        Assert.Equal("data:image/svg+xml,<svg/>", Assert.Single(resource.Icons!).Src);
    }

    [Fact]
    public void Tool_annotations_and_icons_serialize_to_the_ts_wire_shape()
    {
        var tool = new ToolDefinition
        {
            Name = "create-fx-order",
            Description = "Populate the ticket",
            InputSchema = JsonDocument.Parse("""{ "type": "object" }""").RootElement,
            Annotations = new ToolAnnotations { ReadOnlyHint = false, DestructiveHint = false, IdempotentHint = false },
            Icons = [new IconDefinition { Src = "data:image/svg+xml,<svg/>", MimeType = "image/svg+xml", Sizes = "48x48" }],
            Binding = new ToolBinding { Type = "intent", Intent = "CreateFxOrder", ContextType = "demo.fx.order" },
        };

        var json = JsonSerializer.SerializeToElement(tool, PlatformJson.Options);

        var ann = json.GetProperty("annotations");
        Assert.False(ann.GetProperty("readOnlyHint").GetBoolean());
        // A null hint (e.g. openWorldHint) is omitted, not written as null.
        Assert.False(ann.TryGetProperty("openWorldHint", out _));
        Assert.Equal("data:image/svg+xml,<svg/>", json.GetProperty("icons")[0].GetProperty("src").GetString());
        Assert.Equal("48x48", json.GetProperty("icons")[0].GetProperty("sizes").GetString());
    }

    [Fact]
    public void Parses_a_ts_tool_result_envelope_with_resource_links()
    {
        // Shape @platform/platform's toolResult() helper produces on the response leg.
        const string wire = """
        {
          "type": "platform.toolResult",
          "structured": { "orderId": "ORD-1", "status": "PENDING_APPROVAL" },
          "resourceLinks": [
            { "uri": "fx://blotter", "name": "FX trade blotter", "title": "Desk 7 blotter", "mimeType": "application/json" }
          ]
        }
        """;

        var env = JsonSerializer.Deserialize<ToolResultEnvelope>(wire, PlatformJson.Options);

        Assert.NotNull(env);
        Assert.Equal(ToolResultEnvelope.TypeName, PayloadType.Of(JsonSerializer.SerializeToElement(env, PlatformJson.Options)));
        Assert.Equal("ORD-1", env.Structured!.Value.GetProperty("orderId").GetString());
        var link = Assert.Single(env.ResourceLinks);
        Assert.Equal("fx://blotter", link.Uri);
        Assert.Equal("FX trade blotter", link.Name);
    }

    [Fact]
    public void Task_complete_message_serializes_to_the_ts_wire_shape()
    {
        var msg = new TaskCompleteMessage
        {
            AppId = "fx-trader",
            DeferralId = "ORD-1",
            Result = JsonDocument.Parse("""{ "orderId": "ORD-1", "status": "FILLED", "rate": 1.2345 }""").RootElement,
        };

        var json = JsonSerializer.SerializeToElement(msg, PlatformJson.Options);

        // Must satisfy TaskCompleteSchema in protocol/control.ts: serialized discriminator
        // (house rule), explicit appId (kernel forwards the frame), and the raw result.
        Assert.Equal("task.complete", json.GetProperty("type").GetString());
        Assert.Equal("fx-trader", json.GetProperty("appId").GetString());
        Assert.Equal("ORD-1", json.GetProperty("deferralId").GetString());
        Assert.Equal("FILLED", json.GetProperty("result").GetProperty("status").GetString());
    }

    [Fact]
    public void Parses_a_ts_task_complete_frame()
    {
        // Shape @platform/platform's resolveDeferred() publishes on the control topic.
        const string wire = """
        {
          "type": "task.complete",
          "appId": "fx-trader",
          "deferralId": "ORD-7",
          "result": { "orderId": "ORD-7", "status": "REJECTED", "deskMessage": "no" }
        }
        """;

        var msg = JsonSerializer.Deserialize<TaskCompleteMessage>(wire, PlatformJson.Options);

        Assert.NotNull(msg);
        Assert.Equal(ControlMessageTypes.TaskComplete, PayloadType.Of(JsonSerializer.SerializeToElement(msg, PlatformJson.Options)));
        Assert.Equal("fx-trader", msg.AppId);
        Assert.Equal("ORD-7", msg.DeferralId);
        Assert.Equal("REJECTED", msg.Result.GetProperty("status").GetString());
    }

    [Fact]
    public void Parses_a_ts_deferred_result_envelope()
    {
        // Shape @platform/platform's deferredResult() helper produces on the response leg.
        const string wire = """
        {
          "type": "platform.deferredResult",
          "deferralId": "ORD-1",
          "immediate": { "orderId": "ORD-1", "status": "PENDING_APPROVAL" },
          "resourceLinks": [
            { "uri": "fx://blotter", "name": "FX trade blotter" }
          ]
        }
        """;

        var env = JsonSerializer.Deserialize<DeferredResultEnvelope>(wire, PlatformJson.Options);

        Assert.NotNull(env);
        Assert.Equal(DeferredResultEnvelope.TypeName, PayloadType.Of(JsonSerializer.SerializeToElement(env, PlatformJson.Options)));
        Assert.Equal("ORD-1", env.DeferralId);
        Assert.Equal("PENDING_APPROVAL", env.Immediate!.Value.GetProperty("status").GetString());
        Assert.Equal("fx://blotter", Assert.Single(env.ResourceLinks).Uri);
    }

    [Fact]
    public void Parses_a_ts_kernel_registry_push_with_launchable_icons()
    {
        const string wire = """
        {
          "type": "kernel.registry",
          "apps": [
            { "appId": "fx-sales", "title": "FX Sales", "intents": ["CreateFxOrder"],
              "icons": [{ "src": "data:image/svg+xml,<svg/>", "sizes": "48x48" }] }
          ]
        }
        """;

        var msg = JsonSerializer.Deserialize<KernelRegistryMessage>(wire, PlatformJson.Options);

        Assert.NotNull(msg);
        var app = Assert.Single(msg.Apps);
        Assert.Equal("data:image/svg+xml,<svg/>", Assert.Single(app.Icons!).Src);
    }

    [Fact]
    public void Invocation_progress_serializes_to_the_ts_wire_shape()
    {
        var frame = new InvocationProgress { Progress = 2, Message = "launching fx-sales…" };

        var json = JsonSerializer.SerializeToElement(frame, PlatformJson.Options);

        // Must satisfy InvocationProgressSchema in protocol/kernel.ts: the discriminator
        // is serialized (house rule), the counter is present, total is omitted (not null).
        Assert.Equal("invocation.progress", json.GetProperty("type").GetString());
        Assert.Equal(2, json.GetProperty("progress").GetDouble());
        Assert.Equal("launching fx-sales…", json.GetProperty("message").GetString());
        Assert.False(json.TryGetProperty("total", out _));
    }

    [Fact]
    public void Parses_a_ts_invocation_progress_frame()
    {
        // Shape the kernel/router emit on a MessageKind.Progress envelope payload.
        const string wire = """
        { "type": "invocation.progress", "progress": 3, "total": 4, "message": "raising intent" }
        """;

        var frame = JsonSerializer.Deserialize<InvocationProgress>(wire, PlatformJson.Options);

        Assert.NotNull(frame);
        Assert.Equal(3d, frame.Progress);
        Assert.Equal(4d, frame.Total);
        Assert.Equal("raising intent", frame.Message);
        // The discriminator is derived (expression-bodied), so it round-trips regardless
        // of what the incoming JSON said — deserialize ignores it, serialize re-derives it.
        Assert.Equal(KernelMessageTypes.InvocationProgress, frame.Type);
    }

    [Fact]
    public void Progress_envelope_carries_the_frame_correlated_like_a_response()
    {
        // A progress envelope is a normal Envelope of kind "progress", correlated to the
        // request id and addressed to the requester's reply inbox — same carriage as a
        // response, just non-terminal.
        var env = Envelope.Create(
            MessageKind.Progress,
            Topics.Replies("inst-1"),
            new Participant("platform-kernel", "kernel-1"),
            new InvocationProgress { Progress = 1, Message = "received intent CreateFxOrder" },
            correlationId: "req-1");

        var json = JsonSerializer.SerializeToElement(env, PlatformJson.Options);
        Assert.Equal("progress", json.GetProperty("kind").GetString());
        Assert.Equal("req-1", json.GetProperty("correlationId").GetString());
        Assert.Equal("invocation.progress", json.GetProperty("payload").GetProperty("type").GetString());
    }

    [Fact]
    public void Parses_a_ts_sampling_create_message_request()
    {
        // Shape @platform/platform's requestSampling() sends on platform/sampling — the one
        // app-initiated, bridge-answered request in the protocol (the inverted arrow).
        const string wire = """
        {
          "type": "sampling.createMessage",
          "appId": "fx-trader",
          "messages": [
            { "role": "user", "text": "Summarise this blotter: BUY 5,000,000 EURUSD @ 1.0847 [FILLED]" }
          ],
          "systemPrompt": "You are a concise desk assistant.",
          "maxTokens": 400
        }
        """;

        var msg = JsonSerializer.Deserialize<SamplingCreateMessage>(wire, PlatformJson.Options);

        Assert.NotNull(msg);
        Assert.Equal(SamplingMessageTypes.CreateMessage, PayloadType.Of(JsonSerializer.SerializeToElement(msg, PlatformJson.Options)));
        Assert.Equal("fx-trader", msg.AppId);
        var turn = Assert.Single(msg.Messages);
        Assert.Equal("user", turn.Role);
        Assert.Contains("EURUSD", turn.Text);
        Assert.Equal("You are a concise desk assistant.", msg.SystemPrompt);
        Assert.Equal(400, msg.MaxTokens);
    }

    [Fact]
    public void Parses_a_minimal_ts_sampling_request_with_optionals_absent()
    {
        const string wire = """
        { "type": "sampling.createMessage", "appId": "fx-trader", "messages": [{ "role": "user", "text": "hi" }] }
        """;

        var msg = JsonSerializer.Deserialize<SamplingCreateMessage>(wire, PlatformJson.Options);

        Assert.NotNull(msg);
        Assert.Null(msg.SystemPrompt);
        Assert.Null(msg.MaxTokens);
    }

    [Fact]
    public void Sampling_result_serializes_to_the_ts_wire_shape()
    {
        var result = new SamplingResultMessage
        {
            Text = "Mostly EURUSD buying; one large GBPUSD reject.",
            Model = "claude-sonnet-4-5",
            StopReason = "endTurn",
        };

        var json = JsonSerializer.SerializeToElement(result, PlatformJson.Options);

        // Must satisfy SamplingResultSchema in protocol/sampling.ts: camelCase keys, and it is
        // a correlation-routed reply, so it deliberately carries NO type discriminator.
        Assert.Equal("Mostly EURUSD buying; one large GBPUSD reject.", json.GetProperty("text").GetString());
        Assert.Equal("claude-sonnet-4-5", json.GetProperty("model").GetString());
        Assert.Equal("endTurn", json.GetProperty("stopReason").GetString());
        Assert.False(json.TryGetProperty("type", out _));
    }

    [Fact]
    public void Sampling_result_omits_null_model_and_stop_reason()
    {
        var json = JsonSerializer.SerializeToElement(
            new SamplingResultMessage { Text = "summary" }, PlatformJson.Options);

        // Nulls are omitted (not written as null) so the TS optional fields parse cleanly.
        Assert.Equal("summary", json.GetProperty("text").GetString());
        Assert.False(json.TryGetProperty("model", out _));
        Assert.False(json.TryGetProperty("stopReason", out _));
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

    [Theory]
    [InlineData("SOMETHING_NEWER", "INTERNAL")]
    [InlineData("TIMEOUT", "TIMEOUT")]
    [InlineData("UNAUTHORIZED", "UNAUTHORIZED")]
    public void A_received_error_keeps_a_known_code_and_reads_an_unknown_one_as_internal(string sent, string read)
    {
        // The same rule as errors.ts fromSerialized: a newer peer must not break an older one, and
        // both languages must read the same wire the same way, so every switch on the code
        // (the MCP error text, the bridging error map) sees only codes this build knows.
        var received = PlatformBusException.From(new ErrorPayload { Code = sent, Message = "peer said so", Retryable = true });

        Assert.Equal(read, received.Code);
        Assert.Equal("peer said so", received.Message);
        Assert.True(received.Retryable);
    }
}
