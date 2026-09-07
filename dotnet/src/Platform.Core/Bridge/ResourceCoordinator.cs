using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Platform.Core.Bus;
using Platform.Core.Protocol;
using Platform.Core.Registry;

namespace Platform.Core.Bridge;

public sealed record CatalogResource
{
    public required string Uri { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public string? MimeType { get; init; }
    public IReadOnlyList<IconDefinition> Icons { get; init; } = [];
}

public sealed record ResourceReadResult
{
    public required string Uri { get; init; }
    public required string MimeType { get; init; }
    public required string Text { get; init; }
    public required bool FromCache { get; init; }
}

/// <summary>MCP resource semantics over interop channels, as the server consumes them.</summary>
public interface IResourceCoordinator : IDisposable
{
    /// <summary>Raised when new data arrives for a resource URI (drives notifications/resources/updated).</summary>
    event Action<string>? ResourceUpdated;

    IReadOnlyList<CatalogResource> List();
    void Subscribe(string uri, string subscriberKey);
    void Unsubscribe(string uri, string subscriberKey);

    /// <summary>Called when a subscriber (an MCP session, or a listen stream) ends for any reason — its subscriptions must not leak.</summary>
    void DropSubscriber(string subscriberKey);

    Task<ResourceReadResult> ReadAsync(string uri, CancellationToken ct);

    /// <summary>Replay listener counts to a just-(re)registered producer so live streams resume.</summary>
    Task ReannounceListenerCountsAsync(CapabilityRegistration registration, CancellationToken ct);

    /// <summary>Which subscriber keys are subscribed to a resource URI right now.</summary>
    IReadOnlyCollection<string> SubscribersFor(string uri);
}

/// <summary>
/// Bridges MCP resource semantics onto interop channels:
/// - MCP subscribe/unsubscribe drives `channel.listeners` lifecycle messages, so app
///   producers only run while someone is listening;
/// - inbound `channel.data` is cached and surfaced as resource-updated events;
/// - reads round-trip a `channel.snapshot` request to the producing app, with the
///   cache as fallback when the app is slow or briefly away.
/// </summary>
public sealed class ResourceCoordinator : IResourceCoordinator
{
    private sealed class ChannelState
    {
        public JsonElement? Latest;
        public DateTimeOffset? AsOf;
        /// <summary>Subscriber keys (an MCP session id, or a listen stream's own key) subscribed to this channel's resource URI.</summary>
        public readonly HashSet<string> Subscribers = [];
        /// <summary>Resource URI this channel backs — kept so subscriptions outlive the provider.</summary>
        public string? Uri;
        /// <summary>True while no live app provides the resource (tracks the transition for notifications).</summary>
        public bool ProviderMissing;
        public IDisposable? BusSubscription;
        public readonly Lock Gate = new();
    }

    private readonly IBusConnection _bus;
    private readonly ICapabilityRegistry _registry;
    private readonly BridgeOptions _options;
    private readonly ILogger _log;
    private readonly ConcurrentDictionary<string, ChannelState> _channels = new();
    // Named delegate, not an inline lambda: an anonymous handler can never be
    // detached, so Dispose would leave this object rooted by the registry's event
    // for the registry's whole lifetime.
    private readonly Action<RegistryChange> _onRegistryChanged;

    /// <summary>Raised when new data arrives for a resource URI (drives notifications/resources/updated).</summary>
    public event Action<string>? ResourceUpdated;

    public ResourceCoordinator(IBusConnection bus, ICapabilityRegistry registry, BridgeOptions options, ILogger<ResourceCoordinator> log)
    {
        _bus = bus;
        _registry = registry;
        _options = options;
        _log = log;
        _onRegistryChanged = _ => Reconcile();
        _registry.Changed += _onRegistryChanged;
    }

    public IReadOnlyList<CatalogResource> List()
    {
        return LiveResources()
            .Select(r => new CatalogResource
            {
                Uri = r.Definition.Uri,
                Name = r.Definition.Name,
                Description = r.Definition.Description,
                MimeType = r.Definition.MimeType ?? "application/json",
                Icons = r.Definition.Icons ?? [],
            })
            .ToList();
    }

    public bool TryResolveUri(string uri, out ResourceDefinition definition)
    {
        var found = LiveResources().FirstOrDefault(r => r.Definition.Uri == uri);
        definition = found.Definition!;
        return found.Definition is not null;
    }

    public void Subscribe(string uri, string subscriberKey)
    {
        if (!TryResolveUri(uri, out var def))
        {
            throw new PlatformBusException(ErrorCodes.NoHandler, $"no live app provides resource {uri}");
        }
        var state = _channels.GetOrAdd(def.Binding.ChannelId, _ => new ChannelState());
        int count;
        lock (state.Gate)
        {
            state.Subscribers.Add(subscriberKey);
            count = state.Subscribers.Count;
        }
        EnsureBusSubscription(def.Binding.ChannelId, state, def.Uri);
        PublishListeners(def.Binding.ChannelId, count);
        _log.LogInformation("subscriber {Subscriber} subscribed to {Uri}; {Count} listener(s)", Shorten(subscriberKey), uri, count);
    }

    public void Unsubscribe(string uri, string subscriberKey)
    {
        // Resolve through live registrations first, then through remembered channel
        // state: a client must be able to unsubscribe even while the provider is away.
        var channelId = TryResolveUri(uri, out var def)
            ? def.Binding.ChannelId
            : _channels.FirstOrDefault(kv => kv.Value.Uri == uri).Key;
        if (channelId is null || !_channels.TryGetValue(channelId, out var state)) return;

        int count;
        lock (state.Gate)
        {
            if (!state.Subscribers.Remove(subscriberKey)) return;
            count = state.Subscribers.Count;
        }
        PublishListeners(channelId, count);
        _log.LogInformation("subscriber {Subscriber} unsubscribed from {Uri}; {Count} listener(s)", Shorten(subscriberKey), uri, count);
        MaybeDropOrphan(channelId, state);
    }

    /// <summary>Called when a subscriber (an MCP session, or a listen stream) ends for any reason — its subscriptions must not leak.</summary>
    public void DropSubscriber(string subscriberKey)
    {
        foreach (var (channelId, state) in _channels)
        {
            int count;
            bool removed;
            lock (state.Gate)
            {
                removed = state.Subscribers.Remove(subscriberKey);
                count = state.Subscribers.Count;
            }
            if (removed)
            {
                PublishListeners(channelId, count);
                _log.LogInformation("dropped subscriber {Subscriber} from channel {Channel}; {Count} listener(s)", Shorten(subscriberKey), channelId, count);
                MaybeDropOrphan(channelId, state);
            }
        }
    }

    public async Task<ResourceReadResult> ReadAsync(string uri, CancellationToken ct)
    {
        if (!TryResolveUri(uri, out var def))
        {
            var remembered = _channels.Values.Any(s => s.Uri == uri);
            throw new PlatformBusException(
                ErrorCodes.NoHandler,
                remembered
                    ? $"the app providing {uri} is currently offline; existing subscriptions stay armed and will resume if it returns"
                    : $"no live app provides resource {uri}");
        }
        var channelId = def.Binding.ChannelId;
        var state = _channels.GetOrAdd(channelId, _ => new ChannelState());
        EnsureBusSubscription(channelId, state, def.Uri);
        var mimeType = def.MimeType ?? "application/json";

        try
        {
            var reply = await _bus.RequestAsync(
                Topics.Channel(channelId),
                new ChannelSnapshotRequest { ChannelId = channelId },
                TimeSpan.FromMilliseconds(_options.SnapshotTimeoutMs),
                ct).ConfigureAwait(false);
            var snapshot = PlatformJson.Deserialize<ChannelSnapshotResponse>(reply);
            if (snapshot is not null)
            {
                lock (state.Gate)
                {
                    state.Latest = snapshot.Data;
                    state.AsOf = DateTimeOffset.FromUnixTimeMilliseconds(snapshot.AsOf);
                }
                return new ResourceReadResult
                {
                    Uri = uri,
                    MimeType = mimeType,
                    Text = JsonSerializer.Serialize(snapshot.Data, PlatformJson.Options),
                    FromCache = false,
                };
            }
        }
        catch (PlatformBusException ex)
        {
            _log.LogWarning("snapshot for {Uri} failed ({Code}); falling back to cache", uri, ex.Code);
        }

        lock (state.Gate)
        {
            if (state.Latest is { } cached)
            {
                return new ResourceReadResult
                {
                    Uri = uri,
                    MimeType = mimeType,
                    Text = JsonSerializer.Serialize(cached, PlatformJson.Options),
                    FromCache = true,
                };
            }
        }
        throw new PlatformBusException(
            ErrorCodes.Timeout,
            $"the app providing {uri} did not answer the snapshot request and no cached data exists yet");
    }

    /// <summary>
    /// After an app (re)registers, replay current listener counts so a restarted
    /// producer resumes streams that MCP clients are still subscribed to.
    /// </summary>
    public Task ReannounceListenerCountsAsync(CapabilityRegistration registration, CancellationToken ct)
    {
        foreach (var resource in registration.Resources)
        {
            var channelId = resource.Binding.ChannelId;
            var state = _channels.GetOrAdd(channelId, _ => new ChannelState());
            EnsureBusSubscription(channelId, state, resource.Uri);
            int count;
            lock (state.Gate)
            {
                count = state.Subscribers.Count;
            }
            if (count > 0)
            {
                PublishListeners(channelId, count);
            }
        }
        return Task.CompletedTask;
    }

    private void EnsureBusSubscription(string channelId, ChannelState state, string uri)
    {
        lock (state.Gate)
        {
            state.Uri = uri;
            state.BusSubscription ??= _bus.Subscribe(Topics.Channel(channelId), env =>
            {
                if (env.Kind != MessageKind.Publish || PayloadType.Of(env.Payload) != ChannelMessageTypes.Data)
                {
                    return ValueTask.CompletedTask;
                }
                var data = PlatformJson.Deserialize<ChannelDataMessage>(env.Payload);
                if (data is null || data.ChannelId != channelId) return ValueTask.CompletedTask;
                lock (state.Gate)
                {
                    state.Latest = data.Data;
                    state.AsOf = DateTimeOffset.FromUnixTimeMilliseconds(data.PublishedAt);
                }
                ResourceUpdated?.Invoke(uri);
                return ValueTask.CompletedTask;
            });
        }
    }

    private void PublishListeners(string channelId, int count)
    {
        _bus.Publish(Topics.Channel(channelId), new ChannelListenersMessage { ChannelId = channelId, Count = count });
    }

    /// <summary>Which subscriber keys are subscribed to a resource URI right now.</summary>
    public IReadOnlyCollection<string> SubscribersFor(string uri)
    {
        // Live registration first; remembered state second, so provider-loss
        // notifications still reach subscribers of a just-departed resource.
        ChannelState? state = null;
        if (TryResolveUri(uri, out var def))
        {
            _channels.TryGetValue(def.Binding.ChannelId, out state);
        }
        state ??= _channels.Values.FirstOrDefault(s => s.Uri == uri);
        if (state is null) return [];
        lock (state.Gate)
        {
            return [.. state.Subscribers];
        }
    }

    private void Reconcile()
    {
        // A subscription belongs to the MCP-client↔bridge relationship, not to the
        // providing app: when a provider disappears (crash, close, deregistration) we
        // keep the subscriber set armed so a returning producer resumes the stream
        // (ControlPlane replays listener counts on re-registration). Only channels
        // with no subscribers AND no provider are actually dropped.
        var liveChannels = LiveResources().Select(r => r.Definition.Binding.ChannelId).ToHashSet();
        foreach (var (channelId, state) in _channels)
        {
            if (liveChannels.Contains(channelId))
            {
                lock (state.Gate)
                {
                    if (state.ProviderMissing)
                    {
                        state.ProviderMissing = false;
                        _log.LogInformation("resource channel {Channel} has a provider again", channelId);
                    }
                }
                continue;
            }

            string? uri;
            bool hasSubscribers;
            bool justWentMissing = false;
            lock (state.Gate)
            {
                uri = state.Uri;
                hasSubscribers = state.Subscribers.Count > 0;
                if (hasSubscribers && !state.ProviderMissing)
                {
                    state.ProviderMissing = true;
                    justWentMissing = true;
                }
            }

            if (hasSubscribers)
            {
                if (justWentMissing && uri is not null)
                {
                    _log.LogWarning(
                        "provider for {Uri} is gone; keeping {Channel} subscription(s) armed for resumption",
                        uri, channelId);
                    // Nudge subscribers to re-read: they'll get a clear provider-offline
                    // error (or resumed data later). The MCP spec has no
                    // "subscription revoked" notification, so updated + list_changed is
                    // the idiomatic signal pair.
                    ResourceUpdated?.Invoke(uri);
                }
                continue;
            }

            MaybeDropOrphan(channelId, state);
        }
    }

    /// <summary>Drop channel state that has neither subscribers nor a live provider.</summary>
    private void MaybeDropOrphan(string channelId, ChannelState state)
    {
        var hasProvider = LiveResources().Any(r => r.Definition.Binding.ChannelId == channelId);
        lock (state.Gate)
        {
            if (hasProvider || state.Subscribers.Count > 0) return;
        }
        if (_channels.TryRemove(channelId, out _))
        {
            lock (state.Gate)
            {
                state.BusSubscription?.Dispose();
                state.BusSubscription = null;
            }
            _log.LogInformation("resource channel {Channel} dropped (no provider, no subscribers)", channelId);
        }
    }

    private IEnumerable<(ResourceDefinition Definition, CapabilityRegistration App)> LiveResources()
    {
        // Duplicate URIs across apps: last registration wins, deterministically by appId.
        return _registry.LiveByApp()
            .SelectMany(app => app.Resources.Select(r => (Definition: r, App: app)))
            .GroupBy(x => x.Definition.Uri)
            .Select(g => g.OrderBy(x => x.App.AppId).First());
    }

    private static string Shorten(string id) => id.Length > 8 ? id[..8] : id;

    public void Dispose()
    {
        _registry.Changed -= _onRegistryChanged;
        foreach (var (_, state) in _channels)
        {
            lock (state.Gate)
            {
                state.BusSubscription?.Dispose();
            }
        }
        _channels.Clear();
    }
}
