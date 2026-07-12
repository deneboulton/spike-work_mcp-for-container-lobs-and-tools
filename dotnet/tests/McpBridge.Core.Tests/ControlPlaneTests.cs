using McpBridge.Core.Bridge;
using McpBridge.Core.Bus;
using McpBridge.Core.Protocol;
using McpBridge.Core.Registry;
using Microsoft.Extensions.Logging.Abstractions;
using static McpBridge.Core.Tests.TestHelpers;

namespace McpBridge.Core.Tests;

public class ControlPlaneTests
{
    private static readonly BridgeOptions Options = new();

    private static ControlPlane Attach(BusConnection bridgeBus, CapabilityRegistry registry)
    {
        var coordinator = new ResourceCoordinator(bridgeBus, registry, Options, NullLogger<ResourceCoordinator>.Instance);
        var plane = new ControlPlane(bridgeBus, registry, coordinator, Options, NullLogger<ControlPlane>.Instance);
        plane.Attach();
        return plane;
    }

    [Fact]
    public async Task Registration_requests_are_acked_with_the_bridge_session()
    {
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        await using var appBus = await ConnectAsync(hub, "fx-trader");
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        using var plane = Attach(bridgeBus, registry);

        // Identity must match the envelope source, so register from the app's own bus.
        var registration = FxTraderRegistration(appBus.Identity.InstanceId);
        var reply = await appBus.RequestAsync(
            Topics.Control,
            new RegisterCapabilitiesMessage { Registration = registration },
            null,
            CancellationToken.None);

        var ack = PlatformJson.Deserialize<RegistrationAck>(reply)!;
        Assert.True(ack.Accepted);
        Assert.Equal(plane.SessionId, ack.BridgeSessionId);
        Assert.Single(registry.LiveByApp());
    }

    [Fact]
    public async Task Registrations_that_spoof_another_identity_are_rejected()
    {
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        await using var appBus = await ConnectAsync(hub, "fx-trader");
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        using var plane = Attach(bridgeBus, registry);

        var forged = FxTraderRegistration("not-my-instance-id");
        var ex = await Assert.ThrowsAsync<PlatformBusException>(() => appBus.RequestAsync(
            Topics.Control,
            new RegisterCapabilitiesMessage { Registration = forged },
            null,
            CancellationToken.None));
        Assert.Equal(ErrorCodes.ValidationFailed, ex.Code);
        Assert.Empty(registry.LiveByApp());
    }

    [Fact]
    public async Task Heartbeats_from_unknown_instances_trigger_a_directed_resync()
    {
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        await using var appBus = await ConnectAsync(hub, "fx-trader");
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        using var plane = Attach(bridgeBus, registry);

        var resyncs = new List<string>();
        appBus.Subscribe(Topics.Control, env =>
        {
            if (PayloadType.Of(env.Payload) == ControlMessageTypes.BridgeResync)
            {
                var msg = PlatformJson.Deserialize<BridgeResyncMessage>(env.Payload)!;
                lock (resyncs) resyncs.Add(msg.InstanceId);
            }
            return ValueTask.CompletedTask;
        });

        // Alive app, but the registry has never heard of it (evicted while frozen).
        appBus.Publish(Topics.Control, new HeartbeatMessage
        {
            AppId = "fx-trader",
            InstanceId = appBus.Identity.InstanceId,
            Seq = 42,
        });

        await Eventually(() => { lock (resyncs) return resyncs.Contains(appBus.Identity.InstanceId); });
    }
}
