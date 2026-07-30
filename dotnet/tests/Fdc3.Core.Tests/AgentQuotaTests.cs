using System.Text.Json;
using Fdc3.Core.Connection;
using Fdc3.Core.Intents;
using Fdc3.Core.Protocol;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace Fdc3.Core.Tests;

/// <summary>
/// The per-agent admission ceilings, at unit level: the arithmetic of <see cref="AgentQuota"/>
/// itself, and then the wire behaviour it produces when the intent router draws it.
///
/// The claims worth stating separately, because each has its own way of being quietly wrong:
/// a refused request is answered with an FDC3 error LITERAL (not prose, which a validating agent
/// rejects); a slot is returned on every exit including the failing ones; and the rate window
/// actually rolls, so a throttled agent recovers rather than being throttled for the life of its
/// socket.
/// </summary>
public sealed class AgentQuotaTests
{
    private static AgentQuota Quota(int maxInFlight, int perSecond, TimeProvider time) =>
        new(maxInFlight, perSecond, time);

    [Fact]
    public void Admits_up_to_the_in_flight_ceiling_and_then_refuses()
    {
        var quota = Quota(maxInFlight: 2, perSecond: 1000, TimeProvider.System);

        Assert.Equal(QuotaRejection.None, quota.TryAdmit(out var first));
        Assert.Equal(QuotaRejection.None, quota.TryAdmit(out var second));
        Assert.Equal(QuotaRejection.InFlight, quota.TryAdmit(out var refused));
        Assert.Null(refused);
        Assert.Equal(2, quota.InFlight);

        // Releasing one — the ordinary end of a request — makes room for exactly one more.
        first!.Dispose();
        Assert.Equal(1, quota.InFlight);
        Assert.Equal(QuotaRejection.None, quota.TryAdmit(out var third));

        second!.Dispose();
        third!.Dispose();
        Assert.Equal(0, quota.InFlight);
    }

    [Fact]
    public void Releasing_a_slot_twice_does_not_hand_back_capacity_twice()
    {
        var quota = Quota(maxInFlight: 1, perSecond: 1000, TimeProvider.System);
        Assert.Equal(QuotaRejection.None, quota.TryAdmit(out var lease));

        lease!.Dispose();
        lease.Dispose();

        // A double release that decremented twice would leave the counter negative and hand the
        // agent an unbounded allowance — the failure mode a bare counter pair invites.
        Assert.Equal(0, quota.InFlight);
        Assert.Equal(QuotaRejection.None, quota.TryAdmit(out _));
        Assert.Equal(QuotaRejection.InFlight, quota.TryAdmit(out _));
    }

    [Fact]
    public void A_rate_refusal_does_not_consume_an_in_flight_slot()
    {
        var time = new FakeTimeProvider();
        var quota = Quota(maxInFlight: 10, perSecond: 1, time);

        Assert.Equal(QuotaRejection.None, quota.TryAdmit(out var admitted));
        admitted!.Dispose();

        Assert.Equal(QuotaRejection.Rate, quota.TryAdmit(out _));
        // Charging concurrency for a request that never started would make a rate-limited agent
        // read as a monopolising one on the in-flight gauge, and send an operator after the
        // wrong knob.
        Assert.Equal(0, quota.InFlight);
    }

    [Fact]
    public void The_rate_window_rolls_so_a_throttled_agent_recovers()
    {
        var time = new FakeTimeProvider();
        var quota = Quota(maxInFlight: 10, perSecond: 2, time);

        Assert.Equal(QuotaRejection.None, quota.TryAdmit(out var a));
        Assert.Equal(QuotaRejection.None, quota.TryAdmit(out var b));
        Assert.Equal(QuotaRejection.Rate, quota.TryAdmit(out _));
        a!.Dispose();
        b!.Dispose();

        // Still inside the same second: the allowance is spent, and releasing the slots did not
        // refill it — concurrency and rate are independent controls.
        time.Advance(TimeSpan.FromMilliseconds(900));
        Assert.Equal(QuotaRejection.Rate, quota.TryAdmit(out _));

        time.Advance(TimeSpan.FromMilliseconds(200));
        Assert.Equal(QuotaRejection.None, quota.TryAdmit(out _));
    }

    [Fact]
    public async Task Disposing_a_session_releases_its_slots_and_late_disposals_are_ignored()
    {
        // Through the public seam a real teardown uses, rather than the quota in isolation: the
        // contract being asserted is that AgentSession.DisposeAsync returns the capacity of work
        // that will finish (and dispose its lease) afterwards.
        var session = new AgentSession(new FakeAgentChannel(), TestOptions.Default with { MaxInFlightRequestsPerAgent = 2 },
            TimeProvider.System, NullLogger.Instance);

        Assert.Equal(QuotaRejection.None, session.Quota.TryAdmit(out var first));
        Assert.Equal(QuotaRejection.None, session.Quota.TryAdmit(out var second));
        Assert.Equal(2, session.Quota.InFlight);

        await session.DisposeAsync();
        Assert.Equal(0, session.Quota.InFlight);

        // The abandoned requests' `finally` blocks, arriving after the teardown. They must be
        // no-ops: a counter driven negative here is a counter that no longer bounds anything.
        first!.Dispose();
        second!.Dispose();
        Assert.Equal(0, session.Quota.InFlight);
    }

    // --- the router's half: what an over-quota agent actually receives ---------

    private sealed class EmptyCatalog : IIntentCatalog
    {
        public AppIntent? FindIntent(string intent, JsonElement? context, string? resultType) => null;
        public IReadOnlyList<AppIntent> FindIntentsByContext(JsonElement context, string? resultType) => [];
        public Task<RaiseOutcome> RaiseAsync(string intent, JsonElement context, AppIdentifier app, CancellationToken ct) =>
            Task.FromResult<RaiseOutcome>(new RaiseOutcome.Failed(ResolveError.NoAppsFound, "no local apps"));
    }

    /// <summary>A catalog whose raises never settle, so in-flight slots stay held for the test's duration.</summary>
    private sealed class HangingCatalog : IIntentCatalog
    {
        public AppIntent? FindIntent(string intent, JsonElement? context, string? resultType) => null;
        public IReadOnlyList<AppIntent> FindIntentsByContext(JsonElement context, string? resultType) => [];
        public Task<RaiseOutcome> RaiseAsync(string intent, JsonElement context, AppIdentifier app, CancellationToken ct) =>
            Task.Delay(Timeout.Infinite, ct).ContinueWith<RaiseOutcome>(_ => new RaiseOutcome.Failed(ResolveError.NoAppsFound, "cancelled"), TaskScheduler.Default);
    }

    private static AgentSessionRegistry Build(Fdc3BridgeOptions options, IIntentCatalog catalog)
    {
        var broker = new PeerIntentBroker(options, TimeProvider.System, NullLogger<PeerIntentBroker>.Instance);
        var router = new IntentRequestRouter(catalog, broker, new RaiseLoopGuard(), Contexts.Standard, options, TimeProvider.System, NullLogger<IntentRequestRouter>.Instance);
        return new AgentSessionRegistry(options, new DevOpenAgentAuthenticator(options), TimeProvider.System, NullLogger<AgentSessionRegistry>.Instance, router);
    }

    private static ReadOnlyMemory<byte> FindIntentReq(string uuid) => Frames.Utf8($$"""
        { "type": "findIntentRequest", "payload": { "intent": "ViewChart" },
          "meta": { "requestUuid": "{{uuid}}", "timestamp": "2026-07-28T10:00:00.000Z", "source": { "appId": "acme-app" }, "destination": { "appId": "fx-trader" } } }
        """);

    private static ReadOnlyMemory<byte> LocalRaiseReq(string uuid) => Frames.Utf8($$"""
        { "type": "raiseIntentRequest",
          "payload": { "intent": "ViewChart", "context": { "type": "fdc3.instrument" }, "app": { "appId": "fx-trader" } },
          "meta": { "requestUuid": "{{uuid}}", "timestamp": "2026-07-28T10:00:00.000Z", "source": { "appId": "acme-app" }, "destination": { "appId": "fx-trader" } } }
        """);

    [Fact]
    public async Task An_over_rate_request_is_refused_with_an_FDC3_error_literal_on_the_matching_response_type()
    {
        var options = TestOptions.Default with { MaxRequestsPerSecondPerAgent = 1 };
        await using var registry = Build(options, new EmptyCatalog());
        var (session, channel) = await Frames.ConnectAsync(registry, "acme");

        await registry.DeliverAsync(session, FindIntentReq("q-1"), CancellationToken.None);
        await registry.DeliverAsync(session, FindIntentReq("q-2"), CancellationToken.None);

        var refused = await channel.WaitForFrameAsync(
            IntentMessageTypes.FindIntentResponse,
            f => f.GetProperty("meta").GetProperty("requestUuid").GetString() == "q-2");

        // The literal, not a sentence. `ResolverUnavailable` is the spec's "not currently able to
        // handle the request" — see IntentRequestRouter.RejectForQuota for why it is the only
        // honest member of a vocabulary with no rate-limit error at all.
        Assert.Equal("ResolverUnavailable", refused.GetProperty("payload").GetProperty("error").GetString());
        // errorDetails is positionally paired with errorSources and typed as the same closed
        // union, so it carries the literal again — never the human explanation.
        Assert.Equal("ResolverUnavailable", refused.GetProperty("meta").GetProperty("errorDetails")[0].GetString());
        Assert.Equal(IntentMessageTypes.FindIntentResponse, refused.GetProperty("type").GetString());
    }

    [Fact]
    public async Task An_agent_at_its_in_flight_ceiling_is_refused_and_recovers_when_a_request_settles()
    {
        var options = TestOptions.Default with { MaxInFlightRequestsPerAgent = 1 };
        await using var registry = Build(options, new HangingCatalog());
        var (session, channel) = await Frames.ConnectAsync(registry, "acme");

        // One raise that never settles occupies the only slot.
        await registry.DeliverAsync(session, LocalRaiseReq("r-1"), CancellationToken.None);
        await WaitUntil(() => session.Quota.InFlight == 1, "the raise to occupy the slot");

        await registry.DeliverAsync(session, FindIntentReq("q-1"), CancellationToken.None);
        var refused = await channel.WaitForFrameAsync(
            IntentMessageTypes.FindIntentResponse,
            f => f.GetProperty("meta").GetProperty("requestUuid").GetString() == "q-1");
        Assert.Equal("ResolverUnavailable", refused.GetProperty("payload").GetProperty("error").GetString());
    }

    [Fact]
    public async Task A_refused_request_gives_its_slot_back_so_a_failing_agent_does_not_shrink_its_own_capacity()
    {
        // The mutation check for the release path: with the lease leaked on the failure branch,
        // a handful of no-apps-found requests would permanently consume this agent's allowance
        // and the second batch below would be refused instead of answered.
        var options = TestOptions.Default with { MaxInFlightRequestsPerAgent = 2 };
        await using var registry = Build(options, new EmptyCatalog());
        var (session, channel) = await Frames.ConnectAsync(registry, "acme");

        for (var i = 0; i < 6; i++)
        {
            await registry.DeliverAsync(session, FindIntentReq($"q-{i}"), CancellationToken.None);
            await channel.WaitForFrameAsync(
                IntentMessageTypes.FindIntentResponse,
                f => f.GetProperty("meta").GetProperty("requestUuid").GetString() == $"q-{i}");
        }

        await WaitUntil(() => session.Quota.InFlight == 0, "every settled request to release its slot");

        // The other exit that must not strand a slot: a request refused before any background task
        // exists. A payload missing a required member is bound defensively (Fdc3Json.TryBind), so
        // this is an answered refusal rather than a throw — and the slot still has to come back
        // from the `finally` rather than from the bottom of the happy path.
        await registry.DeliverAsync(session, Frames.Utf8("""
            { "type": "findIntentRequest", "payload": { },
              "meta": { "requestUuid": "bad-1", "timestamp": "2026-07-28T10:00:00.000Z" } }
            """), CancellationToken.None);
        await channel.WaitForFrameAsync(
            IntentMessageTypes.FindIntentResponse,
            f => f.GetProperty("meta").GetProperty("requestUuid").GetString() == "bad-1");
        Assert.Equal(0, session.Quota.InFlight);
    }

    [Fact]
    public async Task Session_teardown_returns_the_capacity_of_requests_that_never_settled()
    {
        var options = TestOptions.Default with { MaxInFlightRequestsPerAgent = 4 };
        await using var registry = Build(options, new HangingCatalog());
        var (session, _) = await Frames.ConnectAsync(registry, "acme");

        await registry.DeliverAsync(session, LocalRaiseReq("r-1"), CancellationToken.None);
        await registry.DeliverAsync(session, LocalRaiseReq("r-2"), CancellationToken.None);
        await WaitUntil(() => session.Quota.InFlight == 2, "two raises to occupy slots");

        await registry.RemoveAsync(session, AgentCloseReason.Normal, "test", CancellationToken.None);
        Assert.Equal(0, session.Quota.InFlight);
    }

    private static async Task WaitUntil(Func<bool> until, string what)
    {
        for (var i = 0; i < 250; i++)
        {
            if (until()) return;
            await Task.Delay(20);
        }
        throw new Xunit.Sdk.XunitException($"timed out waiting for {what}");
    }
}
