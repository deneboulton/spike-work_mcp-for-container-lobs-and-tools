using System.Text.Json;

namespace McpBridge.Core.Protocol;

/// <summary>
/// Wire contracts for capability registration.
/// Keep in sync with packages/interop/src/protocol/capabilities.ts.
/// </summary>
public sealed record ToolBinding
{
    /// <summary>"intent" or "request".</summary>
    public required string Type { get; init; }

    // intent binding
    public string? Intent { get; init; }
    public string? ContextType { get; init; }

    // request binding
    public string? Topic { get; init; }
}

/// <summary>
/// One icon for a tool, resource, or launchable app (MCP SEP-973). Mirrors the TS
/// <c>IconSchema</c>; maps onto the SDK's <c>Icon</c> when the surface is built. Named
/// <c>IconDefinition</c> (not <c>Icon</c>) so it never collides with the SDK type in
/// files that touch both. Plain data record — no seam, no discriminator: it is only
/// ever nested inside a tool/resource, never routed on its own.
/// </summary>
public sealed record IconDefinition
{
    public required string Src { get; init; }
    public string? MimeType { get; init; }
    public string? Sizes { get; init; }
}

/// <summary>
/// MCP tool behaviour hints (2025-11-25). Every field is an OPTIONAL advisory hint the
/// client uses to shape UX (auto-run vs. confirm); nothing in the bridge branches on
/// them, so they simply ride the registration wire and surface on the built Tool. All
/// nullable — an absent hint means "unknown", which is not the same as false.
/// </summary>
public sealed record ToolAnnotations
{
    public string? Title { get; init; }
    public bool? ReadOnlyHint { get; init; }
    public bool? DestructiveHint { get; init; }
    public bool? IdempotentHint { get; init; }
    public bool? OpenWorldHint { get; init; }
}

public sealed record ToolDefinition
{
    public required string Name { get; init; }
    public string? Title { get; init; }
    public required string Description { get; init; }
    public required JsonElement InputSchema { get; init; }
    public JsonElement? OutputSchema { get; init; }
    public int? TimeoutMs { get; init; }
    public ToolAnnotations? Annotations { get; init; }
    public List<IconDefinition>? Icons { get; init; }
    public required ToolBinding Binding { get; init; }
}

public sealed record ResourceBinding
{
    /// <summary>Always "channel" today.</summary>
    public required string Type { get; init; }
    public required string ChannelId { get; init; }
}

public sealed record ResourceDefinition
{
    public required string Uri { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public string? MimeType { get; init; }
    public List<IconDefinition>? Icons { get; init; }
    public required ResourceBinding Binding { get; init; }
}

public sealed record CapabilityRegistration
{
    public required string AppId { get; init; }
    public required string InstanceId { get; init; }
    public string? AppTitle { get; init; }
    public List<ToolDefinition> Tools { get; init; } = [];
    public List<ResourceDefinition> Resources { get; init; } = [];
}

public sealed record RegistrationItemResult
{
    public required string Name { get; init; }
    public required bool Accepted { get; init; }
    public string? Error { get; init; }
}

public sealed record RegistrationAck
{
    public required bool Accepted { get; init; }
    public required string BridgeSessionId { get; init; }
    public List<RegistrationItemResult> Tools { get; init; } = [];
    public List<RegistrationItemResult> Resources { get; init; } = [];
}
