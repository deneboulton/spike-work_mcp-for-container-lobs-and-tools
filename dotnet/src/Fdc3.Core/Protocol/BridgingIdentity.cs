using System.Text.Json.Serialization;

namespace Fdc3.Core.Protocol;

// ============================================================================
// The identity types the bridging wire addresses with. Modelled from the vendored
// FDC3 v2.2.3 API schemas (spec/fdc3/v2.2.3/packages/fdc3-schema/schemas/api/), which
// the bridging schemas $ref rather than redefining.
// ============================================================================

/// <summary>
/// <c>api/api.schema.json#/definitions/AppIdentifier</c>, quoted verbatim:
/// "Identifies an application, or instance of an application, and is used to target FDC3
/// API calls... Will always include at least an `appId` field". Required: <c>["appId"]</c>.
///
/// <see cref="DesktopAgent"/> is the third addressing level bridging adds — the schema
/// describes it as "The Desktop Agent that the app is available on. Used in Desktop Agent
/// Bridging to identify the Desktop Agent to target." It is optional on the type but the
/// bridge is required to stamp it on anything it forwards (see
/// <see cref="BridgeRequestMeta"/>), which is what stops one agent impersonating another.
/// </summary>
public sealed record AppIdentifier
{
    [JsonPropertyName("appId")] public required string AppId { get; init; }
    [JsonPropertyName("instanceId")] public string? InstanceId { get; init; }
    [JsonPropertyName("desktopAgent")] public string? DesktopAgent { get; init; }
}

/// <summary>
/// <c>api/api.schema.json#/definitions/DesktopAgentIdentifier</c>: "Identifies a particular
/// Desktop Agent in Desktop Agent Bridging scenarios where a request needs to be directed to
/// a Desktop Agent rather than a specific app". Required: <c>["desktopAgent"]</c>.
/// </summary>
public sealed record DesktopAgentIdentifier
{
    [JsonPropertyName("desktopAgent")] public required string DesktopAgent { get; init; }
}

/// <summary>
/// The serialized union behind <c>bridging/common.schema.json#/$defs/RequestSource</c>
/// ("oneOf AppIdentifier | DesktopAgentIdentifier") and
/// <c>#/$defs/BridgeParticipantIdentifier</c> ("Represents identifiers that MUST include the
/// Desktop Agent name and MAY identify a specific app or instance").
///
/// C# has no anonymous unions, and a custom converter that guessed the arm on the way in
/// would encode the discrimination rule twice. Instead this is the *widest* member set the
/// union admits — the schemas set <c>unevaluatedProperties: false</c> on both arms, so no
/// other key can legally appear — with the arm recoverable from field presence:
/// <see cref="IsAgentOnly"/>. Null-omitting serialization means each arm round-trips to
/// exactly the bytes its own schema describes.
/// </summary>
public sealed record BridgeParticipantIdentifier
{
    [JsonPropertyName("appId")] public string? AppId { get; init; }
    [JsonPropertyName("instanceId")] public string? InstanceId { get; init; }
    [JsonPropertyName("desktopAgent")] public string? DesktopAgent { get; init; }

    /// <summary>True when this is the DesktopAgentIdentifier arm — no app named.</summary>
    [JsonIgnore] public bool IsAgentOnly => AppId is null;

    public static BridgeParticipantIdentifier ForAgent(string desktopAgent) => new() { DesktopAgent = desktopAgent };
}

/// <summary>
/// <c>api/api.schema.json#/definitions/BaseImplementationMetadata</c> — "Metadata relating to
/// the FDC3 Desktop Agent implementation and its provider". Required:
/// <c>["fdc3Version", "optionalFeatures", "provider"]</c>; <c>providerVersion</c> is optional.
/// This is what an agent sends inside its <c>handshake</c>.
/// </summary>
public record BaseImplementationMetadata
{
    [JsonPropertyName("fdc3Version")] public required string Fdc3Version { get; init; }
    [JsonPropertyName("provider")] public required string Provider { get; init; }
    [JsonPropertyName("providerVersion")] public string? ProviderVersion { get; init; }
    [JsonPropertyName("optionalFeatures")] public required OptionalFeatures OptionalFeatures { get; init; }
}

/// <summary>
/// The <c>optionalFeatures</c> object of BaseImplementationMetadata. All three members are in
/// the schema's <c>required</c> list, so all three are non-nullable here — an agent that omits
/// one is malformed, and finding that out at parse time is the point.
/// </summary>
public sealed record OptionalFeatures
{
    [JsonPropertyName("OriginatingAppMetadata")] public required bool OriginatingAppMetadata { get; init; }
    [JsonPropertyName("UserChannelMembershipAPIs")] public required bool UserChannelMembershipApis { get; init; }
    [JsonPropertyName("DesktopAgentBridging")] public required bool DesktopAgentBridging { get; init; }
}

/// <summary>
/// <c>bridging/common.schema.json#/$defs/DesktopAgentImplementationMetadata</c> —
/// "Includes the name assigned to the Desktop Agent by the Bridge." It is
/// BaseImplementationMetadata with <c>desktopAgent</c> added and made **required**.
///
/// That single added required field is the whole anti-impersonation story in type form: the
/// metadata an agent sends cannot carry a name, and the metadata the bridge publishes must.
/// </summary>
public sealed record DesktopAgentImplementationMetadata : BaseImplementationMetadata
{
    [JsonPropertyName("desktopAgent")] public required string DesktopAgent { get; init; }

    public static DesktopAgentImplementationMetadata From(BaseImplementationMetadata metadata, string assignedName) => new()
    {
        Fdc3Version = metadata.Fdc3Version,
        Provider = metadata.Provider,
        ProviderVersion = metadata.ProviderVersion,
        OptionalFeatures = metadata.OptionalFeatures,
        DesktopAgent = assignedName,
    };
}

/// <summary>
/// <c>api/api.schema.json#/definitions/BridgingError</c>, verbatim and complete:
/// <c>["AgentDisconnected", "NotConnectedToBridge", "ResponseToBridgeTimedOut",
/// "MalformedMessage"]</c>. Not a C# enum, because they travel on the wire as the exact
/// literals and an enum would invite a converter to sit between us and the spec.
///
/// Note the member whose C# / TypeScript NAME is not its wire VALUE: the spec's own binding
/// spells the key <c>ResponseTimedOut</c> (<c>agent-bridging/spec.md</c>:
/// <c>ResponseTimedOut = 'ResponseToBridgeTimedOut',</c>) and the bridging prose refers to it
/// by that key, while <c>api.schema.json</c> and every generated type carry the VALUE. The
/// wire carries the value, so that is the name used here — reading the prose and transcribing
/// <c>ResponseTimedOut</c> onto a frame is the obvious trap.
///
/// Only <see cref="MalformedMessage"/> is reachable in the connection layer; the rest belong
/// to the intent surface and are listed so the set is quotable in one place.
/// </summary>
public static class BridgingError
{
    public static readonly ResponseErrorDetail AgentDisconnected = ResponseErrorDetail.From("AgentDisconnected");
    public static readonly ResponseErrorDetail NotConnectedToBridge = ResponseErrorDetail.From("NotConnectedToBridge");
    public static readonly ResponseErrorDetail ResponseToBridgeTimedOut = ResponseErrorDetail.From("ResponseToBridgeTimedOut");
    public static readonly ResponseErrorDetail MalformedMessage = ResponseErrorDetail.From("MalformedMessage");
}
