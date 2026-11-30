using System.Collections.Concurrent;
using System.Text.Json;
using Fdc3.Core.Connection;
using Fdc3.Core.Intents;
using Fdc3.Core.Protocol;
using Microsoft.Extensions.Logging.Abstractions;
using Platform.Core.Bus;
using Platform.Core.Protocol;
using Platform.Core.Registry;

namespace Fdc3.Core.Tests;

/// <summary>
/// The Channel arm's lifecycle, from the bridge's side: demand translated onto a container app's
/// bus channel, data repeated out as <c>PrivateChannel.broadcast</c>, and every way a channel can
/// end. Teardown gets most of the attention here on purpose — a result channel is the only thing
/// on this surface that outlives the request that created it, so it is the only thing that can
/// leak, and every one of these paths is an event rather than a timeout.
/// </summary>
public sealed class ResultChannelTests
{
    private const string BusChannel = "fx.quotes";

    // App identities for the fixtures. Every PrivateChannel frame the bridge emits types its
    // `meta.source` (and any `destination`) as an app, so a creator or holder recorded without one
    // produces frames the vendored schema — which FakeAgentChannel holds every send to — refuses.
    // A conformant flow always has them: the creator from phase 1's `intentResolution.source`, a
    // holder from the raise's own `meta.source`.
    private static readonly AppIdentifier RemoteCreatorApp = new() { AppId = "zenith-quotes", InstanceId = "zq-1" };
    private static readonly AppIdentifier HolderApp = new() { AppId = "acme-chart", InstanceId = "chart-1" };
    private static readonly AppIdentifier ContainerHolderApp = new() { AppId = "fx-trader", InstanceId = "inst-1" };

    /// <summary>
    /// An in-process stand-in for the platform bus: enough to see what the bridge published and to
    /// feed it what an app would publish. Only the members this surface uses are implemented; the
    /// rest throw rather than returning a plausible lie.
    /// </summary>
    private sealed class FakeBus : IBusConnection
    {
        private readonly ConcurrentDictionary<string, List<Func<Envelope, ValueTask>>> _subs = new(StringComparer.Ordinal);
        public readonly List<(string Topic, object? Payload)> Published = [];

        public Participant Identity => new("bridge", "bridge-1");
        public bool IsConnected => true;
        public event Action<bool>? Connected { add { } remove { } }

        public Task StartAsync(CancellationToken ct) => Task.CompletedTask;

        public IDisposable Subscribe(string topic, Func<Envelope, ValueTask> handler)
        {
            var list = _subs.GetOrAdd(topic, _ => []);
            lock (list) list.Add(handler);
            return new Unsub(() => { lock (list) list.Remove(handler); });
        }

        public IDisposable HandleRequests(string topic, Func<Envelope, CancellationToken, ValueTask<object?>> handler) =>
            throw new NotSupportedException();

        public void Publish(string topic, object? payload)
        {
            lock (Published) Published.Add((topic, payload));
        }

        public Task<JsonElement> RequestAsync(string topic, object? payload, TimeSpan? timeout, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<JsonElement> RequestAsync(string topic, object? payload, TimeSpan? timeout, Action<JsonElement>? onProgress, CancellationToken ct) =>
            throw new NotSupportedException();

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        /// <summary>Deliver what an app publishing on its channel would put on the bus.</summary>
        public async Task AppPublishesAsync(string channelId, string json)
        {
            var envelope = new Envelope
            {
                V = 1,
                Id = Guid.NewGuid().ToString(),
                Kind = MessageKind.Publish,
                Topic = Topics.Channel(channelId),
                Ts = 0,
                Source = new Participant("fx-trader", "inst-1"),
                Payload = JsonSerializer.SerializeToElement(new ChannelDataMessage
                {
                    ChannelId = channelId,
                    Data = JsonDocument.Parse(json).RootElement,
                }, PlatformJson.Options),
            };
            if (!_subs.TryGetValue(envelope.Topic, out var handlers)) return;
            List<Func<Envelope, ValueTask>> snapshot;
            lock (handlers) snapshot = [.. handlers];
            foreach (var handler in snapshot) await handler(envelope);
        }

        /// <summary>The listener counts the bridge published for a channel, in order.</summary>
        public IReadOnlyList<int> ListenerCounts(string channelId)
        {
            lock (Published)
            {
                return [.. Published
                    .Where(p => p.Topic == Topics.Channel(channelId) && p.Payload is ChannelListenersMessage)
                    .Select(p => ((ChannelListenersMessage)p.Payload!).Count)];
            }
        }

        private sealed class Unsub(Action off) : IDisposable
        {
            public void Dispose() => off();
        }
    }

    private sealed record Harness(
        ResultChannelRegistry Channels,
        FakeBus Bus,
        CapabilityRegistry Registry,
        AgentSessionRegistry Agents) : IDisposable
    {
        public void Dispose() => Channels.Dispose();
    }

    private static Harness Build()
    {
        var bus = new FakeBus();
        var registry = new CapabilityRegistry(NullLogger<CapabilityRegistry>.Instance);
        var options = TestOptions.Default;
        var channels = new ResultChannelRegistry(bus, registry, options, TimeProvider.System, NullLogger<ResultChannelRegistry>.Instance);
        // Same knot the composition root ties, and the same way out: the connection layer takes the
        // channel registry (so a closing socket releases what it held), and the channel registry
        // reaches the peer set through a lookup resolved at CALL time.
        var agents = Frames.Registry(options, TimeProvider.System, resultChannels: channels);
        channels.PeerLookup = agents.ByAssignedName;
        return new Harness(channels, bus, registry, agents);
    }

    /// <summary>Register a live container app that hosts <see cref="BusChannel"/> as a result channel.</summary>
    private static void RegisterStreamingApp(CapabilityRegistry registry, string instanceId = "inst-1") =>
        registry.Register(new CapabilityRegistration
        {
            AppId = "fx-trader",
            InstanceId = instanceId,
            Tools =
            [
                new ToolDefinition
                {
                    Name = "stream-fx-quotes",
                    Description = "Streams quotes.",
                    InputSchema = JsonDocument.Parse("""{"type":"object"}""").RootElement,
                    Binding = new ToolBinding
                    {
                        Type = "intent",
                        Intent = "QuoteStream",
                        ContextType = "fdc3.instrument",
                        ResultType = "channel<demo.fx.quote>",
                        ResultChannelId = BusChannel,
                    },
                },
            ],
        }, "sess-1");

    private static ReadOnlyMemory<byte> ListenerFrame(string type, string channelId, string? contextType) =>
        Frames.Utf8($$"""
        {
          "type": "{{type}}",
          "payload": { "channelId": "{{channelId}}", "contextType": {{(contextType is null ? "null" : $"\"{contextType}\"")}} },
          "meta": { "requestUuid": "r-1", "timestamp": "2026-07-29T10:00:00.000Z" }
        }
        """);

    private static ReadOnlyMemory<byte> DisconnectFrame(string channelId) =>
        Frames.Utf8($$"""
        {
          "type": "PrivateChannel.onDisconnect",
          "payload": { "channelId": "{{channelId}}" },
          "meta": { "requestUuid": "r-2", "timestamp": "2026-07-29T10:00:00.000Z" }
        }
        """);

    // --- demand --------------------------------------------------------------

    [Fact]
    public async Task Demand_starts_on_a_context_listener_and_not_on_the_handover()
    {
        // The +1 is on onAddContextListener, not on being handed the channel. A consumer that takes
        // the channel and never listens must not start a producer — the same rule the container's
        // own native resource plane follows, and the difference between "a stream exists" and
        // "somebody is reading it".
        using var h = Build();
        RegisterStreamingApp(h.Registry);
        var (session, channel) = await Frames.ConnectAsync(h.Agents, "acme");
        var minted = h.Channels.MintForContainerApp("fx-trader", "inst-1", BusChannel, "demo.fx.quote");
        h.Channels.BindHolder(minted.Key, session, new AppIdentifier { AppId = "acme-chart", InstanceId = "chart-1" });

        Assert.Empty(h.Bus.ListenerCounts(BusChannel));

        h.Channels.Route(session, Decode(ListenerFrame(PrivateChannelMessageTypes.OnAddContextListener, minted.Channel.Id, "demo.fx.quote")));

        Assert.Equal([1], h.Bus.ListenerCounts(BusChannel));
        _ = channel;
    }

    [Fact]
    public async Task Two_holders_of_the_same_stream_are_one_producer_and_the_last_one_out_stops_it()
    {
        // Per-raise channel ids over ONE app channel: the count the app sees is the number of
        // listening holders, so a second consumer does not start a second producer and the first
        // leaving does not strand the second.
        using var h = Build();
        RegisterStreamingApp(h.Registry);
        var (a, _) = await Frames.ConnectAsync(h.Agents, "acme", requestUuid: "h-1");
        var (b, _) = await Frames.ConnectAsync(h.Agents, "zenith", requestUuid: "h-2");
        var first = h.Channels.MintForContainerApp("fx-trader", "inst-1", BusChannel, "demo.fx.quote");
        var second = h.Channels.MintForContainerApp("fx-trader", "inst-1", BusChannel, "demo.fx.quote");
        Assert.NotEqual(first.Channel.Id, second.Channel.Id); // private to each other
        h.Channels.BindHolder(first.Key, a, HolderApp);
        h.Channels.BindHolder(second.Key, b, HolderApp);

        h.Channels.Route(a, Decode(ListenerFrame(PrivateChannelMessageTypes.OnAddContextListener, first.Channel.Id, null)));
        h.Channels.Route(b, Decode(ListenerFrame(PrivateChannelMessageTypes.OnAddContextListener, second.Channel.Id, null)));
        h.Channels.Route(a, Decode(ListenerFrame(PrivateChannelMessageTypes.OnUnsubscribe, first.Channel.Id, null)));

        Assert.Equal([1, 2, 1], h.Bus.ListenerCounts(BusChannel));

        h.Channels.Route(b, Decode(ListenerFrame(PrivateChannelMessageTypes.OnUnsubscribe, second.Channel.Id, null)));

        Assert.Equal(0, h.Bus.ListenerCounts(BusChannel)[^1]);
    }

    [Fact]
    public async Task An_agent_that_does_not_hold_a_channel_cannot_move_its_demand()
    {
        // Why the id is per-raise and opaque: knowing one is not being given one. An agent that
        // guessed an id must not be able to start (or stop) somebody else's producer.
        using var h = Build();
        RegisterStreamingApp(h.Registry);
        var (holder, _) = await Frames.ConnectAsync(h.Agents, "acme", requestUuid: "h-1");
        var (stranger, _) = await Frames.ConnectAsync(h.Agents, "zenith", requestUuid: "h-2");
        var minted = h.Channels.MintForContainerApp("fx-trader", "inst-1", BusChannel, "demo.fx.quote");
        h.Channels.BindHolder(minted.Key, holder, null);

        h.Channels.Route(stranger, Decode(ListenerFrame(PrivateChannelMessageTypes.OnAddContextListener, minted.Channel.Id, null)));

        Assert.Empty(h.Bus.ListenerCounts(BusChannel));
    }

    // --- data ----------------------------------------------------------------

    [Fact]
    public async Task Each_published_datum_is_repeated_once_per_listening_holder_and_carries_the_declared_type()
    {
        using var h = Build();
        RegisterStreamingApp(h.Registry);
        var (listening, listeningChannel) = await Frames.ConnectAsync(h.Agents, "acme", requestUuid: "h-1");
        var (silent, silentChannel) = await Frames.ConnectAsync(h.Agents, "zenith", requestUuid: "h-2");
        var a = h.Channels.MintForContainerApp("fx-trader", "inst-1", BusChannel, "demo.fx.quote");
        var b = h.Channels.MintForContainerApp("fx-trader", "inst-1", BusChannel, "demo.fx.quote");
        h.Channels.BindHolder(a.Key, listening, new AppIdentifier { AppId = "acme-chart", InstanceId = "chart-1" });
        h.Channels.BindHolder(b.Key, silent, HolderApp);
        h.Channels.Route(listening, Decode(ListenerFrame(PrivateChannelMessageTypes.OnAddContextListener, a.Channel.Id, "demo.fx.quote")));

        await h.Bus.AppPublishesAsync(BusChannel, """{"pair":"EURUSD","mid":1.0842}""");

        var frame = await listeningChannel.WaitForFrameAsync(PrivateChannelMessageTypes.Broadcast);
        var payload = frame.GetProperty("payload");
        Assert.Equal(a.Channel.Id, payload.GetProperty("channelId").GetString());
        // An app publishes domain data; the `X` of `channel<X>` is stamped on so the frame is a
        // context and a holder's typed addContextListener matches.
        Assert.Equal("demo.fx.quote", payload.GetProperty("context").GetProperty("type").GetString());
        Assert.Equal("EURUSD", payload.GetProperty("context").GetProperty("pair").GetString());
        // Repeated with a full destination, per ref/PrivateChannel.broadcast.
        Assert.Equal("chart-1", frame.GetProperty("meta").GetProperty("destination").GetProperty("instanceId").GetString());
        // …and the holder that never listened gets nothing.
        Assert.Empty(silentChannel.SentOfType(PrivateChannelMessageTypes.Broadcast));
    }

    [Fact]
    public async Task A_datum_that_names_its_own_context_type_keeps_it()
    {
        using var h = Build();
        RegisterStreamingApp(h.Registry);
        var (session, channel) = await Frames.ConnectAsync(h.Agents, "acme");
        var minted = h.Channels.MintForContainerApp("fx-trader", "inst-1", BusChannel, "demo.fx.quote");
        h.Channels.BindHolder(minted.Key, session, HolderApp);
        h.Channels.Route(session, Decode(ListenerFrame(PrivateChannelMessageTypes.OnAddContextListener, minted.Channel.Id, null)));

        await h.Bus.AppPublishesAsync(BusChannel, """{"type":"fdc3.instrument","id":{"ticker":"AAPL"}}""");

        var frame = await channel.WaitForFrameAsync(PrivateChannelMessageTypes.Broadcast);
        Assert.Equal("fdc3.instrument", frame.GetProperty("payload").GetProperty("context").GetProperty("type").GetString());
    }

    // --- teardown ------------------------------------------------------------

    [Fact]
    public async Task A_holder_disconnect_drops_its_demand_and_forgets_the_channel()
    {
        // The spec's retention rule: the tracked holder "MUST be retained until the receiving
        // application sends a `disconnect` message, after which it can be discarded."
        using var h = Build();
        RegisterStreamingApp(h.Registry);
        var (session, channel) = await Frames.ConnectAsync(h.Agents, "acme");
        var minted = h.Channels.MintForContainerApp("fx-trader", "inst-1", BusChannel, "demo.fx.quote");
        h.Channels.BindHolder(minted.Key, session, HolderApp);
        h.Channels.Route(session, Decode(ListenerFrame(PrivateChannelMessageTypes.OnAddContextListener, minted.Channel.Id, null)));

        h.Channels.Route(session, Decode(DisconnectFrame(minted.Channel.Id)));

        Assert.Equal(0, h.Bus.ListenerCounts(BusChannel)[^1]);
        // Discarded: a frame quoting the id no longer routes at all.
        Assert.False(h.Channels.Route(session, Decode(ListenerFrame(PrivateChannelMessageTypes.OnAddContextListener, minted.Channel.Id, null))));
        // …and nothing more is published for it.
        await h.Bus.AppPublishesAsync(BusChannel, """{"pair":"EURUSD"}""");
        Assert.Empty(channel.SentOfType(PrivateChannelMessageTypes.Broadcast));
    }

    [Fact]
    public async Task A_holders_socket_closing_releases_the_stream_without_waiting_for_a_timeout()
    {
        // The failure mode this whole class exists to prevent: a consumer that vanishes without
        // saying goodbye leaving a container producer running for nobody. The socket closing is the
        // signal, so the release is deterministic rather than a stream falling quiet for N seconds.
        using var h = Build();
        RegisterStreamingApp(h.Registry);
        var (session, _) = await Frames.ConnectAsync(h.Agents, "acme");
        var minted = h.Channels.MintForContainerApp("fx-trader", "inst-1", BusChannel, "demo.fx.quote");
        h.Channels.BindHolder(minted.Key, session, HolderApp);
        h.Channels.Route(session, Decode(ListenerFrame(PrivateChannelMessageTypes.OnAddContextListener, minted.Channel.Id, null)));
        Assert.Equal(1, h.Bus.ListenerCounts(BusChannel)[^1]);

        await h.Agents.RemoveAsync(session, AgentCloseReason.Unresponsive, "socket closed", CancellationToken.None);

        Assert.Equal(0, h.Bus.ListenerCounts(BusChannel)[^1]);
    }

    [Fact]
    public async Task The_providing_app_going_away_disconnects_every_holder()
    {
        // The other end of the same problem: a holder waiting on a stream whose producer has been
        // evicted learns from a message, not from data merely stopping. Driven off the registry's
        // level, so a missed lifecycle event cannot leave a channel pointing at a dead instance.
        using var h = Build();
        RegisterStreamingApp(h.Registry);
        var (session, channel) = await Frames.ConnectAsync(h.Agents, "acme");
        var minted = h.Channels.MintForContainerApp("fx-trader", "inst-1", BusChannel, "demo.fx.quote");
        h.Channels.BindHolder(minted.Key, session, HolderApp);
        h.Channels.Route(session, Decode(ListenerFrame(PrivateChannelMessageTypes.OnAddContextListener, minted.Channel.Id, null)));

        h.Registry.Unregister("fx-trader", "inst-1");

        var goodbye = await channel.WaitForFrameAsync(PrivateChannelMessageTypes.OnDisconnect);
        Assert.Equal(minted.Channel.Id, goodbye.GetProperty("payload").GetProperty("channelId").GetString());
        Assert.Equal("openfin-container", goodbye.GetProperty("meta").GetProperty("source").GetProperty("desktopAgent").GetString());
    }

    /// <summary>
    /// A second window of the same app is not the first window going away. Only one instance per app
    /// is VISIBLE on the surface, but a channel is the creating instance's, and it lives exactly as
    /// long as that instance does.
    /// </summary>
    [Fact]
    public async Task A_second_window_of_the_app_does_not_close_the_first_windows_channels()
    {
        using var h = Build();
        RegisterStreamingApp(h.Registry, "inst-1");
        var (session, channel) = await Frames.ConnectAsync(h.Agents, "acme");
        var minted = h.Channels.MintForContainerApp("fx-trader", "inst-1", BusChannel, "demo.fx.quote");
        h.Channels.BindHolder(minted.Key, session, HolderApp);

        RegisterStreamingApp(h.Registry, "inst-2"); // a second window of fx-trader opens

        // Synchronous evidence the channel still exists: the registry still routes its frames. (A
        // goodbye frame travels through the session's asynchronous pump, so "none sent yet" would
        // prove nothing.)
        Assert.True(h.Channels.Route(session, Decode(ListenerFrame(PrivateChannelMessageTypes.OnAddContextListener, minted.Channel.Id, null))));

        h.Registry.Unregister("fx-trader", "inst-1"); // the first window closes: now its channel goes
        var goodbye = await channel.WaitForFrameAsync(PrivateChannelMessageTypes.OnDisconnect);
        Assert.Equal(minted.Channel.Id, goodbye.GetProperty("payload").GetProperty("channelId").GetString());
    }

    // --- agent-created channels (the relay direction) ------------------------

    [Fact]
    public async Task A_holders_listener_event_is_relayed_to_the_creating_agent_with_the_bridges_own_source_stamp()
    {
        // Both ends are sockets, so the bridge is a relay: "Broadcasts and event messages should be
        // addressed to the Desktop Agent that created the channel." The source stamp is the
        // bridge's, not the sender's claim — the anti-impersonation rule applied to channel traffic.
        using var h = Build();
        var (creator, creatorChannel) = await Frames.ConnectAsync(h.Agents, "zenith", requestUuid: "h-1");
        var (holder, _) = await Frames.ConnectAsync(h.Agents, "acme", requestUuid: "h-2");
        var remote = h.Channels.RecordAgentCreated("pc-remote", "zenith", RemoteCreatorApp);
        h.Channels.BindHolder(remote, holder, new AppIdentifier { AppId = "acme-chart", InstanceId = "chart-1" });

        h.Channels.Route(holder, Decode(ListenerFrame(PrivateChannelMessageTypes.OnAddContextListener, "pc-remote", "fdc3.instrument")));

        var relayed = await creatorChannel.WaitForFrameAsync(PrivateChannelMessageTypes.OnAddContextListener);
        Assert.Equal("pc-remote", relayed.GetProperty("payload").GetProperty("channelId").GetString());
        Assert.Equal("acme", relayed.GetProperty("meta").GetProperty("source").GetProperty("desktopAgent").GetString());
        Assert.Equal("chart-1", relayed.GetProperty("meta").GetProperty("source").GetProperty("instanceId").GetString());
        _ = creator;
    }

    /// <summary>
    /// The other half of "knowing an id is not being given it", and the half that used to leak.
    /// <see cref="An_agent_that_does_not_hold_a_channel_cannot_move_its_demand"/> pins the DEMAND
    /// effect; this pins the VISIBLE one. The holder check lived inside SetDemand, so a stranger's
    /// frame was refused for demand and then relayed to the creating agent anyway on the next line —
    /// correctly stamped by the bridge with the stranger's own identity, which made it look like a
    /// genuine subscriber to every handler the creator had registered.
    ///
    /// A Theory over all three lifecycle frames plus an inward broadcast, because the leak was one
    /// unguarded call shared by all four paths: fixing the one that was noticed would have left the
    /// rest.
    /// </summary>
    [Theory]
    [InlineData(PrivateChannelMessageTypes.OnAddContextListener)]
    [InlineData(PrivateChannelMessageTypes.OnUnsubscribe)]
    [InlineData(PrivateChannelMessageTypes.OnDisconnect)]
    [InlineData(PrivateChannelMessageTypes.Broadcast)]
    public async Task A_stranger_cannot_inject_channel_traffic_into_someone_elses_channel(string type)
    {
        using var h = Build();
        var (creator, creatorChannel) = await Frames.ConnectAsync(h.Agents, "zenith", requestUuid: "h-1");
        var (holder, _) = await Frames.ConnectAsync(h.Agents, "acme", requestUuid: "h-2");
        var (stranger, _) = await Frames.ConnectAsync(h.Agents, "meridian", requestUuid: "h-3");
        var remote = h.Channels.RecordAgentCreated("pc-remote", "zenith", RemoteCreatorApp);
        h.Channels.BindHolder(remote, holder, new AppIdentifier { AppId = "acme-chart", InstanceId = "chart-1" });

        var frame = type == PrivateChannelMessageTypes.Broadcast
            ? Frames.Utf8("""
                { "type": "PrivateChannel.broadcast",
                  "payload": { "channelId": "pc-remote", "context": { "type": "demo.fx.quote", "pair": "EURUSD" } },
                  "meta": { "requestUuid": "r-1", "timestamp": "2026-07-30T10:00:00.000Z" } }
                """)
            : type == PrivateChannelMessageTypes.OnDisconnect
                ? DisconnectFrame("pc-remote")
                : ListenerFrame(type, "pc-remote", "fdc3.instrument");

        Assert.False(h.Channels.Route(stranger, Decode(frame)));

        // A barrier, not a wait-for-nothing: the genuine holder's own event must still arrive, and
        // its arrival proves the stranger's frame ahead of it produced nothing rather than being
        // merely slower than the assertion.
        h.Channels.Route(holder, Decode(ListenerFrame(PrivateChannelMessageTypes.OnAddContextListener, "pc-remote", "fdc3.instrument")));
        var relayed = await creatorChannel.WaitForFrameAsync(PrivateChannelMessageTypes.OnAddContextListener);
        Assert.Equal("acme", relayed.GetProperty("meta").GetProperty("source").GetProperty("desktopAgent").GetString());

        // Nothing the creator received was ever attributed to the stranger.
        Assert.DoesNotContain(creatorChannel.Sent, f =>
            f.TryGetProperty("meta", out var meta)
            && meta.TryGetProperty("source", out var src)
            && src.TryGetProperty("desktopAgent", out var agent)
            && agent.GetString() == "meridian");
        _ = creator;
    }

    /// <summary>
    /// Two agents minting the SAME id, which FDC3 permits: a channel id is required to be unique
    /// only *within* the agent that mints it (`Channel` is `{id, type}` with no owner field), and
    /// agent names are the bridge's own and unique desktop-wide — so the pair is unique exactly
    /// where the id is not.
    ///
    /// Keyed on the id alone, the second `RecordAgentCreated` **overwrote** the first, and neither
    /// agent had done anything wrong: the first creator's channel vanished from the bridge and its
    /// holder's frames went to the second creator, or nowhere.
    ///
    /// The assertion is that each creator sees its own holder's event and only its own. That is
    /// stronger than "both entries exist", because it exercises the routing rather than the table.
    /// </summary>
    [Fact]
    public async Task Two_agents_minting_the_same_channel_id_do_not_collide()
    {
        using var h = Build();
        var (alphaCreator, alphaChannel) = await Frames.ConnectAsync(h.Agents, "alpha", requestUuid: "h-1");
        var (betaCreator, betaChannel) = await Frames.ConnectAsync(h.Agents, "beta", requestUuid: "h-2");
        var (alphaHolder, _) = await Frames.ConnectAsync(h.Agents, "acme", requestUuid: "h-3");
        var (betaHolder, _) = await Frames.ConnectAsync(h.Agents, "zenith", requestUuid: "h-4");

        // The same id, from two different agents. Nobody is misbehaving.
        var fromAlpha = h.Channels.RecordAgentCreated("quotes-1", "alpha", new AppIdentifier { AppId = "alpha-quotes", InstanceId = "aq-1" });
        var fromBeta = h.Channels.RecordAgentCreated("quotes-1", "beta", new AppIdentifier { AppId = "beta-quotes", InstanceId = "bq-1" });
        h.Channels.BindHolder(fromAlpha, alphaHolder, new AppIdentifier { AppId = "acme-chart", InstanceId = "chart-1" });
        h.Channels.BindHolder(fromBeta, betaHolder, new AppIdentifier { AppId = "zenith-chart", InstanceId = "chart-2" });

        h.Channels.Route(alphaHolder, Decode(ListenerFrame(PrivateChannelMessageTypes.OnAddContextListener, "quotes-1", null)));
        h.Channels.Route(betaHolder, Decode(ListenerFrame(PrivateChannelMessageTypes.OnAddContextListener, "quotes-1", null)));

        // Each creator heard from its OWN holder. A holder cannot name the creating agent — it has
        // one id and no field to qualify it — so this resolves through the holder's own holdings,
        // which is the only other fact the frame carries.
        var atAlpha = await alphaChannel.WaitForFrameAsync(PrivateChannelMessageTypes.OnAddContextListener);
        Assert.Equal("acme", atAlpha.GetProperty("meta").GetProperty("source").GetProperty("desktopAgent").GetString());
        var atBeta = await betaChannel.WaitForFrameAsync(PrivateChannelMessageTypes.OnAddContextListener);
        Assert.Equal("zenith", atBeta.GetProperty("meta").GetProperty("source").GetProperty("desktopAgent").GetString());

        // And only from its own: one event each, not one creator seeing both.
        Assert.Single(alphaChannel.SentOfType(PrivateChannelMessageTypes.OnAddContextListener));
        Assert.Single(betaChannel.SentOfType(PrivateChannelMessageTypes.OnAddContextListener));
        _ = (alphaCreator, betaCreator);
    }

    /// <summary>
    /// The residual the pair key cannot remove, pinned so nobody later "fixes" it by guessing. A
    /// holder handed the same id by TWO creators has one id and no field to say whose — the
    /// ambiguity is the STANDARD's, not the bridge's, and the holder could not express the
    /// distinction even if the bridge tracked it perfectly. Refusing is the only honest option:
    /// picking one would drive a stranger's producer half the time.
    ///
    /// The container leg is immune and the contrast is the point — `fdc3.remote.channelEvent` is our
    /// own shape and carries `desktopAgent`, which is exactly the field bridging lacks.
    /// </summary>
    [Fact]
    public async Task A_holder_of_two_same_id_channels_cannot_address_either()
    {
        using var h = Build();
        var (_, alphaChannel) = await Frames.ConnectAsync(h.Agents, "alpha", requestUuid: "h-1");
        var (_, betaChannel) = await Frames.ConnectAsync(h.Agents, "beta", requestUuid: "h-2");
        var (holder, _) = await Frames.ConnectAsync(h.Agents, "acme", requestUuid: "h-3");

        h.Channels.BindHolder(h.Channels.RecordAgentCreated("quotes-1", "alpha", new AppIdentifier { AppId = "alpha-quotes", InstanceId = "aq-1" }), holder, null);
        h.Channels.BindHolder(h.Channels.RecordAgentCreated("quotes-1", "beta", new AppIdentifier { AppId = "beta-quotes", InstanceId = "bq-1" }), holder, null);

        Assert.False(h.Channels.Route(holder, Decode(ListenerFrame(PrivateChannelMessageTypes.OnAddContextListener, "quotes-1", null))));

        Assert.Empty(alphaChannel.SentOfType(PrivateChannelMessageTypes.OnAddContextListener));
        Assert.Empty(betaChannel.SentOfType(PrivateChannelMessageTypes.OnAddContextListener));
    }

    /// <summary>
    /// The regression the standing gate could plausibly have caused: a channel's CREATOR is not one
    /// of its holders, so a gate written as "holders only" would silently stop every agent-created
    /// stream at its source.
    /// </summary>
    [Fact]
    public async Task The_standing_gate_does_not_refuse_the_creators_own_outward_broadcast()
    {
        using var h = Build();
        var (creator, _) = await Frames.ConnectAsync(h.Agents, "zenith", requestUuid: "h-1");
        var (holder, holderChannel) = await Frames.ConnectAsync(h.Agents, "acme", requestUuid: "h-2");
        var remote = h.Channels.RecordAgentCreated("pc-remote", "zenith", RemoteCreatorApp);
        h.Channels.BindHolder(remote, holder, HolderApp);
        h.Channels.Route(holder, Decode(ListenerFrame(PrivateChannelMessageTypes.OnAddContextListener, "pc-remote", null)));

        Assert.True(h.Channels.Route(creator, Decode(CreatorBroadcast("pc-remote", """{ "type": "demo.fx.quote", "pair": "EURUSD" }"""))));

        var repeated = await holderChannel.WaitForFrameAsync(PrivateChannelMessageTypes.Broadcast);
        Assert.Equal("EURUSD", repeated.GetProperty("payload").GetProperty("context").GetProperty("pair").GetString());
    }

    [Fact]
    public async Task A_broadcast_on_a_container_created_channel_is_refused_because_result_channels_are_one_way()
    {
        // A container result channel streams creator → holder. Publishing a holder's broadcast onto
        // the app's bus channel would announce it as producer data to everything else reading that
        // channel, so it is dropped where it can be logged rather than laundered.
        using var h = Build();
        RegisterStreamingApp(h.Registry);
        var (session, _) = await Frames.ConnectAsync(h.Agents, "acme");
        var minted = h.Channels.MintForContainerApp("fx-trader", "inst-1", BusChannel, "demo.fx.quote");
        h.Channels.BindHolder(minted.Key, session, HolderApp);

        var routed = h.Channels.Route(session, Decode(Frames.Utf8($$"""
        {
          "type": "PrivateChannel.broadcast",
          "payload": { "channelId": "{{minted.Channel.Id}}", "context": { "type": "demo.fx.quote", "pair": "EURUSD" } },
          "meta": { "requestUuid": "r-9", "timestamp": "2026-07-29T10:00:00.000Z" }
        }
        """)));

        Assert.False(routed);
        lock (h.Bus.Published) Assert.DoesNotContain(h.Bus.Published, p => p.Payload is ChannelDataMessage);
    }

    [Fact]
    public async Task The_creating_agent_disconnecting_tells_every_holder_the_channel_is_over()
    {
        using var h = Build();
        var (creator, _) = await Frames.ConnectAsync(h.Agents, "zenith", requestUuid: "h-1");
        var (holder, holderChannel) = await Frames.ConnectAsync(h.Agents, "acme", requestUuid: "h-2");
        var remote = h.Channels.RecordAgentCreated("pc-remote", "zenith", RemoteCreatorApp);
        h.Channels.BindHolder(remote, holder, HolderApp);

        await h.Agents.RemoveAsync(creator, AgentCloseReason.Unresponsive, "socket closed", CancellationToken.None);

        var goodbye = await holderChannel.WaitForFrameAsync(PrivateChannelMessageTypes.OnDisconnect);
        Assert.Equal("pc-remote", goodbye.GetProperty("payload").GetProperty("channelId").GetString());
    }

    [Fact]
    public async Task An_unknown_channel_id_is_dropped_rather_than_answered()
    {
        // Every PrivateChannel exchange is "Request only" — there is no response frame in which to
        // report an unroutable one, so the honest outcome is a dropped frame and a log line.
        using var h = Build();
        var (session, _) = await Frames.ConnectAsync(h.Agents, "acme");

        Assert.False(h.Channels.Route(session, Decode(DisconnectFrame("pc-never-existed"))));
    }

    // --- a remote agent's channel, held by the CONTAINER ----------------------
    //
    // The fourth direction. The creator is a socket and the holder is the container, so the traffic
    // crosses two dialects: the spec's PrivateChannel.* frames northbound, and our own
    // `platform/fdc3/remote/channel` southbound.

    private static ReadOnlyMemory<byte> CreatorBroadcast(string channelId, string json, string? destinationAgent = null) =>
        Frames.Utf8($$"""
        {
          "type": "PrivateChannel.broadcast",
          "payload": { "channelId": "{{channelId}}", "context": {{json}} },
          "meta": {
            "requestUuid": "b-1",
            "timestamp": "2026-07-29T10:00:00.000Z",
            "source": { "appId": "zenith-pricer", "instanceId": "p-1", "desktopAgent": "zenith" }
            {{(destinationAgent is null ? "" : $$""", "destination": { "appId": "acme-chart", "instanceId": "chart-1", "desktopAgent": "{{destinationAgent}}" }""")}}
          }
        }
        """);

    private static RemoteChannelEventRequest ContainerEvent(string channelId, string agent, string @event, string? contextType = null) =>
        new() { Event = @event, ChannelId = channelId, DesktopAgent = agent, ContextType = contextType };

    /// <summary>Everything the bridge pushed inward on the container's result-channel topic, in order.</summary>
    private static IReadOnlyList<object?> Inbound(FakeBus bus)
    {
        lock (bus.Published)
        {
            return [.. bus.Published.Where(p => p.Topic == Fdc3RemoteTopics.RemoteChannel).Select(p => p.Payload)];
        }
    }

    [Fact]
    public async Task The_containers_listener_event_reaches_the_creating_agent_stamped_as_the_container()
    {
        // The container is a holder like any other; what differs is only how it is addressed. Its
        // source stamp is the bridge's own container agent name, which is permanently reserved, so a
        // creating agent can trust it the same way it trusts a peer's.
        using var h = Build();
        var (_, creatorChannel) = await Frames.ConnectAsync(h.Agents, "zenith");
        var remote = h.Channels.RecordAgentCreated("pc-remote", "zenith", RemoteCreatorApp);
        h.Channels.BindContainerHolder(remote, new AppIdentifier { AppId = "fx-trader", InstanceId = "inst-1" });

        var ack = h.Channels.RouteFromContainer(
            ContainerEvent("pc-remote", "zenith", RemoteChannelEvents.AddContextListener, "demo.fx.quote"));

        Assert.True(ack.Accepted);
        var relayed = await creatorChannel.WaitForFrameAsync(PrivateChannelMessageTypes.OnAddContextListener);
        Assert.Equal("pc-remote", relayed.GetProperty("payload").GetProperty("channelId").GetString());
        Assert.Equal("demo.fx.quote", relayed.GetProperty("payload").GetProperty("contextType").GetString());
        Assert.Equal("openfin-container", relayed.GetProperty("meta").GetProperty("source").GetProperty("desktopAgent").GetString());
        Assert.Equal("inst-1", relayed.GetProperty("meta").GetProperty("source").GetProperty("instanceId").GetString());
    }

    [Fact]
    public async Task An_untyped_container_listener_relays_an_explicit_null_contextType()
    {
        // Required-and-nullable: omitting the member emits a frame a conforming agent rejects, so the
        // null has to survive the trip through our own message shape.
        using var h = Build();
        var (_, creatorChannel) = await Frames.ConnectAsync(h.Agents, "zenith");
        var remote = h.Channels.RecordAgentCreated("pc-remote", "zenith", RemoteCreatorApp);
        h.Channels.BindContainerHolder(remote, ContainerHolderApp);

        h.Channels.RouteFromContainer(ContainerEvent("pc-remote", "zenith", RemoteChannelEvents.AddContextListener));

        var relayed = await creatorChannel.WaitForFrameAsync(PrivateChannelMessageTypes.OnAddContextListener);
        Assert.Equal(JsonValueKind.Null, relayed.GetProperty("payload").GetProperty("contextType").ValueKind);
    }

    [Fact]
    public async Task The_creating_agents_broadcast_is_pushed_to_the_container_once_it_is_listening()
    {
        using var h = Build();
        var (creator, _) = await Frames.ConnectAsync(h.Agents, "zenith");
        var remote = h.Channels.RecordAgentCreated("pc-remote", "zenith", RemoteCreatorApp);
        h.Channels.BindContainerHolder(remote, new AppIdentifier { AppId = "fx-trader", InstanceId = "inst-1" });

        // Handed over but not listening: demand begins at the LISTENER on this plane too, so nothing
        // is pushed and a desk that takes the channel and ignores it costs the remote producer nothing.
        h.Channels.Route(creator, Decode(CreatorBroadcast("pc-remote", """{ "type": "demo.fx.quote", "pair": "EURUSD" }""")));
        Assert.Empty(Inbound(h.Bus));

        h.Channels.RouteFromContainer(ContainerEvent("pc-remote", "zenith", RemoteChannelEvents.AddContextListener, "demo.fx.quote"));
        h.Channels.Route(creator, Decode(CreatorBroadcast("pc-remote", """{ "type": "demo.fx.quote", "pair": "EURUSD" }""")));

        var push = Assert.IsType<RemoteChannelBroadcastMessage>(Assert.Single(Inbound(h.Bus)));
        Assert.Equal("pc-remote", push.ChannelId);
        // The creating agent rides along: a channel id is only unique within its creator, so the pair
        // is what the kernel keys its proxy on.
        Assert.Equal("zenith", push.DesktopAgent);
        Assert.Equal("EURUSD", push.Context.GetProperty("pair").GetString());
    }

    [Fact]
    public async Task A_creators_broadcast_addressed_to_one_listener_reaches_only_that_listener()
    {
        // The spec lets a creating agent do the per-listener expansion itself ("repeated back to the
        // bridge, once for each listener with the destination set as a full `AppIdentifier`"), so a
        // destination narrows the repeat instead of being ignored.
        using var h = Build();
        var (creator, _) = await Frames.ConnectAsync(h.Agents, "zenith", requestUuid: "h-1");
        var (peer, peerChannel) = await Frames.ConnectAsync(h.Agents, "acme", requestUuid: "h-2");
        var remote = h.Channels.RecordAgentCreated("pc-remote", "zenith", RemoteCreatorApp);
        h.Channels.BindContainerHolder(remote, ContainerHolderApp);
        h.Channels.BindHolder(remote, peer, HolderApp);
        h.Channels.RouteFromContainer(ContainerEvent("pc-remote", "zenith", RemoteChannelEvents.AddContextListener));
        h.Channels.Route(peer, Decode(ListenerFrame(PrivateChannelMessageTypes.OnAddContextListener, "pc-remote", null)));

        h.Channels.Route(creator, Decode(CreatorBroadcast("pc-remote", """{ "type": "demo.fx.quote" }""", destinationAgent: "acme")));

        Assert.Empty(Inbound(h.Bus));
        var repeated = await peerChannel.WaitForFrameAsync(PrivateChannelMessageTypes.Broadcast);
        Assert.Equal("pc-remote", repeated.GetProperty("payload").GetProperty("channelId").GetString());
    }

    [Fact]
    public async Task The_containers_disconnect_tells_the_creator_and_discards_the_channel()
    {
        using var h = Build();
        var (_, creatorChannel) = await Frames.ConnectAsync(h.Agents, "zenith");
        var remote = h.Channels.RecordAgentCreated("pc-remote", "zenith", RemoteCreatorApp);
        h.Channels.BindContainerHolder(remote, ContainerHolderApp);
        h.Channels.RouteFromContainer(ContainerEvent("pc-remote", "zenith", RemoteChannelEvents.AddContextListener));

        Assert.True(h.Channels.RouteFromContainer(ContainerEvent("pc-remote", "zenith", RemoteChannelEvents.Disconnect)).Accepted);

        await creatorChannel.WaitForFrameAsync(PrivateChannelMessageTypes.OnDisconnect);
        // The spec's retention rule ends here: "retained until the receiving application sends a
        // `disconnect` message, after which it can be discarded" — and the last holder out takes the
        // channel with it, so a later frame no longer resolves.
        var after = h.Channels.RouteFromContainer(ContainerEvent("pc-remote", "zenith", RemoteChannelEvents.AddContextListener));
        Assert.False(after.Accepted);
    }

    [Fact]
    public async Task The_creating_agent_disconnecting_pushes_a_closed_to_the_container()
    {
        // Nothing may strand a consumer on a dead producer: the container learns from a MESSAGE, not
        // from broadcasts merely stopping, exactly as a socket holder gets PrivateChannel.onDisconnect.
        using var h = Build();
        var (creator, _) = await Frames.ConnectAsync(h.Agents, "zenith");
        var remote = h.Channels.RecordAgentCreated("pc-remote", "zenith", RemoteCreatorApp);
        h.Channels.BindContainerHolder(remote, ContainerHolderApp);

        await h.Agents.RemoveAsync(creator, AgentCloseReason.Unresponsive, "socket closed", CancellationToken.None);

        var closed = Assert.IsType<RemoteChannelClosedMessage>(Assert.Single(Inbound(h.Bus)));
        Assert.Equal("pc-remote", closed.ChannelId);
        Assert.Equal("zenith", closed.DesktopAgent);
    }

    [Fact]
    public async Task The_bridge_shutting_down_tells_a_container_holder_the_channel_is_over()
    {
        // The bridge IS the relay for a remote agent's channel, so its own shutdown ends every one of
        // them. Saying so while the bus seat is still up is the graceful half; the ungraceful half is
        // the kernel noticing the link came back.
        var h = Build();
        var (_, _) = await Frames.ConnectAsync(h.Agents, "zenith");
        var remote = h.Channels.RecordAgentCreated("pc-remote", "zenith", RemoteCreatorApp);
        h.Channels.BindContainerHolder(remote, ContainerHolderApp);

        h.Channels.Dispose();

        var closed = Assert.IsType<RemoteChannelClosedMessage>(Assert.Single(Inbound(h.Bus)));
        Assert.Equal("pc-remote", closed.ChannelId);
    }

    [Fact]
    public async Task A_container_event_naming_an_agent_that_did_not_create_the_channel_is_refused()
    {
        // The check the spec's own frames cannot make: an id is minted by its creator, so it is unique
        // only within that agent. Refusing here is what stops a frame reaching the wrong producer.
        using var h = Build();
        await Frames.ConnectAsync(h.Agents, "zenith");
        var remote = h.Channels.RecordAgentCreated("pc-remote", "zenith", RemoteCreatorApp);
        h.Channels.BindContainerHolder(remote, ContainerHolderApp);

        var ack = h.Channels.RouteFromContainer(
            ContainerEvent("pc-remote", "acme", RemoteChannelEvents.AddContextListener));

        Assert.False(ack.Accepted);
        Assert.Contains("acme", ack.Reason);
    }

    [Fact]
    public void An_unknown_channel_is_ANSWERED_rather_than_dropped_on_the_container_link()
    {
        // The whole reason this leg's shape is ours: a "Request only" socket exchange has nowhere to
        // report an unroutable frame, and this one does — so the kernel retires its proxy instead of
        // feeding a desk a stream with no producer.
        using var h = Build();

        var ack = h.Channels.RouteFromContainer(
            ContainerEvent("pc-never-existed", "zenith", RemoteChannelEvents.AddContextListener));

        Assert.False(ack.Accepted);
        Assert.Contains("pc-never-existed", ack.Reason);
    }

    [Fact]
    public async Task A_container_event_for_a_channel_the_container_does_not_hold_is_refused()
    {
        // Knowing a per-raise channel id is not being given it — the same privacy property the socket
        // path enforces for an agent that never received the channel.
        using var h = Build();
        await Frames.ConnectAsync(h.Agents, "zenith");
        var remote = h.Channels.RecordAgentCreated("pc-remote", "zenith", RemoteCreatorApp);

        var ack = h.Channels.RouteFromContainer(
            ContainerEvent("pc-remote", "zenith", RemoteChannelEvents.AddContextListener));

        Assert.False(ack.Accepted);
    }

    private static BridgingFrame Decode(ReadOnlyMemory<byte> frame)
    {
        var decoded = BridgingFrameCodec.Decode(frame.Span);
        Assert.True(decoded.IsOk, decoded.Reason);
        return decoded.Frame!;
    }
}
