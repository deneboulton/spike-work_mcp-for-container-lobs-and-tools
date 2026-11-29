using Fdc3.Core.Intents;

namespace Fdc3.Server;

/// <summary>
/// Attaches the FDC3 surface's bus handler for container-originated remote intents
/// (<c>platform/fdc3/remote</c>) and detaches it at shutdown.
///
/// A hosted service with no loop, on purpose. The attach must happen BEFORE the bus connects —
/// a handler registered after the first request has arrived would look like a bridge that
/// silently ignores the container — and hosted services start in registration order, so the FDC3
/// surface (registered ahead of the host's <c>BridgeWorker</c>, which owns
/// <c>IBusConnection.StartAsync</c>) is guaranteed to be listening first. The attach is done here,
/// inside <c>StartAsync</c>, because that order binds only work done inside a start call.
///
/// <para>Attached in every topology and whether or not the bridging surface is enabled. The
/// provider's broker asks whenever it is installed, which includes an app-direct bridge beside a
/// running provider window, and it waits on its own deadlines (seconds for discovery, a minute for
/// a raise) for an answer. Silence would cost every container discovery that wait; an answer is
/// cheap and correct: with no agents connected, discovery is empty and a raise at a named agent is
/// <c>DesktopAgentNotFound</c>. Who may ask is the coordinator's rule (the provider only).</para>
///
/// Why not fold it into <see cref="Fdc3SweepWorker"/>: that worker's whole contract is the
/// registry's time-dependent transitions, and a shutdown drain living beside a bus subscription
/// would tie two unrelated lifecycles together.
/// </summary>
public sealed class Fdc3RemoteIntentWorker(IRemoteIntentCoordinator coordinator) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        coordinator.Attach();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        coordinator.Dispose();
        return Task.CompletedTask;
    }
}
