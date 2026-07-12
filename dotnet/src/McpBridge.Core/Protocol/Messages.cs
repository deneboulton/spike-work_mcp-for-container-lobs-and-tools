using System.Text.Json;
using System.Text.Json.Serialization;

namespace McpBridge.Core.Protocol;

/// <summary>
/// Control-plane and channel messages.
/// Keep in sync with packages/interop/src/protocol/{control,messages}.ts.
/// </summary>
public static class ControlMessageTypes
{
    public const string BridgeHello = "bridge.hello";
    public const string Heartbeat = "heartbeat";
    public const string RegisterCapabilities = "capabilities.register";
    public const string UnregisterCapabilities = "capabilities.unregister";
    public const string BridgeResync = "bridge.resync";
}

/// <summary>
/// Directed re-registration request: sent when a heartbeat arrives from an instance
/// the registry doesn't know — i.e. the app was TTL-evicted while actually alive
/// (frozen tab, GC pause, partition). bridge.hello cannot recover that case because
/// its sessionId is unchanged and the app still believes it is registered.
/// </summary>
public sealed record BridgeResyncMessage
{
    [JsonPropertyName("type")] public string Type => ControlMessageTypes.BridgeResync;
    public required string InstanceId { get; init; }
}

public sealed record BridgeHello
{
    [JsonPropertyName("type")] public string Type => ControlMessageTypes.BridgeHello;
    public required string SessionId { get; init; }
    public required int HeartbeatIntervalMs { get; init; }
}

// Every control/channel record carries its "type" discriminator as an expression-bodied
// property: serialized on the wire (both sides route on it), ignored on deserialize.
// Forgetting one is invisible when only the TS side originates the message — the
// ControlPlane tests exist to catch exactly that drift.

public sealed record HeartbeatMessage
{
    [JsonPropertyName("type")] public string Type => ControlMessageTypes.Heartbeat;
    public required string AppId { get; init; }
    public required string InstanceId { get; init; }
    public long Seq { get; init; }
}

public sealed record RegisterCapabilitiesMessage
{
    [JsonPropertyName("type")] public string Type => ControlMessageTypes.RegisterCapabilities;
    public required CapabilityRegistration Registration { get; init; }
}

public sealed record UnregisterCapabilitiesMessage
{
    [JsonPropertyName("type")] public string Type => ControlMessageTypes.UnregisterCapabilities;
    public required string AppId { get; init; }
    public required string InstanceId { get; init; }
}

public static class ChannelMessageTypes
{
    public const string Data = "channel.data";
    public const string Listeners = "channel.listeners";
    public const string Snapshot = "channel.snapshot";
}

public sealed record ChannelDataMessage
{
    [JsonPropertyName("type")] public string Type => ChannelMessageTypes.Data;
    public required string ChannelId { get; init; }
    public JsonElement Data { get; init; }
    public long PublishedAt { get; init; }
}

public sealed record ChannelListenersMessage
{
    [JsonPropertyName("type")] public string Type => ChannelMessageTypes.Listeners;
    public required string ChannelId { get; init; }
    public required int Count { get; init; }
}

public sealed record ChannelSnapshotRequest
{
    [JsonPropertyName("type")] public string Type => ChannelMessageTypes.Snapshot;
    public required string ChannelId { get; init; }
}

public sealed record ChannelSnapshotResponse
{
    public JsonElement Data { get; init; }
    public long AsOf { get; init; }
}

/// <summary>Payload for intent raises (kind: request on platform/intents/*).</summary>
public sealed record IntentRaiseMessage
{
    [JsonPropertyName("type")] public string Type => "intent.raise";
    public required string Intent { get; init; }
    public required JsonElement Context { get; init; }
    public IntentTarget? Target { get; init; }
}

public sealed record IntentTarget
{
    public required string AppId { get; init; }
    public string? InstanceId { get; init; }
}

/// <summary>
/// A resource_link a tool result can carry (MCP resource_link content block). Mirrors
/// the TS <c>ResourceLinkSchema</c>; maps onto the SDK's <c>ResourceLinkBlock</c> when
/// the CallToolResult is built. <c>Name</c> is required by the MCP content block.
/// </summary>
public sealed record ResourceLink
{
    public required string Uri { get; init; }
    public required string Name { get; init; }
    public string? Title { get; init; }
    public string? Description { get; init; }
    public string? MimeType { get; init; }
}

/// <summary>
/// Optional wrapper a tool handler may return instead of a bare result, so a call can
/// attach resource_link content blocks alongside its structured result. Mirrors the TS
/// <c>ToolResultEnvelopeSchema</c>.
///
/// Two shapes exist for a real reason, not for versioning: a handler with no links
/// returns a plain value (ergonomics), and links cannot ride inside an
/// outputSchema-validated result — an <c>additionalProperties:false</c> outputSchema
/// would reject them and they would pollute <c>structuredContent</c> — so the wrapper is
/// the only place they can travel. The bridge unwraps a payload whose "type" equals
/// <see cref="TypeName"/> (see ToolCatalog); any other payload IS the structured result.
/// The discriminator is namespaced so it cannot collide with a domain result's own
/// "type" field. <c>structured</c> — not the wrapper — is what gets validated against the
/// tool's registered outputSchema.
/// </summary>
public sealed record ToolResultEnvelope
{
    public const string TypeName = "platform.toolResult";
    [JsonPropertyName("type")] public string Type => TypeName;
    public JsonElement? Structured { get; init; }
    public List<ResourceLink> ResourceLinks { get; init; } = [];
}

/// <summary>Reads the "type" discriminator common to control/channel payloads.</summary>
public static class PayloadType
{
    public static string? Of(JsonElement payload) =>
        payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String
            ? t.GetString()
            : null;
}
