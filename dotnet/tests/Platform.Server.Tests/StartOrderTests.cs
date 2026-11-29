using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Platform.Core.Protocol;
using Platform.Core.Registry;

namespace Platform.Server.Tests;

/// <summary>
/// What the composition root's registration order actually guarantees. The host calls each hosted
/// service's <c>StartAsync</c> in registration order, and the composition root registers the two
/// front doors before the bridge worker so that their subscriptions exist before the bus connects:
/// an event raised before a subscriber attaches is simply never seen by it.
///
/// <para>The order binds only work done INSIDE <c>StartAsync</c>. Since .NET 10,
/// <c>BackgroundService.StartAsync</c> hands the whole of <c>ExecuteAsync</c> to <c>Task.Run</c>
/// and returns at once (.NET 9 ran the synchronous prelude inline), so an attach written as the
/// first lines of <c>ExecuteAsync</c> is merely queued first, and races the bridge worker's own
/// queued body. The guarantee therefore has to live in a <c>StartAsync</c> override.</para>
///
/// <para>Why this test reads the call stack. The property is "attached inside the host's start
/// call", and every ordering check (a flag read later, a thread id) can be satisfied by a
/// thread-pool race that happened to go the right way, which would make a broken build pass. The
/// stack at the moment of subscription is the one witness that cannot be won by luck.</para>
/// </summary>
public sealed class StartOrderTests
{
    [Fact]
    public async Task The_MCP_notifier_is_attached_inside_the_hosts_start_call_not_queued_after_it()
    {
        var probe = new AttachProbe();
        using var host = BridgeHost.Create(McpHarness.Settings(), overrides: services =>
        {
            services.AddSingleton<ICapabilityRegistry>(sp => new SubscriptionRecordingRegistry(
                new CapabilityRegistry(sp.GetRequiredService<ILogger<CapabilityRegistry>>(), sp.GetRequiredService<TimeProvider>()),
                probe));
            // Registered last, so the host starts it after every service the composition root
            // registered — the bridge worker included.
            services.AddHostedService(_ => new StartProbe(probe));
        });

        _ = host.Server; // builds and starts the host

        await BridgeHost.WaitUntilAsync(() => probe.NotifierSubscribed, "the notifier subscribed to registry changes");
        Assert.True(probe.NotifierAttachedBeforeLaterServicesStarted,
            "the notifier had not subscribed when the last hosted service started");
        Assert.True(probe.NotifierSubscribedInsideStartAsync,
            "the notifier subscribed from a background body, not from inside StartAsync:\n" + probe.NotifierStack);
    }

    private sealed class AttachProbe
    {
        public volatile bool NotifierSubscribed;
        public bool NotifierSubscribedInsideStartAsync;
        public string NotifierStack = "";
        public bool NotifierAttachedBeforeLaterServicesStarted;
    }

    private sealed class StartProbe(AttachProbe probe) : IHostedService
    {
        public Task StartAsync(CancellationToken cancellationToken)
        {
            probe.NotifierAttachedBeforeLaterServicesStarted = probe.NotifierSubscribed;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    /// <summary>The real registry, with a record of when and from where the notifier subscribed.</summary>
    private sealed class SubscriptionRecordingRegistry(ICapabilityRegistry inner, AttachProbe probe) : ICapabilityRegistry
    {
        public event Action<RegistryChange>? Changed
        {
            add
            {
                if (value?.Target?.GetType().Name == "BridgeNotifier")
                {
                    var frames = new StackTrace().GetFrames();
                    probe.NotifierSubscribedInsideStartAsync = frames.Any(f =>
                        f.GetMethod() is { Name: "StartAsync" } m && m.DeclaringType?.Name == "McpSurfaceWorker");
                    probe.NotifierStack = string.Join("\n", frames.Select(f => $"{f.GetMethod()?.DeclaringType?.Name}.{f.GetMethod()?.Name}"));
                    probe.NotifierSubscribed = true;
                }
                inner.Changed += value;
            }
            remove => inner.Changed -= value;
        }

        public event Action<RegistryLifecycleEvent>? Lifecycle
        {
            add => inner.Lifecycle += value;
            remove => inner.Lifecycle -= value;
        }

        public RegistrationAck Register(CapabilityRegistration registration, string bridgeSessionId) => inner.Register(registration, bridgeSessionId);
        public bool Heartbeat(string appId, string instanceId) => inner.Heartbeat(appId, instanceId);
        public void Unregister(string appId, string instanceId) => inner.Unregister(appId, instanceId);
        public int Sweep(TimeSpan ttl) => inner.Sweep(ttl);
        public IReadOnlyList<CapabilityRegistration> LiveByApp() => inner.LiveByApp();
        public CapabilityRegistration? FindInstance(string instanceId) => inner.FindInstance(instanceId);
    }
}
