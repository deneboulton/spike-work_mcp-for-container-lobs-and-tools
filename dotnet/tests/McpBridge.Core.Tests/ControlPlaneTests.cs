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

    private static ControlPlane Attach(
        BusConnection bridgeBus,
        CapabilityRegistry registry,
        BridgeOptions? options = null,
        LaunchDirectory? launchables = null)
    {
        var opts = options ?? Options;
        var coordinator = new ResourceCoordinator(bridgeBus, registry, opts, NullLogger<ResourceCoordinator>.Instance);
        var plane = new ControlPlane(
            bridgeBus, registry, coordinator, launchables ?? new LaunchDirectory(), opts, NullLogger<ControlPlane>.Instance);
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

    // ------------------------------------------------------------ kernel topology

    private static readonly BridgeOptions KernelOptions = new() { Topology = "kernel" };

    [Fact]
    public async Task Kernel_mode_accepts_delegated_registrations_from_the_kernel_on_the_kernel_link()
    {
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        await using var kernelBus = await ConnectAsync(hub, "platform-kernel");
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        using var plane = Attach(bridgeBus, registry, KernelOptions);

        // The registration identity is the APP's — the kernel registers on its behalf.
        var reply = await kernelBus.RequestAsync(
            Topics.KernelBridge,
            new RegisterCapabilitiesMessage { Registration = FxTraderRegistration("trader-inst-1") },
            null,
            CancellationToken.None);

        var ack = PlatformJson.Deserialize<RegistrationAck>(reply)!;
        Assert.True(ack.Accepted);
        var app = Assert.Single(registry.LiveByApp());
        Assert.Equal("fx-trader", app.AppId);
        Assert.Equal("trader-inst-1", app.InstanceId);
    }

    [Fact]
    public async Task Kernel_mode_rejects_registrations_from_anyone_but_the_kernel()
    {
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        await using var impostorBus = await ConnectAsync(hub, "fx-trader");
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        using var plane = Attach(bridgeBus, registry, KernelOptions);

        // Even a self-consistent registration is refused: in kernel topology the
        // ONLY trusted registrar on this link is the kernel.
        var ex = await Assert.ThrowsAsync<PlatformBusException>(() => impostorBus.RequestAsync(
            Topics.KernelBridge,
            new RegisterCapabilitiesMessage { Registration = FxTraderRegistration(impostorBus.Identity.InstanceId) },
            null,
            CancellationToken.None));
        Assert.Equal(ErrorCodes.ValidationFailed, ex.Code);
        Assert.Empty(registry.LiveByApp());
    }

    [Fact]
    public async Task Kernel_mode_ignores_platform_control_entirely()
    {
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        await using var appBus = await ConnectAsync(hub, "fx-trader");
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        using var plane = Attach(bridgeBus, registry, KernelOptions);

        // platform/control belongs to the kernel now; a bridge answering here would
        // race it. The request must time out unanswered.
        await Assert.ThrowsAsync<PlatformBusException>(() => appBus.RequestAsync(
            Topics.Control,
            new RegisterCapabilitiesMessage { Registration = FxTraderRegistration(appBus.Identity.InstanceId) },
            TimeSpan.FromMilliseconds(300),
            CancellationToken.None));
        Assert.Empty(registry.LiveByApp());
    }

    [Fact]
    public async Task Kernel_registry_pushes_populate_the_launch_directory()
    {
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        await using var kernelBus = await ConnectAsync(hub, "platform-kernel");
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        var launchables = new LaunchDirectory();
        using var plane = Attach(bridgeBus, registry, KernelOptions, launchables);

        kernelBus.Publish(Topics.KernelBridge, new KernelRegistryMessage
        {
            Apps = [new LaunchableApp { AppId = "fx-sales", Title = "FX Sales", Intents = ["CreateFxOrder"] }],
        });

        await Eventually(() => launchables.Get("fx-sales") is not null);
        Assert.Equal(["CreateFxOrder"], launchables.DeclaringIntent("CreateFxOrder").Single().Intents);
    }

    [Fact]
    public async Task Kernel_registry_pushes_from_non_kernel_sources_are_ignored()
    {
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        await using var impostorBus = await ConnectAsync(hub, "fx-evil");
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        var launchables = new LaunchDirectory();
        using var plane = Attach(bridgeBus, registry, KernelOptions, launchables);

        impostorBus.Publish(Topics.KernelBridge, new KernelRegistryMessage
        {
            Apps = [new LaunchableApp { AppId = "fx-evil", Intents = ["CreateFxOrder"] }],
        });

        // Give the publish time to land, then confirm nothing was absorbed.
        await Task.Delay(150);
        Assert.Empty(launchables.All());
    }
}
