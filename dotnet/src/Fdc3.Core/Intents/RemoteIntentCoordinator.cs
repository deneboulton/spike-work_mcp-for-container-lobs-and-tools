using Fdc3.Core.Protocol;
using Microsoft.Extensions.Logging;
using Platform.Core.Bridge;
using Platform.Core.Bus;
using Platform.Core.Diagnostics;
using Platform.Core.Protocol;

namespace Fdc3.Core.Intents;

/// <summary>
/// The FDC3 surface's seat on the platform bus: it serves
/// <see cref="Fdc3RemoteTopics.Remote"/>, where the container's kernel asks for what only the
/// bridge can see — the other connected Desktop Agents.
///
/// <para>Direction is what makes this a coordinator rather than part of the socket layer. Every
/// other message this assembly handles arrives on an agent's WebSocket; these arrive on the bus,
/// because the container's Desktop Agent has no socket to the bridge — it is the bridge's own
/// process-local twin (see docs/FDC3-COVERAGE.md, "Two spec roles in one process"). Shape-wise it
/// is the sibling of <c>SamplingCoordinator</c>: attach at startup, decline anything that is not
/// ours with <see cref="IgnoreRequest"/>, and let the request/response correlation do the rest.</para>
///
/// <para>Its one rule is who may ask: the container's provider only (<c>Bridge:KernelAppId</c>),
/// because only its broker originates these requests. Beyond that it binds a payload and calls
/// <see cref="IRemoteIntentGateway"/>, so the FDC3 rules stay in one place and the bus stays a
/// transport detail.</para>
/// </summary>
public interface IRemoteIntentCoordinator : IDisposable
{
    void Attach();
}

/// <inheritdoc cref="IRemoteIntentCoordinator"/>
public sealed class RemoteIntentCoordinator(
    IBusConnection bus,
    IRemoteIntentGateway gateway,
    BridgeOptions bridgeOptions,
    ILogger<RemoteIntentCoordinator> log) : IRemoteIntentCoordinator
{
    private IDisposable? _subscription;

    public void Attach() => _subscription ??= bus.HandleRequests(Fdc3RemoteTopics.Remote, HandleAsync);

    private async ValueTask<object?> HandleAsync(Envelope env, CancellationToken ct)
    {
        var type = PayloadType.Of(env.Payload);
        if (!RemoteIntentMessageTypes.IsRemoteRequest(type))
        {
            // Not ours. The topic is FDC3's alone today, but declining rather than failing is what
            // lets a second handler share it later without a coordinated change.
            return IgnoreRequest.Instance;
        }

        // Only the container's provider asks: its broker is the one producer of these requests, and
        // what they can do (discover and raise at connected peer agents, under a source app the
        // request itself names) is not something any other bus participant should be able to
        // drive. The same trust anchor as delegated registration, with the same honest limit: the
        // envelope's source is a claim wherever the transport does not attest it (section on
        // attested identity in ARCHITECTURE).
        if (!string.Equals(env.Source.AppId, bridgeOptions.KernelAppId, StringComparison.Ordinal))
        {
            log.LogWarning("fdc3 remote {Type} from {Source} refused: only {Provider} may ask", type, env.Source.AppId, bridgeOptions.KernelAppId);
            throw new PlatformBusException(ErrorCodes.Unauthorized, $"only the container's provider ({bridgeOptions.KernelAppId}) may send {type}");
        }

        switch (type)
        {
            case RemoteIntentMessageTypes.FindIntent:
            {
                var request = Bind<RemoteFindIntentRequest>(env, type);
                log.LogDebug("fdc3 remote findIntent '{Intent}' from the container", request.Intent);
                return await gateway.FindIntentAsync(request, ct, TraceContext.Of(env)).ConfigureAwait(false);
            }
            case RemoteIntentMessageTypes.FindIntentsByContext:
            {
                var request = Bind<RemoteFindIntentsByContextRequest>(env, type);
                return await gateway.FindIntentsByContextAsync(request, ct, TraceContext.Of(env)).ConfigureAwait(false);
            }
            case RemoteIntentMessageTypes.ChannelEvent:
            {
                var request = Bind<RemoteChannelEventRequest>(env, type);
                return gateway.ChannelEvent(request);
            }
            default:
            {
                var request = Bind<RemoteRaiseIntentRequest>(env, type);
                log.LogInformation("fdc3 remote raise of '{Intent}' at {App}@{Agent} from {Source}",
                    request.Intent, request.App.AppId, request.App.DesktopAgent, request.Source?.AppId ?? "(unattributed)");
                return await gateway.RaiseIntentAsync(request, ct, TraceContext.Of(env)).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Bind a payload or fail the request. A malformed frame is the sender's mistake and the
    /// structured error says so — the kernel surfaces it to the raising app rather than hanging
    /// on a request the bridge quietly dropped.
    /// </summary>
    private static T Bind<T>(Envelope env, string type) where T : class =>
        PlatformJson.Deserialize<T>(env.Payload)
        ?? throw new PlatformBusException(ErrorCodes.ProtocolError, $"malformed {type} payload");

    public void Dispose()
    {
        _subscription?.Dispose();
        _subscription = null;
    }
}
