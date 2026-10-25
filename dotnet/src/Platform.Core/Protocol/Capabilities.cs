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

    /// <summary>
    /// The <see cref="ViewDefinition.Name"/> of a view declared by the SAME registration, through
    /// which a front end that can render one presents this tool's results. Null means the tool
    /// has no presentation of its own and its results are plain data, which every front end can
    /// show.
    ///
    /// <para><b>Why a name and not a URI.</b> The address a client fetches a view from belongs to
    /// the protocol that serves it. MCP Apps addresses it as a <c>ui://</c> resource,
    /// and that scheme is MCP's, so the MCP projection mints the URI from (appId, view name)
    /// and an app never writes one. Binding by name within the registration also makes the link
    /// checkable at registration time: the registry refuses a tool whose view is not declared
    /// beside it, so a presented tool can never point at HTML nobody serves.</para>
    /// </summary>
    public string? View { get; init; }

    /// <summary>
    /// WHO may call this tool: <see cref="ToolVisibility.Model"/> (the agent) and/or
    /// <see cref="ToolVisibility.App"/> (an MCP Apps view). Null means both, which is the
    /// MCP Apps default: "<c>visibility</c> defaults to <c>["model", "app"]</c> if omitted"
    /// (spec/mcp-apps/v2.0.3/specification/2026-01-26/apps.mdx, <i>Visibility</i>).
    ///
    /// <para><b>Independent of <see cref="View"/>, deliberately.</b> The spec's canonical
    /// app-only tool is a button inside a view, e.g. "refresh_dashboard" with
    /// <c>visibility: ["app"]</c>. That tool needs no presentation of its own, because whichever
    /// view rendered the button is the caller. So a tool may be app-only with no view, and a
    /// presented tool may still be called by the model.</para>
    ///
    /// <para><b>"App" means any view from the same server, not this app's own.</b> The spec scopes
    /// it as ""app": Tool is callable by the app from the same server connection only" (same
    /// section), and the bridge is ONE server for every desk. So fx-sales's view may call
    /// fx-trader's app-only tool, a host will allow it, and nothing on the wire says which iframe
    /// made the call. The registration cannot narrow this. A desk that must accept only its own
    /// view's calls has to check in its handler.</para>
    ///
    /// <para><b>Who enforces it.</b> In MCP the HOST does: "Host MUST NOT include tools in the
    /// agent's tool list when their visibility does not include "model"" and "Host MUST reject
    /// tools/call requests from apps for tools that don't include "app" in visibility" (same section). A
    /// server cannot tell whether a <c>tools/call</c> came from the model or from an iframe. The
    /// bridge's duty is the degradation path: a client that never declared it can render views
    /// would ignore the field, so the MCP projection withholds app-only tools from such a client
    /// rather than handing an iframe-only action to its model.</para>
    /// </summary>
    public List<string>? Visibility { get; init; }
}

/// <summary>The <see cref="ToolDefinition.Visibility"/> vocabulary. Mirrors the TS <c>TOOL_VISIBILITY</c>.</summary>
public static class ToolVisibility
{
    /// <summary>"Tool visible to and callable by the agent" (apps.mdx, <i>Resource Discovery</i>).</summary>
    public const string Model = "model";

    /// <summary>"Tool callable by the app from this server only" (same section).</summary>
    public const string App = "app";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal) { Model, App };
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

// ============================================================================
// VIEWS — an app's renderable HTML, declared on the neutral registration wire.
//
// WHAT A VIEW IS. A view is an HTML5 document an app serves on request, which a front end that
// can render one shows in place of (or beside) a tool's plain result. The motivating front end
// is MCP Apps (SEP-1865, spec/mcp-apps/v2.0.3/specification/2026-01-26/apps.mdx): a host renders
// a `ui://` resource in a sandboxed iframe, linked from a tool through `_meta.ui.resourceUri`.
//
// WHY IT IS NEUTRAL AND NOT MCP-SHAPED. The placement test is "would a non-MCP front end still
// need this?", and the answer is yes. A capability that has a renderable presentation, served
// from a topic, under a stated content-security policy, is a fact about the APP. Any front end
// that renders UI would want it. What is MCP's is the ADDRESSING, i.e. the `ui://` scheme, the
// `_meta.ui` key and the `text/html;profile=mcp-app` profile. So this record carries none of
// those. Mcp.Core mints `ui://mcp-bridge/{appId}/{name}` and McpSurfaceMap writes `_meta.ui`. IconDefinition
// is the precedent: an MCP-motivated field rides the neutral wire when the registration carries
// it, while its MCP spelling is applied in the projection.
//
// HOW THE HTML TRAVELS. Exactly like a resource-template read (ResourceTemplateDefinition is the
// pattern copied). A read is a REQUEST answered by the app on its ReadTopic and dispatched
// through IInvocationDispatcher, so it works unchanged in both topologies (app-direct hits the
// topic, kernel wraps it in kernel.ingress). The bridge never holds app content. Every read goes
// to the live app, which answers with a ViewContent.
//
// WHAT WAS LEFT OUT, AND WHY — the edges a reimplementation would otherwise rediscover:
// - No mime type. The Stable spec admits one content type: "`mimeType` MUST be
//   `text/html;profile=mcp-app` (other types reserved for future extensions)". A field with one
//   legal value is a field an app can only get wrong, and the profile parameter is MCP's, so the
//   projection supplies it. A second content type becomes an optional field then, which is
//   API design rather than versioning.
// - No `domain`. "The format and validation rules for this field are determined by each host.
//   Servers MUST consult host-specific documentation" (apps.mdx, UIResourceMeta.domain). One
//   bridge serves many hosts at once, so no single value can be right. An app that needs a
//   stable origin is a host-specific deployment concern, not a registration fact.
// - Permissions are a LIST of names here, not the spec's object of empty objects
//   (`{ camera?: {}, ... }`). On our wire, a closed vocabulary validated once is easier to check
//   and to write by hand. The projection turns each name into the spec's `{}` member, so the
//   wire a host sees is the spec's shape exactly.
// ============================================================================

/// <summary>
/// One renderable HTML view an app serves. See the section comment above for what is neutral
/// about it and what the MCP projection adds.
/// </summary>
public sealed record ViewDefinition
{
    /// <summary>
    /// Unique within the registration, and a path segment of the URI a front end mints for it
    /// (MCP: <c>ui://mcp-bridge/{appId}/{name}</c>). That is why it obeys the tool-name pattern
    /// <c>^[a-zA-Z0-9][a-zA-Z0-9_-]{0,127}$</c>: no character can escape the segment or need
    /// escaping inside it.
    /// </summary>
    public required string Name { get; init; }

    /// <summary>Human-readable display name. MCP lists the resource under it.</summary>
    public string? Title { get; init; }

    public string? Description { get; init; }

    /// <summary>
    /// The request topic the app answers a read on, with a <see cref="ViewContent"/>. A read is
    /// an invocation, not control traffic, so it rides the same delivery seam a request tool
    /// does.
    /// </summary>
    public required string ReadTopic { get; init; }

    /// <summary>Deadline for one read round trip; the bridge's snapshot timeout when unset.</summary>
    public int? TimeoutMs { get; init; }

    /// <summary>
    /// The external origins the view needs. Absent means none: "Restrictive Default: If
    /// <c>ui.csp</c> is omitted, Host MUST use" a policy whose <c>connect-src</c> is
    /// <c>'none'</c> (apps.mdx, <i>Host Behavior</i>).
    /// </summary>
    public ViewCsp? Csp { get; init; }

    /// <summary>
    /// Browser capabilities the view asks for, drawn from <see cref="ViewPermissions"/>.
    /// Advisory: "Hosts MAY honor these… Apps SHOULD NOT assume permissions are granted; use JS
    /// feature detection as fallback" (apps.mdx, UIResourceMeta.permissions).
    /// </summary>
    public List<string>? Permissions { get; init; }

    /// <summary>
    /// Whether the host should draw a border and background around the view. Null lets the
    /// host decide, though the spec recommends being explicit "because hosts' defaults may vary".
    /// </summary>
    public bool? PrefersBorder { get; init; }
}

/// <summary>
/// A view's content-security declaration: the external origins it may reach, by CSP directive.
/// Member names are the spec's own (<c>McpUiResourceCsp</c> in spec.types.ts), because they are
/// CSP concepts rather than MCP ones and a one-to-one spelling keeps the projection auditable.
/// Note <see cref="BaseUriDomains"/> in particular. The C# SDK's Apps package spells it
/// <c>baseUris</c>, which is one reason this repo does not take that package (ARCHITECTURE.md).
/// </summary>
public sealed record ViewCsp
{
    /// <summary>Origins for fetch/XHR/WebSocket. Maps to CSP <c>connect-src</c>.</summary>
    public List<string>? ConnectDomains { get; init; }

    /// <summary>Origins for scripts, images, styles, fonts and media. Wildcard subdomains allowed.</summary>
    public List<string>? ResourceDomains { get; init; }

    /// <summary>Origins for nested iframes. Maps to CSP <c>frame-src</c>; absent means <c>'none'</c>.</summary>
    public List<string>? FrameDomains { get; init; }

    /// <summary>Allowed document base URIs. Maps to CSP <c>base-uri</c>; absent means <c>'self'</c>.</summary>
    public List<string>? BaseUriDomains { get; init; }
}

/// <summary>
/// The <see cref="ViewDefinition.Permissions"/> vocabulary: exactly the four members of the
/// Stable spec's <c>McpUiResourcePermissions</c>, each mapping to a Permission Policy feature.
/// Mirrors the TS <c>VIEW_PERMISSIONS</c>.
/// </summary>
public static class ViewPermissions
{
    public const string Camera = "camera";
    public const string Microphone = "microphone";
    public const string Geolocation = "geolocation";

    /// <summary>Permission Policy <c>clipboard-write</c>; the spec's member is camel-cased.</summary>
    public const string ClipboardWrite = "clipboardWrite";

    public static readonly IReadOnlySet<string> All =
        new HashSet<string>(StringComparer.Ordinal) { Camera, Microphone, Geolocation, ClipboardWrite };
}

/// <summary>
/// What the app RECEIVES on <see cref="ViewDefinition.ReadTopic"/>: the name of the view being
/// read. The topic is already per-view, so the name is redundant for routing. It is sent anyway
/// so one handler can serve several views, and so the request carries something a log line
/// can name. It deliberately carries no <c>ui://</c> URI, because that address is the MCP
/// projection's, and an app that keyed on it would be coupled to one front end.
/// </summary>
public sealed record ViewReadRequest
{
    public required string Name { get; init; }
}

/// <summary>
/// What an app answers a view read with. An object rather than a bare string so a second
/// encoding (the spec also allows base64 <c>blob</c>) can be added as an optional field rather
/// than as a new shape. The HTML must be a complete document: "Content MUST be valid HTML5
/// document" (apps.mdx, <i>Content Requirements</i>).
/// </summary>
public sealed record ViewContent
{
    public required string Html { get; init; }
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

    /// <summary>
    /// Renderable views (optional; empty means none). They are declared beside the tools rather
    /// than inside one, because the spec lets several tools present through one view and lets an
    /// app-only tool have none (<see cref="ToolDefinition.Visibility"/>).
    /// </summary>
    public List<ViewDefinition> Views { get; init; } = [];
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
