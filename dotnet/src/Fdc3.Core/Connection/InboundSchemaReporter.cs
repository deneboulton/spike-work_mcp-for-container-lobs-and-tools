using System.Text.Json;
using System.Threading.Channels;
using Fdc3.Core.Diagnostics;
using Fdc3.Core.Protocol;
using Microsoft.Extensions.Logging;

namespace Fdc3.Core.Connection;

/// <summary>
/// Evaluates inbound frames against the vendored bridging schema OFF the receive loop, and
/// reports what it finds: a warning naming the agent, the type and the first violations, and a
/// count on <see cref="Fdc3Diagnostics.InboundSchemaViolations"/>.
///
/// <para>Why not inline: a full evaluation costs on the order of 200 µs per frame (measured, Debug
/// build), and the receive loop is the one place per socket where that cost serialises with
/// everything else the agent sends. A warn-only report must not change the bridge's timing —
/// the outbound-bound test at the assembled host found exactly that it did, by no longer being
/// able to outrun a pump. So the loop pays for a clone of the frame (microseconds) and one
/// bounded-channel write, and a single consumer does the evaluating.</para>
///
/// <para>Why bounded, and why drop: a flood of frames from a local process must not grow this
/// process's heap on the strength of a diagnostic. The queue holds <see cref="Capacity"/> reports
/// and drops the OLDEST when full — the newest frame is the one an operator is most likely to be
/// looking for — and the drop count is carried on the next warning that does get written, so a
/// gap in the report is never a silent one.</para>
/// </summary>
internal sealed class InboundSchemaReporter : IAsyncDisposable
{
    /// <summary>Pending reports held before the oldest is discarded. Sized for a burst, not a flood.</summary>
    public const int Capacity = 1024;

    private readonly record struct Pending(string SessionId, string Agent, string Type, JsonElement Frame);

    private readonly BridgingSchemaCatalog _catalog;
    private readonly Fdc3Diagnostics? _diagnostics;
    private readonly ILogger _log;
    private readonly Channel<Pending> _queue;
    private readonly CancellationTokenSource _stopping = new();
    private readonly Task _consumer;
    private int _dropped;

    public InboundSchemaReporter(BridgingSchemaCatalog catalog, Fdc3Diagnostics? diagnostics, ILogger log)
    {
        _catalog = catalog;
        _diagnostics = diagnostics;
        _log = log;
        _queue = Channel.CreateBounded<Pending>(
            new BoundedChannelOptions(Capacity)
            {
                SingleReader = true,
                FullMode = BoundedChannelFullMode.DropOldest,
            },
            // The channel tells us about every eviction, exactly — no inference from a Count
            // snapshot that races the consumer.
            itemDropped: _ => Interlocked.Increment(ref _dropped));
        _consumer = Task.Run(ConsumeAsync);
    }

    /// <summary>
    /// Queue one frame for evaluation. <paramref name="frame"/> is CLONED here, because the
    /// caller's document is disposed when its delivery returns and the evaluation happens later.
    /// Never blocks and never throws on a full queue — that is the whole point of the design.
    /// </summary>
    public void Report(string sessionId, string agent, string type, JsonElement frame)
    {
        // TryWrite on a DropOldest channel returns true after evicting (counted by the channel's
        // own callback); false only once completed — disposal, the one case a report is
        // legitimately lost without a count.
        _queue.Writer.TryWrite(new Pending(sessionId, agent, type, frame.Clone()));
    }

    private async Task ConsumeAsync()
    {
        try
        {
            await foreach (var pending in _queue.Reader.ReadAllAsync(_stopping.Token).ConfigureAwait(false))
            {
                string? violation;
                try
                {
                    violation = _catalog.Validate(pending.Frame, FrameDirection.AgentToBridge);
                }
                catch (Exception ex)
                {
                    // A catalog fault is a bug in us, not a finding about the agent — but it must
                    // not take the reporter down and leave every later frame unreported.
                    _log.LogError(ex, "fdc3 inbound schema check failed to evaluate a `{Type}` frame", pending.Type);
                    continue;
                }
                if (violation is null) continue;

                var dropped = Interlocked.Exchange(ref _dropped, 0);
                _log.LogWarning(
                    "fdc3 session {Session} (`{Agent}`) sent a `{Type}` that violates its bridging schema: {Detail}{Dropped}",
                    pending.SessionId, pending.Agent, pending.Type, violation,
                    dropped > 0 ? $" ({dropped} earlier frame(s) went unchecked: report queue full)" : "");
                _diagnostics?.InboundSchemaViolation(
                    _catalog.Defines(pending.Type, FrameDirection.AgentToBridge) ? pending.Type : "unknown");
            }
        }
        catch (OperationCanceledException)
        {
            // Disposal.
        }
    }

    private int _disposed;

    /// <summary>
    /// Idempotent, like every disposal on this surface: the registry that owns this reporter is
    /// disposed both by the container and by the host that resolved it, and the second call must
    /// be a no-op rather than a cancel on a token source the first call already disposed.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _queue.Writer.TryComplete();
        _stopping.Cancel();
        try
        {
            await _consumer.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        _stopping.Dispose();
    }
}
