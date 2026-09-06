using System.Collections.Concurrent;
using System.Text.Json;

namespace Mcp.Core.Bridge;

/// <summary>The lifecycle state of a durable task. Mirrors the four MCP task statuses the
/// bridge can produce (the SDK's <c>input_required</c> is unused — the bridge never asks
/// the client for more input mid-task).</summary>
public enum TaskState
{
    Working,
    Completed,
    Failed,
    Cancelled,
}

/// <summary>Immutable snapshot of one task's durable state.</summary>
public sealed record TaskRecord
{
    public required string TaskId { get; init; }
    public required string SessionId { get; init; }
    public required TaskState State { get; init; }
    public string? StatusMessage { get; init; }
    /// <summary>The terminal result payload (opaque to Core — the Server stores a serialized CallToolResult).</summary>
    public JsonElement? Result { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset LastUpdatedAt { get; init; }
    /// <summary>Set once the task reaches a terminal state; drives retention.</summary>
    public DateTimeOffset? TerminalAt { get; init; }
    /// <summary>Client-requested time-to-live (capped by the store); advisory for the client's poll cadence.</summary>
    public TimeSpan? Ttl { get; init; }

    public bool IsTerminal => State is TaskState.Completed or TaskState.Failed or TaskState.Cancelled;
}

/// <summary>
/// Durable task state behind a seam, SDK-free. This is the whole point of the seam: the
/// final 2026-07-28 revision moves tasks from experimental core to an official extension
/// (SEP-2663; polling via <c>tasks/get</c>, no <c>tasks/result</c>), and a production
/// deployment wants a persistent store (a bridge restart
/// today loses every pending task — see the retention/restart notes in ARCHITECTURE).
/// Both migrations are a swap of this interface's implementation; nothing in the bridge's
/// dispatch path or the MCP mapping (the Server adapter) changes.
///
/// <para>The store also owns per-task cancellation: <see cref="TokenFor"/> hands the
/// executor a token that <see cref="Cancel"/> trips, so an MCP <c>tasks/cancel</c> —
/// routed here through the Server adapter — interrupts a task that is still waiting on a
/// human decision.</para>
/// </summary>
public interface ITaskStore
{
    /// <summary>Create a Working task under the given id, session and (already-capped) ttl.</summary>
    TaskRecord Create(string taskId, string sessionId, TimeSpan? ttl);

    /// <summary>Fetch a task; when <paramref name="sessionId"/> is given, only if it owns the task.</summary>
    TaskRecord? Get(string taskId, string? sessionId = null);

    /// <summary>All non-swept tasks for a session (all sessions when null).</summary>
    IReadOnlyList<TaskRecord> List(string? sessionId);

    /// <summary>Update a non-terminal task's status message (used to mark Working with a note).</summary>
    TaskRecord? UpdateStatus(string taskId, TaskState state, string? statusMessage);

    /// <summary>Settle a task terminally with its result payload; disposes its cancellation source.</summary>
    TaskRecord? StoreResult(string taskId, TaskState terminal, JsonElement result);

    /// <summary>The stored terminal result payload, if any.</summary>
    JsonElement? GetResult(string taskId, string? sessionId = null);

    /// <summary>Mark a task Cancelled and trip its cancellation token.</summary>
    TaskRecord? Cancel(string taskId, string? sessionId = null);

    /// <summary>The cancellation token a task's executor should honour (None once terminal/unknown).</summary>
    CancellationToken TokenFor(string taskId);

    /// <summary>Drop terminal records whose retention window has elapsed; returns how many were swept.</summary>
    int SweepExpired();
}

/// <summary>
/// In-memory <see cref="ITaskStore"/> with an explicit retention window: a terminal task
/// stays retrievable (tasks/get, tasks/result) for <c>retention</c> after it settles, then
/// is swept. Everything is process-local — a bridge restart loses all of it, which is the
/// deliberate bound the seam exists to let a durable implementation replace.
/// </summary>
public sealed class InMemoryTaskStore(TimeProvider time, TimeSpan retention) : ITaskStore, IDisposable
{
    private sealed class Entry
    {
        public required TaskRecord Record;
        public CancellationTokenSource? Cts;
    }

    private readonly ConcurrentDictionary<string, Entry> _tasks = new();
    private bool _disposed;

    public TaskRecord Create(string taskId, string sessionId, TimeSpan? ttl)
    {
        var now = time.GetUtcNow();
        var record = new TaskRecord
        {
            TaskId = taskId,
            SessionId = sessionId,
            State = TaskState.Working,
            CreatedAt = now,
            LastUpdatedAt = now,
            Ttl = ttl,
        };
        _tasks[taskId] = new Entry { Record = record, Cts = new CancellationTokenSource() };
        return record;
    }

    public TaskRecord? Get(string taskId, string? sessionId = null) =>
        TryOwned(taskId, sessionId, out var entry) ? entry.Record : null;

    public IReadOnlyList<TaskRecord> List(string? sessionId) =>
        [.. _tasks.Values
            .Where(e => sessionId is null || e.Record.SessionId == sessionId)
            .Select(e => e.Record)
            .OrderBy(r => r.CreatedAt)];

    public TaskRecord? UpdateStatus(string taskId, TaskState state, string? statusMessage)
    {
        if (!_tasks.TryGetValue(taskId, out var entry)) return null;
        lock (entry)
        {
            if (entry.Record.IsTerminal) return entry.Record; // never revive a settled task
            entry.Record = entry.Record with
            {
                State = state,
                StatusMessage = statusMessage,
                LastUpdatedAt = time.GetUtcNow(),
            };
            return entry.Record;
        }
    }

    public TaskRecord? StoreResult(string taskId, TaskState terminal, JsonElement result)
    {
        if (!_tasks.TryGetValue(taskId, out var entry)) return null;
        lock (entry)
        {
            // A cancel that raced ahead wins — don't overwrite a Cancelled terminal with a
            // late Completed/Failed from the (now cancelled) executor.
            if (entry.Record.State == TaskState.Cancelled) return entry.Record;
            var now = time.GetUtcNow();
            entry.Record = entry.Record with
            {
                State = terminal,
                Result = result.Clone(),
                LastUpdatedAt = now,
                TerminalAt = now,
            };
            DisposeCts(entry);
            return entry.Record;
        }
    }

    public JsonElement? GetResult(string taskId, string? sessionId = null) =>
        TryOwned(taskId, sessionId, out var entry) ? entry.Record.Result : null;

    public TaskRecord? Cancel(string taskId, string? sessionId = null)
    {
        if (!TryOwned(taskId, sessionId, out var entry)) return null;
        lock (entry)
        {
            if (!entry.Record.IsTerminal)
            {
                var now = time.GetUtcNow();
                entry.Record = entry.Record with { State = TaskState.Cancelled, LastUpdatedAt = now, TerminalAt = now };
            }
            var cts = entry.Cts;
            // Trip cancellation OUTSIDE nothing special — but do it before disposing.
            try { cts?.Cancel(); } catch (ObjectDisposedException) { }
            DisposeCts(entry);
            return entry.Record;
        }
    }

    public CancellationToken TokenFor(string taskId) =>
        _tasks.TryGetValue(taskId, out var entry) && entry.Cts is { } cts && !cts.IsCancellationRequested
            ? cts.Token
            : CancellationToken.None;

    public int SweepExpired()
    {
        var cutoff = time.GetUtcNow() - retention;
        var swept = 0;
        foreach (var (id, entry) in _tasks)
        {
            if (entry.Record is { IsTerminal: true, TerminalAt: { } t } && t <= cutoff && _tasks.TryRemove(id, out var removed))
            {
                DisposeCts(removed);
                swept++;
            }
        }
        return swept;
    }

    private bool TryOwned(string taskId, string? sessionId, out Entry entry)
    {
        if (_tasks.TryGetValue(taskId, out entry!) && (sessionId is null || entry.Record.SessionId == sessionId))
        {
            return true;
        }
        entry = null!;
        return false;
    }

    private static void DisposeCts(Entry entry)
    {
        entry.Cts?.Dispose();
        entry.Cts = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var entry in _tasks.Values) DisposeCts(entry);
        _tasks.Clear();
    }
}
