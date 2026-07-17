using System.Collections.Concurrent;
using System.Text.Json;
using McpBridge.Core.Bridge;
using McpBridge.Core.Bus;
using McpBridge.Core.Protocol;
using OpenFin.Net.Adapter;
using OpenFin.Net.Adapter.InterApplicationBus;

namespace McpBridge.Server.OpenFin;

/// <summary>
/// Container-mode transport: the bridge joins the OpenFin InterApplicationBus via
/// OpenFin.Net.Adapter, one IAB topic per platform topic — the exact counterpart of
/// the frontend OpenFinTransport (packages/interop/src/transport/openfin.ts).
///
/// The IAB delivers publishes to self-subscribers, so envelopes originating from this
/// instance are filtered out to preserve the platform-wide no-loopback contract.
/// Reconnection is owned by BusConnection: when the runtime disconnects we signal
/// OnDown and each ConnectAsync builds a fresh runtime session.
/// </summary>
public sealed class OpenFinTransport(BridgeOptions options, string selfInstanceId, ILogger<OpenFinTransport> log) : IBusTransport
{
    private readonly ConcurrentDictionary<string, InterAppMessageHandler> _listeners = new();
    private IRuntime? _runtime;
    private IInterApplicationBus? _iab;
    private IBusTransportSession? _session;

    public string Name => "openfin";

    /// <summary>
    /// Per-connect down-signal state. Each ConnectAsync builds a fresh runtime, and a
    /// discarded runtime's Disconnected event can still fire AFTER the replacement
    /// session is up — so the guard must belong to the session the handler was created
    /// for, never to the transport (a transport-level flag reset on reconnect is
    /// exactly the race). Signalling the captured session also lets BusConnection's
    /// epoch check drop stale notifications instead of tearing down the new session.
    /// </summary>
    private sealed class DownOnce(IBusTransportSession session, ILogger log)
    {
        private int _fired;

        public void Signal(string reason)
        {
            if (Interlocked.Exchange(ref _fired, 1) == 1) return;
            log.LogWarning("openfin session down: {Reason}", reason);
            session.OnDown(reason);
        }
    }

    public async Task ConnectAsync(IBusTransportSession session, CancellationToken ct)
    {
        _session = session;
        _listeners.Clear();

        var runtimeOptions = new RuntimeOptions
        {
            Version = options.OpenFinRuntimeVersion,
            UUID = $"mcp-bridge-{Guid.NewGuid():N}",
            LicenseKey = options.OpenFinLicenseKey,
        };
        if (!string.IsNullOrEmpty(options.OpenFinSecurityRealm))
        {
            runtimeOptions.SecurityRealm = options.OpenFinSecurityRealm;
        }

        var runtime = new RuntimeFactory().GetRuntimeInstance(runtimeOptions);
        var downOnce = new DownOnce(session, log);
        // The handler stays attached to this (soon discarded on reconnect) runtime
        // object deliberately: it, the guard and the stale session all become
        // unreachable together, and a late Disconnected can only ever down the
        // session it belonged to.
        runtime.Disconnected += (_, _) => downOnce.Signal("openfin runtime disconnected");

        log.LogInformation("connecting to OpenFin runtime {Version}…", options.OpenFinRuntimeVersion);
        await runtime.ConnectAsync().WaitAsync(ct).ConfigureAwait(false);

        _runtime = runtime;
        _iab = runtime.GetService<IInterApplicationBus>();
        log.LogInformation("connected to OpenFin runtime ({RuntimeId})", runtime.RuntimeID);
    }

    public Task SubscribeAsync(string topic, CancellationToken ct)
    {
        var iab = RequireIab();
        var handler = new InterAppMessageHandler((_, _, message) => OnIabMessage(topic, message));
        if (_listeners.TryAdd(topic, handler))
        {
            iab.Subscribe(topic, handler);
        }
        return Task.CompletedTask;
    }

    public Task UnsubscribeAsync(string topic, CancellationToken ct)
    {
        if (_listeners.TryRemove(topic, out var handler) && _iab is not null)
        {
            try
            {
                _iab.Unsubscribe(topic, handler);
            }
            catch (Exception ex)
            {
                log.LogWarning("iab unsubscribe for {Topic} failed: {Error}", topic, ex.Message);
            }
        }
        return Task.CompletedTask;
    }

    public Task SendAsync(Envelope envelope, CancellationToken ct)
    {
        var iab = RequireIab();
        try
        {
            // The adapter's only surface is Publish(string, object), and it funnels the
            // message through JsonValue.Create — which rejects JsonElement objects/arrays
            // AND JsonNodes outright. So hand it a plain CLR tree built from the
            // platform-serialized envelope: dictionary KEYS are exempt from any naming
            // policy the adapter's serializer might apply, so the platform's camelCase
            // wire contract survives whatever options serialize the value later.
            iab.Publish(envelope.Topic, ToPlainTree(PlatformJson.ToElement(envelope)));
            return Task.CompletedTask;
        }
        catch (Exception ex)
        {
            throw new PlatformBusException(ErrorCodes.Disconnected, $"IAB publish failed: {ex.Message}", retryable: true, inner: ex);
        }
    }

    public async Task CloseAsync()
    {
        var runtime = _runtime;
        _runtime = null;
        _iab = null;
        _listeners.Clear();
        if (runtime is not null)
        {
            try
            {
                await runtime.DisconnectAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                log.LogWarning("openfin disconnect failed: {Error}", ex.Message);
            }
        }
    }

    /// <summary>
    /// JsonElement → plain CLR tree (Dictionary/List/primitives) for the adapter's
    /// Publish. Numbers keep integer identity where they have it so counters and ids
    /// don't round-trip as floats.
    /// </summary>
    private static object? ToPlainTree(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => element.EnumerateObject().ToDictionary(p => p.Name, p => ToPlainTree(p.Value)),
        JsonValueKind.Array => element.EnumerateArray().Select(ToPlainTree).ToList(),
        JsonValueKind.String => element.GetString(),
        JsonValueKind.Number => element.TryGetInt64(out var integer) ? integer : element.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null,
    };

    private void OnIabMessage(string topic, JsonElement message)
    {
        Envelope? envelope;
        try
        {
            envelope = PlatformJson.Deserialize<Envelope>(message);
        }
        catch (JsonException)
        {
            log.LogWarning("dropping malformed envelope from IAB topic {Topic}", topic);
            return;
        }
        if (envelope is null || string.IsNullOrEmpty(envelope.Id)) return;
        if (envelope.Source.InstanceId == selfInstanceId) return; // no loopback
        if (envelope.Topic != topic)
        {
            log.LogWarning("dropping envelope with mismatched topic ({Expected} vs {Actual})", topic, envelope.Topic);
            return;
        }
        _session?.OnEnvelope(envelope);
    }

    private IInterApplicationBus RequireIab() =>
        _iab ?? throw new PlatformBusException(ErrorCodes.Disconnected, "OpenFin runtime is not connected", retryable: true);
}
