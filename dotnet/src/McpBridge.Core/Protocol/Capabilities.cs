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

public sealed record ToolDefinition
{
    public required string Name { get; init; }
    public string? Title { get; init; }
    public required string Description { get; init; }
    public required JsonElement InputSchema { get; init; }
    public JsonElement? OutputSchema { get; init; }
    public int? TimeoutMs { get; init; }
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
