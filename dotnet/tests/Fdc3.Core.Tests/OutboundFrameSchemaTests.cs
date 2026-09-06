using System.Text.Json;
using System.Text.Json.Serialization;
using Fdc3.Core.Protocol;

namespace Fdc3.Core.Tests;

/// <summary>
/// What the bridge EMITS, held to the vendored bridging schemas.
///
/// <para>The bulk of the coverage is not in this file: <see cref="FakeAgentChannel"/> evaluates
/// every frame the bridge sends against <see cref="BridgingSchemas"/>, so each connection,
/// fan-out, relay and channel test in this suite is also a conformance test for the frames it
/// provoked. What lives here is the rest — the checker's own integrity, the one production
/// frame builder no test in this project drives through a socket, and the mutation that proves
/// the check has teeth.</para>
/// </summary>
public sealed class OutboundFrameSchemaTests
{
    // --- the map is honest ---------------------------------------------------

    /// <summary>
    /// Every schema the map names is a real vendored file that builds, with every <c>$ref</c> it
    /// reaches resolved. A typo in the map would otherwise surface as "no such schema" the first
    /// time a frame of that type is sent, which is the wrong test to fail.
    /// </summary>
    [Fact]
    public void Every_mapped_schema_is_vendored_and_builds()
    {
        foreach (var name in BridgingSchemas.ByType.Values.SelectMany(n => n).Distinct())
        {
            Assert.NotNull(BridgingSchemas.Get(name));
        }
    }

    /// <summary>
    /// The map covers every <c>type</c> constant the bridge can put on a socket, so a new message
    /// added to the protocol cannot be sent unchecked. Read from the code's own constants rather
    /// than listed again here.
    /// </summary>
    [Fact]
    public void Every_type_the_bridge_can_send_is_mapped()
    {
        string[] emitted =
        [
            ConnectionStepTypes.Hello, ConnectionStepTypes.AuthenticationFailed, ConnectionStepTypes.ConnectedAgentsUpdate,
            IntentMessageTypes.FindIntentRequest, IntentMessageTypes.FindIntentsByContextRequest, IntentMessageTypes.RaiseIntentRequest,
            IntentMessageTypes.FindIntentResponse, IntentMessageTypes.FindIntentsByContextResponse,
            IntentMessageTypes.RaiseIntentResponse, IntentMessageTypes.RaiseIntentResultResponse,
            PrivateChannelMessageTypes.Broadcast, PrivateChannelMessageTypes.OnAddContextListener,
            PrivateChannelMessageTypes.OnUnsubscribe, PrivateChannelMessageTypes.OnDisconnect,
        ];
        foreach (var type in emitted) Assert.Contains(type, BridgingSchemas.ByType.Keys);
        foreach (var request in new[] { "openRequest", "findInstancesRequest", "getAppMetadataRequest" })
        {
            Assert.True(UnsupportedExchanges.TryResponseType(request, out var response));
            Assert.Contains(response, BridgingSchemas.ByType.Keys);
        }
    }

    /// <summary>
    /// The three constructs <see cref="BridgingSchemas"/> rewrites at load are still in the
    /// vendored text. When a spec bump fixes one, this goes red and the corresponding rewrite is
    /// deleted — a normalisation that has outlived its reason would otherwise keep quietly
    /// loosening the check.
    /// </summary>
    [Fact]
    public void The_vendored_schema_constructs_the_checker_normalises_are_still_present()
    {
        Assert.Contains("\"unevaluatedProperties\"", BridgingSchemas.RawText("api/api.schema.json"));
        Assert.Contains("\"oneOf\"", BridgingSchemas.RawText("api/common.schema.json"));
        Assert.Contains("\"oneOf\"", BridgingSchemas.RawText("bridging/common.schema.json"));
        Assert.Matches("\"items\":\\s*\\[", BridgingSchemas.RawText("bridging/common.schema.json"));
    }

    // --- the one builder nothing here sends over a socket ----------------------

    /// <summary>
    /// The refusal frame for an unimplemented exchange. Driven end to end only in
    /// <c>Platform.Server.Tests</c>, whose fake agent does not run the schema check, so the bytes
    /// are asserted here directly — all three response types, since each exchange's
    /// <c>*BridgeErrorResponse</c> schema constrains <c>payload.error</c> to a different union.
    /// </summary>
    [Theory]
    [InlineData("openRequest")]
    [InlineData("findInstancesRequest")]
    [InlineData("getAppMetadataRequest")]
    public void An_unsupported_exchange_refusal_is_schema_valid(string requestType)
    {
        Assert.True(UnsupportedExchanges.TryResponseType(requestType, out var responseType));
        var frame = UnsupportedExchanges.Refusal(responseType, "req-1", "openfin-container", DateTimeOffset.Parse("2026-09-06T10:00:00Z"));

        Assert.Null(BridgingSchemas.Check(Encode(frame)));
    }

    // --- the check has teeth ---------------------------------------------------

    /// <summary>
    /// The defect this whole check exists for, re-introduced: a serialized <c>type</c> INSIDE a
    /// <c>PrivateChannel.broadcast</c> payload, which the schema closes with
    /// <c>additionalProperties: false</c>. It round-tripped every golden test for as long as the
    /// bug lived, because those tests bound inbound bytes and never asserted what we emit.
    /// </summary>
    [Fact]
    public void A_stray_type_inside_a_broadcast_payload_is_refused()
    {
        var good = new BridgeRequestMessage
        {
            Type = PrivateChannelMessageTypes.Broadcast,
            Payload = JsonSerializer.SerializeToElement(
                new PrivateChannelBroadcastPayload { ChannelId = "pc-1", Context = JsonDocument.Parse("""{"type":"demo.fx.quote"}""").RootElement },
                Fdc3Json.Options),
            Meta = new BridgeRequestMeta
            {
                RequestUuid = "r-1",
                Timestamp = DateTimeOffset.Parse("2026-09-06T10:00:00Z"),
                // An app, not just an agent: the PrivateChannel schemas type `meta.source` as
                // `AppRequestSource` (an AppIdentifier), which is the creator's identity.
                Source = new BridgeParticipantIdentifier { AppId = "fx-trader", InstanceId = "inst-1", DesktopAgent = "openfin-container" },
            },
        };
        Assert.Null(BridgingSchemas.Check(Encode(good)));

        var mutated = good with
        {
            Payload = JsonSerializer.SerializeToElement(
                new BroadcastPayloadWithStrayType { ChannelId = "pc-1", Context = JsonDocument.Parse("""{"type":"demo.fx.quote"}""").RootElement },
                Fdc3Json.Options),
        };
        var detail = BridgingSchemas.Check(Encode(mutated));
        Assert.NotNull(detail);
        Assert.Contains("privateChannelBroadcastBridgeRequest", detail);
    }

    /// <summary>
    /// A timestamp the schema's <c>format: date-time</c> rejects. Proves format assertion is ON —
    /// JsonSchema.Net treats <c>format</c> as an annotation unless asked, and a checker that
    /// waved <c>"yesterday"</c> through would be validating strings, not dates.
    /// </summary>
    [Fact]
    public void A_timestamp_that_is_not_a_date_time_is_refused()
    {
        var frame = JsonDocument.Parse("""
            { "type": "hello",
              "payload": { "desktopAgentBridgeVersion": "1.0", "supportedFDC3Versions": ["2.2"], "authRequired": false },
              "meta": { "timestamp": "yesterday" } }
            """).RootElement;

        var detail = BridgingSchemas.Check(frame);
        Assert.NotNull(detail);
        Assert.Contains("timestamp", detail);
    }

    /// <summary>
    /// A stray member inside an identity node. The identifiers close themselves with
    /// <c>unevaluatedProperties: false</c>, the one keyword the checker's normalisation drops, so
    /// this is the mutation that proves the by-hand closedness check covers the gap.
    /// </summary>
    [Fact]
    public void A_stray_member_inside_meta_source_is_refused()
    {
        var frame = JsonDocument.Parse("""
            { "type": "findIntentRequest",
              "payload": { "intent": "ViewChart" },
              "meta": { "requestUuid": "r-1", "timestamp": "2026-09-06T10:00:00Z",
                        "source": { "appId": "fx-trader", "desktopAgent": "openfin-container", "type": "leak" } } }
            """).RootElement;

        var detail = BridgingSchemas.Check(frame);
        Assert.NotNull(detail);
        Assert.Contains("meta.source", detail);
        Assert.Contains("type", detail);
    }

    /// <summary>A type the bridge has no bridge-direction schema for is a finding, not a pass.</summary>
    [Fact]
    public void An_unmapped_type_is_refused()
    {
        var frame = JsonDocument.Parse("""{ "type": "handshake", "payload": {}, "meta": {} }""").RootElement;
        Assert.Contains("not a type the bridging protocol defines for bridge → agent", BridgingSchemas.Check(frame));
    }

    private static JsonElement Encode<T>(T message) =>
        JsonDocument.Parse(BridgingFrameCodec.Encode(message)).RootElement;

    /// <summary>The historic bug's shape: the house rule for envelopes, misapplied to a payload.</summary>
    private sealed record BroadcastPayloadWithStrayType
    {
        [JsonPropertyName("type")] public string Type => PrivateChannelMessageTypes.Broadcast;
        [JsonPropertyName("channelId")] public required string ChannelId { get; init; }
        [JsonPropertyName("context")] public required JsonElement Context { get; init; }
    }
}
