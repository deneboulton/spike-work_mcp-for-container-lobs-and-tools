using System.Text.Json;
using System.Text.Json.Serialization;

namespace Fdc3.Core.Protocol;

// ============================================================================
// The PrivateChannel message exchanges, modelled from the vendored v2.2.3 bridging schemas
// (spec/fdc3/v2.2.3/packages/fdc3-schema/schemas/bridging/privateChannel*.schema.json).
//
// These are the traffic a result channel carries once it has crossed a socket, and they are the
// SPEC'S OWN shapes rather than ours — the deliberate opposite of the choice made for the
// container link (RemoteIntentMessages.cs). The reason is simply that the spec defines them:
// bridging has no addIntentListener, so intent DISCOVERY had to be invented for the container's
// process-local agent, but channel messaging is fully specified, and inventing a parallel dialect
// for a socket the standard already covers would make every conforming agent unable to speak it.
//
// All four are "Request only" exchanges — fire and forget, no response
// (agent-bridging/spec.md, "Individual message exchanges"). That is why nothing here has a
// response record and why the router answers none: an agent that broadcasts on a dead channel gets
// silence, and the spec gives no frame to say otherwise.
//
// The routing rule they all obey, verbatim (agent-bridging/spec.md, "PrivateChannels"):
//
//   "Broadcasts and event messages should be addressed to the Desktop Agent that created the
//   channel, which will route it to the relevant application and any other listeners. If any of
//   those listeners are remote, the message should be repeated back to the bridge, once for each
//   listener with the destination set as a full `AppIdentifier`. Both these messages and broadcast
//   messages MUST NOT be repeated back to the application that generated them. The source
//   information on repeated messages should be unmodified to ensure that the message is attributed
//   to the original source."
//
// And the state it obliges the bridge to keep, which is ResultChannelRegistry's whole reason for
// existing:
//
//   "For applications receiving a private channel as an `IntentResult`, the `AppIdentifier` with
//   `desktopAgent` field MUST be tracked against the private channel's id. This data MUST be
//   retained until the receiving application sends a `disconnect` message, after which it can be
//   discarded."
//
// NOT modelled, deliberately: PrivateChannel.eventListenerAdded / eventListenerRemoved. Those tell
// the bridge which lifecycle handlers the CREATOR has registered, so a Desktop Agent may skip
// sending events nobody is listening for. This bridge always forwards, so the optimisation has
// nothing to switch off, and a message whose only effect would be to suppress correct behaviour is
// better absent than half-honoured. Recorded in docs/FDC3-COVERAGE.md.
// ============================================================================

/// <summary>The <c>type</c> literals for the PrivateChannel exchanges, verbatim from the schema consts.</summary>
public static class PrivateChannelMessageTypes
{
    /// <summary><c>privateChannelBroadcastAgentRequest.schema.json</c> — "A request to broadcast on a PrivateChannel."</summary>
    public const string Broadcast = "PrivateChannel.broadcast";

    /// <summary><c>privateChannelOnAddContextListenerAgentRequest.schema.json</c> — a consumer started listening.</summary>
    public const string OnAddContextListener = "PrivateChannel.onAddContextListener";

    /// <summary><c>privateChannelOnUnsubscribeAgentRequest.schema.json</c> — a consumer's listener went away.</summary>
    public const string OnUnsubscribe = "PrivateChannel.onUnsubscribe";

    /// <summary><c>privateChannelOnDisconnectAgentRequest.schema.json</c> — a party left the channel for good.</summary>
    public const string OnDisconnect = "PrivateChannel.onDisconnect";

    /// <summary>Is <paramref name="type"/> one of the PrivateChannel exchanges this bridge routes?</summary>
    public static bool Is(string? type) => type is Broadcast or OnAddContextListener or OnUnsubscribe or OnDisconnect;
}

/// <summary>
/// <c>privateChannelBroadcastAgentRequest.schema.json</c> payload. Required:
/// <c>["channelId", "context"]</c> — "The Id of the PrivateChannel that the broadcast was sent on"
/// and "The context object that was the payload of a broadcast message."
///
/// <para>No <c>type</c> member, deliberately, and this is the one payload where saying so earns its
/// space: the discriminator belongs on the ENVELOPE. The house rule that a discriminated payload
/// record needs a serialized <c>type</c> is about envelopes, and applying it here put an extra key
/// inside a payload the schema closes with <c>"additionalProperties": false</c> — which a strict
/// agent rejects, while a permissive one strips it and says nothing. Both sibling payload records
/// have always been correct; only this one drifted, because the golden test round-tripped INBOUND
/// bytes and never asserted what we emit.</para>
/// </summary>
public sealed record PrivateChannelBroadcastPayload
{
    [JsonPropertyName("channelId")] public required string ChannelId { get; init; }
    [JsonPropertyName("context")] public required JsonElement Context { get; init; }
}

/// <summary>
/// The payload shared by <c>PrivateChannel.onAddContextListener</c> and
/// <c>PrivateChannel.onUnsubscribe</c>: required <c>["channelId", "contextType"]</c>, where
/// <c>contextType</c> is <c>oneOf [string, null]</c> — "Should be null for an untyped listener."
///
/// <para>Required-and-nullable is not the same as optional, and the difference is load-bearing
/// here: an untyped listener MUST send an explicit <c>null</c>, so a frame that simply omits the
/// member is malformed. Hence <see cref="ContextType"/> is a nullable property that is always
/// serialized, and the two message types keep one payload record because the schemas give them
/// identical properties.</para>
/// </summary>
public sealed record PrivateChannelListenerPayload
{
    [JsonPropertyName("channelId")] public required string ChannelId { get; init; }

    /// <summary>
    /// Null means an untyped listener (any context). <c>JsonIgnoreCondition.Never</c> overrides the
    /// codec's ignore-nulls default on this one member, because here a null is the VALUE the schema
    /// requires rather than an absent optional — omitting it emits a frame a conforming agent
    /// rejects.
    /// </summary>
    [JsonPropertyName("contextType")]
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? ContextType { get; init; }
}

/// <summary>
/// <c>privateChannelOnDisconnectAgentRequest.schema.json</c> payload. Required:
/// <c>["channelId"]</c> — the only member; a disconnect says nothing about types because it ends
/// every listener the disconnecting party had.
/// </summary>
public sealed record PrivateChannelDisconnectPayload
{
    [JsonPropertyName("channelId")] public required string ChannelId { get; init; }
}
