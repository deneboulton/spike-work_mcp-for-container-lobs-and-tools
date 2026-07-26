using System.Text;
using System.Text.Json;
using Fdc3.Core.Protocol;

namespace Fdc3.Core.Tests;

/// <summary>
/// The codec's job is to be the one place a hostile local process meets our parser, so these
/// tests are mostly about refusal: every malformed shape must produce a *reason*, and none of
/// them may throw.
/// </summary>
public class BridgingFrameCodecTests
{
    [Fact]
    public void Decodes_a_well_formed_frame()
    {
        var result = BridgingFrameCodec.Decode(Frames.Utf8("""{"type":"handshake","payload":{},"meta":{}}""").Span);

        Assert.True(result.IsOk);
        using var frame = result.Frame!;
        Assert.Equal("handshake", frame.Type);
    }

    [Theory]
    // The four structural requirements every bridging message schema states:
    // required: ["type", "payload", "meta"], with payload and meta typed as objects.
    [InlineData("not json at all", FrameRejection.NotJson)]
    [InlineData("""{"type":"hello","payload":{},"meta":{}} trailing""", FrameRejection.NotJson)]
    [InlineData("""["hello"]""", FrameRejection.NotAnObject)]
    [InlineData("""{"payload":{},"meta":{}}""", FrameRejection.MissingType)]
    [InlineData("""{"type":"","payload":{},"meta":{}}""", FrameRejection.MissingType)]
    [InlineData("""{"type":42,"payload":{},"meta":{}}""", FrameRejection.MissingType)]
    [InlineData("""{"type":"hello","meta":{}}""", FrameRejection.MissingPayload)]
    [InlineData("""{"type":"hello","payload":"nope","meta":{}}""", FrameRejection.MissingPayload)]
    [InlineData("""{"type":"hello","payload":{}}""", FrameRejection.MissingMeta)]
    public void Rejects_malformed_frames_with_a_reason_and_no_exception(string json, FrameRejection expected)
    {
        var result = BridgingFrameCodec.Decode(Frames.Utf8(json).Span);

        Assert.False(result.IsOk);
        Assert.Equal(expected, result.Rejection);
        Assert.False(string.IsNullOrWhiteSpace(result.Reason));
    }

    [Fact]
    public void Rejects_an_oversized_frame_without_parsing_it()
    {
        // Bigger than the budget AND invalid JSON: if the size check did not come first, this
        // would be reported as a parse failure, and the operational story ("a peer is sending
        // us megabytes") would be lost.
        var oversized = Encoding.UTF8.GetBytes(new string('x', 2048));

        var result = BridgingFrameCodec.Decode(oversized, maxFrameBytes: 1024);

        Assert.Equal(FrameRejection.TooLarge, result.Rejection);
        Assert.Contains("2048", result.Reason);
    }

    [Fact]
    public void Binds_a_frame_to_its_typed_message()
    {
        var result = BridgingFrameCodec.Decode(Frames.Handshake("acme").Span);
        using var frame = result.Frame!;

        var handshake = frame.Bind<HandshakeMessage>();

        Assert.NotNull(handshake);
        Assert.Equal("acme", handshake.Payload.RequestedName);
        Assert.Equal("2.2", handshake.Payload.ImplementationMetadata.Fdc3Version);
        Assert.True(handshake.Payload.ImplementationMetadata.OptionalFeatures.DesktopAgentBridging);
    }

    [Fact]
    public void Binding_returns_null_when_a_required_schema_field_is_missing()
    {
        // `requestedName` is in connectionStep3Handshake's required list. A frame without it
        // is structurally a bridging message and semantically not a handshake — the codec must
        // say so by returning null rather than by throwing into a receive loop.
        var result = BridgingFrameCodec.Decode(Frames.Utf8("""
            {"type":"handshake","payload":{"channelsState":{}},"meta":{"requestUuid":"r","timestamp":"2026-07-26T10:00:00Z"}}
            """).Span);
        using var frame = result.Frame!;

        Assert.Null(frame.Bind<HandshakeMessage>());
    }

    [Fact]
    public void Hello_serializes_the_field_names_the_schema_declares()
    {
        var hello = new HelloMessage
        {
            Payload = new HelloPayload
            {
                DesktopAgentBridgeVersion = "0.1.0",
                SupportedFdc3Versions = ["2.2"],
                AuthRequired = false,
            },
            Meta = new HelloMeta { Timestamp = DateTimeOffset.Parse("2026-07-26T10:00:00Z") },
        };

        using var json = JsonDocument.Parse(BridgingFrameCodec.Encode(hello));
        var root = json.RootElement;

        // `type` is a serialized, expression-bodied discriminator: without it the peer drops
        // the frame and the connection stalls with no error anywhere.
        Assert.Equal("hello", root.GetProperty("type").GetString());
        var payload = root.GetProperty("payload");
        Assert.Equal("0.1.0", payload.GetProperty("desktopAgentBridgeVersion").GetString());
        // Verbatim from the schema, shouty middle and all — no naming policy produces this.
        Assert.Equal("2.2", payload.GetProperty("supportedFDC3Versions")[0].GetString());
        Assert.False(payload.GetProperty("authRequired").GetBoolean());
        // Optional and absent: omitted, not null. `additionalProperties: false` schemas are
        // unforgiving about extra keys, and an explicit null is an extra key.
        Assert.False(payload.TryGetProperty("authToken", out _));
        // connectionStep2Hello's meta permits ONLY timestamp.
        Assert.Single(root.GetProperty("meta").EnumerateObject());
    }

    [Fact]
    public void Identity_records_round_trip_both_arms_of_the_source_union()
    {
        // common.schema.json models RequestSource as oneOf AppIdentifier | DesktopAgentIdentifier.
        // Null-omitting serialization is what keeps one C# record faithful to both arms.
        var agentOnly = BridgeParticipantIdentifier.ForAgent("acme");
        var app = new BridgeParticipantIdentifier { AppId = "blotter", InstanceId = "i-1", DesktopAgent = "acme" };

        using var agentJson = JsonDocument.Parse(Fdc3Json.ToJson(agentOnly));
        using var appJson = JsonDocument.Parse(Fdc3Json.ToJson(app));

        Assert.Single(agentJson.RootElement.EnumerateObject());
        Assert.True(agentOnly.IsAgentOnly);
        Assert.Equal(3, appJson.RootElement.EnumerateObject().Count());
        Assert.False(app.IsAgentOnly);
    }

    [Fact]
    public void Connected_agents_update_carries_the_bridge_assigned_name_on_every_agent()
    {
        // DesktopAgentImplementationMetadata's whole reason to exist: it is
        // BaseImplementationMetadata with `desktopAgent` added AND made required.
        var metadata = DesktopAgentImplementationMetadata.From(
            new BaseImplementationMetadata
            {
                Fdc3Version = "2.2",
                Provider = "test-agent",
                OptionalFeatures = new OptionalFeatures
                {
                    OriginatingAppMetadata = false,
                    UserChannelMembershipApis = false,
                    DesktopAgentBridging = true,
                },
            },
            assignedName: "acme");

        using var json = JsonDocument.Parse(Fdc3Json.ToJson(metadata));

        Assert.Equal("acme", json.RootElement.GetProperty("desktopAgent").GetString());
        Assert.True(json.RootElement.GetProperty("optionalFeatures").GetProperty("DesktopAgentBridging").GetBoolean());
    }
}
