using System.Text.Json;

namespace Platform.Core.Protocol;

/// <summary>
/// Result-type spelling rules, shared by the registry (which validates a declaration) and the
/// FDC3 projection (which filters on it).
///
/// The <c>channel</c> / <c>channel&lt;X&gt;</c> syntax is FDC3's, and it sits in this
/// protocol-neutral assembly for the same reason <see cref="ToolBinding.ResultType"/> does: the
/// REGISTRATION wire is neutral and carries the string, so the assembly that owns the wire owns
/// what a valid value looks like. What stays above, in <c>Fdc3.Core</c>, is what the string MEANS
/// to a query — the widening rule and the filter. Mirrors <c>isChannelResultType</c> /
/// <c>channelResultContextType</c> in packages/interop/src/protocol/capabilities.ts.
/// </summary>
public static class ResultTypes
{
    private const string ChannelPrefix = "channel<";

    /// <summary>
    /// Does <paramref name="resultType"/> name a CHANNEL result? *"A channel may be requested by
    /// passing the string `"channel"` or a channel that returns a specific type via the syntax
    /// `"channel&lt;contextType&gt;"`, e.g. `"channel&lt;fdc3.instrument&gt;"`"*
    /// (<c>spec/fdc3/v2.2.3/website/docs/api/spec.md</c>).
    /// </summary>
    public static bool IsChannel(string? resultType) =>
        resultType == "channel"
        || (resultType is not null
            && resultType.StartsWith(ChannelPrefix, StringComparison.Ordinal)
            && resultType.EndsWith('>'));

    /// <summary>
    /// The <c>X</c> inside <c>channel&lt;X&gt;</c>, or null for a bare <c>channel</c> (or a
    /// non-channel type). A typed result channel is a promise about the contexts it carries, so
    /// this is the type stamped on a broadcast datum that has none of its own — the outbound
    /// counterpart of the dispatcher stamping the input <c>contextType</c> on the way in.
    /// </summary>
    public static string? ContextTypeOf(string? resultType) =>
        IsChannel(resultType) && resultType != "channel"
            ? resultType![ChannelPrefix.Length..^1] is { Length: > 0 } inner ? inner : null
            : null;
}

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

    /// <summary>
    /// The app-hosted channel a CHANNEL result type (<c>channel</c> / <c>channel&lt;X&gt;</c>) is
    /// served from — the same channel id a channel-backed resource binds to, with the same
    /// demand-driven producer contract. Present exactly when <see cref="ResultType"/> names a
    /// channel; the registry refuses either without the other.
    ///
    /// <para>This field is what makes <c>channel&lt;X&gt;</c> a checkable declaration rather than
    /// a promise about handler behaviour. The platform, not the handler, produces the channel: a
    /// raise of this intent is answered with a per-raise PrivateChannel id minted over this
    /// channel, so a registered channel result type cannot be dishonoured by a handler that
    /// forgot to return one. What it does NOT prove is that the app is actually producing on the
    /// channel — a hand-rolled registration naming a channel it never hosts yields a live,
    /// silent stream. The platform API wires the host for you, which is why declaring it there is
    /// the supported path.</para>
    /// </summary>
    public string? ResultChannelId { get; init; }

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
