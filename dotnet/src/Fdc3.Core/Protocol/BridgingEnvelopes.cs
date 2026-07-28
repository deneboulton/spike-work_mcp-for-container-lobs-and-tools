using System.Text.Json;
using System.Text.Json.Serialization;

namespace Fdc3.Core.Protocol;

// ============================================================================
// The four Bridge Messaging Protocol (BMP) envelopes, from
// spec/fdc3/v2.2.3/packages/fdc3-schema/schemas/bridging/{agent,bridge}{Request,Response}
// .schema.json (+ the two error-response variants).
//
// Every bridging message is `{ type, payload, meta }` — "All messages sent or received by
// the Desktop Agent Bridge will be encoded in JSON and will have the same basic structure
// (including those already defined in the connection protocol)" (agent-bridging/spec.md,
// Message Format).
//
// What the schemas model separately, and this file therefore keeps separate:
//
//   DIRECTION. `agentRequest` and `bridgeRequest` are different types with the same
//   `type` string. The difference is `meta.source`: optional-and-app-shaped on the way in
//   (`RequestSource`), REQUIRED and agent-qualified on the way out ("The Desktop Agent
//   identifier MUST be set by the bridge"). Collapsing the pair into one record would
//   delete the field that carries the bridge's authority over identity.
//
//   SUCCESS vs ERROR. `bridgeResponse` carries `sources`/`errorSources`/`errorDetails` for
//   partial collation; `bridgeErrorResponse` — "used where ALL connected agents returned
//   errors" — makes `errorSources` and `errorDetails` required and drops `sources`
//   entirely. Two different statements about a fan-out, so two records.
//
// Payloads stay JsonElement here: this file is the envelope layer, and the per-message
// payload shapes (findIntent, raiseIntent, …) belong to the batch that implements them.
// ============================================================================

/// <summary>
/// <c>agentRequest.schema.json#/$defs/AgentRequestMeta</c> — "Metadata for a request message
/// sent by Desktop Agents to the Bridge". <c>required: ["requestUuid", "timestamp"]</c>.
///
/// <c>source</c> is optional here and mandatory on the way back out: an agent may say who
/// asked, but only the bridge's stamp is trusted.
/// </summary>
public sealed record AgentRequestMeta
{
    [JsonPropertyName("requestUuid")] public required string RequestUuid { get; init; }
    [JsonPropertyName("timestamp")] public required DateTimeOffset Timestamp { get; init; }
    [JsonPropertyName("source")] public BridgeParticipantIdentifier? Source { get; init; }
    [JsonPropertyName("destination")] public BridgeParticipantIdentifier? Destination { get; init; }
}

/// <summary>
/// <c>bridgeRequest.schema.json#/$defs/BridgeRequestMeta</c> — "Metadata required in a
/// request message forwarded on by the Bridge". <c>required: ["requestUuid", "timestamp",
/// "source"]</c>, and of that source the schema says: "The Desktop Agent identifier MUST be
/// set by the bridge."
///
/// That sentence is the anti-impersonation rule in wire form. An agent cannot forge the
/// <c>desktopAgent</c> another agent sees, because the field an agent controls is not the
/// field that arrives.
/// </summary>
public sealed record BridgeRequestMeta
{
    [JsonPropertyName("requestUuid")] public required string RequestUuid { get; init; }
    [JsonPropertyName("timestamp")] public required DateTimeOffset Timestamp { get; init; }
    [JsonPropertyName("source")] public required BridgeParticipantIdentifier Source { get; init; }
    [JsonPropertyName("destination")] public BridgeParticipantIdentifier? Destination { get; init; }
}

/// <summary>
/// <c>agentResponse.schema.json#/$defs/AgentResponseMeta</c>.
/// <c>required: ["requestUuid", "responseUuid", "timestamp"]</c>.
/// </summary>
public sealed record AgentResponseMeta
{
    [JsonPropertyName("requestUuid")] public required string RequestUuid { get; init; }
    [JsonPropertyName("responseUuid")] public required string ResponseUuid { get; init; }
    [JsonPropertyName("timestamp")] public required DateTimeOffset Timestamp { get; init; }
}

/// <summary>
/// <c>bridgeResponse.schema.json#/$defs/BridgeResponseMeta</c>. Adds the collation fields to
/// <see cref="AgentResponseMeta"/>: <c>sources</c> ("Array of DesktopAgentIdentifiers for the
/// sources that generated responses... Will contain a single value for individual responses
/// and multiple values for responses that were collated by the bridge"), <c>errorSources</c>
/// ("...responses that were not returned to the bridge before the timeout or because an error
/// occurred") and <c>errorDetails</c> ("Should be the same length as the `errorSources` array
/// and ordered the same").
///
/// This trio is the spec's own partial-result disclosure: a caller can tell "nobody has that
/// intent" from "we could not ask everyone" without any invented field.
///
/// <c>errorDetails</c> is <see cref="ResponseErrorDetail"/>-typed, not <c>string</c>-typed,
/// because <c>common.schema.json#/$defs/BridgeResponseErrorDetails</c> gives its items as
/// <c>"$ref": "../api/common.schema.json#/$defs/ErrorMessages"</c> — the closed error
/// vocabulary. "Error message" reads like an invitation to explain; it is not one.
/// </summary>
public sealed record BridgeResponseMeta
{
    [JsonPropertyName("requestUuid")] public required string RequestUuid { get; init; }
    [JsonPropertyName("responseUuid")] public required string ResponseUuid { get; init; }
    [JsonPropertyName("timestamp")] public required DateTimeOffset Timestamp { get; init; }
    [JsonPropertyName("sources")] public IReadOnlyList<DesktopAgentIdentifier>? Sources { get; init; }
    [JsonPropertyName("errorSources")] public IReadOnlyList<DesktopAgentIdentifier>? ErrorSources { get; init; }
    [JsonPropertyName("errorDetails")] public IReadOnlyList<ResponseErrorDetail>? ErrorDetails { get; init; }
}

/// <summary>
/// <c>bridgeErrorResponse.schema.json#/$defs/BridgeErrorResponseMeta</c>. The total-failure
/// shape: <c>required: ["requestUuid", "responseUuid", "timestamp", "errorSources",
/// "errorDetails"]</c> and no <c>sources</c> member at all, because by definition nothing
/// succeeded.
/// </summary>
public sealed record BridgeErrorResponseMeta
{
    [JsonPropertyName("requestUuid")] public required string RequestUuid { get; init; }
    [JsonPropertyName("responseUuid")] public required string ResponseUuid { get; init; }
    [JsonPropertyName("timestamp")] public required DateTimeOffset Timestamp { get; init; }
    [JsonPropertyName("errorSources")] public required IReadOnlyList<DesktopAgentIdentifier> ErrorSources { get; init; }
    [JsonPropertyName("errorDetails")] public required IReadOnlyList<ResponseErrorDetail> ErrorDetails { get; init; }
}

/// <summary>A request message from a Desktop Agent to the Bridge (<c>agentRequest.schema.json</c>).</summary>
public sealed record AgentRequestMessage
{
    [JsonPropertyName("type")] public required string Type { get; init; }
    [JsonPropertyName("payload")] public required JsonElement Payload { get; init; }
    [JsonPropertyName("meta")] public required AgentRequestMeta Meta { get; init; }
}

/// <summary>A request forwarded by the Bridge onto a connected agent (<c>bridgeRequest.schema.json</c>).</summary>
public sealed record BridgeRequestMessage
{
    [JsonPropertyName("type")] public required string Type { get; init; }
    [JsonPropertyName("payload")] public required JsonElement Payload { get; init; }
    [JsonPropertyName("meta")] public required BridgeRequestMeta Meta { get; init; }
}

/// <summary>A response from a Desktop Agent to the Bridge (<c>agentResponse.schema.json</c>).</summary>
public sealed record AgentResponseMessage
{
    [JsonPropertyName("type")] public required string Type { get; init; }
    [JsonPropertyName("payload")] public required JsonElement Payload { get; init; }
    [JsonPropertyName("meta")] public required AgentResponseMeta Meta { get; init; }
}

/// <summary>A collated response from the Bridge to the originating agent (<c>bridgeResponse.schema.json</c>).</summary>
public sealed record BridgeResponseMessage
{
    [JsonPropertyName("type")] public required string Type { get; init; }
    [JsonPropertyName("payload")] public required JsonElement Payload { get; init; }
    [JsonPropertyName("meta")] public required BridgeResponseMeta Meta { get; init; }
}

/// <summary>
/// Payload of an error response, both directions:
/// <c>{ "error": ErrorMessages }</c>, <c>required: ["error"]</c>, where <c>ErrorMessages</c>
/// is the oneOf over ChannelError | OpenError | ResolveError | ResultError | BridgingError.
///
/// The same <see cref="ResponseErrorDetail"/> as <c>meta.errorDetails</c>' items, because the
/// spec's own generated types say they are the same vocabulary: <c>ErrorResponseMessagePayload
/// { error: ResponseErrorDetail }</c> (bridging/BridgingTypes.ts).
/// </summary>
public sealed record ErrorResponsePayload
{
    [JsonPropertyName("error")] public required ResponseErrorDetail Error { get; init; }
}

/// <summary>
/// An error response from a Desktop Agent to the Bridge — "to be used in preference to the
/// standard response when an error needs to be returned"
/// (<c>agentErrorResponse.schema.json</c>).
/// </summary>
public sealed record AgentErrorResponseMessage
{
    [JsonPropertyName("type")] public required string Type { get; init; }
    [JsonPropertyName("payload")] public required ErrorResponsePayload Payload { get; init; }
    [JsonPropertyName("meta")] public required AgentResponseMeta Meta { get; init; }
}

/// <summary>
/// An error response from the Bridge to the originating agent, "used where all connected
/// agents returned errors" (<c>bridgeErrorResponse.schema.json</c>).
/// </summary>
public sealed record BridgeErrorResponseMessage
{
    [JsonPropertyName("type")] public required string Type { get; init; }
    [JsonPropertyName("payload")] public required ErrorResponsePayload Payload { get; init; }
    [JsonPropertyName("meta")] public required BridgeErrorResponseMeta Meta { get; init; }
}
