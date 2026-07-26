using System.Text.Json;
using System.Text.Json.Serialization;

namespace Fdc3.Core.Protocol;

// ============================================================================
// The Bridge Connection Protocol (BCP) messages, modelled from
// spec/fdc3/v2.2.3/packages/fdc3-schema/schemas/bridging/connectionStep*.schema.json.
//
// Two spec facts shape every record below, and both invert the intuitive design:
//
//   1. THE BRIDGE SPEAKS FIRST. "When a new connection is made to the Desktop Agent
//      Bridge websocket, it sends a `hello` message" (agent-bridging/spec.md, step 2).
//      A client that opens with a connect request is not speaking this protocol.
//
//   2. THE BRIDGE ASSIGNS THE NAME. "The bridge is ultimately responsible for assigning
//      each Desktop Agent a name and for routing messages using those names. Desktop
//      Agents MUST accept the name they are assigned by the bridge." (ibid, Bridge
//      Connection Protocol). Hence `requestedName` on the way in and `addAgent` on the
//      way out — a proposal and a decision, never one field.
//
// Every record carries its `type` as a serialized, expression-bodied property. The
// connectionStep schema pins the legal set to a four-member enum and each step then
// narrows it with a `const`, so a missing discriminator is not a cosmetic slip: the peer
// drops the frame and the connection stalls with no error anywhere.
// ============================================================================

/// <summary>
/// <c>connectionStep.schema.json</c>: "Identifies the type of the connection step message",
/// <c>enum: ["hello", "handshake", "authenticationFailed", "connectedAgentsUpdate"]</c>.
/// Nothing else may appear in the <c>type</c> of a connection-step message.
/// </summary>
public static class ConnectionStepTypes
{
    public const string Hello = "hello";
    public const string Handshake = "handshake";
    public const string AuthenticationFailed = "authenticationFailed";
    public const string ConnectedAgentsUpdate = "connectedAgentsUpdate";
}

// --- meta -------------------------------------------------------------------
//
// connectionStep.schema.json#/$defs/ConnectionStepMeta permits {requestUuid, timestamp,
// responseUuid} with only `timestamp` required — but each individual step narrows that,
// and the narrowing is the interesting part, so the meta types are modelled per step
// rather than as one permissive bag. `hello` legitimately has no requestUuid (it precedes
// any request); `authenticationFailed` and `connectedAgentsUpdate` require both uuids.

/// <summary>
/// <c>connectionStep2Hello.schema.json</c> meta: <c>{ timestamp }</c>,
/// <c>additionalProperties: false</c>, <c>required: ["timestamp"]</c>. No uuid at all —
/// hello is unsolicited, so there is nothing yet to correlate to.
/// </summary>
public sealed record HelloMeta
{
    [JsonPropertyName("timestamp")] public required DateTimeOffset Timestamp { get; init; }
}

/// <summary>
/// <c>connectionStep3Handshake.schema.json</c> meta: <c>required: ["requestUuid","timestamp"]</c>.
/// The spec is explicit about what that uuid is for: "This ... will be used to link the
/// handshake message to a response from the Desktop Agent Bridge that assigns it a name."
/// </summary>
public sealed record HandshakeMeta
{
    [JsonPropertyName("requestUuid")] public required string RequestUuid { get; init; }
    [JsonPropertyName("timestamp")] public required DateTimeOffset Timestamp { get; init; }
}

/// <summary>
/// The meta shared by the two bridge-authored responses in the connection flow
/// (<c>authenticationFailed</c>, <c>connectedAgentsUpdate</c>): both declare
/// <c>required: ["requestUuid", "responseUuid", "timestamp"]</c>.
/// </summary>
public sealed record ConnectionResponseMeta
{
    [JsonPropertyName("requestUuid")] public required string RequestUuid { get; init; }
    [JsonPropertyName("responseUuid")] public required string ResponseUuid { get; init; }
    [JsonPropertyName("timestamp")] public required DateTimeOffset Timestamp { get; init; }
}

// --- step 2: hello (bridge -> agent) ----------------------------------------

/// <summary>
/// Payload of <c>connectionStep2Hello.schema.json</c>.
/// <c>required: ["desktopAgentBridgeVersion", "supportedFDC3Versions", "authRequired"]</c>;
/// <c>authToken</c> optional — "An optional Desktop Agent Bridge JWT authentication token
/// if the Desktop Agent want to authenticate a bridge."
///
/// <c>supportedFDC3Versions</c> keeps its shouty middle: the schema spells it exactly so,
/// and no naming policy would produce it from a C# identifier — hence the explicit
/// attribute, and hence the rule that every field on this wire carries one.
/// </summary>
public sealed record HelloPayload
{
    [JsonPropertyName("desktopAgentBridgeVersion")] public required string DesktopAgentBridgeVersion { get; init; }
    [JsonPropertyName("supportedFDC3Versions")] public required IReadOnlyList<string> SupportedFdc3Versions { get; init; }
    [JsonPropertyName("authRequired")] public required bool AuthRequired { get; init; }
    [JsonPropertyName("authToken")] public string? AuthToken { get; init; }
}

/// <summary>
/// Step 2. The bridge's opening move, and an agent's proof it reached a bridge rather than
/// some other websocket: the spec tells agents to check
/// <c>msg.type === "hello" &amp;&amp; msg.payload.desktopAgentBridgeVersion</c>.
/// </summary>
public sealed record HelloMessage
{
    [JsonPropertyName("type")] public string Type => ConnectionStepTypes.Hello;
    [JsonPropertyName("payload")] public required HelloPayload Payload { get; init; }
    [JsonPropertyName("meta")] public required HelloMeta Meta { get; init; }
}

// --- step 3: handshake (agent -> bridge) ------------------------------------

/// <summary>
/// Payload of <c>connectionStep3Handshake.schema.json</c>.
/// <c>required: ["implementationMetadata", "requestedName", "channelsState"]</c>;
/// <c>authToken</c> optional.
///
/// <c>channelsState</c> is "a mapping of channel id to an array of Context objects, one per
/// type found in the channel, most recent first". Contexts stay as <see cref="JsonElement"/>:
/// this library implements the connection protocol, not channel messaging, and the only
/// thing the connection flow does with a context is compare its <c>type</c> during the step-5
/// merge (see <see cref="ChannelsState"/>). Parsing the full context taxonomy to move it
/// through untouched would be work with a drift risk and no reader.
/// </summary>
public sealed record HandshakePayload
{
    [JsonPropertyName("implementationMetadata")] public required BaseImplementationMetadata ImplementationMetadata { get; init; }
    [JsonPropertyName("requestedName")] public required string RequestedName { get; init; }
    [JsonPropertyName("channelsState")] public required IReadOnlyDictionary<string, IReadOnlyList<JsonElement>> ChannelsState { get; init; }
    [JsonPropertyName("authToken")] public string? AuthToken { get; init; }
}

/// <summary>
/// Step 3. The agent's reply to hello: who it is, what name it would like, what its channels
/// hold, and (if the bridge said <c>authRequired</c>) a JWT.
/// </summary>
public sealed record HandshakeMessage
{
    [JsonPropertyName("type")] public string Type => ConnectionStepTypes.Handshake;
    [JsonPropertyName("payload")] public required HandshakePayload Payload { get; init; }
    [JsonPropertyName("meta")] public required HandshakeMeta Meta { get; init; }
}

// --- step 4: authenticationFailed (bridge -> agent) -------------------------

/// <summary>
/// Payload of <c>connectionStep4AuthenticationFailed.schema.json</c>: a single optional
/// <c>message</c> string, <c>additionalProperties: false</c>, and no <c>required</c> list.
///
/// The message is for the operator's log, not the client's control flow — it must never
/// disclose which check failed (unknown key vs bad signature vs name refused). A local
/// process probing the loopback socket learns "no" and nothing else.
/// </summary>
public sealed record AuthenticationFailedPayload
{
    [JsonPropertyName("message")] public string? Message { get; init; }
}

/// <summary>
/// Step 4, failure branch. "If the signature can't be verified, the bridge should respond
/// with the below authentication failed message and the socket should be disconnected by the
/// bridge" — so this frame is always immediately followed by a close, never by a retry
/// window.
///
/// The step's own <c>required</c> list is <c>["type", "meta"]</c>, but it <c>allOf</c>s
/// <c>connectionStep.schema.json</c> whose list is <c>["type", "payload", "meta"]</c>;
/// the intersection wins, so payload is required and is modelled so.
/// </summary>
public sealed record AuthenticationFailedMessage
{
    [JsonPropertyName("type")] public string Type => ConnectionStepTypes.AuthenticationFailed;
    [JsonPropertyName("payload")] public required AuthenticationFailedPayload Payload { get; init; }
    [JsonPropertyName("meta")] public required ConnectionResponseMeta Meta { get; init; }
}

// --- step 6: connectedAgentsUpdate (bridge -> ALL agents) -------------------

/// <summary>
/// Payload of <c>connectionStep6ConnectedAgentsUpdate.schema.json</c>.
/// <c>required: ["allAgents"]</c> — <c>addAgent</c>, <c>removeAgent</c> and
/// <c>channelsState</c> are all optional, because one message shape serves both a join and a
/// leave.
///
/// <c>addAgent</c> is described as "Should be set when an agent first connects to the bridge
/// and provide its assigned name" — this is where a newly connected agent learns what it is
/// actually called, which is why the assigned name is not communicated in step 4.
/// </summary>
public sealed record ConnectedAgentsUpdatePayload
{
    [JsonPropertyName("addAgent")] public string? AddAgent { get; init; }
    [JsonPropertyName("removeAgent")] public string? RemoveAgent { get; init; }
    [JsonPropertyName("allAgents")] public required IReadOnlyList<DesktopAgentImplementationMetadata> AllAgents { get; init; }
    [JsonPropertyName("channelsState")] public IReadOnlyDictionary<string, IReadOnlyList<JsonElement>>? ChannelsState { get; init; }
}

/// <summary>
/// Step 6, and step 7's disconnect notice: "a `connectedAgentsUpdate` message sent to all
/// connected sockets". Agent arrival and departure are a fan-out obligation, not a private
/// fact between one socket and the bridge — every connected agent hears about every other.
/// </summary>
public sealed record ConnectedAgentsUpdateMessage
{
    [JsonPropertyName("type")] public string Type => ConnectionStepTypes.ConnectedAgentsUpdate;
    [JsonPropertyName("payload")] public required ConnectedAgentsUpdatePayload Payload { get; init; }
    [JsonPropertyName("meta")] public required ConnectionResponseMeta Meta { get; init; }
}
