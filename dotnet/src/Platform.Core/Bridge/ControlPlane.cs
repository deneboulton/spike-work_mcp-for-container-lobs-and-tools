using Microsoft.Extensions.Logging;
using Platform.Core.Bus;
using Platform.Core.Protocol;
using Platform.Core.Registry;

namespace Platform.Core.Bridge;

/// <summary>
/// The bridge side of the control plane: answers capability registrations, absorbs
/// heartbeats/unregisters, and periodically announces itself (bridge.hello) so its
/// counterparty knows when to (re)register.
///
/// The counterparty depends on topology, but the protocol does not:
/// - app-direct: N apps on `platform/control`, each registering itself. Trust rule:
///   a registration's identity must match its envelope source (anti-spoof).
/// - kernel: ONE kernel on `platform/kernel/bridge`, registering on behalf of apps.
///   The anti-spoof rule inverts into a delegation rule: the envelope source must be
///   the kernel, and the registration identity is whoever it aggregates for. Same
///   messages, same registry, different trust anchor — which is the entire diff.
/// In kernel topology the bridge deliberately never touches `platform/control`:
/// that topic belongs to the kernel, and the bridge is just another satellite.
/// </summary>
public interface IControlPlane : IDisposable
{
    /// <summary>New per process start; a change tells the counterparty the bridge restarted.</summary>
    string SessionId { get; }

    /// <summary>Where this bridge's control-plane traffic lives (topology-dependent).</summary>
    string ControlTopic { get; }

    /// <summary>
    /// Raised (with the instanceId) when the bridge asks a live-but-unknown instance to
    /// re-register — the resync path. Advisory, for the MCP logging channel only; the
    /// resync itself proceeds regardless of whether anyone is listening.
    /// </summary>
    event Action<string>? ResyncRequested;

    void Attach();
    void PublishHello();
}

/// <inheritdoc cref="IControlPlane"/>
public sealed class ControlPlane : IControlPlane
{
    private readonly IBusConnection _bus;
    private readonly ICapabilityRegistry _registry;
    private readonly IResourceCoordinator _resources;
    private readonly ILaunchDirectory _launchables;
    private readonly IDeferredInvocationRegistry _deferrals;
    private readonly BridgeOptions _options;
    private readonly ILogger _log;
    private readonly List<IDisposable> _subscriptions = [];
    private readonly bool _kernelMode;
    // Named so Dispose can detach it — an inline lambda on someone else's event is
    // a subscription with no unsubscribe.
    private readonly Action<bool> _onBusConnected;

    /// <summary>New per process start; a change tells apps the bridge restarted.</summary>
    public string SessionId { get; } = Guid.NewGuid().ToString();

    /// <summary>Where this bridge's control-plane traffic lives (topology-dependent).</summary>
    public string ControlTopic { get; }

    /// <inheritdoc />
    public event Action<string>? ResyncRequested;

    public ControlPlane(
        IBusConnection bus,
        ICapabilityRegistry registry,
        IResourceCoordinator resources,
        ILaunchDirectory launchables,
        BridgeOptions options,
        ILogger<ControlPlane> log,
        IDeferredInvocationRegistry? deferrals = null)
    {
        _bus = bus;
        _registry = registry;
        _resources = resources;
        _launchables = launchables;
        // Shared with the ToolCatalog: the catalog registers a deferral when it awaits a
        // terminal result, the control plane resolves it here. The default keeps existing
        // ControlPlane tests constructing with the original argument list.
        _deferrals = deferrals ?? new DeferredInvocationRegistry();
        _options = options;
        _log = log;
        _kernelMode = options.Topology == "kernel";
        ControlTopic = _kernelMode ? Topics.KernelBridge : Topics.Control;
        _onBusConnected = _ => PublishHello();
    }

    public void Attach()
    {
        _subscriptions.Add(_bus.HandleRequests(ControlTopic, HandleControlRequestAsync));
        _subscriptions.Add(_bus.Subscribe(ControlTopic, HandleControlPublishAsync));
        // After any reconnect, re-announce immediately so apps re-register fast.
        _bus.Connected += _onBusConnected;
    }

    public void PublishHello()
    {
        _bus.Publish(ControlTopic, new BridgeHello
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
        if (_kernelMode)
        {
            // Delegation rule: only the kernel may speak for other apps here.
            if (env.Source.AppId != _options.KernelAppId)
            {
                throw new PlatformBusException(
                    ErrorCodes.ValidationFailed,
                    $"only '{_options.KernelAppId}' may register on the kernel link (got '{env.Source.AppId}')");
            }
        }
        else if (registration.InstanceId != env.Source.InstanceId || registration.AppId != env.Source.AppId)
        {
            throw new PlatformBusException(
                ErrorCodes.ValidationFailed,
                $"registration identity ({registration.AppId}/{registration.InstanceId}) must match envelope source ({env.Source.AppId}/{env.Source.InstanceId})");
        }

        var ack = _registry.Register(registration, SessionId);

        // Tell a (re)registered producer the current subscriber counts so it can
        // resume streams that MCP clients are still subscribed to. From the registry's stored
        // copy, not the message: the stored copy holds only the items that were accepted, and a
        // refused one (a null binding, say) must cost the app that item, not its whole ack.
        var accepted = _registry.FindInstance(registration.InstanceId) ?? registration with { Resources = [] };
        await _resources.ReannounceListenerCountsAsync(accepted, ct).ConfigureAwait(false);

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
                    // ask that specific instance to re-send its registration. In kernel
                    // topology the resync is even cheaper: the kernel answers from its
                    // own store without waking the app.
                    _log.LogWarning(
                        "heartbeat from unknown instance {AppId}/{InstanceId}; requesting resync",
                        beat.AppId, beat.InstanceId);
                    _bus.Publish(ControlTopic, new BridgeResyncMessage { InstanceId = beat.InstanceId });
                    ResyncRequested?.Invoke(beat.InstanceId);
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
            case ControlMessageTypes.TaskComplete:
            {
                // The out-of-band terminal result of a deferred (task-augmented) invocation.
                // Route it to whoever is awaiting the matching deferral; an unknown key
                // (a manual, non-agent draft, or a completion that raced past its window)
                // is a silent no-op — best-effort by design. This handler runs in both
                // topologies: app-direct the app publishes here directly, kernel the kernel
                // forwards the frame verbatim onto this same (kernel-bridge) topic.
                var msg = PlatformJson.Deserialize<TaskCompleteMessage>(env.Payload);
                if (msg is not null)
                {
                    // Anti-spoof: the resolved payload becomes the AUTHORITATIVE task
                    // result an MCP client trusts, so the same identity rule as
                    // registration applies — an app may only complete its own deferrals.
                    // App-direct the envelope source IS the app; kernel mode the source
                    // is the kernel, which enforces the identical check before
                    // forwarding (controlPlane.ts), preserving one rule across both
                    // topologies. The body carries AppId because the kernel-forwarded
                    // envelope can't.
                    if (!_kernelMode && env.Source.AppId != msg.AppId)
                    {
                        _log.LogWarning(
                            "task.complete for {AppId}/{DeferralId} rejected: sender '{Sender}' may only complete its own deferrals",
                            msg.AppId, msg.DeferralId, env.Source.AppId);
                        break;
                    }
                    var key = IDeferredInvocationRegistry.Key(msg.AppId, msg.DeferralId);
                    var resolved = _deferrals.TryResolve(key, PlatformJson.NullIfAbsent(msg.Result));
                    _log.Log(resolved ? LogLevel.Information : LogLevel.Debug,
                        "task.complete for {AppId}/{DeferralId}: {Outcome}",
                        msg.AppId, msg.DeferralId, resolved ? "delivered to awaiting task" : "no awaiting task (dropped)");
                }
                break;
            }
            case KernelMessageTypes.Registry when _kernelMode && env.Source.AppId == _options.KernelAppId:
            {
                // Launch metadata push from the kernel (hosted app registry contents).
                var msg = PlatformJson.Deserialize<KernelRegistryMessage>(env.Payload);
                if (msg is not null)
                {
                    _launchables.Set(msg.Apps);
                    _log.LogInformation("kernel registry push: {Count} launchable app(s)", msg.Apps.Count);
                }
                break;
            }
        }
        return ValueTask.CompletedTask;
    }

    public void Dispose()
    {
        _bus.Connected -= _onBusConnected;
        foreach (var sub in _subscriptions) sub.Dispose();
        _subscriptions.Clear();
    }
}
