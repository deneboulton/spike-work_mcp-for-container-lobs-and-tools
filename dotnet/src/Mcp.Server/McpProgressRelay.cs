using System.Diagnostics;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Platform.Core.Protocol;

namespace Mcp.Server;

/// <summary>
/// Relays the neutral <see cref="InvocationProgress"/> frames the Core dispatcher
/// surfaces onto the MCP client, in two independent lenses:
///
/// 1. <c>notifications/progress</c> — only when the client attached a
///    <c>progressToken</c> to its tools/call. Throttled (min interval, drop-not-queue)
///    as a second line of defence so a chatty router cannot flood the session; the
///    router already bounds/throttles upstream, this just guarantees it session-side.
/// 2. the MCP logging channel (<see cref="McpLogForwarder.LaunchStage"/>) — always, so a
///    client that turned logging up but sent no progressToken still sees the hop story.
///
/// Advisory throughout: every send is fire-and-forget and swallows its own failure, so a
/// progress hiccup can never fail the tool call it narrates. Progress is monotonic because
/// the upstream reporter owns the counter — dropping frames here preserves that (we only
/// ever skip values, never reorder them). Progress never extends any deadline.
/// </summary>
public sealed class McpProgressRelay(
    McpServer server,
    ProgressToken? token,
    McpLogForwarder logForwarder,
    TimeSpan throttle,
    ILogger logger,
    string? keyId = null) : IProgress<InvocationProgress>
{
    private readonly Stopwatch _sinceSent = Stopwatch.StartNew();
    private bool _everSent;

    public void Report(InvocationProgress frame)
    {
        // Log lens: unconditional (the log channel does its own level filtering).
        if (!string.IsNullOrEmpty(frame.Message))
        {
            // To the calling key's sessions only, when keys are on (see McpLogForwarder).
            logForwarder.LaunchStage(frame.Message!, keyId);
        }

        // Progress lens: only if the client asked for it, and only past the throttle.
        if (token is not { } t) return;
        if (_everSent && _sinceSent.Elapsed < throttle) return;
        _everSent = true;
        _sinceSent.Restart();

        var value = new ProgressNotificationValue
        {
            // The SDK models progress as float; our neutral frame carries double. The
            // counter is a small monotonic integer in practice, so the narrowing is lossless.
            Progress = (float)frame.Progress,
            Total = (float?)frame.Total,
            Message = frame.Message,
        };
        _ = SendSafeAsync(t, value);
    }

    private async Task SendSafeAsync(ProgressToken t, ProgressNotificationValue value)
    {
        try
        {
            await server.NotifyProgressAsync(t, value, options: null, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogDebug("progress notification dropped: {Error}", ex.Message);
        }
    }
}
