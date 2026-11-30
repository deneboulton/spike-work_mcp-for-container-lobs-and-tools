using System.Collections.Concurrent;
using System.Text.Json;
using Platform.Core.Bridge;
using Platform.Core.Bus;
using Platform.Core.Protocol;

namespace Platform.Server.OpenFin;

/// <summary>
/// Container-mode transport: the bridge is a client of the bus hub the platform provider window
/// hosts as the OpenFin Channel <c>platform-bus</c> — the counterpart of the frontend
/// <c>OpenFinTransport</c> (packages/interop/src/transport/openfin.ts), on the .NET adapter's
/// Channel API (<see cref="AdapterBusChannelConnector"/>).
///
/// <para><b>Why a channel and not the InterApplicationBus.</b> The IAB is topic fan-out: whoever
/// subscribes to a topic receives it, so any participant in the realm could read this bridge's
/// reply inbox. On the channel every envelope goes to the hub, which delivers per recipient. The
/// adapter's <c>IInterApplicationBus</c> has no directed send at all (only <c>Publish</c> and
/// <c>Subscribe</c>), so the Channel API is the only way to take part in that.</para>
///
/// <para><b>Identity.</b> The runtime cannot vouch for an outside process — the adapter connects
/// under a uuid the process chose — so this transport presents the platform-issued bus key
/// (<see cref="BridgeOptions.BusKey"/>) as its connect payload, and the hub gives it the bridge
/// role. A wrong key is refused at connect; the refusal surfaces here as <c>UNAUTHORIZED</c>, and
/// <see cref="BusConnection"/>'s reconnect loop backs off and logs it.</para>
///
/// <para><b>Everything is a dispatch.</b> <c>sub</c>/<c>unsub</c> with the topic, <c>env</c> with
/// the envelope; inbound envelopes are the hub's <c>env</c> dispatches. The hub may refuse any of
/// them (a role-only topic for an unroled connection, a reply inbox another connection holds),
/// and a refusal is a <see cref="PlatformBusException"/> with the hub's own code, not a transport
/// fault. The hub attaches its record of the sender to every delivery; the bridge does not use it
/// (nothing in the .NET core attests), so it is parsed and dropped.</para>
///
/// <para>The hub never delivers to the sending connection; the <c>source.instanceId</c> filter is
/// kept anyway because it costs nothing and keeps every transport on one no-loopback contract.
/// Reconnection is owned by <see cref="BusConnection"/>: when the hub or the runtime goes away the
/// session is signalled down once, and each <see cref="ConnectAsync"/> opens a fresh connection
/// (with <c>Wait</c>, so a bridge started before the provider, or across a provider reload, waits
/// for the hub rather than failing).</para>
/// </summary>
public sealed class OpenFinTransport(BridgeOptions options, string selfInstanceId, IBusChannelConnector connector, ILogger<OpenFinTransport> log) : IBusTransport
{
    private readonly ConcurrentDictionary<string, byte> _topics = new(StringComparer.Ordinal);
    private volatile SessionState? _current;
    /// <summary>
    /// Bumped by every <see cref="CloseAsync"/>. A connect captures it before its first await and
    /// compares after: a close during the connect would otherwise be undone when the connect
    /// completed and stored a connection nobody will ever close.
    /// </summary>
    private int _closeGeneration;

    public string Name => "openfin";

    /// <summary>
    /// One connect's state. Every callback the connector holds closes over its own state, and acts
    /// only while that state is current: a discarded connection's late <c>Closed</c> or delivery can
    /// then never touch the session that replaced it (and BusConnection's epoch check would drop a
    /// stale down signal anyway — this is the transport's half of the same defence).
    /// </summary>
    private sealed class SessionState(IBusTransportSession session, ILogger log)
    {
        private int _downFired;
        public IBusTransportSession Session { get; } = session;
        public IBusChannelClient? Client { get; set; }

        public void SignalDown(string reason)
        {
            if (Interlocked.Exchange(ref _downFired, 1) == 1) return;
            log.LogWarning("openfin bus session down: {Reason}", reason);
            Session.OnDown(reason);
        }
    }

    public async Task ConnectAsync(IBusTransportSession session, CancellationToken ct)
    {
        // A reconnect replaces the session, and the previous connection must not outlive it: the hub
        // still holds its subscriptions and inbox claim until it hears the disconnect, and a claim
        // held by a dead-but-connected endpoint is exactly what refuses this connect's inbox. So the
        // old state is detached first (its late Closed then sees it is no longer current) and its
        // client disconnected, which also disposes the runtime connection the connector opened for
        // it. BusConnection calls ConnectAsync again after a failed session open, so this is also
        // what cleans up a connection the hub admitted but the bus could not use.
        var generation = Volatile.Read(ref _closeGeneration);
        await DisconnectCurrentAsync().ConfigureAwait(false);
        _topics.Clear();
        var state = new SessionState(session, log);
        _current = state;
        var payload = PlatformJson.ToElement(new BusConnectPayload { Key = options.BusKey });
        try
        {
            state.Client = await connector.ConnectAsync(
                payload,
                delivery => { if (ReferenceEquals(_current, state)) OnDelivery(state, delivery); },
                reason => { if (ReferenceEquals(_current, state)) state.SignalDown(reason); },
                ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (ReferenceEquals(_current, state)) _current = null;
            throw ToBusException(ex, "bus hub connect");
        }
        if (generation != Volatile.Read(ref _closeGeneration))
        {
            if (ReferenceEquals(_current, state)) _current = null;
            try
            {
                await state.Client.DisconnectAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                log.LogWarning("bus hub disconnect failed: {Error}", ex.Message);
            }
            throw new PlatformBusException(ErrorCodes.Disconnected, "the transport was closed while connecting");
        }
    }

    public async Task SubscribeAsync(string topic, CancellationToken ct)
    {
        if (!_topics.TryAdd(topic, 0)) return;
        // Added before the dispatch settles: the hub starts delivering the moment it accepts, and
        // its first delivery can overtake the acknowledgement of the `sub` that enabled it.
        try
        {
            await DispatchAsync(BusChannelActions.Sub, new BusTopics { Topics = [topic] }, $"subscribe to {topic}").ConfigureAwait(false);
        }
        catch
        {
            _topics.TryRemove(topic, out _);
            throw;
        }
    }

    public async Task UnsubscribeAsync(string topic, CancellationToken ct)
    {
        if (!_topics.TryRemove(topic, out _)) return;
        try
        {
            await DispatchAsync(BusChannelActions.Unsub, new BusTopics { Topics = [topic] }, $"unsubscribe from {topic}").ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            log.LogWarning("bus unsubscribe from {Topic} failed: {Error}", topic, ex.Message);
        }
    }

    public Task SendAsync(Envelope envelope, CancellationToken ct) =>
        DispatchAsync(BusChannelActions.Env, new BusSend { Envelope = envelope }, $"send to {envelope.Topic}");

    public async Task CloseAsync()
    {
        Interlocked.Increment(ref _closeGeneration);
        _topics.Clear();
        await DisconnectCurrentAsync().ConfigureAwait(false);
    }

    /// <summary>Detach the current session's state, then disconnect its client; failures are logged, never thrown.</summary>
    private async Task DisconnectCurrentAsync()
    {
        var state = _current;
        _current = null;
        if (state?.Client is { } client)
        {
            try
            {
                await client.DisconnectAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                log.LogWarning("bus hub disconnect failed: {Error}", ex.Message);
            }
        }
    }

    private async Task DispatchAsync<T>(string action, T payload, string what)
    {
        var client = _current?.Client
            ?? throw new PlatformBusException(ErrorCodes.Disconnected, $"{what}: not connected to the bus hub", retryable: true);
        try
        {
            await client.DispatchAsync(action, PlatformJson.ToElement(payload)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not PlatformBusException)
        {
            throw ToBusException(ex, what);
        }
    }

    /// <summary>
    /// A hub refusal keeps its own code (the hub encodes it into the message, because a message is
    /// all the runtime carries — see <see cref="BusRefusal"/>); anything else is the fabric failing,
    /// reported as the retryable DISCONNECTED the bus already backs off on.
    /// </summary>
    private static PlatformBusException ToBusException(Exception ex, string what) =>
        BusRefusal.TryDecode(ex.Message, out var code, out var message)
            ? new PlatformBusException(ErrorCodes.Normalize(code), message, retryable: false, inner: ex)
            : new PlatformBusException(ErrorCodes.Disconnected, $"{what} failed: {ex.Message}", retryable: true, inner: ex);

    private void OnDelivery(SessionState state, JsonElement payload)
    {
        BusDelivery? delivery;
        try
        {
            delivery = PlatformJson.Deserialize<BusDelivery>(payload);
        }
        catch (JsonException)
        {
            log.LogWarning("dropping malformed delivery from the bus hub");
            return;
        }
        var envelope = delivery?.Envelope;
        if (envelope is null || string.IsNullOrEmpty(envelope.Id) || envelope.Source is null)
        {
            log.LogWarning("dropping malformed delivery from the bus hub");
            return;
        }
        if (envelope.Source.InstanceId == selfInstanceId) return; // no loopback
        // The hub delivers only subscribed topics; this closes the one window where it cannot know
        // better — a delivery already in flight when this side unsubscribed.
        if (!_topics.ContainsKey(envelope.Topic)) return;
        state.Session.OnEnvelope(envelope);
    }
}
