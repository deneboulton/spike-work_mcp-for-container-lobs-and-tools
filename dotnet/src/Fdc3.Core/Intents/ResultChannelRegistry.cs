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
//   creator = another connected AGENT. Then the creating end is a socket and the bridge is a relay:
//   a holder's frame goes to the creating agent, and that agent's broadcasts come back and are
//   repeated to each holder. No demand translation exists or is needed — the creating agent is a
//   Desktop Agent and manages its own producer.
//
// AND EACH HOLDER, SYMMETRICALLY, IS ON ONE OF TWO PLANES:
//
//   holder = another connected AGENT. Its frames arrive on its socket (`Route`) and repeats go back
//   down it.
//
//   holder = a CONTAINER APP. It has no socket: it reached the bridge over the platform bus, so its
//   three holder-side events arrive as `fdc3.remote.channelEvent` (`RouteFromContainer`) and the
//   creator's broadcasts go back out as publishes on `Fdc3RemoteTopics.RemoteChannel`. The kernel's
//   interop broker turns those into a real PrivateChannel the raising desk can subscribe to; from
//   here the container is simply one more holder, addressed differently.
//
// Only three of the four creator×holder combinations reach this class. A container app holding a
// CONTAINER-created channel never does: the kernel's own broker mints and hands over PrivateChannels
// natively inside the container, and the bridge is not in that path at all.
//
// WHY ONE CLASS FOR ALL OF IT. The routing rule is one rule ("addressed to the Desktop Agent that
// created the channel, which will route it to the relevant application and any other listeners"),
// and the only thing that varies is what each end resolves to — a socket, or the container's
// process-local twin. Splitting it would duplicate the lifecycle bookkeeping, which is the part
// that leaks if it is wrong.
//
// A result channel is ONE-WAY (creator → holder), and that is a deliberate scope line rather than
// an oversight: the demo case, and the case the spec's own example shows, is a stream of quotes
// flowing out of the app that minted the channel. A holder broadcasting INTO a container-created
// channel is refused with a log line rather than published onto the app's bus channel, because
// that channel's `channel.data` means "the producer produced" to every other reader of it,
// including the resource cache. Recorded in docs/FDC3-COVERAGE.md.
// ============================================================================

/// <summary>
/// What identifies one result channel: the agent that created it, plus the id that agent minted.
///
/// **The id alone is not enough, and the standard says so.** FDC3 requires a channel id to be
/// unique only *within* the agent that mints it — `Channel` is `{ id, type }` with
/// `additionalProperties: false`, so there is nowhere on the wire to carry an owner, and nothing
/// stops two agents choosing `quotes-1`. Keying the bridge's table on the id alone therefore let the
/// second agent's channel **silently destroy the first's**, with no misbehaviour by anyone: the
/// entry was overwritten, and the first creator's holders were left addressing a channel the bridge
/// now believed belonged to somebody else.
///
/// Agent names, by contrast, are minted by the bridge and unique desktop-wide, so the pair is unique
/// exactly where the id is not. A record struct rather than a delimited string because the
/// dictionary is ours: there is no delimiter to get wrong and no name that could smuggle one in.
/// </summary>
/// <param name="CreatorAgent">The bridge-assigned name of the creating agent — or
/// <see cref="Fdc3BridgeOptions.ContainerAgentName"/> for a channel the container minted, that name
/// being permanently reserved.</param>
public readonly record struct ResultChannelKey(string CreatorAgent, string ChannelId);

/// <summary>
/// A freshly minted container result channel: the <see cref="Fdc3Channel"/> to answer a raise with,
/// and the key to bind its holder against. Returned as a pair so a caller cannot bind by id — the
/// mistake that made same-id channels collide in the first place.
/// </summary>
public readonly record struct MintedResultChannel(Fdc3Channel Channel, ResultChannelKey Key);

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

    /// <summary>
    /// Another connected Desktop Agent, addressed down its socket. <paramref name="App"/> is the
    /// app on that agent which phase 1 named as the creator — the identity the bridge attributes
    /// the channel's frames to — or null when the resolution did not say.
    /// </summary>
    public sealed record Agent(string DesktopAgent, AppIdentifier? App = null) : ResultChannelCreator;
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
    MintedResultChannel MintForContainerApp(string appId, string instanceId, string busChannelId, string? contextType);

    /// <summary>
    /// Record a channel that a REMOTE agent's handler created, seen on a result this bridge is
    /// relaying. Called before the result reaches the holder, so the first frame the holder sends
    /// back already resolves. Returns the key to bind that holder against.
    /// <paramref name="creatorApp"/> is the app phase 1 named as having taken the intent — the
    /// identity every frame attributed to the creator must carry, since the PrivateChannel
    /// schemas type <c>meta.source</c> as an app. Null only when the resolution did not say.
    /// </summary>
    ResultChannelKey RecordAgentCreated(string channelId, string creatorAgent, AppIdentifier? creatorApp = null);

    /// <summary>
    /// Note that <paramref name="holder"/> has been handed this channel as an intent result — the
    /// spec's "MUST be tracked against the private channel's id". <paramref name="holderApp"/> is
    /// the receiving app when the raise disclosed one (<c>meta.source</c>), used as the
    /// <c>destination</c> on repeated messages.
    ///
    /// Takes the <see cref="ResultChannelKey"/> the mint or record returned rather than a bare id,
    /// so a holder cannot be bound to "whichever channel currently answers to that id" — the shape
    /// of the collision this key exists to end.
    /// </summary>
    void BindHolder(ResultChannelKey key, AgentSession holder, AppIdentifier? holderApp);

    /// <summary>
    /// The same, for the CONTAINER as holder — a container app that raised at a remote agent and
    /// was answered with that agent's channel. There is one container, so there is at most one
    /// container holder per channel; <paramref name="holderApp"/> is the raising app, used as the
    /// <c>destination</c> on frames repeated to the creating agent.
    /// </summary>
    void BindContainerHolder(ResultChannelKey key, AppIdentifier? holderApp);

    /// <summary>
    /// Route one PrivateChannel frame that arrived on <paramref name="from"/>'s socket. Returns
    /// false when the channel id is unknown — an unroutable fire-and-forget frame, which the spec
    /// gives no way to answer.
    /// </summary>
    bool Route(AgentSession from, BridgingFrame frame);

    /// <summary>
    /// Route one holder-side event that arrived from the CONTAINER over the platform bus. Unlike
    /// <see cref="Route"/> this direction can answer, so it returns the verdict instead of dropping
    /// an unroutable frame in silence — see <see cref="RemoteChannelEventAck"/>.
    /// </summary>
    RemoteChannelEventAck RouteFromContainer(RemoteChannelEventRequest request);

    /// <summary>A socket went away: release everything it created or held.</summary>
    void DropSession(AgentSession session);
}

public sealed class ResultChannelRegistry : IResultChannelRegistry
{
    private sealed class Holder
    {
        /// <summary>
        /// The holder's socket, or null when the holder is the CONTAINER — which has none, and is
        /// reached by publishing on <see cref="Fdc3RemoteTopics.RemoteChannel"/> instead. Null is
        /// the discriminator rather than a separate record because every other field, and every
        /// lifecycle rule below, is identical for both planes.
        /// </summary>
        public AgentSession? Session { get; init; }
        public AppIdentifier? App { get; init; }
        /// <summary>True between onAddContextListener and onUnsubscribe/onDisconnect — one unit of demand.</summary>
        public bool Listening { get; set; }
        /// <summary>The listener's context type filter (null = untyped), echoed on nothing but kept for the log.</summary>
        public string? ContextType { get; set; }
    }

    private sealed class Entry
    {
        public required ResultChannelKey Key { get; init; }
        public required ResultChannelCreator Creator { get; init; }
        public readonly Dictionary<string, Holder> Holders = new(StringComparer.Ordinal);
        public readonly Lock Gate = new();

        /// <summary>The id as it travels on the wire — the half of the key a frame can carry.</summary>
        public string ChannelId => Key.ChannelId;
    }

    /// <summary>
    /// The <see cref="Entry.Holders"/> key for the container. Every other key is an
    /// <see cref="AgentSession.SessionId"/>, which is a GUID string — hex and dashes — so a key
    /// containing a colon can never be one. The two planes therefore share one holder dictionary,
    /// and every lifecycle rule below applies to both without a second code path.
    /// </summary>
    private const string ContainerHolderKey = "holder:container";

    private readonly IBusConnection _bus;
    private readonly ICapabilityRegistry _registry;
    private readonly Fdc3BridgeOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger _log;

    private readonly ConcurrentDictionary<ResultChannelKey, Entry> _channels = new();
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

    public MintedResultChannel MintForContainerApp(string appId, string instanceId, string busChannelId, string? contextType)
    {
        // `pc-` + a GUID: opaque to the holder by design. The app's own channel id is internal
        // addressing, and handing it out would let one consumer guess (and disconnect) another's.
        var key = new ResultChannelKey(_options.ContainerAgentName, $"pc-{Guid.NewGuid():n}");
        _channels[key] = new Entry
        {
            Key = key,
            Creator = new ResultChannelCreator.ContainerApp(appId, instanceId, busChannelId, contextType),
        };
        EnsureBusSubscription(busChannelId);
        _log.LogInformation("fdc3 minted result channel {Channel} for {App} over channel `{BusChannel}`",
            key.ChannelId, appId, busChannelId);
        return new MintedResultChannel(Fdc3Channel.PrivateChannel(key.ChannelId), key);
    }

    public ResultChannelKey RecordAgentCreated(string channelId, string creatorAgent, AppIdentifier? creatorApp = null)
    {
        // Two agents may legitimately mint the same id, so this is an add against the PAIR: a second
        // creator gets its own entry rather than overwriting the first's. Same creator, same id is
        // still a replacement — that is one agent reusing its own id, which only it can resolve.
        var key = new ResultChannelKey(creatorAgent, channelId);
        _channels[key] = new Entry
        {
            Key = key,
            Creator = new ResultChannelCreator.Agent(creatorAgent, creatorApp),
        };
        _log.LogInformation("fdc3 tracking result channel {Channel} created by agent `{Agent}`", channelId, creatorAgent);
        return key;
    }

    public void BindHolder(ResultChannelKey key, AgentSession holder, AppIdentifier? holderApp)
    {
        if (!_channels.TryGetValue(key, out var entry)) return;
        lock (entry.Gate)
        {
            entry.Holders[holder.SessionId] = new Holder { Session = holder, App = holderApp };
        }
    }

    public void BindContainerHolder(ResultChannelKey key, AppIdentifier? holderApp)
    {
        if (!_channels.TryGetValue(key, out var entry)) return;
        lock (entry.Gate)
        {
            entry.Holders[ContainerHolderKey] = new Holder { Session = null, App = holderApp };
        }
        _log.LogInformation("fdc3 result channel {Channel} is now held by the container ({App})",
            key.ChannelId, holderApp?.AppId ?? "unattributed");
    }

    // --- routing -------------------------------------------------------------

    public bool Route(AgentSession from, BridgingFrame frame)
    {
        // Everything is read out of the frame synchronously: its JsonDocument dies when the
        // delivering method returns, and a context we repeat outlives that.
        var channelId = ChannelIdOf(frame);
        if (channelId is null) return false;
        var entry = Resolve(from, channelId, frame.Type);
        if (entry is null) return false;

        switch (frame.Type)
        {
            case PrivateChannelMessageTypes.OnAddContextListener:
            case PrivateChannelMessageTypes.OnUnsubscribe:
            {
                if (!Fdc3Json.TryBind<PrivateChannelListenerPayload>(frame.Payload, out var payload)) return false;
                var listening = frame.Type == PrivateChannelMessageTypes.OnAddContextListener;
                SetDemand(entry, from.SessionId, AgentLabel(from), listening, payload.ContextType);
                RelayToCreator(entry, from.SessionId, AgentLabel(from), frame.Type, frame.Payload);
                return true;
            }
            case PrivateChannelMessageTypes.OnDisconnect:
            {
                if (!Fdc3Json.TryBind<PrivateChannelDisconnectPayload>(frame.Payload, out _)) return false;
                // Relay BEFORE forgetting the holder: the creating agent's onDisconnect handler is
                // the reason it is told at all, and a holder we have already dropped has no
                // destination left to attribute the message to.
                RelayToCreator(entry, from.SessionId, AgentLabel(from), frame.Type, frame.Payload);
                Release(entry, from.SessionId, "holder disconnected");
                return true;
            }
            case PrivateChannelMessageTypes.Broadcast:
            {
                if (!Fdc3Json.TryBind<PrivateChannelBroadcastPayload>(frame.Payload, out var payload)) return false;
                if (IsCreator(entry, from))
                {
                    // The creating agent's OWN stream, flowing outward. This is the direction the
                    // spec describes as repeating "once for each listener with the destination set
                    // as a full `AppIdentifier`", and it is the only direction in which a holder on
                    // the container plane can be reached at all.
                    Repeat(entry, payload.Context.Clone(), CreatorIdentity(entry.Creator), DestinationOf(frame));
                    return true;
                }
                if (entry.Creator is ResultChannelCreator.Agent)
                {
                    // A holder broadcasting inward on an agent-created channel: repeat it to the
                    // creator, which is responsible for fanning it to its app and any other
                    // listeners.
                    RelayToCreator(entry, from.SessionId, AgentLabel(from), frame.Type, frame.Payload);
                    return true;
                }
                // A container-created result channel is one-way. Publishing this onto the app's bus
                // channel would announce it as producer data to everything else reading that
                // channel (the resource cache included), so it is refused where it can be seen.
                _log.LogWarning(
                    "fdc3 agent `{Agent}` broadcast on container-created result channel {Channel}; result channels are one-way (creator → holder) and the frame was dropped",
                    AgentLabel(from), channelId);
                return false;
            }
            default:
                return false;
        }
    }

    public RemoteChannelEventAck RouteFromContainer(RemoteChannelEventRequest request)
    {
        if (!RemoteChannelEvents.Is(request.Event))
        {
            return RemoteChannelEventAck.Refused($"'{request.Event}' is not a PrivateChannel holder event");
        }
        // The pair lookup the spec's own frames cannot make. `fdc3.remote.channelEvent` is OUR shape,
        // so it carries `desktopAgent` — precisely the field bridging lacks — and this leg addresses
        // a channel exactly rather than searching for it.
        if (!_channels.TryGetValue(new ResultChannelKey(request.DesktopAgent, request.ChannelId), out var entry))
        {
            // Answering rather than dropping is the whole point of owning this leg's shape: the
            // kernel retires its proxy channel instead of feeding a desk a stream nobody produces.
            // The two misses are told apart for the operator's sake — an id nobody minted is a stale
            // proxy, while an id minted by somebody ELSE is a routing mistake worth a warning.
            if (_channels.Values.Any(e => e.ChannelId == request.ChannelId))
            {
                _log.LogWarning("fdc3 container `{Event}` named agent `{Agent}` for result channel {Channel}, which it did not create",
                    request.Event, request.DesktopAgent, request.ChannelId);
                return RemoteChannelEventAck.Refused($"agent '{request.DesktopAgent}' did not create '{request.ChannelId}'");
            }
            _log.LogDebug("fdc3 container `{Event}` for unknown result channel `{Channel}`", request.Event, request.ChannelId);
            return RemoteChannelEventAck.Refused($"no result channel '{request.ChannelId}' is tracked");
        }
        if (entry.Creator is not ResultChannelCreator.Agent)
        {
            // A container-created channel reached by the container leg: the kernel's own broker owns
            // that handover natively and the bridge is not in the path at all.
            _log.LogWarning("fdc3 container `{Event}` for result channel {Channel}, which the container itself created",
                request.Event, request.ChannelId);
            return RemoteChannelEventAck.Refused($"agent '{request.DesktopAgent}' did not create '{request.ChannelId}'");
        }
        lock (entry.Gate)
        {
            if (!entry.Holders.ContainsKey(ContainerHolderKey))
            {
                // Same privacy property the socket path enforces: knowing a per-raise channel id is
                // not being given it.
                return RemoteChannelEventAck.Refused($"the container does not hold '{request.ChannelId}'");
            }
        }

        var label = _options.ContainerAgentName;
        switch (request.Event)
        {
            case RemoteChannelEvents.AddContextListener:
            case RemoteChannelEvents.Unsubscribe:
            {
                var listening = request.Event == RemoteChannelEvents.AddContextListener;
                SetDemand(entry, ContainerHolderKey, label, listening, request.ContextType);
                RelayToCreator(entry, ContainerHolderKey, label, listening
                    ? PrivateChannelMessageTypes.OnAddContextListener
                    : PrivateChannelMessageTypes.OnUnsubscribe,
                    PlatformJson.ToElement(new PrivateChannelListenerPayload
                    {
                        ChannelId = request.ChannelId,
                        ContextType = request.ContextType,
                    }));
                return RemoteChannelEventAck.Ok();
            }
            default:
            {
                // Relay before releasing, for the same reason the socket path does.
                RelayToCreator(entry, ContainerHolderKey, label, PrivateChannelMessageTypes.OnDisconnect,
                    PlatformJson.ToElement(new PrivateChannelDisconnectPayload { ChannelId = request.ChannelId }));
                Release(entry, ContainerHolderKey, "container holder disconnected");
                return RemoteChannelEventAck.Ok();
            }
        }
    }

    /// <summary>
    /// Repeat a holder's event to the channel's creator, "unmodified" as to source. On a socket
    /// creator that is a literal relay of the payload; on a container creator there is no frame to
    /// send — the app learns of demand through <c>channel.listeners</c>, which
    /// <see cref="SetDemand"/> already published.
    /// </summary>
    private void RelayToCreator(Entry entry, string holderKey, string holderAgent, string type, JsonElement payload)
    {
        if (entry.Creator is not ResultChannelCreator.Agent agent) return;
        var creator = ByName(agent.DesktopAgent);
        if (creator is null)
        {
            _log.LogInformation("fdc3 result channel {Channel}'s creating agent `{Agent}` has gone; dropping `{Type}`",
                entry.ChannelId, agent.DesktopAgent, type);
            return;
        }
        // meta.source is the bridge's stamp of who really sent this — the spec's anti-impersonation
        // rule ("The Desktop Agent identifier MUST be set by the bridge") and the reason a holder
        // cannot forge another agent's identity on channel traffic. It reads the same whether the
        // holder was a socket or the container: the container's agent name is the bridge's own
        // `Fdc3:ContainerAgentName`, which is permanently reserved.
        creator.TrySend(new BridgeRequestMessage
        {
            Type = type,
            Payload = payload.Clone(),
            Meta = new BridgeRequestMeta
            {
                RequestUuid = Guid.NewGuid().ToString(),
                Timestamp = _time.GetUtcNow(),
                Source = SourceOf(entry, holderKey, holderAgent),
            },
        });
    }

    // ------------------------------------------------------------------------
    // RESOLUTION IS THE STANDING CHECK, not a step before it.
    //
    // A socket frame carries a channel ID and nothing else — `Channel` is `{ id, type }` with
    // `additionalProperties: false`, and there is no spec field to add without breaking
    // conformance. So the sender's own identity is the only other fact available, and it turns out
    // to be sufficient, because the two parties entitled to send are addressable in two different
    // ways:
    //
    //   THE CREATOR names the channel exactly. Its assigned agent name is the first half of the
    //   key, so (name, id) is a direct lookup and no scan is needed.
    //
    //   A HOLDER cannot name it — it knows an id a DIFFERENT agent minted. But it can only have
    //   been handed channels it holds, so the search is over its own holdings, and an id it does
    //   not hold simply is not found.
    //
    // Which means "which channel is this?" and "may you touch it?" are answered by the SAME
    // lookup. That is deliberate: the previous shape resolved first and checked standing second,
    // and a check that is a separate step is a check some path can skip — as one did.
    //
    // THE RESIDUAL, AND WHY IT IS NOT FIXABLE HERE. A holder that has been handed the same id by
    // two different creators cannot address either: it has one id and no field to say whose. The
    // ambiguity is the STANDARD's, not ours — the holder could not express the distinction even if
    // this bridge tracked it perfectly. It is refused rather than guessed, because picking one at
    // random would drive a stranger's producer half the time. The container leg does not have this
    // problem: `fdc3.remote.channelEvent` is our own shape and carries `desktopAgent` explicitly,
    // which is exactly the field bridging lacks.
    // ------------------------------------------------------------------------

    /// <summary>
    /// The channel one socket frame refers to, or null when the sender has no standing on any such
    /// channel. Refusals are logged rather than answered: every PrivateChannel exchange is
    /// "Request only", so there is no frame to refuse on.
    /// </summary>
    private Entry? Resolve(AgentSession from, string channelId, string type)
    {
        if (from.AssignedName is { } name && _channels.TryGetValue(new ResultChannelKey(name, channelId), out var own))
        {
            return own;
        }

        var held = _channels.Values
            .Where(e => e.ChannelId == channelId && Holds(e, from.SessionId))
            .ToList();
        switch (held.Count)
        {
            case 1:
                return held[0];
            case 0:
                _log.LogWarning(
                    "fdc3 agent `{Agent}` sent `{Type}` for result channel {Channel} it neither created nor holds; dropped",
                    AgentLabel(from), type, channelId);
                return null;
            default:
                _log.LogWarning(
                    "fdc3 agent `{Agent}` holds {Count} channels called {Channel}, minted by different agents, so `{Type}` cannot be attributed; dropped",
                    AgentLabel(from), held.Count, channelId, type);
                return null;
        }
    }

    /// <summary>
    /// Does <paramref name="holderKey"/> currently hold this channel? A holder is recorded when the
    /// channel is handed over (a raise's result) and forgotten on disconnect or teardown, so this is
    /// the same fact the demand bookkeeping keys on — deliberately, because "may I affect this
    /// channel" and "do you count towards its demand" must never be able to disagree.
    /// </summary>
    private static bool Holds(Entry entry, string holderKey)
    {
        lock (entry.Gate) return entry.Holders.ContainsKey(holderKey);
    }

    /// <summary>Is this frame coming FROM the channel's creator? Then the stream is flowing outward.</summary>
    private static bool IsCreator(Entry entry, AgentSession from) =>
        entry.Creator is ResultChannelCreator.Agent agent
        && from.AssignedName is { } name
        && string.Equals(agent.DesktopAgent, name, StringComparison.Ordinal);

    /// <summary>
    /// The <c>meta.destination</c> a creating agent set when repeating a broadcast per listener, or
    /// null when it broadcast once for everyone. Read out of the raw meta rather than a bound record
    /// because the relay must not become a filter that drops a member we do not model.
    /// </summary>
    private static BridgeParticipantIdentifier? DestinationOf(BridgingFrame frame) =>
        frame.Meta.ValueKind == JsonValueKind.Object && frame.Meta.TryGetProperty("destination", out var dest)
        && dest.ValueKind == JsonValueKind.Object
            ? dest.Deserialize<BridgeParticipantIdentifier>(Fdc3Json.Options)
            : null;

    private static string AgentLabel(AgentSession session) => session.AssignedName ?? "unnamed";

    private BridgeParticipantIdentifier SourceOf(Entry entry, string holderKey, string holderAgent)
    {
        var app = HolderApp(entry, holderKey);
        return app is null
            ? BridgeParticipantIdentifier.ForAgent(holderAgent)
            : new BridgeParticipantIdentifier { AppId = app.AppId, InstanceId = app.InstanceId, DesktopAgent = holderAgent };
    }

    private static AppIdentifier? HolderApp(Entry entry, string holderKey)
    {
        lock (entry.Gate)
        {
            return entry.Holders.TryGetValue(holderKey, out var holder) ? holder.App : null;
        }
    }

    // --- demand -------------------------------------------------------------

    /// <summary>
    /// Move one holder's demand and, where the creator is a container app, republish the resulting
    /// count onto its bus channel. The count is over RESULT CHANNELS sharing that bus channel, so
    /// two concurrent consumers of one stream keep the producer running until both leave — the same
    /// 0→1 / →0 contract MCP subscriptions drive, which is what lets an app host a result channel
    /// with no new code.
    ///
    /// <para>Demand is tracked for an AGENT creator too even though nothing is published for it: the
    /// listening flag is what decides who a broadcast is repeated to, so a holder that took the
    /// channel and never listened costs the creator nothing on either plane.</para>
    /// </summary>
    private void SetDemand(Entry entry, string holderKey, string holderAgent, bool listening, string? contextType)
    {
        bool changed;
        lock (entry.Gate)
        {
            if (!entry.Holders.TryGetValue(holderKey, out var holder))
            {
                // Defence in depth, and deliberately kept after the standing gate in Route made it
                // unreachable on the socket path: this method is also reached from the container leg,
                // and an invariant that holds only because one caller remembers to check is not an
                // invariant. A holder can also be released concurrently between the two checks.
                _log.LogWarning("fdc3 `{Agent}` sent channel traffic for result channel {Channel} it does not hold",
                    holderAgent, entry.ChannelId);
                return;
            }
            changed = holder.Listening != listening;
            holder.Listening = listening;
            holder.ContextType = contextType;
        }
        if (changed && entry.Creator is ResultChannelCreator.ContainerApp app) PublishDemand(app.BusChannelId);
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
            Repeat(entry, AsContext(data, app.ContextType), CreatorIdentity(entry.Creator), destination: null);
        }
    }

    /// <summary>
    /// Repeat one context to the channel's LISTENING holders — the single outbound step shared by
    /// both creator planes: a container app publishing <c>channel.data</c>, and a remote creating
    /// agent broadcasting on its socket. A holder that has been handed the channel but has not
    /// listened yet receives nothing, which is the point of tying demand to
    /// <c>onAddContextListener</c> rather than to handover.
    ///
    /// <para><paramref name="destination"/> narrows the repeat to one holder, honouring a creating
    /// agent that already did the spec's per-listener expansion itself ("the message should be
    /// repeated back to the bridge, once for each listener with the destination set as a full
    /// `AppIdentifier`"). Without it every listening holder is sent one copy, which is the same
    /// outcome for a creator that broadcast once. Either way the creator is never sent its own
    /// message back — it is not a holder of its own channel.</para>
    /// </summary>
    private void Repeat(Entry entry, JsonElement context, BridgeParticipantIdentifier source, BridgeParticipantIdentifier? destination)
    {
        List<KeyValuePair<string, Holder>> listening;
        lock (entry.Gate)
        {
            listening = entry.Holders.Where(kv => kv.Value.Listening && Addresses(destination, kv.Key, kv.Value)).ToList();
        }
        foreach (var (key, holder) in listening)
        {
            if (holder.Session is null)
            {
                // The container plane: no socket, so the bridge publishes and the kernel's broker
                // turns it into a `broadcast` on the proxy PrivateChannel the desk is listening to.
                // The creating agent rides along because a channel id is only unique within its
                // creator — see RemoteChannelEventRequest.
                _bus.Publish(Fdc3RemoteTopics.RemoteChannel, new RemoteChannelBroadcastMessage
                {
                    ChannelId = entry.ChannelId,
                    DesktopAgent = CreatorAgentName(entry.Creator),
                    Context = context,
                });
                continue;
            }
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
                    // The creator is the source: this is its data, repeated.
                    Source = source,
                    Destination = HolderIdentity(key, holder),
                },
            });
        }
    }

    /// <summary>
    /// Does <paramref name="destination"/> name this holder? A null destination addresses everyone.
    /// The agent must match; the app members narrow further only when the creator set them, because
    /// a bridge that demanded an <c>instanceId</c> the creator never learnt would silently drop
    /// every repeat.
    /// </summary>
    private bool Addresses(BridgeParticipantIdentifier? destination, string holderKey, Holder holder)
    {
        if (destination is null) return true;
        var holderAgent = holderKey == ContainerHolderKey ? _options.ContainerAgentName : holder.Session?.AssignedName;
        if (destination.DesktopAgent is { } agent && !string.Equals(agent, holderAgent, StringComparison.Ordinal)) return false;
        if (destination.AppId is { } appId && holder.App is { } app && !string.Equals(appId, app.AppId, StringComparison.Ordinal)) return false;
        return true;
    }

    private BridgeParticipantIdentifier HolderIdentity(string holderKey, Holder holder)
    {
        var agent = holderKey == ContainerHolderKey ? _options.ContainerAgentName : holder.Session?.AssignedName ?? "unnamed";
        return holder.App is { } app
            ? new BridgeParticipantIdentifier { AppId = app.AppId, InstanceId = app.InstanceId, DesktopAgent = agent }
            : BridgeParticipantIdentifier.ForAgent(agent);
    }

    private string CreatorAgentName(ResultChannelCreator creator) => creator switch
    {
        ResultChannelCreator.Agent agent => agent.DesktopAgent,
        _ => _options.ContainerAgentName,
    };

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
    private void Release(Entry entry, string holderKey, string reason)
    {
        bool hadDemand;
        bool empty;
        lock (entry.Gate)
        {
            if (!entry.Holders.Remove(holderKey, out var holder)) return;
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
        if (!_channels.TryRemove(entry.Key, out _)) return;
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
                if (holder.Session is null)
                {
                    // The container plane's equivalent of `PrivateChannel.onDisconnect`: the kernel
                    // disconnects its proxy PrivateChannel, which is what the desk's own disconnect
                    // handler is waiting for. Same commitment as the socket branch — an ending is a
                    // message, never data merely stopping.
                    _bus.Publish(Fdc3RemoteTopics.RemoteChannel, new RemoteChannelClosedMessage
                    {
                        ChannelId = entry.ChannelId,
                        DesktopAgent = CreatorAgentName(entry.Creator),
                        Reason = reason,
                    });
                    continue;
                }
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
        ResultChannelCreator.Agent { App: { } app } agent => new BridgeParticipantIdentifier
        {
            AppId = app.AppId,
            InstanceId = app.InstanceId,
            DesktopAgent = agent.DesktopAgent,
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
        // Judged by the creator's OWN instance, not by which instance is visible for its app. Only
        // one instance per app is visible on the surface, so a second window of the app would
        // otherwise read as the first window going away and close channels whose creator is alive.
        foreach (var entry in _channels.Values.ToList())
        {
            if (entry.Creator is ResultChannelCreator.ContainerApp app && !IsLive(app))
            {
                CloseChannel(entry, $"providing app {app.AppId} is no longer live", notifyHolders: true);
            }
        }
    }

    /// <summary>The creating instance is still registered, and still as the same app.</summary>
    private bool IsLive(ResultChannelCreator.ContainerApp app) =>
        _registry.FindInstance(app.InstanceId) is { } registration
        && string.Equals(registration.AppId, app.AppId, StringComparison.Ordinal);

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
        // The bridge itself is the relay for a remote agent's channel, so its shutdown ends every
        // one of them. Closing each with `notifyHolders` is the graceful half of "the bridge went
        // away": a container holder is told, in a message, while the bus seat is still up. The
        // ungraceful half — a bridge that died without disposing — is the kernel's to notice, and it
        // does, on the bus link coming back (see `RemoteChannelLink.linkLost`).
        foreach (var entry in _channels.Values.ToList())
        {
            CloseChannel(entry, "the bridge is shutting down", notifyHolders: true);
        }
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
