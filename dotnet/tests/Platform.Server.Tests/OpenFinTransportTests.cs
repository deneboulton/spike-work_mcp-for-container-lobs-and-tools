using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Platform.Core.Bridge;
using Platform.Core.Bus;
using Platform.Core.Protocol;
using Platform.Server.OpenFin;

namespace Platform.Server.Tests;

/// <summary>
/// The bridge's container transport is a client of the platform provider's bus hub
/// (<c>platform-bus</c>). Driven here against a fake channel behind the transport's seam
/// (<see cref="IBusChannelConnector"/>), which stands where OpenFin.Net.Adapter's
/// <c>IChannelClient</c> stands in production. The twin of
/// packages/interop/test/attestation.test.ts for the TS transport.
/// </summary>
public sealed class OpenFinTransportTests
{
    private const string SelfInstance = "bridge-1";

    private sealed class FakeChannel : IBusChannelClient
    {
        public readonly List<(string Action, JsonElement Payload)> Dispatched = [];
        public readonly Dictionary<string, string> Refuse = new(StringComparer.Ordinal);
        public bool Disconnected;

        public Task DispatchAsync(string action, JsonElement payload)
        {
            lock (Dispatched) Dispatched.Add((action, payload.Clone()));
            return Refuse.TryGetValue(action, out var reason)
                ? Task.FromException(new Exception(reason))
                : Task.CompletedTask;
        }

        public Task DisconnectAsync()
        {
            Disconnected = true;
            return Task.CompletedTask;
        }
    }

    private sealed class FakeConnector : IBusChannelConnector
    {
        public FakeChannel Channel = new();
        public readonly List<FakeChannel> Opened = [];
        public JsonElement? ConnectPayload;
        public Action<JsonElement>? Deliver;
        public Action<string>? Close;
        public Exception? FailWith;

        public Task<IBusChannelClient> ConnectAsync(JsonElement connectPayload, Action<JsonElement> onDelivery, Action<string> onClosed, CancellationToken ct)
        {
            ConnectPayload = connectPayload.Clone();
            Deliver = onDelivery;
            Close = onClosed;
            if (FailWith is { } ex) return Task.FromException<IBusChannelClient>(ex);
            Opened.Add(Channel);
            return Task.FromResult<IBusChannelClient>(Channel);
        }
    }

    private sealed class RecordingSession : IBusTransportSession
    {
        public readonly List<Envelope> Received = [];
        public readonly List<string> Downs = [];
        public void OnEnvelope(Envelope envelope) { lock (Received) Received.Add(envelope); }
        public void OnDown(string reason) { lock (Downs) Downs.Add(reason); }
    }

    private static readonly BridgeOptions Options = new() { Transport = "openfin", Topology = "kernel", BusKey = "issued-key" };

    private static async Task<(OpenFinTransport Transport, FakeConnector Connector, RecordingSession Session)> ConnectedAsync()
    {
        var connector = new FakeConnector();
        var transport = new OpenFinTransport(Options, SelfInstance, connector, NullLogger<OpenFinTransport>.Instance);
        var session = new RecordingSession();
        await transport.ConnectAsync(session, CancellationToken.None);
        await transport.SubscribeAsync(Topics.Control, CancellationToken.None);
        return (transport, connector, session);
    }

    private static JsonElement Delivery(string appId, string instanceId, string topic = Topics.Control) =>
        PlatformJson.ToElement(new BusDelivery
        {
            Envelope = Envelope.Create(MessageKind.Publish, topic, new Participant(appId, instanceId), new { n = 1 }),
            Sender = new BusSender("platform-kernel", "platform-kernel"),
        });

    [Fact]
    public async Task Connects_with_the_bus_key_as_its_connect_payload()
    {
        var (_, connector, _) = await ConnectedAsync();
        Assert.Equal("""{"key":"issued-key"}""", connector.ConnectPayload!.Value.GetRawText());
    }

    [Fact]
    public async Task Subscribe_unsubscribe_and_send_are_dispatches_to_the_hub()
    {
        var (transport, connector, _) = await ConnectedAsync();
        await transport.UnsubscribeAsync(Topics.Control, CancellationToken.None);
        var env = Envelope.Create(MessageKind.Publish, Topics.KernelBridge, new Participant("mcp-bridge", SelfInstance), new { type = "bridge.hello" });
        await transport.SendAsync(env, CancellationToken.None);

        var sent = connector.Channel.Dispatched;
        Assert.Equal(["sub", "unsub", "env"], sent.Select(d => d.Action));
        Assert.Equal("""{"topics":["platform/control"]}""", sent[0].Payload.GetRawText());
        Assert.Equal("""{"topics":["platform/control"]}""", sent[1].Payload.GetRawText());
        Assert.Equal(env.Id, sent[2].Payload.GetProperty("envelope").GetProperty("id").GetString());
        Assert.Equal("platform/kernel/bridge", sent[2].Payload.GetProperty("envelope").GetProperty("topic").GetString());
    }

    [Fact]
    public async Task A_delivery_reaches_the_session()
    {
        var (_, connector, session) = await ConnectedAsync();
        connector.Deliver!(Delivery("platform-kernel", "kernel-1"));
        var received = Assert.Single(session.Received);
        Assert.Equal("platform-kernel", received.Source.AppId);
    }

    [Fact]
    public async Task Drops_its_own_loopback_an_unsubscribed_topic_and_a_malformed_delivery()
    {
        var (_, connector, session) = await ConnectedAsync();
        connector.Deliver!(Delivery("mcp-bridge", SelfInstance));
        connector.Deliver!(Delivery("platform-kernel", "kernel-1", Topics.KernelIngress));
        connector.Deliver!(JsonDocument.Parse("""{ "nonsense": true }""").RootElement);
        Assert.Empty(session.Received);
    }

    [Fact]
    public async Task The_hubs_refusal_of_a_subscribe_or_a_send_arrives_as_unauthorized()
    {
        var (transport, connector, _) = await ConnectedAsync();
        // Exactly the text the adapter produces for a dispatch the provider rejected.
        connector.Channel.Refuse["sub"] = $"SendActionAsync exception: {BusRefusal.Encode(ErrorCodes.Unauthorized, "subscribe to platform/sampling refused: only the platform provider serves platform/sampling")}";
        var sub = await Assert.ThrowsAsync<PlatformBusException>(() => transport.SubscribeAsync(Topics.Sampling, CancellationToken.None));
        Assert.Equal(ErrorCodes.Unauthorized, sub.Code);
        Assert.StartsWith("subscribe to platform/sampling refused", sub.Message, StringComparison.Ordinal);

        connector.Channel.Refuse["env"] = $"SendActionAsync exception: {BusRefusal.Encode(ErrorCodes.Unauthorized, "send refused")}";
        var send = await Assert.ThrowsAsync<PlatformBusException>(() => transport.SendAsync(
            Envelope.Create(MessageKind.Publish, Topics.Control, new Participant("mcp-bridge", SelfInstance), new { }), CancellationToken.None));
        Assert.Equal(ErrorCodes.Unauthorized, send.Code);
    }

    [Fact]
    public async Task A_close_during_an_in_flight_connect_disconnects_the_new_connection()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connector = new GatedConnector(gate.Task);
        var transport = new OpenFinTransport(Options, SelfInstance, connector, NullLogger<OpenFinTransport>.Instance);

        var connecting = transport.ConnectAsync(new RecordingSession(), CancellationToken.None);
        await transport.CloseAsync();
        gate.SetResult();

        var ex = await Assert.ThrowsAsync<PlatformBusException>(() => connecting);
        Assert.Equal(ErrorCodes.Disconnected, ex.Code);
        Assert.True(connector.Channel.Disconnected);
        await Assert.ThrowsAsync<PlatformBusException>(() => transport.SendAsync(
            Envelope.Create(MessageKind.Publish, Topics.Control, new Participant("mcp-bridge", SelfInstance), new { }), CancellationToken.None));
    }

    private sealed class GatedConnector(Task gate) : IBusChannelConnector
    {
        public readonly FakeChannel Channel = new();
        public async Task<IBusChannelClient> ConnectAsync(JsonElement connectPayload, Action<JsonElement> onDelivery, Action<string> onClosed, CancellationToken ct)
        {
            await gate;
            return Channel;
        }
    }

    [Fact]
    public async Task A_hub_internal_fault_is_reported_as_itself_and_not_retryable()
    {
        var (transport, connector, _) = await ConnectedAsync();
        connector.Channel.Refuse["env"] = $"SendActionAsync exception: {BusRefusal.Encode(ErrorCodes.Internal, "hub fault")}";
        var ex = await Assert.ThrowsAsync<PlatformBusException>(() => transport.SendAsync(
            Envelope.Create(MessageKind.Publish, Topics.Control, new Participant("mcp-bridge", SelfInstance), new { }), CancellationToken.None));
        Assert.Equal(ErrorCodes.Internal, ex.Code);
        Assert.False(ex.Retryable);
    }

    [Fact]
    public async Task A_second_connect_disconnects_the_first_connection_and_ignores_its_late_close()
    {
        var (transport, connector, session) = await ConnectedAsync();
        var first = connector.Channel;
        var firstClose = connector.Close!;
        connector.Channel = new FakeChannel();

        await transport.ConnectAsync(session, CancellationToken.None);

        Assert.True(first.Disconnected);
        Assert.False(connector.Channel.Disconnected);
        firstClose("channel closed");
        Assert.Empty(session.Downs);
    }

    [Fact]
    public async Task A_session_that_fails_to_open_leaves_no_admitted_connection_behind()
    {
        // The hub admits the connection, then refuses its inbox once (the old claim not yet
        // released). BusConnection fails that session open and connects again; the transport must
        // disconnect the first connection rather than leave it admitted with nothing using it.
        var connector = new FakeConnector();
        connector.Channel.Refuse["sub"] = BusRefusal.Encode(ErrorCodes.Unauthorized, "inbox held by another live connection");
        var transport = new OpenFinTransport(Options, SelfInstance, new SwapAfterFirst(connector), NullLogger<OpenFinTransport>.Instance);
        await using var bus = new BusConnection("mcp-bridge", transport, NullLogger<BusConnection>.Instance,
            new BusConnectionOptions { ReconnectBase = TimeSpan.FromMilliseconds(1), ReconnectCap = TimeSpan.FromMilliseconds(5) },
            instanceId: SelfInstance);

        await bus.StartAsync(CancellationToken.None);

        Assert.Equal(2, connector.Opened.Count);
        Assert.True(connector.Opened[0].Disconnected);
        Assert.False(connector.Opened[1].Disconnected);
    }

    /** Hands out a fresh, well-behaved channel for every connect after the first. */
    private sealed class SwapAfterFirst(FakeConnector inner) : IBusChannelConnector
    {
        private int _connects;

        public Task<IBusChannelClient> ConnectAsync(JsonElement connectPayload, Action<JsonElement> onDelivery, Action<string> onClosed, CancellationToken ct)
        {
            if (Interlocked.Increment(ref _connects) > 1) inner.Channel = new FakeChannel();
            return inner.ConnectAsync(connectPayload, onDelivery, onClosed, ct);
        }
    }

    [Fact]
    public async Task Any_other_dispatch_failure_is_a_retryable_disconnect()
    {
        var (transport, connector, _) = await ConnectedAsync();
        connector.Channel.Refuse["env"] = "SendActionAsync exception: Generic";
        var ex = await Assert.ThrowsAsync<PlatformBusException>(() => transport.SendAsync(
            Envelope.Create(MessageKind.Publish, Topics.Control, new Participant("mcp-bridge", SelfInstance), new { }), CancellationToken.None));
        Assert.Equal(ErrorCodes.Disconnected, ex.Code);
        Assert.True(ex.Retryable);
    }

    [Fact]
    public async Task A_refused_connect_fails_the_connect_attempt_as_unauthorized()
    {
        var connector = new FakeConnector
        {
            FailWith = new Exception(BusRefusal.Encode(ErrorCodes.Unauthorized, "the bus key presented does not match the key this platform issued")),
        };
        var transport = new OpenFinTransport(Options, SelfInstance, connector, NullLogger<OpenFinTransport>.Instance);
        var ex = await Assert.ThrowsAsync<PlatformBusException>(() => transport.ConnectAsync(new RecordingSession(), CancellationToken.None));
        Assert.Equal(ErrorCodes.Unauthorized, ex.Code);
    }

    [Fact]
    public async Task The_hub_going_away_downs_the_session_once()
    {
        var (_, connector, session) = await ConnectedAsync();
        connector.Close!("channel closed");
        connector.Close!("runtime disconnected");
        Assert.Single(session.Downs);
    }

    [Fact]
    public async Task Close_disconnects_and_does_not_report_itself_down()
    {
        var (transport, connector, session) = await ConnectedAsync();
        await transport.CloseAsync();
        Assert.True(connector.Channel.Disconnected);
        connector.Close!("channel closed");
        connector.Deliver!(Delivery("platform-kernel", "kernel-1"));
        Assert.Empty(session.Downs);
        Assert.Empty(session.Received);
    }
}
