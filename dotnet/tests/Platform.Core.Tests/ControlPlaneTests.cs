using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Platform.Core.Bridge;
using Platform.Core.Bus;
using Platform.Core.Protocol;
using Platform.Core.Registry;
using static Platform.Core.Tests.TestHelpers;

namespace Platform.Core.Tests;

public class ControlPlaneTests
{
    private static readonly BridgeOptions Options = new();

    private static ControlPlane Attach(
        BusConnection bridgeBus,
        CapabilityRegistry registry,
        BridgeOptions? options = null,
        LaunchDirectory? launchables = null,
        IDeferredInvocationRegistry? deferrals = null)
    {
        var opts = options ?? Options;
        var coordinator = new ResourceCoordinator(bridgeBus, registry, opts, NullLogger<ResourceCoordinator>.Instance);
        var plane = new ControlPlane(
            bridgeBus, registry, coordinator, launchables ?? new LaunchDirectory(), opts, NullLogger<ControlPlane>.Instance, deferrals);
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

    [Fact]
    public async Task Task_complete_resolves_a_waiting_deferral()
    {
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        await using var appBus = await ConnectAsync(hub, "fx-trader");
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        var deferrals = new DeferredInvocationRegistry();
        using var plane = Attach(bridgeBus, registry, deferrals: deferrals);

        // A tool call is awaiting the terminal result of ORD-1 from fx-trader.
        using var handle = deferrals.Register(IDeferredInvocationRegistry.Key("fx-trader", "ORD-1"));

        // The desk publishes the human's decision on the control topic.
        appBus.Publish(Topics.Control, new TaskCompleteMessage
        {
            AppId = "fx-trader",
            DeferralId = "ORD-1",
            Result = JsonOf("""{ "orderId": "ORD-1", "status": "FILLED", "rate": 1.2345 }"""),
        });

        var terminal = await handle.Completion.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("FILLED", terminal.GetProperty("status").GetString());
    }

    /// <summary>
    /// <c>resolveDeferred(id)</c> with no value sends a <c>task.complete</c> with no <c>result</c>
    /// member (the schema allows it; JSON drops undefined). The waiting call must receive JSON
    /// null, the same rule the bus applies to a reply with no payload, not an undefined element.
    /// </summary>
    [Fact]
    public async Task Task_complete_with_no_result_settles_the_deferral_with_json_null()
    {
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        await using var appBus = await ConnectAsync(hub, "fx-trader");
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        var deferrals = new DeferredInvocationRegistry();
        using var plane = Attach(bridgeBus, registry, deferrals: deferrals);
        using var handle = deferrals.Register(IDeferredInvocationRegistry.Key("fx-trader", "ORD-1"));

        appBus.Publish(Topics.Control, new { type = "task.complete", appId = "fx-trader", deferralId = "ORD-1" });

        var terminal = await handle.Completion.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(JsonValueKind.Null, terminal.ValueKind);
    }

    /// <summary>
    /// A registration with a refused resource is acknowledged with that resource refused: after
    /// registering, the control plane re-announces listener counts, and it must do so from the
    /// ACCEPTED items, or a refused resource's null binding would fail the whole request.
    /// </summary>
    [Fact]
    public async Task A_registration_with_a_refused_resource_is_acknowledged_not_failed()
    {
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        await using var appBus = await ConnectAsync(hub, "fx-trader");
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        using var plane = Attach(bridgeBus, registry);

        // Raw JSON, because the case is an explicit null (what a TypeScript sender writes); the .NET
        // serialiser would drop a null property and turn it into a missing one, a different case.
        var payload = JsonOf($$"""
            { "type": "capabilities.register",
              "registration": { "appId": "fx-trader", "instanceId": "{{appBus.Identity.InstanceId}}", "tools": [],
                "resources": [ { "uri": "app://a", "name": "a", "binding": null } ] } }
            """);
        var reply = await appBus.RequestAsync(Topics.Control, payload, TimeSpan.FromSeconds(5), CancellationToken.None);

        var ack = PlatformJson.Deserialize<RegistrationAck>(reply)!;
        Assert.False(Assert.Single(ack.Resources).Accepted);
    }

    [Fact]
    public async Task Task_complete_for_an_unknown_deferral_is_a_harmless_no_op()
    {
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        await using var appBus = await ConnectAsync(hub, "fx-trader");
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        var deferrals = new DeferredInvocationRegistry();
        using var plane = Attach(bridgeBus, registry, deferrals: deferrals);

        // Nobody is awaiting ORD-99 (a manual, non-agent draft): the frame is dropped and
        // TryResolve reports false. The publish must not throw or hang the control plane.
        appBus.Publish(Topics.Control, new TaskCompleteMessage
        {
            AppId = "fx-trader",
            DeferralId = "ORD-99",
            Result = JsonOf("""{ "status": "FILLED" }"""),
        });

        await Task.Delay(100);
        Assert.False(deferrals.TryResolve(IDeferredInvocationRegistry.Key("fx-trader", "ORD-99"),
            JsonOf("""{ "x": 1 }""")));
    }

    [Fact]
    public async Task Task_complete_claiming_another_apps_identity_is_rejected()
    {
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        await using var rogueBus = await ConnectAsync(hub, "fx-sales");
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        var deferrals = new DeferredInvocationRegistry();
        using var plane = Attach(bridgeBus, registry, deferrals: deferrals);
        using var handle = deferrals.Register(IDeferredInvocationRegistry.Key("fx-trader", "ORD-1"));

        // The resolved payload becomes the authoritative task result an MCP client
        // trusts, so the registration anti-spoof rule applies here too: fx-sales may
        // not complete fx-trader's deferral. The forged frame must be dropped and the
        // deferral left awaiting.
        rogueBus.Publish(Topics.Control, new TaskCompleteMessage
        {
            AppId = "fx-trader",
            DeferralId = "ORD-1",
            Result = JsonOf("""{ "orderId": "ORD-1", "status": "FILLED", "rate": 0.0001 }"""),
        });

        await Task.Delay(150);
        Assert.False(handle.Completion.IsCompleted);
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
    public async Task Kernel_mode_forwarding_carries_resource_templates_unchanged()
    {
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        await using var kernelBus = await ConnectAsync(hub, "platform-kernel");
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        using var plane = Attach(bridgeBus, registry, KernelOptions);

        // The kernel forwards the whole registration verbatim; templates must survive the trip
        // with no kernel-topology change (they ride the same delegated registration).
        var reply = await kernelBus.RequestAsync(
            Topics.KernelBridge,
            new RegisterCapabilitiesMessage { Registration = FxTraderRegistrationWithTemplate("trader-inst-1") },
            null,
            CancellationToken.None);

        var ack = PlatformJson.Deserialize<RegistrationAck>(reply)!;
        Assert.True(ack.Accepted);
        var app = Assert.Single(registry.LiveByApp());
        var template = Assert.Single(app.ResourceTemplates);
        Assert.Equal("fx://orders/{orderId}", template.UriTemplate);
        Assert.Equal("orderId", Assert.Single(template.Completions!).Variable);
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
