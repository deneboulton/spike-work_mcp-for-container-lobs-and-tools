using McpBridge.Core.Protocol;

namespace McpBridge.Core.Bus;

/// <summary>
/// One connection session to the platform message fabric. Transports are dumb:
/// no reconnection, no queueing — <see cref="BusConnection"/> owns those policies.
/// Mirrors packages/interop/src/transport/transport.ts.
/// </summary>
public interface IBusTransportSession
{
    void OnEnvelope(Envelope envelope);
    /// <summary>The session is unusable; fired at most once per connect.</summary>
    void OnDown(string reason);
}

public interface IBusTransport
{
    string Name { get; }
    Task ConnectAsync(IBusTransportSession session, CancellationToken ct);
    Task SubscribeAsync(string topic, CancellationToken ct);
    Task UnsubscribeAsync(string topic, CancellationToken ct);
    Task SendAsync(Envelope envelope, CancellationToken ct);
    Task CloseAsync();
}
