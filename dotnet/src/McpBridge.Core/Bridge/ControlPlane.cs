using McpBridge.Core.Bus;
using McpBridge.Core.Protocol;
using McpBridge.Core.Registry;
using Microsoft.Extensions.Logging;

namespace McpBridge.Core.Bridge;

/// <summary>
/// The bridge side of `platform/control`: answers capability registrations, absorbs
/// heartbeats/unregisters, and periodically announces itself (bridge.hello) so apps
/// know when to (re)register.
/// </summary>
public sealed class ControlPlane : IDisposable
{
    private readonly BusConnection _bus;
    private readonly CapabilityRegistry _registry;
    private readonly ResourceCoordinator _resources;
    private readonly BridgeOptions _options;
    private readonly ILogger _log;
    private readonly List<IDisposable> _subscriptions = [];

    /// <summary>New per process start; a change tells apps the bridge restarted.</summary>
    public string SessionId { get; } = Guid.NewGuid().ToString();

    public ControlPlane(
        BusConnection bus,
        CapabilityRegistry registry,
        ResourceCoordinator resources,
        BridgeOptions options,
        ILogger<ControlPlane> log)
    {
        _bus = bus;
        _registry = registry;
        _resources = resources;
        _options = options;
        _log = log;
    }

    public void Attach()
    {
        _subscriptions.Add(_bus.HandleRequests(Topics.Control, HandleControlRequestAsync));
        _subscriptions.Add(_bus.Subscribe(Topics.Control, HandleControlPublishAsync));
        // After any reconnect, re-announce immediately so apps re-register fast.
        _bus.Connected += _ => PublishHello();
    }

    public void PublishHello()
    {
        _bus.Publish(Topics.Control, new BridgeHello
        {
            SessionId = SessionId,
            HeartbeatIntervalMs = _options.HeartbeatIntervalMs,
        });
    }

    private async ValueTask<object?> HandleControlRequestAsync(Envelope env, CancellationToken ct)
    {
        var type = PayloadType.Of(env.Payload);
        if (type != ControlMessageTypes.RegisterCapabilities)
        {
            // Not ours to answer (e.g. app-to-app control experiments) — stay silent.
            return IgnoreRequest.Instance;
        }

        var message = PlatformJson.Deserialize<RegisterCapabilitiesMessage>(env.Payload);
        if (message?.Registration is null)
        {
            throw new PlatformBusException(ErrorCodes.ProtocolError, "malformed capabilities.register payload");
        }

        var registration = message.Registration;
        if (registration.InstanceId != env.Source.InstanceId || registration.AppId != env.Source.AppId)
        {
            throw new PlatformBusException(
                ErrorCodes.ValidationFailed,
                $"registration identity ({registration.AppId}/{registration.InstanceId}) must match envelope source ({env.Source.AppId}/{env.Source.InstanceId})");
        }

        var ack = _registry.Register(registration, SessionId);

        // Tell a (re)registered producer the current subscriber counts so it can
        // resume streams that MCP clients are still subscribed to.
        await _resources.ReannounceListenerCountsAsync(registration, ct).ConfigureAwait(false);

        return ack;
    }

    private ValueTask HandleControlPublishAsync(Envelope env)
    {
        if (env.Kind != MessageKind.Publish) return ValueTask.CompletedTask;
        switch (PayloadType.Of(env.Payload))
        {
            case ControlMessageTypes.Heartbeat:
            {
                var beat = PlatformJson.Deserialize<HeartbeatMessage>(env.Payload);
                if (beat is not null && !_registry.Heartbeat(beat.AppId, beat.InstanceId))
                {
                    // A heartbeat from an instance we don't know means the app is alive
                    // but we evicted it (frozen tab, pause, partition). hello won't help —
                    // its sessionId is unchanged and the app thinks it's registered — so
                    // ask that specific instance to re-send its registration.
                    _log.LogWarning(
                        "heartbeat from unknown instance {AppId}/{InstanceId}; requesting resync",
                        beat.AppId, beat.InstanceId);
                    _bus.Publish(Topics.Control, new BridgeResyncMessage { InstanceId = beat.InstanceId });
                }
                break;
            }
            case ControlMessageTypes.UnregisterCapabilities:
            {
                var msg = PlatformJson.Deserialize<UnregisterCapabilitiesMessage>(env.Payload);
                if (msg is not null)
                {
                    _registry.Unregister(msg.AppId, msg.InstanceId);
                }
                break;
            }
        }
        return ValueTask.CompletedTask;
    }

    public void Dispose()
    {
        foreach (var sub in _subscriptions) sub.Dispose();
        _subscriptions.Clear();
    }
}
