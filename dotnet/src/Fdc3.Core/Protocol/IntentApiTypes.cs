using System.Text.Json;
using System.Text.Json.Serialization;

namespace Fdc3.Core.Protocol;

// ============================================================================
// The FDC3 API types the intent surface speaks, modelled verbatim from the vendored
// v2.2.3 API schemas (spec/fdc3/v2.2.3/packages/fdc3-schema/schemas/api/api.schema.json).
// The bridging message payloads ($ref these rather than redefining them), so they live
// here alongside the identity types (BridgingIdentity.cs) that batch 1 already modelled.
//
// House rule: the names are the spec's own — AppIntent, IntentMetadata, AppMetadata,
// IntentResolution, IntentResult, ResolveError, ResultError — no parallel vocabulary. A
// reader who knows FDC3 recognises everything.
// ============================================================================

/// <summary>
/// <c>api.schema.json#/definitions/IntentMetadata</c> — "Metadata describing an Intent".
/// Required: <c>["name"]</c>; <c>displayName</c> optional.
/// </summary>
public sealed record IntentMetadata
{
    [JsonPropertyName("name")] public required string Name { get; init; }
    [JsonPropertyName("displayName")] public string? DisplayName { get; init; }
}

/// <summary>
/// <c>api.schema.json#/definitions/AppMetadata</c> — "Extends an `AppIdentifier`... with
/// additional descriptive metadata". Required: <c>["appId"]</c>. All the descriptive fields
/// (title, description, icons, …) are optional and app-directory-sourced; we populate the
/// identity trio (<c>appId</c>/<c>instanceId</c>/<c>desktopAgent</c>) plus <c>title</c> where
/// the registry or launch directory has one, and leave the rest null so they serialize away.
///
/// The one member that carries meaning for a raise is <c>instanceId</c>: a live provider has
/// one (it is running), a launchable latent does not (it is not) — which is exactly the
/// running/latent distinction the resolver already draws.
/// </summary>
public sealed record AppMetadata
{
    [JsonPropertyName("appId")] public required string AppId { get; init; }
    [JsonPropertyName("instanceId")] public string? InstanceId { get; init; }
    [JsonPropertyName("desktopAgent")] public string? DesktopAgent { get; init; }
    [JsonPropertyName("title")] public string? Title { get; init; }
    [JsonPropertyName("description")] public string? Description { get; init; }
    [JsonPropertyName("resultType")] public string? ResultType { get; init; }
}

/// <summary>
/// <c>api.schema.json#/definitions/AppIntent</c> — "An interface that relates an intent to
/// apps". Required: <c>["apps", "intent"]</c>. This is the shape <c>findIntent</c> returns and
/// the shape a <c>raiseIntent</c> that needed further resolution would carry (we never emit the
/// latter — bridged raises are pre-targeted, see <see cref="RaiseIntentRequestPayload"/>).
/// </summary>
public sealed record AppIntent
{
    [JsonPropertyName("intent")] public required IntentMetadata Intent { get; init; }
    [JsonPropertyName("apps")] public required IReadOnlyList<AppMetadata> Apps { get; init; }
}

/// <summary>
/// <c>api.schema.json#/definitions/IntentResolution</c> — "provides a standard format for data
/// returned upon resolving an intent". Required: <c>["intent", "source"]</c>, and of the source
/// the schema is emphatic: "`source.instanceId` MUST be set, indicating the specific app
/// instance that received the intent." So this is the first phase of the two-phase raise — it
/// names the instance that took the call, before any result exists.
/// </summary>
public sealed record IntentResolution
{
    [JsonPropertyName("intent")] public required string Intent { get; init; }
    [JsonPropertyName("source")] public required AppIdentifier Source { get; init; }
}

/// <summary>
/// <c>api.schema.json#/definitions/DisplayMetadata</c> — "gives us some hints to render them in
/// a standard way". Every member optional; a result channel carries none (the schema notes "For
/// App channels, displayMetadata would typically not be present", and a PrivateChannel is not
/// user-selectable at all), so this exists to model the shape rather than to be populated.
/// </summary>
public sealed record DisplayMetadata
{
    [JsonPropertyName("name")] public string? Name { get; init; }
    [JsonPropertyName("color")] public string? Color { get; init; }
    [JsonPropertyName("glyph")] public string? Glyph { get; init; }
}

/// <summary>
/// <c>api.schema.json#/definitions/Channel</c> — "Represents a context channel that applications
/// can use to send and receive context data". Required: <c>["id", "type"]</c>, with <c>type</c> an
/// enum of <c>["app", "private", "user"]</c>, and — the detail that decides the design of the
/// remote leg — <c>"additionalProperties": false</c>.
///
/// <para>That closed shape means a channel crosses a bridging socket as an ID AND NOTHING ELSE.
/// There is nowhere to hang a route, a topic, an owning agent or a correlation token, so the
/// bridge must hold the mapping from this id to whoever created the channel itself — which is
/// exactly what the spec asks for in prose: *"For applications receiving a private channel as an
/// `IntentResult`, the `AppIdentifier` with `desktopAgent` field MUST be tracked against the
/// private channel's id"* (<c>agent-bridging/spec.md</c>). See
/// <c>Fdc3.Core.Intents.ResultChannelRegistry</c>.</para>
///
/// <para>Only <c>private</c> is ever minted here: a result channel is created for one raise and
/// handed to one holder, which is what <c>PrivateChannel</c> means ("intended to provide a private
/// communication channel for applications"). User and app channels are a different feature and are
/// out of scope for this surface (docs/FDC3-COVERAGE.md).</para>
/// </summary>
public sealed record Fdc3Channel
{
    /// <summary>The <c>type</c> values the schema's enum allows.</summary>
    public const string Private = "private";
    public const string App = "app";
    public const string User = "user";

    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("type")] public required string Type { get; init; }
    [JsonPropertyName("displayMetadata")] public DisplayMetadata? DisplayMetadata { get; init; }

    public static Fdc3Channel PrivateChannel(string id) => new() { Id = id, Type = Private };
}

/// <summary>
/// <c>api.schema.json#/definitions/IntentResult</c> — <c>anyOf</c> { <c>context</c> } |
/// { <c>channel</c> } | {} (void), each arm <c>additionalProperties: false</c>. The second phase of
/// the raise: the actual answer, delivered on <c>raiseIntentResultResponse</c> quoting the original
/// requestUuid.
///
/// All three arms are supported. Because the arms are exclusive by schema, at most ONE member is
/// ever non-null: a JSON-object handler result is the Context arm, an intent binding that declares
/// a channel result type is the Channel arm (see <c>ResultChannelRegistry</c>), and an all-null
/// instance is the void arm — a valid FDC3 result meaning "handled, nothing to return". Both
/// members are optional so the serializer omits whichever is absent and the emitted object matches
/// exactly one arm.
/// </summary>
public sealed record IntentResult
{
    [JsonPropertyName("context")] public JsonElement? Context { get; init; }

    /// <summary>
    /// The Channel arm. Carries an id and nothing else (see <see cref="Fdc3Channel"/>); everything
    /// needed to use it — who created it, what it streams, who is listening — is bridge-side state
    /// keyed on that id.
    /// </summary>
    [JsonPropertyName("channel")] public Fdc3Channel? Channel { get; init; }

    /// <summary>The void arm: handled, no data returned (an empty object on the wire).</summary>
    public static IntentResult Void => new();

    public static IntentResult FromContext(JsonElement context) => new() { Context = context };

    public static IntentResult FromChannel(Fdc3Channel channel) => new() { Channel = channel };
}

/// <summary>
/// <c>api.schema.json#/definitions/ResolveError</c>, verbatim and complete. Named groupings of
/// <see cref="ResponseErrorDetail"/> rather than a C# enum: they travel as the exact literals a
/// client branches on, and an enum would invite a converter between us and the spec. They are
/// <see cref="ResponseErrorDetail"/>-typed rather than <c>const string</c> so that the phase
/// they belong to is visible at the call site while the wire field stays closed to prose —
/// see the header of <c>ResponseErrorDetail.cs</c>. The subset this surface actually raises is
/// mapped in <c>Fdc3ErrorMap</c>.
/// </summary>
public static class ResolveError
{
    public static readonly ResponseErrorDetail DesktopAgentNotFound = ResponseErrorDetail.From("DesktopAgentNotFound");
    public static readonly ResponseErrorDetail IntentDeliveryFailed = ResponseErrorDetail.From("IntentDeliveryFailed");
    public static readonly ResponseErrorDetail MalformedContext = ResponseErrorDetail.From("MalformedContext");
    public static readonly ResponseErrorDetail NoAppsFound = ResponseErrorDetail.From("NoAppsFound");
    public static readonly ResponseErrorDetail ResolverTimeout = ResponseErrorDetail.From("ResolverTimeout");
    public static readonly ResponseErrorDetail ResolverUnavailable = ResponseErrorDetail.From("ResolverUnavailable");
    public static readonly ResponseErrorDetail TargetAppUnavailable = ResponseErrorDetail.From("TargetAppUnavailable");
    public static readonly ResponseErrorDetail TargetInstanceUnavailable = ResponseErrorDetail.From("TargetInstanceUnavailable");
    public static readonly ResponseErrorDetail UserCancelledResolution = ResponseErrorDetail.From("UserCancelledResolution");
    public static readonly ResponseErrorDetail ApiTimeout = ResponseErrorDetail.From("ApiTimeout");
    public static readonly ResponseErrorDetail InvalidArguments = ResponseErrorDetail.From("InvalidArguments");
    public static readonly ResponseErrorDetail IntentListenerConflict = ResponseErrorDetail.From("IntentListenerConflict");
}

/// <summary>
/// <c>api.schema.json#/definitions/OpenError</c>, verbatim and complete. Present for one call
/// site — the refusal of an <c>openRequest</c> — and worth having in full anyway, because the
/// overlap with <see cref="ResolveError"/> is the fact that makes that refusal expressible:
/// <c>ResolverUnavailable</c>, <c>MalformedContext</c>, <c>DesktopAgentNotFound</c>,
/// <c>ApiTimeout</c> and <c>InvalidArguments</c> are members of BOTH enums, so a literal chosen
/// for one exchange can be legal on another without anyone having to check twice.
/// </summary>
public static class OpenError
{
    public static readonly ResponseErrorDetail AppNotFound = ResponseErrorDetail.From("AppNotFound");
    public static readonly ResponseErrorDetail AppTimeout = ResponseErrorDetail.From("AppTimeout");
    public static readonly ResponseErrorDetail DesktopAgentNotFound = ResponseErrorDetail.From("DesktopAgentNotFound");
    public static readonly ResponseErrorDetail ErrorOnLaunch = ResponseErrorDetail.From("ErrorOnLaunch");
    public static readonly ResponseErrorDetail MalformedContext = ResponseErrorDetail.From("MalformedContext");
    public static readonly ResponseErrorDetail ResolverUnavailable = ResponseErrorDetail.From("ResolverUnavailable");
    public static readonly ResponseErrorDetail ApiTimeout = ResponseErrorDetail.From("ApiTimeout");
    public static readonly ResponseErrorDetail InvalidArguments = ResponseErrorDetail.From("InvalidArguments");
}

/// <summary>
/// <c>api.schema.json#/definitions/ResultError</c>, verbatim and complete:
/// <c>["IntentHandlerRejected", "NoResultReturned", "ApiTimeout"]</c>. These belong to the
/// result phase — the handler ran and threw, or returned nothing.
/// </summary>
public static class ResultError
{
    public static readonly ResponseErrorDetail IntentHandlerRejected = ResponseErrorDetail.From("IntentHandlerRejected");
    public static readonly ResponseErrorDetail NoResultReturned = ResponseErrorDetail.From("NoResultReturned");
    public static readonly ResponseErrorDetail ApiTimeout = ResponseErrorDetail.From("ApiTimeout");
}
