using System.Diagnostics;
using System.Text.Json;
using Fdc3.Core.Protocol;

namespace McpBridge.Server.Tests;

/// <summary>
/// THE claim of this batch: one hostile or broken agent must not degrade a healthy one.
///
/// Everything else in the suite proves a single mechanism in isolation — a bound, a deadline, a
/// teardown. These tests prove the property those mechanisms exist for, and they do it the only
/// way that means anything: with the misbehaving agent connected and misbehaving THROUGHOUT,
/// assert on the healthy agent's own outcomes and on the time it waited. "Nothing crashed" is
/// not the claim. "The healthy agent got the right answer, inside its budget, while the other
/// one was doing its worst" is.
/// </summary>
public sealed class IsolationTests
{
    /// <summary>
    /// The per-peer discovery deadline, shrunk from the spec's recommended 1500ms maximum. The
    /// path exercised is identical; only the number differs, and a chaos suite that waits the
    /// shipped value on every silent peer is one nobody runs often enough to catch a regression.
    /// </summary>
    private const int PeerDeadlineMs = 400;

    private static Dictionary<string, string?> Settings => new(StringComparer.Ordinal)
    {
        ["Fdc3:PeerRequestTimeoutMs"] = PeerDeadlineMs.ToString(),
        // Far longer than anything here should take: a raise that hits this budget has hung, and
        // the test must fail on its own assertion rather than be rescued by the production timeout.
        ["Fdc3:ForwardRaiseTimeoutMs"] = "30000",
    };

    [Fact]
    public async Task A_hostile_agent_does_not_stop_a_healthy_one_completing_discovery_and_a_raise()
    {
        using var host = BridgeHost.Create(Settings);

        // Three roles, because "healthy" needs someone to talk to: a caller, a conforming peer
        // that answers it, and the hostile agent that shares their bridge.
        await using var caller = await host.ConnectAsync("caller", AgentBehaviour.Silent);
        await using var peer = await host.ConnectAsync("peer", AgentBehaviour.Responsive);
        await using var hostile = await host.ConnectAsync("hostile", AgentBehaviour.Silent);

        // The hostile agent's work: flood the bridge with well-formed frames it will never answer
        // and never stop. Well-formed on purpose — a malformed frame is answered by closing the
        // socket, so a peer that wants to stay and hurt has to stay inside the protocol, which is
        // precisely the adversary worth defending against.
        using var flooding = new CancellationTokenSource();
        var flood = Task.Run(async () =>
        {
            while (!flooding.IsCancellationRequested)
            {
                await hostile.FindIntentAsync("ViewChart", ct: flooding.Token).ConfigureAwait(false);
                await hostile.KeepAliveAsync(flooding.Token).ConfigureAwait(false);
                // Throttled deliberately, and NOT to be kind to the bridge. Each flooded
                // findIntent fans out to `caller` too, queueing a frame against the caller's own
                // outbound bound — so an unthrottled loop on a fast machine can overrun the very
                // agent whose health this test is asserting, and the failure would look like the
                // isolation claim breaking when it is really the harness competing with itself.
                // The claim under test is that the caller is unaffected by the hostile agent's
                // SILENCE; starving it of queue depth would be testing something else.
                await Task.Delay(1, flooding.Token).ConfigureAwait(false);
            }
        }, flooding.Token);

        try
        {
            // Discovery, with the hostile agent in the fan-out. It never answers, so the caller
            // waits the per-peer deadline for it and not a millisecond of anyone else's.
            var started = Stopwatch.StartNew();
            var findUuid = await caller.FindIntentAsync("ViewChart");
            var found = await caller.WaitForResponseAsync(IntentMessageTypes.FindIntentResponse, findUuid, TimeSpan.FromSeconds(10));
            var discoveryMs = started.ElapsedMilliseconds;

            // The conforming peer's app is in the result, and the hostile one is named as the
            // source that failed — a partial answer, which is the spec's own model for this.
            Assert.Null(FakeAgent.ErrorOf(found));
            Assert.Contains("peer-handler", AppIds(found));
            Assert.Contains(peer.AssignedName, FakeAgent.Sources(found));
            Assert.Contains(hostile.AssignedName, FakeAgent.ErrorSources(found));

            // The budget claim, stated as the design does: a silent peer costs the caller the
            // per-peer deadline and no more. The margin is generous because a wall clock on a
            // loaded machine is not precise; what it still rules out is the failure that matters,
            // where a hostile peer's silence is inherited by the caller without bound.
            Assert.True(discoveryMs < PeerDeadlineMs + 3000, $"discovery took {discoveryMs}ms against a {PeerDeadlineMs}ms peer budget");

            // Now the delivery half. A raise pre-targeted at the conforming peer is forwarded down
            // that peer's socket; the hostile agent is not in this path at all, and the point is
            // that its flood does not put it there.
            started.Restart();
            var raiseUuid = await caller.RaiseAtAgentAsync("ViewChart", peer.AssignedName, "peer-handler");
            var resolution = await caller.WaitForResponseAsync(IntentMessageTypes.RaiseIntentResponse, raiseUuid, TimeSpan.FromSeconds(10));
            var result = await caller.WaitForResponseAsync(IntentMessageTypes.RaiseIntentResultResponse, raiseUuid, TimeSpan.FromSeconds(10));
            var raiseMs = started.ElapsedMilliseconds;

            Assert.Null(FakeAgent.ErrorOf(resolution));
            Assert.Null(FakeAgent.ErrorOf(result));
            // Both phases are attributed to the peer that answered — the bridge stamps the source,
            // never the peer, so this also proves the flood could not have forged provenance.
            Assert.Equal([peer.AssignedName], FakeAgent.Sources(result));
            Assert.True(raiseMs < 5000, $"a forwarded raise to a healthy peer took {raiseMs}ms");
        }
        finally
        {
            await flooding.CancelAsync();
            await Task.WhenAny(flood, Task.Delay(TimeSpan.FromSeconds(5)));
        }

        // And the healthy agents are still healthy afterwards — the flood cost them nothing that
        // outlives it.
        var names = host.Agents.Connected.Select(a => a.Name).ToList();
        Assert.Contains(caller.AssignedName, names);
        Assert.Contains(peer.AssignedName, names);
    }

    /// <summary>
    /// The same claim from the other side: an agent whose socket the bridge cannot write to must
    /// not hold up a fan-out that includes it. The wedged agent reads nothing, so every frame the
    /// bridge sends it either queues against a bound or is dropped; either way the caller's answer
    /// arrives inside the per-peer budget and carries the wedged agent as an error source.
    /// </summary>
    [Fact]
    public async Task A_consumer_that_never_reads_its_socket_does_not_hold_up_anyone_else()
    {
        using var host = BridgeHost.Create(Settings);

        await using var caller = await host.ConnectAsync("caller", AgentBehaviour.Silent);
        await using var peer = await host.ConnectAsync("peer", AgentBehaviour.Responsive);
        // Connected, named, and never reading. It cannot complete the handshake handshake-side
        // without reading, so it is opened and driven manually: send the handshake, never look at
        // the answer. That IS the slow consumer — a socket that is up and going nowhere.
        await using var wedged = await host.OpenAsync("wedged", AgentBehaviour.Wedged);
        await wedged.SendAsync(FakeAgent.HandshakeFrame("wedged"));
        await BridgeHost.WaitUntilAsync(
            () => host.Agents.Connected.Any(a => a.Name == "wedged"),
            "the wedged agent to be named");

        var started = Stopwatch.StartNew();
        var uuid = await caller.FindIntentAsync("ViewChart");
        var found = await caller.WaitForResponseAsync(IntentMessageTypes.FindIntentResponse, uuid, TimeSpan.FromSeconds(10));

        Assert.Contains("peer-handler", AppIds(found));
        Assert.Contains("wedged", FakeAgent.ErrorSources(found));
        Assert.True(started.ElapsedMilliseconds < PeerDeadlineMs + 3000,
            $"discovery took {started.ElapsedMilliseconds}ms with a wedged peer in the fan-out");
    }

    private static IReadOnlyList<string> AppIds(JsonElement findIntentResponse) =>
    [
        .. findIntentResponse.GetProperty("payload").GetProperty("appIntent").GetProperty("apps")
            .EnumerateArray().Select(a => a.GetProperty("appId").GetString()!)
    ];
}
