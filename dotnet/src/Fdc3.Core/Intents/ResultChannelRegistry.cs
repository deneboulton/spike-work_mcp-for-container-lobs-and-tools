using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using Fdc3.Core.Connection;
using Fdc3.Core.Protocol;
using Microsoft.Extensions.Logging;
using Platform.Core.Bus;
using Platform.Core.Protocol;
using Platform.Core.Registry;

namespace Fdc3.Core.Intents;

// ============================================================================
// ResultChannelRegistry — the state FDC3 obliges a bridge to keep for a PrivateChannel handed
// back as an IntentResult, and the translation between the two planes it can live on.
//
// The spec's requirement is explicit, and it is a requirement about STATE rather than about a
// message (agent-bridging/spec.md, "PrivateChannels"):
//
//   "For applications receiving a private channel as an `IntentResult`, the `AppIdentifier` with
//   `desktopAgent` field MUST be tracked against the private channel's id. This data MUST be
//   retained until the receiving application sends a `disconnect` message, after which it can be
//   discarded."
//
// It has to be bridge-side because a Channel on the wire is `{ id, type }` and
// `additionalProperties: false` (api.schema.json#/definitions/Channel) — there is nowhere on the
// frame to carry who owns the channel, so the id is the whole handle and the bridge is the only
// party that can resolve it.
//
// WHAT THIS TRANSLATES. A result channel has a creator and zero or more holders, and each end can
// be on either of two planes:
//
//   creator = a CONTAINER APP. The channel is the app's own platform-bus channel, named on the
//   intent binding (`ToolBinding.ResultChannelId`) and hosted with the same demand-driven producer
//   contract a channel-backed resource uses. So the translation is: a holder's
//   PrivateChannel.onAddContextListener becomes +1 on `channel.listeners`, onUnsubscribe/onDisconnect
//   becomes −1, and each `channel.data` the app publishes becomes one PrivateChannel.broadcast per
//   listening holder. Nothing new is asked of the app: 0→1 starts its producer and →0 stops it,
//   exactly as an MCP subscribe would.
//
//   creator = another connected AGENT. Then both ends are sockets and the bridge is a relay: a
//   frame goes to the creating agent, and that agent's broadcasts come back and are repeated to
//   each holder. No demand translation exists or is needed — the creating agent is a Desktop Agent
//   and manages its own producer.
//
// WHY ONE CLASS FOR BOTH. The routing rule is one rule ("addressed to the Desktop Agent that
// created the channel, which will route it to the relevant application and any other listeners"),
// and the only difference between the two creators is what "the Desktop Agent that created it"
// resolves to — a socket, or the container's process-local twin. Splitting it would duplicate the
// lifecycle bookkeeping, which is the part that leaks if it is wrong.
//
// A result channel is ONE-WAY (creator → holder), and that is a deliberate scope line rather than
// an oversight: the demo case, and the case the spec's own example shows, is a stream of quotes
// flowing out of the app that minted the channel. A holder broadcasting INTO a container-created
// channel is refused with a log line rather than published onto the app's bus channel, because
// that channel's `channel.data` means "the producer produced" to every other reader of it,
// including the resource cache. Recorded in docs/FDC3-COVERAGE.md.
// ============================================================================

/// <summary>Who created a result channel, and therefore where its traffic is addressed.</summary>
public abstract record ResultChannelCreator
{
    private ResultChannelCreator() { }

    /// <summary>
    /// A container app, streaming over its own platform-bus channel. <paramref name="ContextType"/>
    /// is the <c>X</c> of a <c>channel&lt;X&gt;</c> declaration, stamped onto a broadcast datum
    /// that carries no <c>type</c> of its own.
    /// </summary>
    public sealed record ContainerApp(string AppId, string InstanceId, string BusChannelId, string? ContextType)
        : ResultChannelCreator;

    /// <summary>Another connected Desktop Agent, addressed down its socket.</summary>
    public sealed record Agent(string DesktopAgent) : ResultChannelCreator;
}

/// <summary>
/// The bridge's PrivateChannel bookkeeping and routing. Disposable because a container-created
/// channel holds a bus subscription per channel and a registry event handler — both of which
/// outlive any single raise and neither of which anyone else would release.
/// </summary>
public interface IResultChannelRegistry : IDisposable
{
    /// <summary>
    /// Mint the Channel a container app's raise answers with: a fresh, per-raise PrivateChannel id
    /// over the app's hosted bus channel. Per-raise rather than per-channel so that two consumers
    /// of the same stream are genuinely private to each other — one holder's <c>disconnect</c> can
    /// never tear down another's, which a shared id would make unavoidable.
    /// </summary>
    Fdc3Channel MintForContainerApp(string appId, string instanceId, string busChannelId, string? contextType);

    /// <summary>
    /// Record a channel that a REMOTE agent's handler created, seen on a result this bridge is
    /// relaying. Called before the result reaches the holder, so the first frame the holder sends
    /// back already resolves.
    /// </summary>
    void RecordAgentCreated(string channelId, string creatorAgent);

    /// <summary>
    /// Note that <paramref name="holder"/> has been handed this channel as an intent result — the
    /// spec's "MUST be tracked against the private channel's id". <paramref name="holderApp"/> is
    /// the receiving app when the raise disclosed one (<c>meta.source</c>), used as the
    /// <c>destination</c> on repeated messages.
    /// </summary>
    void BindHolder(string channelId, AgentSession holder, AppIdentifier? holderApp);

    /// <summary>
    /// Route one PrivateChannel frame that arrived on <paramref name="from"/>'s socket. Returns
    /// false when the channel id is unknown — an unroutable fire-and-forget frame, which the spec
    /// gives no way to answer.
    /// </summary>
    bool Route(AgentSession from, BridgingFrame frame);

    /// <summary>A socket went away: release everything it created or held.</summary>
    void DropSession(AgentSession session);
}

public sealed class ResultChannelRegistry : IResultChannelRegistry
{
    private sealed class Holder
    {
        public required AgentSession Session { get; init; }
        public AppIdentifier? App { get; init; }
        /// <summary>True between onAddContextListener and onUnsubscribe/onDisconnect — one unit of demand.</summary>
        public bool Listening { get; set; }
        /// <summary>The listener's context type filter (null = untyped), echoed on nothing but kept for the log.</summary>
        public string? ContextType { get; set; }
    }

    private sealed class Entry
    {
        public required string ChannelId { get; init; }
        public required ResultChannelCreator Creator { get; init; }
        public readonly Dictionary<string, Holder> Holders = new(StringComparer.Ordinal);
        public readonly Lock Gate = new();
    }

    private readonly IBusConnection _bus;
    private readonly ICapabilityRegistry _registry;
    private readonly Fdc3BridgeOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger _log;

    private readonly ConcurrentDictionary<string, Entry> _channels = new(StringComparer.Ordinal);
    /// <summary>One bus subscription per app channel, shared by every result channel minted over it.</summary>
    private readonly ConcurrentDictionary<string, IDisposable> _busSubscriptions = new(StringComparer.Ordinal);
    // Named delegate: an inline lambda could never be detached, leaving this object rooted by the
    // registry's event for the registry's lifetime — the leak the house rules call out.
    private readonly Action<RegistryChange> _onRegistryChanged;

    public ResultChannelRegistry(
        IBusConnection bus,
        ICapabilityRegistry registry,
        Fdc3BridgeOptions options,
        TimeProvider time,
        ILogger<ResultChannelRegistry> log)
    {
        _bus = bus;
        _registry = registry;
        _options = options;
        _time = time;
        _log = log;
        _onRegistryChanged = _ => ReconcileCreators();
        _registry.Changed += _onRegistryChanged;
    }

    // --- minting and binding -------------------------------------------------

    public Fdc3Channel MintForContainerApp(string appId, string instanceId, string busChannelId, string? contextType)
    {
        // `pc-` + a GUID: opaque to the holder by design. The app's own channel id is internal
        // addressing, and handing it out would let one consumer guess (and disconnect) another's.
        var channelId = $"pc-{Guid.NewGuid():n}";
        _channels[channelId] = new Entry
        {
            ChannelId = channelId,
            Creator = new ResultChannelCreator.ContainerApp(appId, instanceId, busChannelId, contextType),
        };
        EnsureBusSubscription(busChannelId);
        _log.LogInformation("fdc3 minted result channel {Channel} for {App} over channel `{BusChannel}`",
            channelId, appId, busChannelId);
        return Fdc3Channel.PrivateChannel(channelId);
    }

    public void RecordAgentCreated(string channelId, string creatorAgent)
    {
        _channels[channelId] = new Entry
        {
            ChannelId = channelId,
            Creator = new ResultChannelCreator.Agent(creatorAgent),
        };
        _log.LogInformation("fdc3 tracking result channel {Channel} created by agent `{Agent}`", channelId, creatorAgent);
    }

    public void BindHolder(string channelId, AgentSession holder, AppIdentifier? holderApp)
    {
        if (!_channels.TryGetValue(channelId, out var entry)) return;
        lock (entry.Gate)
        {
            entry.Holders[holder.SessionId] = new Holder { Session = holder, App = holderApp };
        }
    }

    // --- routing -------------------------------------------------------------

    public bool Route(AgentSession from, BridgingFrame frame)
    {
        // Everything is read out of the frame synchronously: its JsonDocument dies when the
        // delivering method returns, and a context we repeat outlives that.
        var channelId = ChannelIdOf(frame);
        if (channelId is null || !_channels.TryGetValue(channelId, out var entry))
        {
            _log.LogDebug("fdc3 dropping `{Type}` for unknown result channel `{Channel}` from session {Session}",
                frame.Type, channelId ?? "<none>", from.SessionId);
            return false;
        }

        switch (frame.Type)
        {
            case PrivateChannelMessageTypes.OnAddContextListener:
            case PrivateChannelMessageTypes.OnUnsubscribe:
            {
                if (!Fdc3Json.TryBind<PrivateChannelListenerPayload>(frame.Payload, out var payload)) return false;
                var listening = frame.Type == PrivateChannelMessageTypes.OnAddContextListener;
                SetDemand(entry, from, listening, payload.ContextType);
                RelayToCreator(entry, from, frame);
                return true;
            }
            case PrivateChannelMessageTypes.OnDisconnect:
            {
                if (!Fdc3Json.TryBind<PrivateChannelDisconnectPayload>(frame.Payload, out _)) return false;
                // Relay BEFORE forgetting the holder: the creating agent's onDisconnect handler is
                // the reason it is told at all, and a holder we have already dropped has no
                // destination left to attribute the message to.
                RelayToCreator(entry, from, frame);
                Release(entry, from.SessionId, "holder disconnected");
                return true;
            }
            case PrivateChannelMessageTypes.Broadcast:
            {
                if (!Fdc3Json.TryBind<PrivateChannelBroadcastPayload>(frame.Payload, out var payload)) return false;
                if (entry.Creator is ResultChannelCreator.Agent)
                {
                    // Both ends are sockets: repeat the broadcast to the creator, which is
                    // responsible for fanning it to its app and any other listeners.
                    RelayToCreator(entry, from, frame);
                    return true;
                }
                // A container-created result channel is one-way. Publishing this onto the app's bus
                // channel would announce it as producer data to everything else reading that
                // channel (the resource cache included), so it is refused where it can be seen.
                _log.LogWarning(
                    "fdc3 agent `{Agent}` broadcast on container-created result channel {Channel}; result channels are one-way (creator → holder) and the frame was dropped",
                    from.AssignedName ?? "unnamed", channelId);
                _ = payload;
                return false;
            }
            default:
                return false;
        }
    }

    /// <summary>
    /// Repeat a holder's frame to the channel's creator, "unmodified" as to source. On a socket
    /// creator that is a literal relay of the payload; on a container creator there is no frame to
    /// send — the app learns of demand through <c>channel.listeners</c>, which
    /// <see cref="SetDemand"/> already published.
    /// </summary>
    private void RelayToCreator(Entry entry, AgentSession from, BridgingFrame frame)
    {
        if (entry.Creator is not ResultChannelCreator.Agent agent) return;
        var creator = ByName(agent.DesktopAgent);
        if (creator is null)
        {
            _log.LogInformation("fdc3 result channel {Channel}'s creating agent `{Agent}` has gone; dropping `{Type}`",
                entry.ChannelId, agent.DesktopAgent, frame.Type);
            return;
        }
        // meta.source is the bridge's stamp of who really sent this — the spec's anti-impersonation
        // rule ("The Desktop Agent identifier MUST be set by the bridge") and the reason a holder
        // cannot forge another agent's identity on channel traffic.
        creator.TrySend(new BridgeRequestMessage
        {
            Type = frame.Type,
            Payload = frame.Payload.Clone(),
            Meta = new BridgeRequestMeta
            {
                RequestUuid = Guid.NewGuid().ToString(),
                Timestamp = _time.GetUtcNow(),
                Source = SourceOf(entry, from),
            },
        });
    }

    private BridgeParticipantIdentifier SourceOf(Entry entry, AgentSession from)
    {
        var app = HolderApp(entry, from.SessionId);
        var agentName = from.AssignedName ?? "unnamed";
        return app is null
            ? BridgeParticipantIdentifier.ForAgent(agentName)
            : new BridgeParticipantIdentifier { AppId = app.AppId, InstanceId = app.InstanceId, DesktopAgent = agentName };
    }

    private static AppIdentifier? HolderApp(Entry entry, string sessionId)
    {
        lock (entry.Gate)
        {
            return entry.Holders.TryGetValue(sessionId, out var holder) ? holder.App : null;
        }
    }

    // --- demand translation (container creators) ------------------------------

    /// <summary>
    /// Move one holder's demand and republish the resulting count onto the app's bus channel. The
    /// count is over RESULT CHANNELS sharing that bus channel, so two concurrent consumers of one
    /// stream keep the producer running until both leave — the same 0→1 / →0 contract MCP
    /// subscriptions drive, which is what lets an app host a result channel with no new code.
    /// </summary>
    private void SetDemand(Entry entry, AgentSession from, bool listening, string? contextType)
    {
        if (entry.Creator is not ResultChannelCreator.ContainerApp app) return;
        bool changed;
        lock (entry.Gate)
        {
            if (!entry.Holders.TryGetValue(from.SessionId, out var holder))
            {
                // A frame for a channel this session was never handed. Refusing is the privacy
                // property a per-raise id exists for: knowing an id is not being given it.
                _log.LogWarning("fdc3 agent `{Agent}` sent channel traffic for result channel {Channel} it does not hold",
                    from.AssignedName ?? "unnamed", entry.ChannelId);
                return;
            }
            changed = holder.Listening != listening;
            holder.Listening = listening;
            holder.ContextType = contextType;
        }
        if (changed) PublishDemand(app.BusChannelId);
    }

    /// <summary>Total listening holders across every result channel minted over one app bus channel.</summary>
    private void PublishDemand(string busChannelId)
    {
        var count = 0;
        foreach (var entry in _channels.Values)
        {
            if (entry.Creator is not ResultChannelCreator.ContainerApp app || app.BusChannelId != busChannelId) continue;
            lock (entry.Gate)
            {
                count += entry.Holders.Values.Count(h => h.Listening);
            }
        }
        _bus.Publish(Topics.Channel(busChannelId), new ChannelListenersMessage { ChannelId = busChannelId, Count = count });
        _log.LogInformation("fdc3 result-channel demand on `{BusChannel}` is now {Count} listener(s)", busChannelId, count);
    }

    private void EnsureBusSubscription(string busChannelId)
    {
        _busSubscriptions.GetOrAdd(busChannelId, id => _bus.Subscribe(Topics.Channel(id), env =>
        {
            if (env.Kind != MessageKind.Publish || PayloadType.Of(env.Payload) != ChannelMessageTypes.Data)
            {
                return ValueTask.CompletedTask;
            }
            var data = PlatformJson.Deserialize<ChannelDataMessage>(env.Payload);
            if (data is not null && data.ChannelId == id) FanOut(id, data.Data);
            return ValueTask.CompletedTask;
        }));
    }

    /// <summary>
    /// One datum the app published becomes one <c>PrivateChannel.broadcast</c> per LISTENING holder
    /// — "the broadcast message should be repeated once for each subscriber, and modified such that
    /// it includes a destination, specified as a full `AppIdentifier`"
    /// (<c>agent-bridging/ref/PrivateChannel.broadcast.md</c>). A holder that has been handed the
    /// channel but has not listened yet receives nothing, which is the point of tying demand to
    /// <c>onAddContextListener</c> rather than to handover.
    /// </summary>
    private void FanOut(string busChannelId, JsonElement data)
    {
        foreach (var entry in _channels.Values)
        {
            if (entry.Creator is not ResultChannelCreator.ContainerApp app || app.BusChannelId != busChannelId) continue;

            var context = AsContext(data, app.ContextType);
            List<Holder> listening;
            lock (entry.Gate)
            {
                listening = entry.Holders.Values.Where(h => h.Listening).ToList();
            }
            foreach (var holder in listening)
            {
                holder.Session.TrySend(new BridgeRequestMessage
                {
                    Type = PrivateChannelMessageTypes.Broadcast,
                    Payload = JsonSerializer.SerializeToElement(
                        new PrivateChannelBroadcastPayload { ChannelId = entry.ChannelId, Context = context },
                        Fdc3Json.Options),
                    Meta = new BridgeRequestMeta
                    {
                        RequestUuid = Guid.NewGuid().ToString(),
                        Timestamp = _time.GetUtcNow(),
                        // The creating container app is the source: this is its data, repeated.
                        Source = new BridgeParticipantIdentifier
                        {
                            AppId = app.AppId,
                            InstanceId = app.InstanceId,
                            DesktopAgent = _options.ContainerAgentName,
                        },
                        Destination = holder.App is { } h
                            ? new BridgeParticipantIdentifier
                            {
                                AppId = h.AppId,
                                InstanceId = h.InstanceId,
                                DesktopAgent = holder.Session.AssignedName,
                            }
                            : BridgeParticipantIdentifier.ForAgent(holder.Session.AssignedName ?? "unnamed"),
                    },
                });
            }
        }
    }

    /// <summary>
    /// A broadcast payload must be a CONTEXT — the schema <c>$ref</c>s <c>context.schema.json</c>,
    /// whose only required member is a string <c>type</c>. An app publishes domain data, so the
    /// declared <c>channel&lt;X&gt;</c> type is stamped on when the datum has none: the outbound
    /// mirror of the dispatcher stamping the binding's input <c>contextType</c> on the way in, and
    /// what makes a holder's typed <c>addContextListener(X, …)</c> match. A datum that already
    /// names its own type keeps it; a non-object datum is wrapped so the frame stays conformant
    /// rather than being silently dropped by the holder's validator.
    /// </summary>
    private static JsonElement AsContext(JsonElement data, string? contextType)
    {
        var type = contextType ?? "fdc3.nothing";
        if (data.ValueKind != JsonValueKind.Object)
        {
            return JsonSerializer.SerializeToElement(new JsonObject { ["type"] = type, ["value"] = ValueOf(data) });
        }
        var obj = JsonNode.Parse(data.GetRawText())!.AsObject();
        if (obj["type"] is not JsonValue existing || existing.GetValueKind() != JsonValueKind.String)
        {
            obj["type"] = type;
        }
        return JsonSerializer.SerializeToElement(obj);
    }

    private static JsonNode? ValueOf(JsonElement data) =>
        data.ValueKind == JsonValueKind.Null || data.ValueKind == JsonValueKind.Undefined
            ? null
            : JsonNode.Parse(data.GetRawText());

    // --- teardown ------------------------------------------------------------

    public void DropSession(AgentSession session)
    {
        foreach (var entry in _channels.Values.ToList())
        {
            // Creator gone: the channel cannot produce again, so every holder is told and the entry
            // goes. Deterministic — driven by the socket closing, not by a stream falling quiet.
            if (entry.Creator is ResultChannelCreator.Agent agent
                && string.Equals(agent.DesktopAgent, session.AssignedName, StringComparison.Ordinal))
            {
                CloseChannel(entry, "creating agent disconnected", notifyHolders: true);
                continue;
            }
            Release(entry, session.SessionId, "holder's agent disconnected");
        }
    }

    /// <summary>
    /// Forget one holder and rebalance demand. Also drops the whole entry once nobody holds it: the
    /// spec's retention rule is "until the receiving application sends a `disconnect` message,
    /// after which it can be discarded", and a per-raise channel with no holders has no future
    /// reader.
    /// </summary>
    private void Release(Entry entry, string sessionId, string reason)
    {
        bool hadDemand;
        bool empty;
        lock (entry.Gate)
        {
            if (!entry.Holders.Remove(sessionId, out var holder)) return;
            hadDemand = holder.Listening;
            empty = entry.Holders.Count == 0;
        }
        _log.LogInformation("fdc3 result channel {Channel}: holder released ({Reason})", entry.ChannelId, reason);
        if (entry.Creator is ResultChannelCreator.ContainerApp app && hadDemand) PublishDemand(app.BusChannelId);
        if (empty) CloseChannel(entry, reason, notifyHolders: false);
    }

    /// <summary>
    /// Retire a channel. <paramref name="notifyHolders"/> sends each remaining holder a
    /// <c>PrivateChannel.onDisconnect</c> — the creator's side of the same event, so a holder learns
    /// its stream ended from a message rather than from data stopping.
    /// </summary>
    private void CloseChannel(Entry entry, string reason, bool notifyHolders)
    {
        if (!_channels.TryRemove(entry.ChannelId, out _)) return;
        List<Holder> holders;
        bool hadDemand;
        lock (entry.Gate)
        {
            holders = entry.Holders.Values.ToList();
            hadDemand = holders.Any(h => h.Listening);
            entry.Holders.Clear();
        }
        if (notifyHolders)
        {
            foreach (var holder in holders)
            {
                holder.Session.TrySend(new BridgeRequestMessage
                {
                    Type = PrivateChannelMessageTypes.OnDisconnect,
                    Payload = JsonSerializer.SerializeToElement(
                        new PrivateChannelDisconnectPayload { ChannelId = entry.ChannelId }, Fdc3Json.Options),
                    Meta = new BridgeRequestMeta
                    {
                        RequestUuid = Guid.NewGuid().ToString(),
                        Timestamp = _time.GetUtcNow(),
                        Source = CreatorIdentity(entry.Creator),
                    },
                });
            }
        }
        _log.LogInformation("fdc3 result channel {Channel} closed ({Reason})", entry.ChannelId, reason);
        if (entry.Creator is ResultChannelCreator.ContainerApp app)
        {
            if (hadDemand) PublishDemand(app.BusChannelId);
            DropBusSubscriptionIfUnused(app.BusChannelId);
        }
    }

    private BridgeParticipantIdentifier CreatorIdentity(ResultChannelCreator creator) => creator switch
    {
        ResultChannelCreator.ContainerApp app => new BridgeParticipantIdentifier
        {
            AppId = app.AppId,
            InstanceId = app.InstanceId,
            DesktopAgent = _options.ContainerAgentName,
        },
        ResultChannelCreator.Agent agent => BridgeParticipantIdentifier.ForAgent(agent.DesktopAgent),
        _ => BridgeParticipantIdentifier.ForAgent(_options.ContainerAgentName),
    };

    /// <summary>
    /// The creating app went away (evicted, crashed, unregistered): close its channels and tell the
    /// holders. Driven from the registry's LEVEL rather than from a lifecycle event, so a missed
    /// notification cannot leave a channel pointing at a dead instance — the same reason
    /// <c>ResourceCoordinator</c> reconciles on <c>Changed</c>.
    /// </summary>
    private void ReconcileCreators()
    {
        var live = _registry.LiveByApp().Select(r => r.InstanceId).ToHashSet(StringComparer.Ordinal);
        foreach (var entry in _channels.Values.ToList())
        {
            if (entry.Creator is ResultChannelCreator.ContainerApp app && !live.Contains(app.InstanceId))
            {
                CloseChannel(entry, $"providing app {app.AppId} is no longer live", notifyHolders: true);
            }
        }
    }

    private void DropBusSubscriptionIfUnused(string busChannelId)
    {
        var stillUsed = _channels.Values.Any(e =>
            e.Creator is ResultChannelCreator.ContainerApp a && a.BusChannelId == busChannelId);
        if (stillUsed) return;
        if (_busSubscriptions.TryRemove(busChannelId, out var sub)) sub.Dispose();
    }

    public void Dispose()
    {
        _registry.Changed -= _onRegistryChanged;
        foreach (var sub in _busSubscriptions.Values) sub.Dispose();
        _busSubscriptions.Clear();
        _channels.Clear();
    }

    // --- helpers -------------------------------------------------------------

    /// <summary>
    /// A peer lookup this class deliberately does NOT hold: sessions come and go, and caching them
    /// here would be a second liveness authority. Set by the composition root.
    /// </summary>
    public Func<string, AgentSession?>? PeerLookup { get; set; }

    private AgentSession? ByName(string desktopAgent) => PeerLookup?.Invoke(desktopAgent);

    private static string? ChannelIdOf(BridgingFrame frame) =>
        frame.Payload.ValueKind == JsonValueKind.Object
        && frame.Payload.TryGetProperty("channelId", out var id)
        && id.ValueKind == JsonValueKind.String
            ? id.GetString()
            : null;
}
