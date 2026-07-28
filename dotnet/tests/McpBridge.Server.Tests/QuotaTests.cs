using System.Diagnostics;
using System.Text.Json;
using Fdc3.Core.Protocol;
using Microsoft.Extensions.Time.Testing;

namespace McpBridge.Server.Tests;

/// <summary>
/// The per-agent quotas, at the assembled host — the batch-4b isolation claim extended from
/// "a hostile agent cannot make a healthy one slow" to "a GREEDY one cannot take a healthy one's
/// capacity".
///
/// The distinction matters and is the reason these are separate scenarios from
/// <see cref="IsolationTests"/>: the earlier claim is about latency inherited through a shared
/// deadline, and it holds because every peer budget is bounded. This one is about a shared
/// resource — dispatch slots — where boundedness alone proves nothing, because a bound one agent
/// can consume entirely is not isolation. What has to be shown is that the ceiling is drawn
/// PER AGENT: the greedy one is refused while the healthy one, doing ordinary work at the same
/// moment, is not.
/// </summary>
public sealed class QuotaTests
{
    private const int PeerDeadlineMs = 400;

    /// <summary>
    /// A ceiling small enough to reach deterministically without a flood. The path is the same at
    /// 2 as at the shipped 64; only the number of frames needed to get there differs, and a chaos
    /// test that has to send sixty-five requests to prove one rule is a test that hides its rule.
    /// </summary>
    private const int InFlightCeiling = 2;

    [Fact]
    public async Task A_greedy_agent_hits_its_own_ceiling_while_a_healthy_agent_is_served_normally()
    {
        using var host = BridgeHost.Create(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Fdc3:PeerRequestTimeoutMs"] = PeerDeadlineMs.ToString(),
            ["Fdc3:ForwardRaiseTimeoutMs"] = "30000",
            ["Fdc3:MaxInFlightRequestsPerAgent"] = InFlightCeiling.ToString(),
            // High enough that the in-flight ceiling is unambiguously the control under test —
            // two ceilings firing at once would leave the assertion unable to say which held.
            ["Fdc3:MaxRequestsPerSecondPerAgent"] = "100000",
        });

        await using var caller = await host.ConnectAsync("caller", AgentBehaviour.Silent);
        await using var peer = await host.ConnectAsync("peer", AgentBehaviour.Responsive);
        await using var greedy = await host.ConnectAsync("greedy", AgentBehaviour.Silent);

        // The greedy agent's work: keep more discovery in flight than it is allowed. Each of its
        // findIntents holds a slot for the per-peer deadline (nobody but `peer` answers), so a
        // handful of frames is enough to sit permanently at the ceiling.
        using var flooding = new CancellationTokenSource();
        var flood = Task.Run(async () =>
        {
            while (!flooding.IsCancellationRequested)
            {
                await greedy.FindIntentAsync("ViewChart", ct: flooding.Token).ConfigureAwait(false);
                await Task.Delay(5, flooding.Token).ConfigureAwait(false);
            }
        }, flooding.Token);

        try
        {
            // The greedy agent learns it is over its ceiling — as an FDC3 error literal on a
            // findIntentResponse, on the socket it asked over, not as a closed connection.
            var refused = await greedy.WaitForAsync(
                f => FakeAgent.TypeOf(f) == IntentMessageTypes.FindIntentResponse
                     && FakeAgent.ErrorOf(f) == "ResolverUnavailable",
                "a quota refusal");
            Assert.Equal("ResolverUnavailable", FakeAgent.ErrorOf(refused));
            // The bridge's own name is the error source: this is the BRIDGE refusing, not a peer.
            Assert.Contains("openfin-container", FakeAgent.ErrorSources(refused));

            // Meanwhile the healthy caller — one request at a time, well inside its own ceiling —
            // gets a real answer inside its budget. This is the whole claim: the greedy agent
            // spent ITS allowance, not the bridge's.
            var started = Stopwatch.StartNew();
            var findUuid = await caller.FindIntentAsync("ViewChart");
            var found = await caller.WaitForResponseAsync(IntentMessageTypes.FindIntentResponse, findUuid, TimeSpan.FromSeconds(10));
            var discoveryMs = started.ElapsedMilliseconds;

            Assert.Null(FakeAgent.ErrorOf(found));
            Assert.Contains("peer-handler", AppIds(found));
            Assert.True(discoveryMs < PeerDeadlineMs + 3000, $"discovery took {discoveryMs}ms against a {PeerDeadlineMs}ms peer budget");

            // And delivery: a forwarded raise at the conforming peer completes both phases while
            // the greedy agent is still being refused.
            started.Restart();
            var raiseUuid = await caller.RaiseAtAgentAsync("ViewChart", peer.AssignedName, "peer-handler");
            var resolution = await caller.WaitForResponseAsync(IntentMessageTypes.RaiseIntentResponse, raiseUuid, TimeSpan.FromSeconds(10));
            var result = await caller.WaitForResponseAsync(IntentMessageTypes.RaiseIntentResultResponse, raiseUuid, TimeSpan.FromSeconds(10));

            Assert.Null(FakeAgent.ErrorOf(resolution));
            Assert.Null(FakeAgent.ErrorOf(result));
            Assert.True(started.ElapsedMilliseconds < 5000, $"a forwarded raise took {started.ElapsedMilliseconds}ms");

            // The caller was never refused — the mutation check for "per agent". Remove the
            // per-session scoping (make the quota global) and this is the assertion that reddens.
            Assert.DoesNotContain(caller.Received, f => FakeAgent.ErrorOf(f) == "ResolverUnavailable");
        }
        finally
        {
            await flooding.CancelAsync();
            await Task.WhenAny(flood, Task.Delay(TimeSpan.FromSeconds(5)));
        }

        // A quota refusal is not a disconnection: the greedy agent is still connected and welcome
        // to try again, which is the difference between shedding load and evicting a peer.
        Assert.Contains(greedy.AssignedName, host.Agents.Connected.Select(a => a.Name));
        Assert.Null(greedy.ClosedWith);
    }

    [Fact]
    public async Task A_rate_limited_agent_recovers_when_its_window_rolls()
    {
        // A fake clock, because the subject IS the window boundary and a test that sleeps a real
        // second to cross it is one that gets deleted the first time CI is slow. The agent is
        // alone on the bridge so its discovery has no peers to wait for — every request settles
        // on the container's own (empty) catalog immediately, and nothing else here reads a clock.
        var time = new FakeTimeProvider();
        using var host = BridgeHost.Create(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Fdc3:MaxRequestsPerSecondPerAgent"] = "2",
        }, fakeTime: time);

        await using var agent = await host.ConnectAsync("chatty", AgentBehaviour.Silent);

        // Two inside the allowance: answered on their merits (no app registers the intent).
        foreach (var uuid in new[] { "q-1", "q-2" })
        {
            await agent.FindIntentAsync("ViewChart", uuid);
            var answered = await agent.WaitForResponseAsync(IntentMessageTypes.FindIntentResponse, uuid);
            Assert.Equal("NoAppsFound", FakeAgent.ErrorOf(answered));
        }

        // The third is refused by the ceiling, and the two literals are distinguishable — which is
        // what makes this assertion mean anything at all.
        await agent.FindIntentAsync("ViewChart", "q-3");
        var refused = await agent.WaitForResponseAsync(IntentMessageTypes.FindIntentResponse, "q-3");
        Assert.Equal("ResolverUnavailable", FakeAgent.ErrorOf(refused));

        // Roll the window. A fixed window, so this is a hard boundary rather than a decay.
        time.Advance(TimeSpan.FromMilliseconds(1100));

        await agent.FindIntentAsync("ViewChart", "q-4");
        var recovered = await agent.WaitForResponseAsync(IntentMessageTypes.FindIntentResponse, "q-4");
        Assert.Equal("NoAppsFound", FakeAgent.ErrorOf(recovered));
    }

    [Fact]
    public async Task A_settled_request_gives_its_slot_back_so_an_agent_can_keep_working_forever()
    {
        // The release path at the assembled host. With a ceiling of one, an agent that works
        // strictly serially must never be refused — however many requests it makes — because each
        // one returns its slot before the next arrives. Leak the lease on any exit and this test
        // fails on the first request after the leak.
        using var host = BridgeHost.Create(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Fdc3:MaxInFlightRequestsPerAgent"] = "1",
        });

        await using var agent = await host.ConnectAsync("serial", AgentBehaviour.Silent);

        for (var i = 0; i < 12; i++)
        {
            var uuid = $"s-{i}";
            await agent.FindIntentAsync("ViewChart", uuid);
            var answered = await agent.WaitForResponseAsync(IntentMessageTypes.FindIntentResponse, uuid);
            // NoAppsFound is the honest answer (nothing registers it); ResolverUnavailable here
            // would mean the previous request never released its slot.
            Assert.Equal("NoAppsFound", FakeAgent.ErrorOf(answered));
        }
    }

    [Fact]
    public async Task A_raise_that_fails_releases_its_slot_too()
    {
        // The failure branches are where a lease goes missing: a raise refused before anything is
        // dispatched (no such agent) takes an early return, not the measured path. One slot, and
        // a dozen refusals in a row.
        using var host = BridgeHost.Create(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Fdc3:MaxInFlightRequestsPerAgent"] = "1",
        });

        await using var agent = await host.ConnectAsync("raiser", AgentBehaviour.Silent);

        for (var i = 0; i < 8; i++)
        {
            var uuid = $"r-{i}";
            await agent.RaiseAtAgentAsync("ViewChart", "nobody-is-called-this", "ghost-app", uuid);
            var answered = await agent.WaitForResponseAsync(IntentMessageTypes.RaiseIntentResponse, uuid);
            Assert.Equal("DesktopAgentNotFound", FakeAgent.ErrorOf(answered));
        }
    }

    private static IReadOnlyList<string> AppIds(JsonElement findIntentResponse) =>
    [
        .. findIntentResponse.GetProperty("payload").GetProperty("appIntent").GetProperty("apps")
            .EnumerateArray().Select(a => a.GetProperty("appId").GetString()!)
    ];
}
