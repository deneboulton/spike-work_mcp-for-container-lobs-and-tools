using System.Text.Json;
using Fdc3.Core.Protocol;

namespace Fdc3.Core.Tests;

/// <summary>
/// Golden-JSON parity for the intent surface — the C# half of the pair whose TS half is
/// packages/fdc3-agent/test/wire.test.ts. The SAME fixtures are asserted on both sides, so a
/// drift from the vendored v2.2.3 schema fails one suite or the other. Every fixture is a
/// literal from the schema shapes in IntentApiTypes.cs / IntentMessages.cs / BridgingEnvelopes.cs.
/// </summary>
public sealed class IntentWireGoldenTests
{
    private static T Bind<T>(string json) where T : class
    {
        var decoded = BridgingFrameCodec.Decode(System.Text.Encoding.UTF8.GetBytes(json));
        Assert.True(decoded.IsOk, decoded.Reason);
        using var frame = decoded.Frame!;
        var bound = frame.Bind<T>();
        Assert.NotNull(bound);
        return bound!;
    }

    [Fact]
    public void FindIntentResponse_round_trips_with_an_AppIntent()
    {
        const string json = """
        {
          "type": "findIntentResponse",
          "payload": { "appIntent": {
            "intent": { "name": "CreateFxOrder" },
            "apps": [
              { "appId": "fx-trader", "instanceId": "inst-1", "desktopAgent": "openfin-container", "title": "fx-trader desk", "resultType": "fdc3.fx.order" },
              { "appId": "fx-sales", "desktopAgent": "openfin-container", "title": "FX Sales" }
            ] } },
          "meta": { "requestUuid": "req-1", "responseUuid": "res-1", "timestamp": "2026-07-27T10:00:00.000Z", "sources": [ { "desktopAgent": "openfin-container" } ] }
        }
        """;

        var msg = Bind<BridgeResponseMessage>(json);
        Assert.Equal(IntentMessageTypes.FindIntentResponse, msg.Type);
        var payload = msg.Payload.Deserialize<FindIntentSuccessResponsePayload>(Fdc3Json.Options)!;
        Assert.Equal("CreateFxOrder", payload.AppIntent.Intent.Name);
        Assert.Equal(2, payload.AppIntent.Apps.Count);
        Assert.Null(payload.AppIntent.Apps[1].InstanceId); // the latent has no instance
        Assert.Equal("openfin-container", Assert.Single(msg.Meta.Sources!).DesktopAgent);
    }

    [Fact]
    public void RaiseIntent_two_phase_round_trips()
    {
        const string resolutionJson = """
        {
          "type": "raiseIntentResponse",
          "payload": { "intentResolution": { "intent": "CreateFxOrder", "source": { "appId": "fx-trader", "instanceId": "inst-1", "desktopAgent": "openfin-container" } } },
          "meta": { "requestUuid": "req-2", "responseUuid": "res-2a", "timestamp": "2026-07-27T10:00:01.000Z", "sources": [ { "desktopAgent": "openfin-container" } ] }
        }
        """;
        var res = Bind<BridgeResponseMessage>(resolutionJson).Payload.Deserialize<RaiseIntentSuccessResponsePayload>(Fdc3Json.Options)!;
        Assert.Equal("inst-1", res.IntentResolution.Source.InstanceId); // MUST be set

        const string resultJson = """
        {
          "type": "raiseIntentResultResponse",
          "payload": { "intentResult": { "context": { "type": "fdc3.fx.orderStatus", "status": "FILLED" } } },
          "meta": { "requestUuid": "req-2", "responseUuid": "res-2b", "timestamp": "2026-07-27T10:00:05.000Z", "sources": [ { "desktopAgent": "openfin-container" } ] }
        }
        """;
        var result = Bind<BridgeResponseMessage>(resultJson).Payload.Deserialize<RaiseIntentResultSuccessResponsePayload>(Fdc3Json.Options)!;
        Assert.Equal("fdc3.fx.orderStatus", result.IntentResult.Context!.Value.GetProperty("type").GetString());
    }

    [Fact]
    public void Error_response_round_trips_with_an_fdc3_error_literal()
    {
        const string json = """
        {
          "type": "raiseIntentResponse",
          "payload": { "error": "TargetAppUnavailable" },
          "meta": { "requestUuid": "req-3", "responseUuid": "res-3", "timestamp": "2026-07-27T10:00:00.000Z", "errorSources": [ { "desktopAgent": "openfin-container" } ], "errorDetails": [ "TargetAppUnavailable" ] }
        }
        """;
        var msg = Bind<BridgeErrorResponseMessage>(json);
        Assert.Equal(ResolveError.TargetAppUnavailable, msg.Payload.Error);
        Assert.Equal("openfin-container", Assert.Single(msg.Meta.ErrorSources).DesktopAgent);
        // `errorDetails` is not the place for "'nope' does not resolve intent 'CreateFxOrder'":
        // `common.schema.json#/$defs/BridgeResponseErrorDetails` gives its items as
        // `api/common.schema.json#/$defs/ErrorMessages`, so a bridgeErrorResponse's single error
        // source is answered with the same literal the payload carries — the explanation goes to
        // the bridge's log.
        Assert.Equal(ResolveError.TargetAppUnavailable, Assert.Single(msg.Meta.ErrorDetails));
    }

    [Fact]
    public void Prose_in_errorDetails_does_not_bind()
    {
        const string json = """
        {
          "type": "raiseIntentResponse",
          "payload": { "error": "TargetAppUnavailable" },
          "meta": { "requestUuid": "req-4", "responseUuid": "res-4", "timestamp": "2026-07-27T10:00:00.000Z", "errorSources": [ { "desktopAgent": "openfin-container" } ], "errorDetails": [ "'nope' does not resolve intent 'CreateFxOrder'" ] }
        }
        """;
        // The inbound half of the same rule, and the reason ResponseErrorDetail refuses a
        // non-member rather than shrugging: a golden test that accepted prose on the way IN would
        // no longer be evidence about what a conforming agent may send us, and this repo's claim
        // is conformance in both directions.
        var decoded = BridgingFrameCodec.Decode(System.Text.Encoding.UTF8.GetBytes(json));
        Assert.True(decoded.IsOk, decoded.Reason);
        using var frame = decoded.Frame!;
        Assert.Null(frame.Bind<BridgeErrorResponseMessage>());
    }

    [Fact]
    public void RaiseIntentRequest_carries_a_required_app_target()
    {
        const string json = """
        {
          "type": "raiseIntentRequest",
          "payload": { "intent": "CreateFxOrder", "context": { "type": "fdc3.fx.order", "symbol": "EURUSD" }, "app": { "appId": "fx-trader", "desktopAgent": "openfin-container" } },
          "meta": { "requestUuid": "req-4", "timestamp": "2026-07-27T10:00:00.000Z", "source": { "appId": "acme-app" } }
        }
        """;
        var msg = Bind<AgentRequestMessage>(json);
        var payload = msg.Payload.Deserialize<RaiseIntentRequestPayload>(Fdc3Json.Options)!;
        Assert.Equal("fx-trader", payload.App.AppId);
        Assert.Equal("fdc3.fx.order", payload.Context.GetProperty("type").GetString());
    }

    [Fact]
    public void Constructed_records_serialize_to_the_expected_field_names()
    {
        // The other direction: a record we build must emit the vendored field names verbatim.
        var resolution = new IntentResolution
        {
            Intent = "CreateFxOrder",
            Source = new AppIdentifier { AppId = "fx-trader", InstanceId = "inst-1", DesktopAgent = "openfin-container" },
        };
        var json = JsonSerializer.Serialize(resolution, Fdc3Json.Options);
        using var doc = JsonDocument.Parse(json);
        Assert.Equal("CreateFxOrder", doc.RootElement.GetProperty("intent").GetString());
        Assert.Equal("inst-1", doc.RootElement.GetProperty("source").GetProperty("instanceId").GetString());
        // A void result is the empty object — no `context` key.
        Assert.False(JsonDocument.Parse(JsonSerializer.Serialize(IntentResult.Void, Fdc3Json.Options)).RootElement.TryGetProperty("context", out _));
    }
}
