using System.Text.Json;

namespace Platform.Core.Protocol;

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

    /// <summary>
    /// What a raise of this intent RETURNS, as an FDC3 result type — "The type of output
    /// returned for any intent specified during resolution" (<c>api.schema.json</c>). It rides
    /// the BINDING rather than the tool because it is the FDC3 half of the contract, beside the
    /// intent and input context type it completes; a request-bound tool has no
    /// <c>AppMetadata</c> to surface it on and no <c>findIntent</c> to be filtered by.
    ///
    /// <para>Null is meaningful and is not "match anything": an app that declares nothing is
    /// excluded from result-typed discovery. See <c>Fdc3.Core.Intents.IntentCatalog</c> for the
    /// filter and the spec quotes behind it.</para>
    /// </summary>
    public string? ResultType { get; init; }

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

/// <summary>
/// One completable variable of a resource template. Mirrors the TS
/// <c>ResourceTemplateCompletionSchema</c>. The bridge answers <c>completion/complete</c>
/// for <see cref="Variable"/> by dispatching a request to <see cref="Topic"/> through the
/// ordinary <c>IInvocationDispatcher</c> — completions are invocations, not control
/// traffic, so this is a request topic exactly like a request tool's binding.
/// </summary>
public sealed record ResourceTemplateCompletion
{
    public required string Variable { get; init; }
    public required string Topic { get; init; }
}

/// <summary>
/// A resource template (MCP 2025-11-25 <c>resources/templates/list</c>): a parameterised
/// URI whose concrete expansions are read live from the providing app. Mirrors the TS
/// <c>ResourceTemplateDefinitionSchema</c>. Unlike a channel-backed
/// <see cref="ResourceDefinition"/> it has no subscribe/listener lifecycle — a read of an
/// expansion is a REQUEST answered by the app (hence <see cref="ReadTopic"/>, not a channel
/// binding), and completions ride the same invocation path.
/// </summary>
public sealed record ResourceTemplateDefinition
{
    public required string UriTemplate { get; init; }
    public required string Name { get; init; }
    public string? Title { get; init; }
    public string? Description { get; init; }
    public string? MimeType { get; init; }
    public List<IconDefinition>? Icons { get; init; }
    public int? TimeoutMs { get; init; }
    public required string ReadTopic { get; init; }
    public List<ResourceTemplateCompletion>? Completions { get; init; }
}

public sealed record CapabilityRegistration
{
    public required string AppId { get; init; }
    public required string InstanceId { get; init; }
    public string? AppTitle { get; init; }
    public List<ToolDefinition> Tools { get; init; } = [];
    public List<ResourceDefinition> Resources { get; init; } = [];
    /// <summary>
    /// Resource templates (optional — an empty list means none). Serializes as an empty
    /// array from C#; a TS registration that omits it deserializes to an empty list.
    /// </summary>
    public List<ResourceTemplateDefinition> ResourceTemplates { get; init; } = [];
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
