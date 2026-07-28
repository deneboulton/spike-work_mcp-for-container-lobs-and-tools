using Platform.Core.Bridge;
using Platform.Core.Protocol;

namespace Fdc3.Core.Protocol;

// ============================================================================
// The FDC3 error mapping — a first-class deliverable, not an afterthought (plan
// "Error mapping is a first-class deliverable"). FDC3 clients branch on FDC3 error
// STRINGS, so the moment an outcome crosses back out to a connected agent it must wear a
// ResolveError / ResultError / BridgingError literal, never one of our internal codes.
//
// The table is split by PHASE, because the same underlying failure lands in a different
// FDC3 error space depending on whether resolution has happened yet:
//   - resolution phase (before raiseIntentResponse): ResolveError space — "could this be
//     delivered at all?"
//   - result phase (after raiseIntentResponse): ResultError space — "the handler ran; what
//     came back?"
// This mirrors FDC3's own two-phase raise, where raiseIntentResponse errors and
// raiseIntentResultResponse errors are drawn from different enums.
//
// Every literal below is quoted from the vendored v2.2.3 enums (IntentApiTypes.cs /
// BridgingIdentity.cs), which are in turn from api.schema.json. Deviations and the one
// genuinely-open case (UNAUTHORIZED) are recorded in docs/FDC3-COVERAGE.md.
// ============================================================================

/// <summary>
/// Translates a resolver verdict or a dispatched-call failure into the FDC3 error literal a
/// connected agent should see.
/// </summary>
public static class Fdc3ErrorMap
{
    /// <summary>
    /// Resolution-phase mapping: the verdict from <see cref="IProviderResolver.Resolve"/>
    /// before anything is dispatched. Only the non-success arms are mapped; a
    /// <see cref="ProviderResolution.Resolved"/> has no error.
    /// </summary>
    public static ResponseErrorDetail ForResolution(ProviderResolution resolution) => resolution switch
    {
        // Nothing registered for the intent's capability at all → the spec's own "no apps".
        ProviderResolution.NotFound => ResolveError.NoAppsFound,
        // The capability exists but the named app is neither a live provider nor launchable:
        // "distinguishes 'no such app' from 'that instance is gone'" (plan). We only ever
        // resolve by appId (bridged raises are pre-targeted), so this is the app-level member.
        ProviderResolution.TargetNotFound => ResolveError.TargetAppUnavailable,
        // Our schema rejection IS a malformed context — the precise member (plan).
        ProviderResolution.ValidationFailed => ResolveError.MalformedContext,
        // A bridged raise always carries `app`, so the resolver cannot return Ambiguous here.
        // If it somehow did, the honest answer is that we will not resolve it, not a guess.
        ProviderResolution.Ambiguous => ResolveError.ResolverUnavailable,
        _ => ResolveError.IntentDeliveryFailed,
    };

    /// <summary>
    /// Result-phase mapping: a <see cref="PlatformBusException"/> that surfaced from the
    /// dispatched invocation. <paramref name="afterResolution"/> selects the error space — a
    /// failure that happened before we could answer <c>raiseIntentResponse</c> is still a
    /// resolution-phase error (did it deliver?), whereas one after is a result-phase error
    /// (the handler ran; what happened?).
    /// </summary>
    public static ResponseErrorDetail ForDispatchFailure(PlatformBusException ex, bool afterResolution) => ex.Code switch
    {
        // The handler ran and threw — the same fact in both phases, but only meaningful once
        // delivery succeeded. ResultError.IntentHandlerRejected is "the handler ran and threw".
        ErrorCodes.HandlerError => ResultError.IntentHandlerRejected,

        // Schema rejection anywhere downstream is still a malformed context.
        ErrorCodes.ValidationFailed => ResolveError.MalformedContext,

        // A timeout: before resolution it is a delivery that began and did not complete
        // (ResolveError.IntentDeliveryFailed, plan); after resolution the handler was reached
        // but produced nothing in time (ResultError.NoResultReturned is the closest honest
        // member — the result phase has no timeout member of its own besides ApiTimeout).
        ErrorCodes.Timeout => afterResolution ? ResultError.NoResultReturned : ResolveError.IntentDeliveryFailed,

        // No handler took it, or the target was not running and this topology cannot launch:
        // delivery failed.
        ErrorCodes.NoHandler => ResolveError.IntentDeliveryFailed,

        // The provider vanished mid-flight. On a bridged response BridgingError.AgentDisconnected
        // is scoped to a peer *agent* dropping; here it is a container app instance, so the
        // faithful member is that delivery failed / that instance is gone.
        ErrorCodes.Disconnected => afterResolution ? ResultError.NoResultReturned : ResolveError.TargetInstanceUnavailable,

        // UNAUTHORIZED — the genuinely OPEN case (plan "Open questions", Q2). Bridging has no
        // "refused by policy" member: AgentError.AccessDenied is scoped to getAgent connectivity
        // (a category error on a bridged response), and neither ResolveError nor BridgingError
        // carries one. Batch-2 decision, recorded in docs/FDC3-COVERAGE.md: map a post-connection
        // policy refusal to ResolveError.IntentDeliveryFailed (the delivery was attempted and
        // refused) — the least-wrong member until the spec grows one. This was pinned to batch 3
        // originally; batch 3 shipped without forcing it, because the case only becomes reachable
        // in earnest once remote agents face attested registration, which they still do not. It
        // stays open in TASKS.md rather than pointing at a batch that has already landed.
        ErrorCodes.Unauthorized => ResolveError.IntentDeliveryFailed,

        _ => ResolveError.IntentDeliveryFailed,
    };
}

/// <summary>
/// Carries an FDC3 error literal out of the intent pipeline so the wire handler can put it in a
/// <c>raiseIntentResponse</c> / <c>raiseIntentResultResponse</c> error payload. Not a
/// <see cref="PlatformBusException"/>: by the time this is thrown the internal code has already
/// been translated to the FDC3 vocabulary, and re-translating downstream is how a mapping drifts.
/// </summary>
public sealed class Fdc3IntentException(ResponseErrorDetail fdc3Error, string detail) : Exception(detail)
{
    /// <summary>A ResolveError / ResultError / BridgingError literal.</summary>
    public ResponseErrorDetail Fdc3Error { get; } = fdc3Error;
}
