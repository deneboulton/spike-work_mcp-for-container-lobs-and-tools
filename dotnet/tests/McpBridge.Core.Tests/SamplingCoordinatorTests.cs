using McpBridge.Core.Bridge;
using McpBridge.Core.Protocol;
using Microsoft.Extensions.Logging.Abstractions;
using static McpBridge.Core.Tests.TestHelpers;

namespace McpBridge.Core.Tests;

/// <summary>
/// The bridge side of the inverted arrow: an app-initiated sampling request arrives on the
/// bus, the coordinator maps it onto the <see cref="ISamplingBroker"/> seam, and the outcome
/// (completion / honest no-capability error / timeout) unwinds along the correlation. The
/// broker here is a fake — the real SDK mapping (McpSamplingBroker) is Server-layer and
/// verified live; these tests own everything up to that seam.
/// </summary>
public class SamplingCoordinatorTests
{
    /// <summary>Scripted broker: records the request it received and plays back an outcome.</summary>
    private sealed class FakeBroker(Func<SamplingRequest, CancellationToken, Task<SamplingOutcome>> handler) : ISamplingBroker
    {
        public readonly List<SamplingRequest> Requests = [];

        public Task<SamplingOutcome> CompleteAsync(SamplingRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            return handler(request, ct);
        }
    }

    private static SamplingCoordinator Attach(
        Core.Bus.BusConnection bus, ISamplingBroker broker, BridgeOptions? options = null)
    {
        var coordinator = new SamplingCoordinator(
            bus, broker, options ?? new BridgeOptions(), NullLogger<SamplingCoordinator>.Instance);
        coordinator.Attach();
        return coordinator;
    }

    private static SamplingCreateMessage Request(string text = "Summarise this blotter") => new()
    {
        AppId = "fx-trader",
        Messages = [new SamplingChatMessage { Role = "user", Text = text }],
        SystemPrompt = "Be concise.",
        MaxTokens = 400,
    };

    [Fact]
    public async Task Maps_the_wire_request_onto_the_broker_and_returns_the_completion()
    {
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        await using var appBus = await ConnectAsync(hub, "fx-trader");
        var broker = new FakeBroker((_, _) =>
            Task.FromResult(SamplingOutcome.Completed("Mostly EURUSD buying.", "fake-model", "endTurn")));
        using var coordinator = Attach(bridgeBus, broker);

        var reply = await appBus.RequestAsync(Topics.Sampling, Request(), null, CancellationToken.None);

        var result = PlatformJson.Deserialize<SamplingResultMessage>(reply)!;
        Assert.Equal("Mostly EURUSD buying.", result.Text);
        Assert.Equal("fake-model", result.Model);
        Assert.Equal("endTurn", result.StopReason);

        // The neutral request the broker saw carries everything the wire did.
        var seen = Assert.Single(broker.Requests);
        Assert.Equal("fx-trader", seen.AppId);
        var turn = Assert.Single(seen.Messages);
        Assert.Equal("user", turn.Role);
        Assert.Equal("Summarise this blotter", turn.Text);
        Assert.Equal("Be concise.", seen.SystemPrompt);
        Assert.Equal(400, seen.MaxTokens);
    }

    [Fact]
    public async Task No_capable_client_surfaces_as_an_honest_no_handler_error()
    {
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        await using var appBus = await ConnectAsync(hub, "fx-trader");
        // NullSamplingBroker IS the no-capability path: every request reports NoCapableClient,
        // exactly what the real broker returns when no session declared the sampling capability.
        using var coordinator = Attach(bridgeBus, NullSamplingBroker.Instance);

        var ex = await Assert.ThrowsAsync<PlatformBusException>(() =>
            appBus.RequestAsync(Topics.Sampling, Request(), null, CancellationToken.None));

        Assert.Equal(ErrorCodes.NoHandler, ex.Code);
        Assert.Contains("supports sampling", ex.Message);
    }

    [Fact]
    public async Task A_slow_model_hits_the_sampling_deadline_not_a_tool_deadline()
    {
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        await using var appBus = await ConnectAsync(hub, "fx-trader");
        // The broker honours cancellation but never answers — a hung/slow model. The
        // coordinator's own SamplingTimeoutMs (shrunk here) must cut it off; note the tool
        // deadline (DefaultToolTimeoutMs, 10s) plays no part.
        var broker = new FakeBroker(async (_, ct) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return SamplingOutcome.Completed("never", null, null);
        });
        using var coordinator = Attach(bridgeBus, broker, new BridgeOptions { SamplingTimeoutMs = 1_000 });

        var ex = await Assert.ThrowsAsync<PlatformBusException>(() =>
            appBus.RequestAsync(Topics.Sampling, Request(), TimeSpan.FromSeconds(5), CancellationToken.None));

        Assert.Equal(ErrorCodes.Timeout, ex.Code);
        Assert.Contains("sampling", ex.Message);
    }

    [Fact]
    public async Task Malformed_requests_fail_with_a_protocol_error_before_the_broker()
    {
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        await using var appBus = await ConnectAsync(hub, "fx-trader");
        var broker = new FakeBroker((_, _) => Task.FromResult(SamplingOutcome.Completed("x", null, null)));
        using var coordinator = Attach(bridgeBus, broker);

        var ex = await Assert.ThrowsAsync<PlatformBusException>(() => appBus.RequestAsync(
            Topics.Sampling,
            JsonOf("""{ "type": "sampling.createMessage", "appId": "fx-trader", "messages": [] }"""),
            null,
            CancellationToken.None));

        Assert.Equal(ErrorCodes.ProtocolError, ex.Code);
        Assert.Empty(broker.Requests);
    }

    [Fact]
    public async Task Kernel_topology_answers_forwarded_requests_on_the_kernel_bridge_link()
    {
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        await using var kernelBus = await ConnectAsync(hub, "platform-kernel");
        var broker = new FakeBroker((_, _) =>
            Task.FromResult(SamplingOutcome.Completed("Desk is net long EURUSD.", "fake-model", null)));
        using var coordinator = Attach(bridgeBus, broker, new BridgeOptions { Topology = "kernel" });

        // In kernel topology the KERNEL forwards the app's request onto the bridge link —
        // the coordinator must serve it there, not on platform/sampling.
        var reply = await kernelBus.RequestAsync(Topics.KernelBridge, Request(), null, CancellationToken.None);

        var result = PlatformJson.Deserialize<SamplingResultMessage>(reply)!;
        Assert.Equal("Desk is net long EURUSD.", result.Text);
        Assert.Single(broker.Requests);
    }

    [Fact]
    public async Task Kernel_topology_ignores_non_sampling_requests_on_the_shared_link()
    {
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        await using var kernelBus = await ConnectAsync(hub, "platform-kernel");
        var broker = new FakeBroker((_, _) => Task.FromResult(SamplingOutcome.Completed("x", null, null)));
        using var coordinator = Attach(bridgeBus, broker, new BridgeOptions { Topology = "kernel" });

        // A capabilities.register on the shared link is the CONTROL PLANE's to answer; the
        // sampling coordinator must decline it silently (IgnoreRequest), so with no control
        // plane attached the request simply times out — it is never mis-answered.
        await Assert.ThrowsAsync<PlatformBusException>(() => kernelBus.RequestAsync(
            Topics.KernelBridge,
            new RegisterCapabilitiesMessage { Registration = FxTraderRegistration() },
            TimeSpan.FromMilliseconds(300),
            CancellationToken.None));
        Assert.Empty(broker.Requests);
    }
}

/// <summary>
/// The session-selection rule, unit-tested as the pure function it is: most recently
/// connected sampling-capable session wins; incapable sessions are invisible to it.
/// </summary>
public class SamplingSessionSelectorTests
{
    [Fact]
    public void Picks_the_most_recently_connected_capable_session()
    {
        var chosen = SamplingSessionSelector.Pick(
        [
            new SamplingSessionInfo("old-capable", 1, SupportsSampling: true),
            new SamplingSessionInfo("newest-but-incapable", 3, SupportsSampling: false),
            new SamplingSessionInfo("new-capable", 2, SupportsSampling: true),
        ]);

        // Recency among CAPABLE sessions decides — the newest overall lacks the capability.
        Assert.Equal("new-capable", chosen);
    }

    [Fact]
    public void Returns_null_when_no_session_declared_the_sampling_capability()
    {
        var chosen = SamplingSessionSelector.Pick(
        [
            new SamplingSessionInfo("a", 1, SupportsSampling: false),
            new SamplingSessionInfo("b", 2, SupportsSampling: false),
        ]);

        Assert.Null(chosen);
    }

    [Fact]
    public void Returns_null_for_no_sessions_at_all()
    {
        Assert.Null(SamplingSessionSelector.Pick([]));
    }
}
