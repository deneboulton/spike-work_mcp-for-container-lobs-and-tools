using System.Diagnostics;
using System.Text.Json;
using Fdc3.Core.Intents;
using Fdc3.Core.Protocol;
using Microsoft.Extensions.Logging.Abstractions;
using Platform.Core.Bridge;
using Platform.Core.Bus;
using Platform.Core.Diagnostics;
using Platform.Core.Protocol;

namespace Fdc3.Core.Tests;

/// <summary>
/// The bus seat's one job beyond binding a payload: handing the gateway the trace context the
/// envelope arrived with, so the FDC3 spans a container-origin request produces are children
/// of the container's span rather than roots. Asserted through a recording gateway because
/// what the coordinator forwards is the whole of what is under test here.
/// </summary>
public sealed class RemoteIntentCoordinatorTests
{
    private sealed class RecordingGateway : IRemoteIntentGateway
    {
        public readonly List<(string Operation, ActivityContext Trace)> Seen = [];

        public Task<RemoteFindIntentResponse> FindIntentAsync(RemoteFindIntentRequest request, CancellationToken ct, ActivityContext trace = default)
        {
            Seen.Add((RemoteIntentMessageTypes.FindIntent, trace));
            return Task.FromResult(new RemoteFindIntentResponse { AppIntent = new AppIntent { Intent = new IntentMetadata { Name = request.Intent }, Apps = [] } });
        }

        public Task<RemoteFindIntentsByContextResponse> FindIntentsByContextAsync(RemoteFindIntentsByContextRequest request, CancellationToken ct, ActivityContext trace = default)
        {
            Seen.Add((RemoteIntentMessageTypes.FindIntentsByContext, trace));
            return Task.FromResult(new RemoteFindIntentsByContextResponse { AppIntents = [] });
        }

        public Task<RemoteRaiseIntentResponse> RaiseIntentAsync(RemoteRaiseIntentRequest request, CancellationToken ct, ActivityContext trace = default)
        {
            Seen.Add((RemoteIntentMessageTypes.RaiseIntent, trace));
            return Task.FromResult(RemoteRaiseIntentResponse.Failed(ResolveError.NoAppsFound, "recording only", RemoteRaisePhase.Resolution));
        }

        public RemoteChannelEventAck ChannelEvent(RemoteChannelEventRequest request) => RemoteChannelEventAck.Ok();
    }

    private static async Task<BusConnection> ConnectAsync(BusHub hub, string appId)
    {
        var bus = new BusConnection(appId, new LocalHubTransport(hub), NullLogger<BusConnection>.Instance,
            new BusConnectionOptions { DefaultRequestTimeout = TimeSpan.FromSeconds(2) });
        await bus.StartAsync(CancellationToken.None);
        return bus;
    }

    private static JsonElement Instrument() =>
        JsonDocument.Parse("""{ "type": "fdc3.instrument", "id": { "ticker": "AAPL" } }""").RootElement.Clone();

    [Fact]
    public async Task Every_remote_request_hands_the_gateway_the_trace_context_the_envelope_carried()
    {
        var hub = new BusHub(NullLogger<BusHub>.Instance);
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        await using var kernelBus = await ConnectAsync(hub, "platform-kernel");
        var gateway = new RecordingGateway();
        using var coordinator = new RemoteIntentCoordinator(bridgeBus, gateway, new BridgeOptions(), NullLogger<RemoteIntentCoordinator>.Instance);
        coordinator.Attach();

        // The kernel relays the desk's context verbatim, so what arrives here is the container's
        // span; the coordinator's job is to make it the parent of whatever the gateway records.
        const string traceId = "0af7651916cd43dd8448eb211c80319c";
        const string spanId = "00f067aa0ba902b7";
        using var source = new ActivitySource("RemoteIntentCoordinatorTests");
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == "RemoteIntentCoordinatorTests",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);
        using var container = source.StartActivity("desk", ActivityKind.Internal, TraceContext.Parse($"00-{traceId}-{spanId}-01"));
        Assert.NotNull(container);

        await kernelBus.RequestAsync(Fdc3RemoteTopics.Remote, new RemoteFindIntentRequest { Intent = "ViewChart" }, null, CancellationToken.None);
        await kernelBus.RequestAsync(Fdc3RemoteTopics.Remote, new RemoteFindIntentsByContextRequest { Context = Instrument() }, null, CancellationToken.None);
        await kernelBus.RequestAsync(Fdc3RemoteTopics.Remote, new RemoteRaiseIntentRequest
        {
            Intent = "ViewChart",
            Context = Instrument(),
            App = new AppIdentifier { AppId = "blotter", DesktopAgent = "zenith" },
        }, null, CancellationToken.None);

        Assert.Equal(3, gateway.Seen.Count);
        Assert.All(gateway.Seen, seen =>
        {
            Assert.Equal(container.TraceId, seen.Trace.TraceId);
            Assert.Equal(container.SpanId, seen.Trace.SpanId);
            // Load-bearing, not decoration: on the in-process hub the requester's flow runs
            // INTO the coordinator's handler, so `Activity.Current.Context` would match the
            // two ids above just as well. Only a context parsed off the envelope is remote —
            // this line is what proves the coordinator read the wire, not the ambient.
            Assert.True(seen.Trace.IsRemote);
        });
    }

    [Fact]
    public async Task An_envelope_without_trace_context_hands_the_gateway_the_default_context()
    {
        var hub = new BusHub(NullLogger<BusHub>.Instance);
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        await using var kernelBus = await ConnectAsync(hub, "platform-kernel");
        var gateway = new RecordingGateway();
        using var coordinator = new RemoteIntentCoordinator(bridgeBus, gateway, new BridgeOptions(), NullLogger<RemoteIntentCoordinator>.Instance);
        coordinator.Attach();

        Assert.Null(Activity.Current);
        await kernelBus.RequestAsync(Fdc3RemoteTopics.Remote, new RemoteFindIntentRequest { Intent = "ViewChart" }, null, CancellationToken.None);

        var seen = Assert.Single(gateway.Seen);
        Assert.Equal(default, seen.Trace);
    }

    /// <summary>
    /// Only the container's provider asks these questions: its broker is the one producer of
    /// `fdc3.remote.*` requests. Answering any other bus participant would let it drive discovery
    /// and raises at connected peer agents under whatever source app it chose to name. The check
    /// compares the envelope's claimed source with the trusted registrar, the same rule (and the
    /// same honest limit: a claim, where the transport does not attest) as "only the provider may
    /// register".
    /// </summary>
    [Fact]
    public async Task A_remote_request_from_anyone_but_the_provider_is_refused_unauthorized()
    {
        var hub = new BusHub(NullLogger<BusHub>.Instance);
        await using var bridgeBus = await ConnectAsync(hub, "mcp-bridge");
        await using var stranger = await ConnectAsync(hub, "some-desk");
        var gateway = new RecordingGateway();
        using var coordinator = new RemoteIntentCoordinator(bridgeBus, gateway, new BridgeOptions(), NullLogger<RemoteIntentCoordinator>.Instance);
        coordinator.Attach();

        var refusal = await Assert.ThrowsAsync<PlatformBusException>(() =>
            stranger.RequestAsync(Fdc3RemoteTopics.Remote, new RemoteFindIntentRequest { Intent = "ViewChart" }, null, CancellationToken.None));

        Assert.Equal(ErrorCodes.Unauthorized, refusal.Code);
        Assert.Empty(gateway.Seen);
    }
}
