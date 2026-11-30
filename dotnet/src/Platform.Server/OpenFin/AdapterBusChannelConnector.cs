using System.Text.Json;
using OpenFin.Net.Adapter;
using OpenFin.Net.Adapter.Channels;
using Platform.Core.Bridge;
using Platform.Core.Protocol;

namespace Platform.Server.OpenFin;

/// <summary>
/// The production <see cref="IBusChannelConnector"/>: OpenFin.Net.Adapter 44.146's Channel API.
///
/// <para>Adapter facts this relies on (read from the 44.146.0 assembly):</para>
/// <list type="bullet">
/// <item><c>IRuntime.GetService&lt;IChannels&gt;()</c> is how a runtime exposes the Channel API
/// (<c>RuntimeImpl.GetService</c> special-cases <c>IChannels</c> beside
/// <c>IInterApplicationBus</c>).</item>
/// <item><c>IChannels.CreateClient(ChannelConnectOptions)</c>; the options take
/// <c>(channelName, payload)</c> and a settable <c>Wait</c>. With <c>Wait</c> set, a connect that
/// finds no provider (<c>internal-nack</c>) is not failed but re-attempted when the channel is
/// created (<c>ChannelClientImpl.ConnectInternalAsync</c> and its <c>ChannelCreated</c> handler);
/// any other nack — the provider's <c>onConnection</c> throwing — faults <c>ConnectAsync</c> with a
/// <c>RuntimeApiException</c> carrying the provider's message.</item>
/// <item>Payloads are serialized with <c>JsonSerializer.SerializeToNode</c> under the adapter's own
/// options (camelCase naming). A <see cref="JsonElement"/> serializes verbatim under any options,
/// so every payload is handed over as one, built by <see cref="PlatformJson"/>; a CLR record would
/// be re-named by the adapter's policy instead of the platform's.</item>
/// <item><c>RegisterTopic&lt;T&gt;(topic, Action&lt;T&gt;)</c> deserializes the provider's dispatch
/// to <c>T</c>; registered before connecting, so no early dispatch can miss its handler.</item>
/// <item><c>IChannel.Closed</c> fires when the provider's channel is destroyed
/// (<c>ChannelDestroyed</c>) or the client disconnects; <c>IRuntime.Disconnected</c> fires when the
/// runtime connection drops. Either is "the hub is gone" for this session.</item>
/// </list>
///
/// <para>One runtime connection per session, as before: the adapter's runtime object cannot be
/// reconnected after a drop, and a stale one's late events must only ever reach the session they
/// belonged to (the transport's per-session guard handles that half).</para>
/// </summary>
public sealed class AdapterBusChannelConnector(BridgeOptions options, ILogger<AdapterBusChannelConnector> log) : IBusChannelConnector
{
    public async Task<IBusChannelClient> ConnectAsync(JsonElement connectPayload, Action<JsonElement> onDelivery, Action<string> onClosed, CancellationToken ct)
    {
        var runtimeOptions = new RuntimeOptions
        {
            Version = options.OpenFinRuntimeVersion,
            // The adapter requires a uuid and the runtime believes whatever it is given, which is
            // exactly why the bridge's role on the bus comes from the bus key and not from this.
            UUID = $"mcp-bridge-{Guid.NewGuid():N}",
            LicenseKey = options.OpenFinLicenseKey,
        };
        if (!string.IsNullOrEmpty(options.OpenFinSecurityRealm))
        {
            runtimeOptions.SecurityRealm = options.OpenFinSecurityRealm;
        }

        var runtime = new RuntimeFactory().GetRuntimeInstance(runtimeOptions);
        EventHandler runtimeDown = (_, _) => onClosed("openfin runtime disconnected");
        runtime.Disconnected += runtimeDown;
        IChannelClient? client = null;
        EventHandler? channelClosed = null;
        try
        {
            log.LogInformation("connecting to OpenFin runtime {Version}…", options.OpenFinRuntimeVersion);
            await runtime.ConnectAsync().WaitAsync(ct).ConfigureAwait(false);

            client = runtime.GetService<IChannels>().CreateClient(new ChannelConnectOptions(BusChannelActions.ChannelName, connectPayload) { Wait = true });
            client.RegisterTopic<JsonElement>(BusChannelActions.Env, onDelivery);
            channelClosed = (_, _) => onClosed("bus hub channel closed (platform provider gone)");
            client.Closed += channelClosed;

            log.LogInformation("connected to OpenFin runtime ({RuntimeId}); waiting for the bus hub ({Channel})…", runtime.RuntimeID, BusChannelActions.ChannelName);
            await client.ConnectAsync().WaitAsync(ct).ConfigureAwait(false);
            log.LogInformation("joined the container bus hub ({Channel})", BusChannelActions.ChannelName);
            return new Connected(runtime, client, runtimeDown, channelClosed, log);
        }
        catch
        {
            // Nothing of this attempt survives a failed connect: the runtime connection it opened
            // is this connector's to close, and a refused or cancelled attempt must not leave one
            // behind per retry.
            if (channelClosed is not null && client is not null) client.Closed -= channelClosed;
            runtime.Disconnected -= runtimeDown;
            await DisconnectQuietlyAsync(runtime, log).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// How long a disconnect may take. A runtime that has died answers nothing, and an unbounded
    /// await here would hold BusConnection's connect gate (ConnectAsync disconnects the previous
    /// connection first) — so a dead runtime would wedge every reconnect after it.
    /// </summary>
    private static readonly TimeSpan DisconnectTimeout = TimeSpan.FromSeconds(5);

    private static async Task DisconnectQuietlyAsync(IRuntime runtime, ILogger log)
    {
        try
        {
            await runtime.DisconnectAsync().WaitAsync(DisconnectTimeout).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            log.LogWarning("openfin disconnect failed: {Error}", ex.Message);
        }
    }

    private sealed class Connected(IRuntime runtime, IChannelClient client, EventHandler runtimeDown, EventHandler channelClosed, ILogger log) : IBusChannelClient
    {
        public Task DispatchAsync(string action, JsonElement payload) => client.DispatchAsync(action, payload);

        public async Task DisconnectAsync()
        {
            // Detached first: an orderly close is not the hub going away.
            client.Closed -= channelClosed;
            runtime.Disconnected -= runtimeDown;
            client.UnregisterTopic(BusChannelActions.Env);
            try
            {
                await client.DisconnectAsync().WaitAsync(DisconnectTimeout).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                log.LogWarning("bus hub disconnect failed: {Error}", ex.Message);
            }
            await DisconnectQuietlyAsync(runtime, log).ConfigureAwait(false);
        }
    }
}
