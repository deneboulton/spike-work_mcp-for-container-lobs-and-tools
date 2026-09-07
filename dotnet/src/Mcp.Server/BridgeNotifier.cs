using ModelContextProtocol.Protocol;
using Platform.Core.Bridge;
using Platform.Core.Registry;

namespace Mcp.Server;

/// <summary>
/// Pushes bridge-side events to MCP clients, to two audiences that differ by revision:
/// - [MCP 2025-11-25] sessions, which take unsolicited notifications: registry changes →
///   tools/resources listChanged (every session), channel data → notifications/resources/updated
///   (subscribed sessions only);
/// - [MCP 2026-07-28] open <c>subscriptions/listen</c> streams, which take only the kinds they
///   were granted — "The server MUST NOT send notification types the client has not explicitly
///   requested" — each frame tagged with the stream's subscription id.
/// One event, both audiences, and the coordinator's subscriber set decides who gets a resource
/// update without knowing which kind of subscriber a key names. Notification failures are
/// logged and never propagate — a dead client must not break the event path for the healthy ones.
/// </summary>
public sealed class BridgeNotifier(
    McpSessionRegistry sessions,
    McpListenStreams streams,
    IResourceCoordinator coordinator,
    ICapabilityRegistry registry,
    ILaunchDirectory launchables,
    ILogger<BridgeNotifier> log) : IDisposable
{
    // Attach captures the exact delegates it registered so Dispose can detach them —
    // attaching an inline lambda to an event you don't own is a subscription with no
    // unsubscribe.
    private Action? _detach;

    public void Attach()
    {
        Action onLaunchablesChanged =
            // Launch metadata feeds targetAppId enums, so a directory change is a tool
            // surface change too (kernel topology only; the directory is inert otherwise).
            () => OnRegistryChanged(new RegistryChange(ToolsChanged: true, ResourcesChanged: false));

        registry.Changed += OnRegistryChanged;
        coordinator.ResourceUpdated += OnResourceUpdated;
        launchables.Changed += onLaunchablesChanged;
        _detach = () =>
        {
            registry.Changed -= OnRegistryChanged;
            coordinator.ResourceUpdated -= OnResourceUpdated;
            launchables.Changed -= onLaunchablesChanged;
        };
    }

    public void Dispose()
    {
        _detach?.Invoke();
        _detach = null;
    }

    private void OnRegistryChanged(RegistryChange change)
    {
        foreach (var (sessionId, server) in sessions.All())
        {
            _ = NotifySafeAsync(sessionId, async () =>
            {
                if (change.ToolsChanged)
                {
                    await server.SendNotificationAsync(NotificationMethods.ToolListChangedNotification, CancellationToken.None);
                }
                if (change.ResourcesChanged)
                {
                    await server.SendNotificationAsync(NotificationMethods.ResourceListChangedNotification, CancellationToken.None);
                }
            });
        }
        foreach (var stream in streams.All())
        {
            // A stream is told about a change only if it asked for that kind; a session, above,
            // is told about every change, because that is what a session's listChanged means.
            _ = NotifySafeAsync(stream.Key, async () =>
            {
                if (change.ToolsChanged && stream.Granted.ToolsListChanged == true)
                {
                    await McpListenStreams.SendAsync(stream, NotificationMethods.ToolListChangedNotification, null, CancellationToken.None);
                }
                if (change.ResourcesChanged && stream.Granted.ResourcesListChanged == true)
                {
                    await McpListenStreams.SendAsync(stream, NotificationMethods.ResourceListChangedNotification, null, CancellationToken.None);
                }
            });
        }
    }

    private void OnResourceUpdated(string uri)
    {
        foreach (var subscriber in coordinator.SubscribersFor(uri))
        {
            // The coordinator hands back keys, not kinds; which registry a key belongs to is what
            // decides the delivery model, and a key in neither is a subscriber that has already
            // gone (its stream or session ended between the coordinator's answer and this send).
            if (sessions.Find(subscriber) is { } server)
            {
                _ = NotifySafeAsync(subscriber, () =>
                    server.SendNotificationAsync(
                        NotificationMethods.ResourceUpdatedNotification,
                        new ResourceUpdatedNotificationParams { Uri = uri },
                        cancellationToken: CancellationToken.None));
            }
            else if (streams.Find(subscriber) is { } stream)
            {
                _ = NotifySafeAsync(subscriber, () =>
                    McpListenStreams.SendAsync(
                        stream,
                        NotificationMethods.ResourceUpdatedNotification,
                        new System.Text.Json.Nodes.JsonObject { ["uri"] = uri },
                        CancellationToken.None));
            }
        }
    }

    private async Task NotifySafeAsync(string sessionId, Func<Task> send)
    {
        try
        {
            await send().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            log.LogWarning("notification to mcp session {Session} failed: {Error}", sessionId, ex.Message);
        }
    }
}
