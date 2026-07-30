using System.Collections.Frozen;

namespace Fdc3.Core.Protocol;

// ============================================================================
// UnsupportedExchanges — answering the exchanges this bridge does not implement.
//
// The spec defines twelve message exchanges: "broadcast, findInstances, findIntent,
// findIntentsByContext, getAppMetadata, open, raiseIntent, and the PrivateChannel.* messages"
// (agent-bridging/spec.md, Individual message exchanges). This bridge implements the intent
// ones, because intent workflows are what it exists for.
//
// Of the rest, the distinction that matters is not "implemented or not" but WHAT AN EXCHANGE
// PROMISES ITS CALLER:
//
//   REQUEST ONLY — `broadcast`, `PrivateChannel.eventListenerAdded`/`Removed`. The spec defines
//   no response frame, so a caller is not waiting for one. Dropping these is conformant and they
//   are not in the map below.
//
//   REQUEST/RESPONSE — `open` (single), `findInstances` (collated), `getAppMetadata` (single).
//   The caller IS waiting. Dropping one of these buys nothing and costs the client its entire
//   timeout to learn a fact we knew instantly, which is the worst answer available: silence is
//   indistinguishable from a slow bridge, so a client cannot even fail fast.
//
// WHY WE ANSWER RATHER THAN BUILD THEM. Each is a second route to something an intent workflow
// already has: `findIntent` candidates ARE `AppMetadata` (so `getAppMetadata` adds nothing a
// caller has not been handed) and they carry `instanceId` for running providers and omit it for
// launchable latents (so `findInstances` adds nothing either). `open` launches an app WITHOUT an
// intent, which is outside this bridge's remit by design — the intent equivalent, launch-on-intent,
// already works. So the gap is a scope decision; only the silence was a defect.
//
// THE LITERAL, AND ITS HONEST LIMIT. FDC3's closed error vocabulary has no member meaning
// "unsupported exchange" — checked member by member against
// `api/common.schema.json#/$defs/ErrorMessages`. `ResolverUnavailable` is the only one whose
// normative definition describes what happened — "Returned if the FDC3 desktop agent
// implementation is not currently able to handle the request" (api/ref/Errors.md) — and it is a
// member of BOTH error enums in play here, which is what lets one literal serve all three:
// `open`'s payload is `OpenError | BridgingError` and the other two are
// `ResolveError | BridgingError` (each exchange's `*ErrorResponsePayload` in
// `schemas/api/*Response.schema.json`), and `ResolverUnavailable` is in both.
//
// What a client cannot tell from the wire is "we never implemented this" from "we could not do it
// just now" — the same imprecision the quota refusal carries, and recorded the same way, in
// docs/FDC3-COVERAGE.md. The distinguishing sentence goes to the log.
// ============================================================================

/// <summary>
/// The request/response exchanges this bridge refuses rather than implements, and the response
/// type each refusal must carry.
/// </summary>
public static class UnsupportedExchanges
{
    /// <summary>
    /// Request type → response type, for the three the spec defines a response for. The strings are
    /// the schemas' own <c>const</c> values (<c>schemas/api/{open,findInstances,getAppMetadata}
    /// {Request,Response}.schema.json</c>), not transcriptions of the prose.
    /// </summary>
    private static readonly FrozenDictionary<string, string> RequestToResponse = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["openRequest"] = "openResponse",
        ["findInstancesRequest"] = "findInstancesResponse",
        ["getAppMetadataRequest"] = "getAppMetadataResponse",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>
    /// Is <paramref name="requestType"/> an exchange we refuse but must ANSWER? Returns the response
    /// type to answer under — which the spec fixes: a response quotes its request's exchange, so a
    /// refused <c>openRequest</c> is an <c>openResponse</c> carrying <c>payload.error</c> and never
    /// a bare error frame of some other type.
    /// </summary>
    public static bool TryResponseType(string requestType, out string responseType) =>
        RequestToResponse.TryGetValue(requestType, out responseType!);

    /// <summary>
    /// The refusal frame. <c>bridgeErrorResponse</c> rather than <c>bridgeResponse</c>, because its
    /// schema is the one for "all connected agents returned errors" and here nobody could answer at
    /// all; it makes <c>errorSources</c> and <c>errorDetails</c> required, and both name this bridge
    /// — the refusal is ours, not some peer's.
    /// </summary>
    public static BridgeErrorResponseMessage Refusal(string responseType, string requestUuid, string containerAgentName, DateTimeOffset timestamp) => new()
    {
        Type = responseType,
        Payload = new ErrorResponsePayload { Error = ResolveError.ResolverUnavailable },
        Meta = new BridgeErrorResponseMeta
        {
            RequestUuid = requestUuid,
            ResponseUuid = Guid.NewGuid().ToString(),
            Timestamp = timestamp,
            ErrorSources = [new DesktopAgentIdentifier { DesktopAgent = containerAgentName }],
            ErrorDetails = [ResolveError.ResolverUnavailable],
        },
    };
}
