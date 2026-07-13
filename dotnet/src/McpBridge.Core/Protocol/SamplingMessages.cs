using System.Text.Json.Serialization;

namespace McpBridge.Core.Protocol;

/// <summary>
/// Sampling wire contracts (MCP 2025-11-25 <c>sampling/createMessage</c>, the arrow
/// INVERTED). Keep in sync with packages/interop/src/protocol/sampling.ts.
///
/// Every other request the bridge deals with flows toward an app; sampling is the one an
/// APP initiates and the BRIDGE answers — a desk asks the connected MCP client's LLM to
/// complete some messages, and the completion returns on the correlated response. The
/// request rides <see cref="Topics.Sampling"/> (bridge-owned in app-direct; kernel-owned
/// and forwarded to the bridge link in kernel topology).
///
/// Deliberately TEXT-ONLY (see ARCHITECTURE "Sampling: the inverted arrow"): the wire
/// carries plain messages plus the two knobs a blotter summary needs. SEP-1577's optional
/// tools-in-sampling is a documented gap, not a wire this build carries.
/// </summary>
public static class SamplingMessageTypes
{
    public const string CreateMessage = "sampling.createMessage";
}

/// <summary>
/// One chat message in a sampling request. <see cref="Role"/> is the MCP sampling role
/// ("user"/"assistant"); <see cref="Text"/> is plain-text content. Mirrors the TS
/// <c>SamplingMessageSchema</c>. No discriminator — it is a leaf value inside the request.
/// </summary>
public sealed record SamplingChatMessage
{
    public required string Role { get; init; }
    public required string Text { get; init; }
}

/// <summary>
/// The app→bridge request payload on <see cref="Topics.Sampling"/>. Mirrors the TS
/// <c>SamplingCreateMessageSchema</c>. The discriminator is serialized (house rule) so the
/// bridge/kernel can route it off the shared control/kernel-bridge topics; <see cref="AppId"/>
/// is explicit (like <see cref="TaskCompleteMessage"/>) so the bridge can attribute the call
/// even when the kernel forwarded it and the envelope source is the kernel.
/// </summary>
public sealed record SamplingCreateMessage
{
    [JsonPropertyName("type")] public string Type => SamplingMessageTypes.CreateMessage;
    public required string AppId { get; init; }
    public required List<SamplingChatMessage> Messages { get; init; }
    public string? SystemPrompt { get; init; }
    public int? MaxTokens { get; init; }
}

/// <summary>
/// The correlated response the bridge returns after the client's LLM answers. Mirrors the
/// TS <c>SamplingResultSchema</c>. No <c>type</c> discriminator — like
/// <see cref="ChannelSnapshotResponse"/> it is a reply routed by correlation on the
/// requester's private inbox, not a topic-routed message.
/// </summary>
public sealed record SamplingResultMessage
{
    public required string Text { get; init; }
    public string? Model { get; init; }
    public string? StopReason { get; init; }
}
