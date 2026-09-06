using System.Text.Json;
using Fdc3.Core.Protocol;

namespace Fdc3.Core.Tests;

/// <summary>
/// The agent → bridge half of <see cref="BridgingSchemaCatalog"/>: what an agent SENDS, held to
/// the <c>*Agent*</c> schemas. The bridge → agent half is exercised by every test in this suite
/// through <see cref="FakeAgentChannel"/>, and pinned in <see cref="OutboundFrameSchemaTests"/>.
/// </summary>
public sealed class BridgingSchemaCatalogTests
{
    private static readonly BridgingSchemaCatalog Catalog = BridgingSchemas.Catalog;

    private static JsonElement Json(ReadOnlyMemory<byte> utf8) => JsonDocument.Parse(utf8).RootElement;
    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;

    /// <summary>The handshake every test in this suite connects with is, itself, conformant.</summary>
    [Fact]
    public void The_suites_handshake_fixture_is_schema_valid() =>
        Assert.Null(Catalog.Validate(Json(Frames.Handshake("acme")), FrameDirection.AgentToBridge));

    /// <summary>
    /// Every <c>type</c> the bridge accepts on a socket — routed, refused or dropped — has an
    /// agent-direction schema, so the inbound check can never report "unknown" for a frame the
    /// bridge then goes on to handle.
    /// </summary>
    [Fact]
    public void Every_type_the_bridge_accepts_is_mapped()
    {
        string[] accepted =
        [
            ConnectionStepTypes.Handshake,
            IntentMessageTypes.FindIntentRequest, IntentMessageTypes.FindIntentsByContextRequest, IntentMessageTypes.RaiseIntentRequest,
            IntentMessageTypes.FindIntentResponse, IntentMessageTypes.FindIntentsByContextResponse,
            IntentMessageTypes.RaiseIntentResponse, IntentMessageTypes.RaiseIntentResultResponse,
            "openRequest", "findInstancesRequest", "getAppMetadataRequest", "broadcastRequest",
            PrivateChannelMessageTypes.Broadcast, PrivateChannelMessageTypes.OnAddContextListener,
            PrivateChannelMessageTypes.OnUnsubscribe, PrivateChannelMessageTypes.OnDisconnect,
            "PrivateChannel.eventListenerAdded", "PrivateChannel.eventListenerRemoved",
        ];
        foreach (var type in accepted) Assert.True(Catalog.Defines(type, FrameDirection.AgentToBridge), type);
    }

    /// <summary>
    /// The agent-direction twin is the one applied: a <c>raiseIntentRequest</c> whose
    /// <c>meta.source</c> names only an agent is legal on the generic <c>agentRequest</c> envelope
    /// but not on the raise's own base, which types the field <c>AppRequestSource</c>. This is the
    /// frame the bridge currently accepts leniently (docs/FDC3-COVERAGE.md, recorded deviation),
    /// so the check must be what tells an operator it happened.
    /// </summary>
    [Fact]
    public void An_inbound_raise_with_an_agent_only_source_is_reported()
    {
        var detail = Catalog.Validate(Json("""
            { "type": "raiseIntentRequest",
              "payload": { "intent": "ViewChart", "context": { "type": "fdc3.instrument", "id": { "ticker": "AAPL" } },
                           "app": { "appId": "blotter", "desktopAgent": "zenith" } },
              "meta": { "requestUuid": "r-1", "timestamp": "2026-09-06T10:00:00Z",
                        "source": { "desktopAgent": "acme" },
                        "destination": { "appId": "blotter", "desktopAgent": "zenith" } } }
            """), FrameDirection.AgentToBridge);

        Assert.NotNull(detail);
        Assert.Contains("appId", detail);
    }

    [Fact]
    public void A_conformant_inbound_raise_passes() =>
        Assert.Null(Catalog.Validate(Json("""
            { "type": "raiseIntentRequest",
              "payload": { "intent": "ViewChart", "context": { "type": "fdc3.instrument", "id": { "ticker": "AAPL" } },
                           "app": { "appId": "blotter", "desktopAgent": "zenith" } },
              "meta": { "requestUuid": "r-1", "timestamp": "2026-09-06T10:00:00Z",
                        "source": { "appId": "acme-app", "instanceId": "a-1" },
                        "destination": { "appId": "blotter", "desktopAgent": "zenith" } } }
            """), FrameDirection.AgentToBridge));

    /// <summary>A bridge-only type arriving FROM an agent is a finding, not a pass — the twin sets do not overlap on connection steps.</summary>
    [Fact]
    public void A_bridge_only_type_from_an_agent_is_refused() =>
        Assert.Contains("not a type the bridging protocol defines for agent → bridge",
            Catalog.Validate(Json("""{ "type": "hello", "payload": {}, "meta": {} }"""), FrameDirection.AgentToBridge));

    /// <summary>
    /// The context catalog and the bridging catalog share one embedded set, and the context
    /// catalog must index standard types from the context documents alone: a bridging schema pins
    /// a <c>type</c> const too (<c>hello</c>), and a flat namespace would have indexed it.
    /// </summary>
    [Fact]
    public void The_shared_set_does_not_leak_bridging_types_into_the_context_catalog()
    {
        Assert.False(Contexts.Standard.IsStandardType("hello"));
        Assert.False(Contexts.Standard.IsStandardType("raiseIntentRequest"));
        Assert.True(Contexts.Standard.IsStandardType("fdc3.instrument"));
    }
}
