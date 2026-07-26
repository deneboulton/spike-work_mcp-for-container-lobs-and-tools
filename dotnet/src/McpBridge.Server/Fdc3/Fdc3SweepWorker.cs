using Fdc3.Core.Connection;

namespace McpBridge.Server.Fdc3;

/// <summary>
/// Drives the FDC3 session registry's time-dependent transitions — handshake deadlines, TTL
/// degradation, degraded-grace closure — and wires the state machine's <c>Draining</c> state
/// to the host's real shutdown rather than to a bespoke lifecycle of its own.
///
/// Time is read exclusively through the injected <see cref="TimeProvider"/>, here and in the
/// registry, which is what lets every deadline in the state machine be tested against a fake
/// clock instead of a sleep.
/// </summary>
public sealed class Fdc3SweepWorker(
    IAgentSessionRegistry registry,
    Fdc3BridgeOptions options,
    TimeProvider time,
    ILogger<Fdc3SweepWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(options.SweepIntervalMs), time);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
            {
                await registry.SweepAsync(stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down; the drain below is the orderly exit.
        }
        finally
        {
            // Host shutdown drains every agent concurrently, so a disconnect is something the
            // bridge announces rather than something an agent discovers from a dead socket.
            log.LogInformation("fdc3 bridge draining {Count} agent(s)", registry.Connected.Count);
            await registry.DrainAllAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }
}
