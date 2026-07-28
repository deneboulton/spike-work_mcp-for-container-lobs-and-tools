using System.Diagnostics;
using System.Net.WebSockets;

namespace McpBridge.Server.Tests;

/// <summary>
/// Host shutdown. The claim is not merely that the process exits — it is that shutdown is an
/// EVENT agents are told about rather than one they infer from a dead socket. An agent that is
/// closed with a reason can reconnect deliberately; an agent whose socket simply stops has to
/// guess between "the bridge went away", "the network broke" and "I am being throttled", and
/// every one of those has a different correct response.
/// </summary>
public sealed class ShutdownTests
{
    [Fact]
    public async Task Shutdown_closes_every_agent_with_a_reason_rather_than_dropping_the_socket()
    {
        using var host = BridgeHost.Create(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Fdc3:DrainTimeoutMs"] = "2000",
        });

        await using var first = await host.ConnectAsync("first", AgentBehaviour.Responsive);
        await using var second = await host.ConnectAsync("second", AgentBehaviour.Responsive);

        await host.ShutdownAsync();

        foreach (var agent in new[] { first, second })
        {
            await BridgeHost.WaitUntilAsync(() => agent.ClosedWith is not null, $"`{agent.RequestedName}` to be closed");
            // A normal closure, not an error status: the bridge leaving on purpose is not the
            // same fact as the bridge failing, and an agent's reconnect policy turns on which.
            Assert.Equal(WebSocketCloseStatus.NormalClosure, agent.ClosedWith);
            Assert.Equal("bridge shutting down", agent.CloseDescription);
            Assert.False(agent.Aborted, "the socket was aborted rather than closed");
        }
    }

    /// <summary>
    /// The drain is BOUNDED, and that bound is what makes shutdown safe to wait on. A peer that
    /// has stopped taking delivery cannot hold the whole host open: the per-agent budget is spent
    /// once, concurrently across agents, and then the sockets are closed regardless.
    ///
    /// Concurrently is the load-bearing word — the budget is per agent, not per agent times the
    /// count, or a desktop with a handful of agents would take seconds of dead time to close.
    /// </summary>
    [Fact]
    public async Task A_wedged_agent_cannot_hold_shutdown_open()
    {
        using var host = BridgeHost.Create(new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Fdc3:DrainTimeoutMs"] = "500",
            ["Fdc3:OutboundQueueDepth"] = "2",
        });

        await using var healthy = await host.ConnectAsync("healthy", AgentBehaviour.Responsive);
        await using var wedged = await host.OpenAsync("wedged", AgentBehaviour.Wedged);
        await wedged.SendAsync(FakeAgent.HandshakeFrame("wedged"));
        await BridgeHost.WaitUntilAsync(
            () => host.Agents.Connected.Count == 2,
            "both agents to be named");

        var started = Stopwatch.StartNew();
        await host.ShutdownAsync();
        var elapsed = started.ElapsedMilliseconds;

        // Generous against the 500ms budget, because host shutdown also stops the MCP surface and
        // the bus worker; what it rules out is the failure that matters, where one undeliverable
        // peer makes shutdown unbounded.
        Assert.True(elapsed < 15000, $"shutdown took {elapsed}ms with an undeliverable agent connected");
        await BridgeHost.WaitUntilAsync(() => healthy.ClosedWith is not null, "the healthy agent to be told");
        Assert.Equal(WebSocketCloseStatus.NormalClosure, healthy.ClosedWith);
    }
}
