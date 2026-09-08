using Microsoft.Extensions.Logging.Abstractions;
using Platform.Core.Bridge;
using Platform.Core.Bus;
using Platform.Core.Protocol;
using Platform.Core.Registry;
using static Platform.Core.Tests.TestHelpers;

namespace Platform.Core.Tests;

public class ResourceCoordinatorTests
{
    private static readonly BridgeOptions Options = new() { SnapshotTimeoutMs = 300 };

    private static (CapabilityRegistry registry, ResourceCoordinator coordinator) Fixture(BusConnection bus)
    {
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        var coordinator = new ResourceCoordinator(bus, registry, Options, NullLogger<ResourceCoordinator>.Instance);
        return (registry, coordinator);
    }

    [Fact]
    public async Task Subscribe_and_unsubscribe_drive_channel_listener_lifecycle()
    {
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        await using var appBus = await ConnectAsync(hub, "fx-trader");
        var (registry, coordinator) = Fixture(bridgeBus);
        registry.Register(FxTraderRegistration(), "s1");

        var counts = new List<int>();
        appBus.Subscribe(Topics.Channel("fx.blotter"), env =>
        {
            if (PayloadType.Of(env.Payload) == ChannelMessageTypes.Listeners)
            {
                var msg = PlatformJson.Deserialize<ChannelListenersMessage>(env.Payload)!;
                lock (counts) counts.Add(msg.Count);
            }
            return ValueTask.CompletedTask;
        });

        coordinator.Subscribe("fx://blotter", "session-1");
        coordinator.Subscribe("fx://blotter", "session-2");
        coordinator.Unsubscribe("fx://blotter", "session-1");
        coordinator.DropSubscriber("session-2"); // session died without unsubscribing

        await Eventually(() => { lock (counts) return counts.Count == 4; });
        Assert.Equal([1, 2, 1, 0], counts);
    }

    [Fact]
    public async Task Channel_data_updates_the_cache_and_raises_resource_updated()
    {
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        await using var appBus = await ConnectAsync(hub, "fx-trader");
        var (registry, coordinator) = Fixture(bridgeBus);
        registry.Register(FxTraderRegistration(), "s1");

        var updated = new List<string>();
        coordinator.ResourceUpdated += uri => { lock (updated) updated.Add(uri); };
        coordinator.Subscribe("fx://blotter", "session-1");

        appBus.Publish(Topics.Channel("fx.blotter"), new ChannelDataMessage
        {
            ChannelId = "fx.blotter",
            Data = JsonOf("""[{ "id": "t1", "pair": "EURUSD" }]"""),
            PublishedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        });

        await Eventually(() => { lock (updated) return updated.Contains("fx://blotter"); });

        // Read falls back to the cached payload when the producer won't answer snapshots.
        var read = await coordinator.ReadAsync("fx://blotter", CancellationToken.None);
        Assert.True(read.FromCache);
        Assert.Contains("EURUSD", read.Text);
    }

    [Fact]
    public async Task Read_prefers_a_live_snapshot_from_the_producer()
    {
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        await using var appBus = await ConnectAsync(hub, "fx-trader");
        var (registry, coordinator) = Fixture(bridgeBus);
        registry.Register(FxTraderRegistration(), "s1");

        appBus.HandleRequests(Topics.Channel("fx.blotter"), (env, _) =>
        {
            if (PayloadType.Of(env.Payload) != ChannelMessageTypes.Snapshot)
            {
                return ValueTask.FromResult<object?>(IgnoreRequest.Instance);
            }
            return ValueTask.FromResult<object?>(new ChannelSnapshotResponse
            {
                Data = JsonOf("""[{ "id": "live-1" }]"""),
                AsOf = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            });
        });

        var read = await coordinator.ReadAsync("fx://blotter", CancellationToken.None);
        Assert.False(read.FromCache);
        Assert.Contains("live-1", read.Text);
    }

    [Fact]
    public async Task Read_of_unknown_resource_fails_with_no_handler()
    {
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        var (_, coordinator) = Fixture(bridgeBus);

        var ex = await Assert.ThrowsAsync<PlatformBusException>(
            () => coordinator.ReadAsync("fx://nowhere", CancellationToken.None));
        Assert.Equal(ErrorCodes.NoHandler, ex.Code);
    }

    [Fact]
    public async Task Subscriptions_survive_provider_loss_and_streams_resume_on_return()
    {
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        await using var appBus = await ConnectAsync(hub, "fx-trader");
        var (registry, coordinator) = Fixture(bridgeBus);
        var registration = FxTraderRegistration();
        registry.Register(registration, "s1");
        coordinator.Subscribe("fx://blotter", "session-1");

        var updated = new List<string>();
        coordinator.ResourceUpdated += uri => { lock (updated) updated.Add(uri); };

        // The app closes gracefully (or is TTL-evicted): the resource disappears from
        // the surface, but the MCP client's subscription must stay armed…
        registry.Unregister("fx-trader", registration.InstanceId);
        await Eventually(() => { lock (updated) return updated.Contains("fx://blotter"); }); // provider-loss nudge
        Assert.Contains("session-1", coordinator.SubscribersFor("fx://blotter"));

        // …reads while it's away fail with a clear "offline, will resume" error…
        var ex = await Assert.ThrowsAsync<PlatformBusException>(
            () => coordinator.ReadAsync("fx://blotter", CancellationToken.None));
        Assert.Equal(ErrorCodes.NoHandler, ex.Code);
        Assert.Contains("stay armed", ex.Message);

        // …and when the app re-registers, the replayed listener count restarts the producer.
        var counts = new List<int>();
        appBus.Subscribe(Topics.Channel("fx.blotter"), env =>
        {
            if (PayloadType.Of(env.Payload) == ChannelMessageTypes.Listeners)
            {
                lock (counts) counts.Add(PlatformJson.Deserialize<ChannelListenersMessage>(env.Payload)!.Count);
            }
            return ValueTask.CompletedTask;
        });
        registry.Register(FxTraderRegistration("inst-2"), "s1");
        await coordinator.ReannounceListenerCountsAsync(registry.LiveByApp()[0], CancellationToken.None);
        await Eventually(() => { lock (counts) return counts.Contains(1); });
    }

    [Fact]
    public async Task Channel_state_is_dropped_once_no_provider_and_no_subscribers_remain()
    {
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        var (registry, coordinator) = Fixture(bridgeBus);
        var registration = FxTraderRegistration();
        registry.Register(registration, "s1");
        coordinator.Subscribe("fx://blotter", "session-1");

        registry.Unregister("fx-trader", registration.InstanceId);
        Assert.Contains("session-1", coordinator.SubscribersFor("fx://blotter")); // still armed

        // Unsubscribing while the provider is away must still work — and now the
        // orphaned channel is cleaned up entirely.
        coordinator.Unsubscribe("fx://blotter", "session-1");
        Assert.Empty(coordinator.SubscribersFor("fx://blotter"));
    }

    [Fact]
    public async Task Reregistration_replays_current_listener_counts_to_the_producer()
    {
        var hub = NewHub();
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        await using var appBus = await ConnectAsync(hub, "fx-trader");
        var (registry, coordinator) = Fixture(bridgeBus);
        var registration = FxTraderRegistration();
        registry.Register(registration, "s1");
        coordinator.Subscribe("fx://blotter", "session-1");

        var counts = new List<int>();
        appBus.Subscribe(Topics.Channel("fx.blotter"), env =>
        {
            if (PayloadType.Of(env.Payload) == ChannelMessageTypes.Listeners)
            {
                lock (counts) counts.Add(PlatformJson.Deserialize<ChannelListenersMessage>(env.Payload)!.Count);
            }
            return ValueTask.CompletedTask;
        });

        // The app restarted and registered again: it must learn there is 1 subscriber.
        await coordinator.ReannounceListenerCountsAsync(registration, CancellationToken.None);

        await Eventually(() => { lock (counts) return counts.Contains(1); });
    }
}
