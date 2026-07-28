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
/// <c>api.schema.json#/definitions/IntentResult</c> — <c>anyOf</c> { <c>context</c> } |
/// { <c>channel</c> } | {} (void). The second phase of the raise: the actual answer, delivered
/// on <c>raiseIntentResultResponse</c> quoting the original requestUuid.
///
/// We model the two arms we support and OMIT <c>channel</c> deliberately: channels are out of
/// scope for this plan (docs/FDC3-COVERAGE.md), so a handler that returned a Channel result is
/// answered as unsupported rather than silently dropped. An all-null instance is the void arm —
/// a valid FDC3 result meaning "handled, nothing to return" — so both members are optional and
/// the serializer omits whichever is absent.
/// </summary>
public sealed record IntentResult
{
    [JsonPropertyName("context")] public JsonElement? Context { get; init; }

    /// <summary>The void arm: handled, no data returned (an empty object on the wire).</summary>
    public static IntentResult Void => new();

    public static IntentResult FromContext(JsonElement context) => new() { Context = context };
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
