using Platform.Core.Bridge;
using Platform.Core.Bus;
using Platform.Core.Registry;

namespace McpBridge.Server.Workers;

/// <summary>
/// Owns the bridge's neutral runtime loops: connect the bus (retrying forever), attach
/// the control plane and sampling coordinator, announce bridge.hello periodically, and
/// sweep stale registrations. Surface-specific lifecycle (the MCP listChanged/logging
/// forwarders, the task-store sweep) belongs to each surface's own worker, not here — the
/// host worker only touches the protocol-neutral core.
/// </summary>
public sealed class BridgeWorker(
    IBusConnection bus,
    IControlPlane controlPlane,
    ISamplingCoordinator samplingCoordinator,
    ICapabilityRegistry registry,
    BridgeOptions options,
    ILogger<BridgeWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        controlPlane.Attach();
        // Listen for app-initiated sampling requests (topology picks the topic).
        samplingCoordinator.Attach();
        await bus.StartAsync(stoppingToken).ConfigureAwait(false);
        controlPlane.PublishHello();
        log.LogInformation("bridge session {SessionId} on the bus; hello every {Hello}ms, ttl {Ttl}ms",
            controlPlane.SessionId, options.HelloIntervalMs, options.AppTtlMs);

        // `using`: PeriodicTimer holds real timer state; letting the GC find it after
        // shutdown is the kind of "works until it doesn't" laxness this worker exists
        // to model against.
        using var helloTimer = new PeriodicTimer(TimeSpan.FromMilliseconds(options.HelloIntervalMs));
        using var sweepTimer = new PeriodicTimer(TimeSpan.FromMilliseconds(options.SweepIntervalMs));

        var helloLoop = LoopAsync(helloTimer, () => controlPlane.PublishHello(), stoppingToken);
        var sweepLoop = LoopAsync(sweepTimer, () => registry.Sweep(TimeSpan.FromMilliseconds(options.AppTtlMs)), stoppingToken);

        await Task.WhenAll(helloLoop, sweepLoop).ConfigureAwait(false);
    }

    private async Task LoopAsync(PeriodicTimer timer, Action tick, CancellationToken ct)
    {
        try
        {
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    tick();
                }
                catch (Exception ex)
                {
                    log.LogError(ex, "periodic bridge task failed; continuing");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // shutdown
        }
    }
}
