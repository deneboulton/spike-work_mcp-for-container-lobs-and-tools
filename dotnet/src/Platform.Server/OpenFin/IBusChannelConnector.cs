using System.Text.Json;

namespace Platform.Server.OpenFin;

/// <summary>
/// One connected client of the container's bus hub channel. The slice of OpenFin.Net.Adapter's
/// <c>IChannelClient</c> the transport uses, as a seam so <see cref="OpenFinTransport"/>'s own
/// rules (refusal mapping, loopback, the down-once guard) are testable without a runtime.
/// </summary>
public interface IBusChannelClient
{
    /// <summary>
    /// Dispatch an action to the hub. Faults with the hub handler's rejection text when the hub
    /// refuses (see <c>BusRefusal</c>), or with the adapter's own error when the fabric fails.
    /// </summary>
    Task DispatchAsync(string action, JsonElement payload);

    /// <summary>Leave the channel and release everything the connection owns (its runtime included).</summary>
    Task DisconnectAsync();
}

/// <summary>Opens <see cref="IBusChannelClient"/>s; one per transport session.</summary>
public interface IBusChannelConnector
{
    /// <summary>
    /// Connect to the hub, waiting until it exists.
    /// </summary>
    /// <param name="connectPayload">The connect payload (<c>{ key }</c>).</param>
    /// <param name="onDelivery">Called with each <c>env</c> the hub dispatches to this client.</param>
    /// <param name="onClosed">Called when the channel or the runtime goes away; may be called more than once.</param>
    /// <param name="ct">Cancels the wait.</param>
    Task<IBusChannelClient> ConnectAsync(JsonElement connectPayload, Action<JsonElement> onDelivery, Action<string> onClosed, CancellationToken ct);
}
