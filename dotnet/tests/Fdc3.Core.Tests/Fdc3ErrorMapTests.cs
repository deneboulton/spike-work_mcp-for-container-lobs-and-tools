using Fdc3.Core.Protocol;
using Platform.Core.Protocol;

namespace Fdc3.Core.Tests;

/// <summary>
/// The internal-taxonomy → FDC3-literal mapping, pinned where the choice was a judgement rather
/// than an obvious correspondence.
///
/// Most rows of <see cref="Fdc3ErrorMap"/> are self-evident (a handler that threw is
/// <c>IntentHandlerRejected</c>). These are the ones where the spec offers no exact member and
/// the answer had to be argued, so a later "tidy-up" that swaps a literal would be changing a
/// documented conformance position rather than a detail — and would turn these red.
/// </summary>
public sealed class Fdc3ErrorMapTests
{
    /// <summary>
    /// A post-connection POLICY refusal. Bridging has no "refused by policy" member, and the
    /// near-misses are category errors: the only admissible <c>AccessDenied</c> is
    /// <c>ChannelError</c>'s, scoped to <c>joinUserChannel</c>/<c>getOrCreateChannel</c>.
    /// <c>IntentDeliveryFailed</c> states the fact — it was not delivered — without fixing the
    /// cause, which is why it is honest here.
    ///
    /// This is reachable in production: in kernel topology the kernel's ingress gate refuses an
    /// invocation with <c>UNAUTHORIZED</c>, and that is a bridged raise's own path.
    /// </summary>
    [Fact]
    public void A_policy_refusal_before_delivery_is_IntentDeliveryFailed()
    {
        var refusal = new PlatformBusException(ErrorCodes.Unauthorized, "ingress rejected: no api key");

        Assert.Equal(ResolveError.IntentDeliveryFailed, Fdc3ErrorMap.ForDispatchFailure(refusal, afterResolution: false));
    }

    /// <summary>
    /// The deviation, asserted rather than only described: a policy refusal and a genuine
    /// delivery failure are the SAME literal on the wire. An agent cannot tell them apart, and
    /// the distinguishing sentence lives only in our log. Stating that here means a future change
    /// that made them differ would show up as a failing test to be reasoned about, not a silent
    /// improvement to a conformance claim recorded in docs/FDC3-COVERAGE.md.
    /// </summary>
    [Fact]
    public void A_policy_refusal_is_wire_indistinguishable_from_a_delivery_failure()
    {
        var policy = new PlatformBusException(ErrorCodes.Unauthorized, "ingress rejected: no api key");
        var undeliverable = new PlatformBusException(ErrorCodes.NoHandler, "nobody took it");

        Assert.Equal(
            Fdc3ErrorMap.ForDispatchFailure(undeliverable, afterResolution: false),
            Fdc3ErrorMap.ForDispatchFailure(policy, afterResolution: false));
    }

    /// <summary>
    /// After resolution the error space changes: the handler was reached, so a failure is a
    /// RESULT-phase fact. A policy refusal cannot arrive here today (the gate runs before
    /// delivery), but the phase split must not silently answer a resolution-space member if it
    /// ever does — <c>raiseIntentResultResponse</c> is typed to the result space.
    /// </summary>
    [Fact]
    public void After_resolution_a_timeout_is_a_result_space_member()
    {
        var timeout = new PlatformBusException(ErrorCodes.Timeout, "took too long");

        Assert.Equal(ResultError.NoResultReturned, Fdc3ErrorMap.ForDispatchFailure(timeout, afterResolution: true));
        Assert.Equal(ResolveError.IntentDeliveryFailed, Fdc3ErrorMap.ForDispatchFailure(timeout, afterResolution: false));
    }
}
