using System.Text.Json;
using System.Text.Json.Serialization;

namespace Fdc3.Core.Protocol;

// ============================================================================
// The intent-surface message payloads, modelled from the vendored v2.2.3 schemas under
// spec/fdc3/v2.2.3/packages/fdc3-schema/schemas/{api,bridging}/. These ride inside the
// `payload` of the envelopes in BridgingEnvelopes.cs (which keep `payload` a JsonElement so
// the envelope layer stays payload-agnostic — this is the batch that fills it in).
//
// A `context` is FDC3's loosely-typed context object; it stays a JsonElement here (the
// vendored context.schema.json only mandates a string `type`), and the platform validates it
// against the target's registered inputSchema before anything is raised — validation stays
// ours (ARCHITECTURE "Validation, error taxonomy and result conventions stay ours").
// ============================================================================

/// <summary>The <c>type</c> literals for the intent surface, verbatim from the schema consts.</summary>
public static class IntentMessageTypes
{
    // Requests (agent → bridge). const in api/<name>Request.schema.json#/$defs/<Name>RequestType.
    public const string FindIntentRequest = "findIntentRequest";
    public const string FindIntentsByContextRequest = "findIntentsByContextRequest";
    public const string RaiseIntentRequest = "raiseIntentRequest";

    // Responses (bridge → agent). const in api/<name>Response.schema.json#/$defs/<Name>ResponseType.
    public const string FindIntentResponse = "findIntentResponse";
    public const string FindIntentsByContextResponse = "findIntentsByContextResponse";
    public const string RaiseIntentResponse = "raiseIntentResponse";
    public const string RaiseIntentResultResponse = "raiseIntentResultResponse";

    /// <summary>
    /// A request type an agent sends to the bridge (the agent is initiating): the bridge answers
    /// it from the container registry and/or by fanning out to other agents.
    /// </summary>
    public static bool IsRequest(string type) => type is
        FindIntentRequest or FindIntentsByContextRequest or RaiseIntentRequest;

    /// <summary>
    /// A response type an agent sends to the bridge: it is a reply to a request the BRIDGE
    /// initiated (a fan-out or a forwarded raise), correlated by <c>meta.requestUuid</c> — never
    /// something an agent sends unsolicited.
    /// </summary>
    public static bool IsResponse(string type) => type is
        FindIntentResponse or FindIntentsByContextResponse or RaiseIntentResponse or RaiseIntentResultResponse;

    /// <summary>
    /// The response type that answers <paramref name="requestType"/>. A raise maps to
    /// <see cref="RaiseIntentResponse"/> — the FIRST of its two phases — because this exists for
    /// answering a request that was refused before anything ran, and a refusal before phase one
    /// cannot be reported on phase two. ("The bridge should respond… with the type set to match
    /// the request message type" — agent-bridging spec, *Handling Malformed Messages*.)
    /// </summary>
    public static string ResponseFor(string requestType) => requestType switch
    {
        FindIntentRequest => FindIntentResponse,
        FindIntentsByContextRequest => FindIntentsByContextResponse,
        RaiseIntentRequest => RaiseIntentResponse,
        _ => throw new ArgumentOutOfRangeException(nameof(requestType), requestType, "not an intent-surface request type"),
    };
}

/// <summary>
/// <c>api/findIntentRequest.schema.json#/$defs/FindIntentRequestPayload</c>. Required:
/// <c>["intent"]</c>; <c>context</c> and <c>resultType</c> narrow the search.
/// </summary>
public sealed record FindIntentRequestPayload
{
    [JsonPropertyName("intent")] public required string Intent { get; init; }
    [JsonPropertyName("context")] public JsonElement? Context { get; init; }
    [JsonPropertyName("resultType")] public string? ResultType { get; init; }
}

/// <summary><c>api/findIntentResponse.schema.json#/$defs/FindIntentSuccessResponsePayload</c>. Required: <c>["appIntent"]</c>.</summary>
public sealed record FindIntentSuccessResponsePayload
{
    [JsonPropertyName("appIntent")] public required AppIntent AppIntent { get; init; }
}

/// <summary>
/// <c>api/findIntentsByContextRequest.schema.json#/$defs/FindIntentsByContextRequestPayload</c>.
/// Required: <c>["context"]</c> — context-first discovery, "how a lot of real FDC3 code is
/// written" (plan). <c>resultType</c> narrows it.
/// </summary>
public sealed record FindIntentsByContextRequestPayload
{
    [JsonPropertyName("context")] public required JsonElement Context { get; init; }
    [JsonPropertyName("resultType")] public string? ResultType { get; init; }
}

/// <summary><c>api/findIntentsByContextResponse.schema.json#/$defs/FindIntentsByContextSuccessResponsePayload</c>. Required: <c>["appIntents"]</c>.</summary>
public sealed record FindIntentsByContextSuccessResponsePayload
{
    [JsonPropertyName("appIntents")] public required IReadOnlyList<AppIntent> AppIntents { get; init; }
}

/// <summary>
/// <c>bridging/raiseIntentAgentRequest.schema.json</c> payload. The bridging variant makes
/// <c>app</c> **required** (<c>required: ["intent", "context", "app"]</c>) where the plain API
/// request leaves it optional — because "Bridged raises are always pre-targeted; resolution
/// happens in the originating agent before anything crosses the bridge. The bridge never
/// resolves ambiguity." <c>app</c> is an <c>AppDestination</c> (a DesktopAgentIdentifier AND an
/// AppIdentifier), so it carries both which agent and which app; <see cref="AppIdentifier"/>
/// models the widest shape and the handler enforces that <c>appId</c> is present.
/// </summary>
public sealed record RaiseIntentRequestPayload
{
    [JsonPropertyName("intent")] public required string Intent { get; init; }
    [JsonPropertyName("context")] public required JsonElement Context { get; init; }
    [JsonPropertyName("app")] public required AppIdentifier App { get; init; }
}

/// <summary>
/// <c>api/raiseIntentResponse.schema.json#/$defs/RaiseIntentSuccessResponsePayload</c>. Required:
/// <c>["intentResolution"]</c>. The first phase: who took the intent. We never emit the sibling
/// <c>RaiseIntentNeedsResolutionResponsePayload</c> (the "show a resolver UI" arm) — a bridged
/// raise is pre-targeted, so there is nothing to resolve.
/// </summary>
public sealed record RaiseIntentSuccessResponsePayload
{
    [JsonPropertyName("intentResolution")] public required IntentResolution IntentResolution { get; init; }
}

/// <summary>
/// <c>api/raiseIntentResultResponse.schema.json#/$defs/RaiseIntentResultSuccessResponsePayload</c>.
/// Required: <c>["intentResult"]</c>. The second phase: the actual answer, on a message that
/// "should quote the original requestUuid of the raiseIntentRequest message".
/// </summary>
public sealed record RaiseIntentResultSuccessResponsePayload
{
    [JsonPropertyName("intentResult")] public required IntentResult IntentResult { get; init; }
}
