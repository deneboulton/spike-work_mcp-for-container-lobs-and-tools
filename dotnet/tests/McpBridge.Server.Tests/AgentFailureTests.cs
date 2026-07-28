using System.Diagnostics;
using Fdc3.Core.Connection;
using Fdc3.Core.Protocol;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using Microsoft.Extensions.Time.Testing;
using Platform.Core.Diagnostics;

namespace McpBridge.Server.Tests;

/// <summary>
/// The three ways an agent fails without saying so: it stops answering, it stops existing, and
/// it stops being reachable at all while its socket still looks fine. Each has a different right
/// answer, and the difference is the point — a caller must be able to tell "nobody there" from
/// "one peer had nothing" from "the peer died holding my request".
/// </summary>
public sealed class AgentFailureTests
{
    // --- scenario: an agent that never answers discovery ----------------------

    /// <summary>
    /// The spec's partial-result model, asserted end to end: a peer that says nothing must cost
    /// the caller its own per-peer budget and nothing further, must appear in
    /// <c>meta.errorSources</c>, and must not stop the answering peer's apps from reaching the
    /// caller. Discovery is never blocked on the slowest peer.
    ///
    /// The determinism here comes from a shrunk <c>Fdc3:PeerRequestTimeoutMs</c>, not a sleep:
    /// the production deadline is what ends the wait, and the test simply polls for the response
    /// frame with a bound far larger than that deadline.
    /// </summary>
    [Fact]
    public async Task A_peer_that_never_answers_yields_partial_results_and_never_a_stall()
    {
        using var host = BridgeHost.Create(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Fdc3:PeerRequestTimeoutMs"] = "400",
        });
        using var failures = new MetricCollector<long>(host.Diagnostics.PeerFailures);

        await using var caller = await host.ConnectAsync("caller", AgentBehaviour.Silent);
        await using var answering = await host.ConnectAsync("answering", AgentBehaviour.Responsive);
        await using var mute = await host.ConnectAsync("mute", AgentBehaviour.Silent);

        var started = Stopwatch.StartNew();
        var uuid = await caller.FindIntentAsync("ViewChart");
        var response = await caller.WaitForResponseAsync(IntentMessageTypes.FindIntentResponse, uuid, TimeSpan.FromSeconds(10));
        var elapsed = started.ElapsedMilliseconds;

        // A partial answer, not an error: at least one agent had something, so the caller gets a
        // success carrying both halves of the provenance.
        Assert.Null(FakeAgent.ErrorOf(response));
        Assert.Equal([answering.AssignedName], FakeAgent.Sources(response));
        Assert.Equal([mute.AssignedName], FakeAgent.ErrorSources(response));

        // Unblocked at the peer deadline, with margin for a loaded machine — what this rules out
        // is the caller inheriting a silent peer's silence without bound.
        Assert.True(elapsed < 5000, $"the caller waited {elapsed}ms on a 400ms peer budget");

        // And the silence is attributed to the peer that produced it, by name and by reason —
        // "discovery was slow" becoming "agent `mute` timed out" is the whole point of the
        // per-peer instruments.
        Assert.Contains(failures.GetMeasurementSnapshot(), m =>
            (string?)m.Tags[DiagnosticTags.Agent] == mute.AssignedName
            && (string?)m.Tags[DiagnosticTags.Reason] == "timeout");
    }

    /// <summary>
    /// The spec is explicit about what goes in <c>meta.errorDetails</c>, and it is not prose:
    /// *"its `DesktopAgentIdentifier` should be added to the `meta.errorSources` element instead
    /// of `meta.sources` and the appropriate error (`ResolveError.DesktopAgentNotFound`,
    /// `BridgingError.ResponseTimedOut` or `BridgingError.AgentDisconnected`) should be added to
    /// `meta.errorDetails`"* (`agent-bridging/ref/findIntent.md`). The JSON Schema says the same
    /// thing normatively: `errorDetails` items are
    /// `common.schema.json#/$defs/ErrorMessages`, a `oneOf` over the ChannelError / OpenError /
    /// ResolveError / ResultError / BridgingError enums — so a free-text string is not merely
    /// unidiomatic, it fails validation.
    ///
    /// SKIPPED, ASSERTING THE CORRECT BEHAVIOUR. The bridge currently writes human prose there
    /// ("no response before the peer deadline", "no app registers intent 'X'") on every error
    /// path in <c>PeerIntentBroker</c> and <c>IntentRequestRouter</c>. Fixing it is a wire change
    /// that lands on the golden tests in both languages and on the reference agent, which is a
    /// bigger decision than this batch should take on its own — so the assertion states what is
    /// right and stays red-in-waiting rather than being softened to match what is.
    /// </summary>
    [Fact(Skip = "Known defect: meta.errorDetails carries free text where the schema requires an FDC3 error literal. See docs/PRODUCTION-READINESS.md.")]
    public async Task A_timed_out_peer_is_reported_with_the_specs_own_error_literal()
    {
        using var host = BridgeHost.Create(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Fdc3:PeerRequestTimeoutMs"] = "400",
        });

        await using var caller = await host.ConnectAsync("caller", AgentBehaviour.Silent);
        await using var answering = await host.ConnectAsync("answering", AgentBehaviour.Responsive);
        await using var mute = await host.ConnectAsync("mute", AgentBehaviour.Silent);

        var uuid = await caller.FindIntentAsync("ViewChart");
        var response = await caller.WaitForResponseAsync(IntentMessageTypes.FindIntentResponse, uuid, TimeSpan.FromSeconds(10));

        var details = response.GetProperty("meta").GetProperty("errorDetails")
            .EnumerateArray().Select(d => d.GetString()).ToList();
        Assert.Equal([BridgingError.ResponseToBridgeTimedOut], details);
    }

    // --- scenario: an agent that disconnects mid-raise -------------------------

    /// <summary>
    /// The failure most likely to hang a caller: a raise is forwarded to a peer, and the peer
    /// dies holding it. A dropped socket is a stronger liveness signal than any deadline, so the
    /// caller must be failed immediately with <c>BridgingError.AgentDisconnected</c> — the spec's
    /// own member for exactly this — rather than waiting out the forward budget.
    ///
    /// The forward budget is deliberately set to thirty seconds so that a pass cannot be a
    /// timeout wearing a disguise: if the eviction path did not fail the raise, this test would
    /// fail on its own bound long before the production one fired.
    /// </summary>
    [Fact]
    public async Task An_agent_that_dies_mid_raise_fails_the_caller_fast_with_AgentDisconnected()
    {
        using var host = BridgeHost.Create(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Fdc3:ForwardRaiseTimeoutMs"] = "30000",
            ["Fdc3:DrainTimeoutMs"] = "0",
        });

        await using var caller = await host.ConnectAsync("caller", AgentBehaviour.Silent);
        // Reads its socket (so it receives the forwarded raise) but answers no raise: it takes
        // the request and then dies with it.
        await using var doomed = await host.ConnectAsync("doomed", AgentBehaviour.Silent);

        var uuid = await caller.RaiseAtAgentAsync("ViewChart", doomed.AssignedName, "doomed-handler");
        // Only drop the socket once the raise has demonstrably reached it — otherwise the test
        // would be proving the "no such agent" path instead.
        await doomed.WaitForAsync(f => FakeAgent.TypeOf(f) == IntentMessageTypes.RaiseIntentRequest, "the forwarded raise");

        var started = Stopwatch.StartNew();
        doomed.Abort();

        var failure = await caller.WaitForResponseAsync(IntentMessageTypes.RaiseIntentResponse, uuid, TimeSpan.FromSeconds(10));
        Assert.Equal(BridgingError.AgentDisconnected, FakeAgent.ErrorOf(failure));
        // Phase 1, because no resolution ever arrived: the failure belongs to the error space the
        // caller is still waiting in.
        Assert.False(caller.Has(f => FakeAgent.TypeOf(f) == IntentMessageTypes.RaiseIntentResultResponse));
        Assert.True(started.ElapsedMilliseconds < 5000,
            $"the caller waited {started.ElapsedMilliseconds}ms for a peer that had already gone");
    }

    // --- scenario: a half-open socket ------------------------------------------

    /// <summary>
    /// The case a TCP close never reports: the peer is gone, but the socket still says Open. No
    /// message in the bridging protocol carries a heartbeat, so the only evidence available is
    /// silence, and the state machine spends it in two stages — <c>Degraded</c> at the TTL,
    /// closed at the end of the grace. Two stages rather than one because flapping a live agent's
    /// whole app population out of every other agent's discovery is worse than being a few
    /// seconds late to notice a death.
    ///
    /// Deterministic by <see cref="FakeTimeProvider"/>: the sweep worker's <c>PeriodicTimer</c>,
    /// the TTL and the grace all read the injected provider, so this test advances a clock rather
    /// than waiting on one. The witness agent sends a keepalive frame on every step — the
    /// protocol affords no heartbeat, so an ordinary request is the only proof of life there is,
    /// and without it the witness would age out alongside the zombie and prove nothing.
    /// </summary>
    [Fact]
    public async Task A_half_open_socket_is_degraded_at_the_ttl_and_closed_after_the_grace()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-07-28T10:00:00Z"));
        using var host = BridgeHost.Create(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Fdc3:AgentTtlMs"] = "10000",
            ["Fdc3:DegradedGraceMs"] = "5000",
            ["Fdc3:SweepIntervalMs"] = "1000",
            ["Fdc3:DrainTimeoutMs"] = "0",
        }, clock);

        await using var witness = await host.ConnectAsync("witness", AgentBehaviour.Responsive);
        // Connected, reading, and about to go permanently quiet without closing anything.
        await using var zombie = await host.ConnectAsync("zombie", AgentBehaviour.Responsive);

        await AdvanceWithKeepalivesAsync(clock, witness,
            () => State(host, "zombie") == AgentConnectionState.Degraded,
            "the silent agent to be degraded at its TTL");

        // Degraded, not gone: the population is still listed, because "slow" and "dead" are
        // different operational situations and only one of them warrants evicting a desktop's
        // worth of apps.
        Assert.Contains(host.Agents.Connected, a => a.Name == "zombie");

        await AdvanceWithKeepalivesAsync(clock, witness,
            () => host.Agents.Connected.All(a => a.Name != "zombie"),
            "the degraded agent to be closed after its grace");

        // And the departure is public: every remaining agent is told, in the same breath as the
        // eviction, because agent liveness is not a private fact between one socket and the bridge.
        var departure = await witness.WaitForAsync(
            f => FakeAgent.TypeOf(f) == ConnectionStepTypes.ConnectedAgentsUpdate
                 && f.GetProperty("payload").TryGetProperty("removeAgent", out var gone)
                 && gone.GetString() == "zombie",
            "the departure broadcast for the zombie");
        Assert.Equal("zombie", departure.GetProperty("payload").GetProperty("removeAgent").GetString());

        // The witness rode all of it out untouched.
        Assert.Equal(AgentConnectionState.Active, State(host, witness.AssignedName));
    }

    private static AgentConnectionState? State(BridgeHost host, string name) =>
        host.Agents.Connected.SingleOrDefault(a => a.Name == name)?.State;

    /// <summary>
    /// Advance the fake clock in sweep-sized steps until <paramref name="until"/> holds, keeping
    /// one agent demonstrably alive as we go. The keepalive is inside the loop on purpose: aging
    /// the clock ages every session, so a witness that did not speak would be evicted by the very
    /// mechanism it is there to witness.
    /// </summary>
    private static async Task AdvanceWithKeepalivesAsync(
        FakeTimeProvider clock, FakeAgent witness, Func<bool> until, string what)
    {
        for (var i = 0; i < 200; i++)
        {
            if (until()) return;
            await witness.KeepAliveAsync();
            clock.Advance(TimeSpan.FromMilliseconds(1000));
            await Task.Delay(5);
        }
        throw new Xunit.Sdk.XunitException($"timed out advancing the clock waiting for: {what}");
    }
}
