using McpBridge.Core.Bridge;
using McpBridge.Core.Registry;
using ModelContextProtocol.Protocol;

namespace McpBridge.Server.Mcp;

/// <summary>
/// Pushes bridge-side events to MCP clients:
/// - registry changes → tools/resources listChanged (all sessions),
/// - channel data → notifications/resources/updated (subscribed sessions only).
/// Notification failures are logged and never propagate — a dead client must not
/// break the event path for the healthy ones.
/// </summary>
public sealed class BridgeNotifier(
    McpSessionRegistry sessions,
    ResourceCoordinator coordinator,
    CapabilityRegistry registry,
    ILogger<BridgeNotifier> log)
{
    public void Attach()
    {
        registry.Changed += OnRegistryChanged;
        coordinator.ResourceUpdated += OnResourceUpdated;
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
    }

    private void OnResourceUpdated(string uri)
    {
        foreach (var sessionId in coordinator.SessionsFor(uri))
        {
            var server = sessions.Find(sessionId);
            if (server is null) continue;
            _ = NotifySafeAsync(sessionId, () =>
                server.SendNotificationAsync(
                    NotificationMethods.ResourceUpdatedNotification,
                    new ResourceUpdatedNotificationParams { Uri = uri },
                    cancellationToken: CancellationToken.None));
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
