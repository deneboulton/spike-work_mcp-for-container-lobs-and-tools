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

        // UNAUTHORIZED — a POST-CONNECTION policy refusal, and this is the decided answer.
        //
        // It is reachable today, which is the fact that makes it decidable: in kernel topology
        // every bridged raise enters through the kernel's satellite ingress, and IngressGate
        // refuses one with UNAUTHORIZED ("a policy refusal, not a malformed message"). It does
        // not wait on attested registration for remote agents.
        //
        // Bridging has no "refused by policy" member, and the near-misses are category errors
        // rather than close calls. The only `AccessDenied` admissible on a bridging response is
        // ChannelError's, and it is scoped to a different API entirely: "SHOULD be returned when
        // a request to join a user channel or to a retrieve a Channel object via the
        // `joinUserChannel` or `getOrCreateChannel` methods of the DesktopAgent (`fdc3`) object
        // is denied" (api/ref/Errors.md). Nothing was joining a channel. AgentError is scoped to
        // `getAgent` connectivity for a web app reaching its OWN agent and is not in the closed
        // union at all, so it cannot travel here even if it fitted.
        //
        // So: ResolveError.IntentDeliveryFailed — "Returned if the intent and context could not
        // be delivered to the selected application or instance, for example because it has not
        // added an intent handler within a timeout" (ibid.). The "for example" is the point: the
        // member states the FACT (not delivered) and offers one cause among others rather than
        // fixing the cause, and a refusal at the ingress is exactly a non-delivery. It says less
        // than we know, but nothing untrue — which is the bar, since inventing a member or adding
        // a field breaks every agent that validates its frames.
        //
        // The deviation this leaves is recorded in docs/FDC3-COVERAGE.md: a policy refusal is
        // wire-indistinguishable from a genuine delivery failure. The reason ("ingress rejected:
        // …") reaches the log and the kernel's own activity feed, and nowhere else.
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
