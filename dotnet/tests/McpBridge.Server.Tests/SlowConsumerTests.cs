using Fdc3.Core.Connection;
using Fdc3.Core.Protocol;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using Platform.Core.Diagnostics;

namespace McpBridge.Server.Tests;

/// <summary>
/// The slow consumer, at the assembled host.
///
/// The guarantee is a MEMORY guarantee, and it is the reason the outbound queue is bounded
/// rather than merely serialized: a peer the bridge cannot deliver to must cost at most
/// <c>Fdc3:OutboundQueueDepth</c> queued frames and then be refused, so no local process can
/// grow the bridge's heap on everyone else's behalf. What this file adds over the state
/// machine's own tests is the second half of the claim — that the refusal is a LIVENESS
/// VERDICT taken on the real intent path, with two other agents connected and unaffected.
///
/// HONEST LIMIT OF THE HARNESS, because it changes what a pass here means. TestServer's
/// WebSocket is an in-memory pair with an unbounded receive buffer: a client that never calls
/// ReceiveAsync applies no transport backpressure at all, so the pressure here comes from the
/// bridge producing frames faster than one session's pump drains them, not from the far end
/// stalling. The bound and the demotion path are the same code either way — but the
/// stalled-peer form, where the pump itself parks inside a send, is only deterministic against
/// a blocking channel, and that is proven in <c>Fdc3.Core.Tests.AgentSessionRegistryTests</c>.
/// </summary>
public sealed class SlowConsumerTests
{
    /// <summary>
    /// A tiny queue, so the bound is reached by a burst instead of by a flood; and a TTL so long
    /// that nothing here can be explained by the silence backstop. That second value is the load
    /// bearing one: with a ten-minute TTL, a demotion inside a test that runs for a second can
    /// only have come from the outbound bound.
    /// </summary>
    private static Dictionary<string, string?> Settings => new(StringComparer.Ordinal)
    {
        ["Fdc3:OutboundQueueDepth"] = "2",
        ["Fdc3:PeerRequestTimeoutMs"] = "300",
        ["Fdc3:AgentTtlMs"] = "600000",
        ["Fdc3:DegradedGraceMs"] = "600000",
        // Zero, because a peer that is not taking delivery is exactly the case where queued
        // frames are forfeit: waiting on a drain that cannot progress would make every teardown
        // here cost the budget for nothing.
        ["Fdc3:DrainTimeoutMs"] = "0",
    };

    [Fact]
    public async Task The_outbound_bound_refuses_frames_for_an_undeliverable_agent_and_demotes_it()
    {
        using var host = BridgeHost.Create(Settings);
        using var drops = new MetricCollector<long>(host.Diagnostics.OutboundDrops);
        // The in-flight up-down counter doubles as the suite's quiescence signal: summed, it is
        // zero exactly when no intent work is outstanding. That is a far better barrier than a
        // guessed interval, because every request in the burst below is held open for the wedged
        // peer's full deadline before it can settle.
        using var inFlight = new MetricCollector<long>(host.Diagnostics.RequestsActive);

        await using var caller = await host.ConnectAsync("caller", AgentBehaviour.Silent);
        await using var healthy = await host.ConnectAsync("healthy", AgentBehaviour.Responsive);
        // Connected and named, but never reading its socket — so it is driven by hand, because
        // the handshake's answer is a frame it will never look at.
        await using var wedged = await host.OpenAsync("wedged", AgentBehaviour.Wedged);
        await wedged.SendAsync(FakeAgent.HandshakeFrame("wedged"));
        await BridgeHost.WaitUntilAsync(
            () => host.Agents.Connected.Any(a => a.Name == "wedged"),
            "the wedged agent to be named");

        // Every question fans out to every peer, so this is a burst of frames the bridge must
        // hold for an agent that is taking none of them.
        for (var i = 0; i < 60; i++)
        {
            await caller.FindIntentAsync("ViewChart");
        }

        await BridgeHost.WaitUntilAsync(
            () => WedgedDrops(drops) > 0,
            "the outbound queue bound to refuse a frame for the wedged agent",
            TimeSpan.FromSeconds(20));

        // The refusal moves the session out of the healthy population rather than being silently
        // absorbed. Before this batch it did not: the demotion existed only on the connection
        // fan-out path, so intent traffic could overrun a queue indefinitely and leave the agent
        // Active — in every subsequent fan-out, and caught only by a silence TTL it might well be
        // refreshing. That regression is what this assertion pins.
        await BridgeHost.WaitUntilAsync(
            () => host.Agents.Connected.SingleOrDefault(a => a.Name == "wedged") is not { State: AgentConnectionState.Active },
            "the wedged agent to leave the Active population on the strength of the outbound bound alone");

        // Let the burst settle before judging anyone's steady state: sixty collations that each
        // wait out the wedged peer's deadline all land at once, and a queue two frames deep has
        // opinions about that.
        await BridgeHost.WaitUntilAsync(
            () => inFlight.GetMeasurementSnapshot().Sum(m => m.Value) == 0,
            "the burst of discovery requests to settle",
            TimeSpan.FromSeconds(20));

        // A depth-2 queue is small enough that a burst of sixty questions outruns the READING
        // agents' queues too, and that is the interesting asymmetry: for them, degraded is a state
        // to LEAVE. Their queues drain, their next frame is proof of life in both directions, and
        // they are Active again. Recovery is observed rather than scheduled — the bridge never
        // promotes an agent on a timer, only on evidence — so the test has to hand them a frame.
        for (var i = 0; i < 200; i++)
        {
            if (host.Agents.Connected.Where(a => a.Name != "wedged").All(a => a.State == AgentConnectionState.Active)) break;
            await caller.KeepAliveAsync();
            await healthy.KeepAliveAsync();
            await Task.Delay(10);
        }
        Assert.All(
            host.Agents.Connected.Where(a => a.Name != "wedged"),
            a => Assert.Equal(AgentConnectionState.Active, a.State));

        // Recovered and functional: a fresh discovery still collates the healthy peer's app, and
        // the agent that takes delivery of nothing is an errorSource rather than a stall.
        var uuid = await caller.FindIntentAsync("ViewChart");
        var response = await caller.WaitForResponseAsync(IntentMessageTypes.FindIntentResponse, uuid, TimeSpan.FromSeconds(10));
        Assert.Null(FakeAgent.ErrorOf(response));
        Assert.Contains(healthy.AssignedName, FakeAgent.Sources(response));
        Assert.Contains("wedged", FakeAgent.ErrorSources(response));

        // And the one that took delivery of nothing is still out of the healthy population.
        Assert.DoesNotContain(host.Agents.Connected, a => a.Name == "wedged" && a.State == AgentConnectionState.Active);
    }

    private static long WedgedDrops(MetricCollector<long> drops) =>
        drops.GetMeasurementSnapshot()
            .Where(m => (string?)m.Tags[DiagnosticTags.Agent] == "wedged")
            .Sum(m => m.Value);
}
