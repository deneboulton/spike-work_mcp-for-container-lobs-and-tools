using Mcp.Core.Bridge;
using McpBridge.Server.Mcp;
using Platform.Core.Bridge;
using Platform.Core.Bus;
using Platform.Core.Registry;

namespace McpBridge.Server.Workers;

/// <summary>
/// Owns the bridge's runtime loops: connect the bus (retrying forever), attach the
/// control plane, announce bridge.hello periodically, and sweep stale registrations.
/// </summary>
public sealed class BridgeWorker(
    IBusConnection bus,
    IControlPlane controlPlane,
    ISamplingCoordinator samplingCoordinator,
    ICapabilityRegistry registry,
    ITaskStore tasks,
    BridgeNotifier notifier,
    McpLogForwarder logForwarder,
    BridgeOptions options,
    ILogger<BridgeWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        notifier.Attach();
        // Subscribe the MCP logging channel to the same lifecycle seams (registry +
        // control-plane resync) before the control plane starts producing events. The
        // forwarder is a singleton; the container disposes it (detaching) on shutdown.
        logForwarder.Attach();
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
        // The same sweep tick that evicts stale registrations also drops task records past
        // their retention window — one owned timer, both housekeeping jobs (the store's
        // sweep is a pure function of the clock, so it needs no timer of its own to dispose).
        var sweepLoop = LoopAsync(sweepTimer, () =>
        {
            registry.Sweep(TimeSpan.FromMilliseconds(options.AppTtlMs));
            tasks.SweepExpired();
        }, stoppingToken);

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
