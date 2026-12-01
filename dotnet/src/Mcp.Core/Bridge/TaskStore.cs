using System.Collections.Concurrent;
using System.Text.Json;

namespace Mcp.Core.Bridge;

/// <summary>The lifecycle state of a durable task: the four terminal-or-working statuses the
/// bridge records. The extension's fifth, <c>input_required</c>, is an outstanding-question
/// overlay the Server adapter reports on top of <see cref="Working"/>, not a durable state of
/// the result.</summary>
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
    /// <summary>The time-to-live advertised on the task handle — how long a poll will still find it.</summary>
    public TimeSpan? Ttl { get; init; }

    /// <summary>
    /// Who created the task, as an opaque principal id (the Server stores the creating API key's id),
    /// or null when callers are not authenticated. The store records it and never judges it: whether
    /// a caller may see a task is the front end's decision, because only the front end knows who the
    /// caller is. Set once at creation and carried through every transition.
    /// </summary>
    public string? Owner { get; init; }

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
/// <para>Cancellation is a state transition here, not a signal: <see cref="Cancel"/> settles
/// the record, and a terminal record is never overwritten by a result that arrives later.
/// Interrupting the work itself is the front end's job (the MCP tasks extension signals the
/// handler's own token), which is why the store hands out no tokens.</para>
/// </summary>
public interface ITaskStore
{
    /// <summary>Create a Working task under the given id, session, (already-capped) ttl and optional owner.</summary>
    TaskRecord Create(string taskId, string sessionId, TimeSpan? ttl, string? owner = null);

    /// <summary>Fetch a task; when <paramref name="sessionId"/> is given, only if it owns the task.</summary>
    TaskRecord? Get(string taskId, string? sessionId = null);

    /// <summary>All non-swept tasks for a session (all sessions when null).</summary>
    IReadOnlyList<TaskRecord> List(string? sessionId);

    /// <summary>Update a non-terminal task's status message (used to mark Working with a note).</summary>
    TaskRecord? UpdateStatus(string taskId, TaskState state, string? statusMessage);

    /// <summary>Settle a task terminally with its result payload; a no-op on a task already settled (the first settlement wins).</summary>
    TaskRecord? StoreResult(string taskId, TaskState terminal, JsonElement result);

    /// <summary>The stored terminal result payload, if any.</summary>
    JsonElement? GetResult(string taskId, string? sessionId = null);

    /// <summary>Mark a task Cancelled (terminal); idempotent, and a no-op on an already-settled task.</summary>
    TaskRecord? Cancel(string taskId, string? sessionId = null);

    /// <summary>Drop terminal records whose retention window has elapsed; returns how many were swept.</summary>
    int SweepExpired();
}

/// <summary>
/// In-memory <see cref="ITaskStore"/> with an explicit retention window: a terminal task
/// stays retrievable (tasks/get) for <c>retention</c> after it settles, then
/// is swept. Everything is process-local — a bridge restart loses all of it, which is the
/// deliberate bound the seam exists to let a durable implementation replace.
/// </summary>
public sealed class InMemoryTaskStore(TimeProvider time, TimeSpan retention) : ITaskStore
{
    private sealed class Entry
    {
        public required TaskRecord Record;
    }

    private readonly ConcurrentDictionary<string, Entry> _tasks = new();

    public TaskRecord Create(string taskId, string sessionId, TimeSpan? ttl, string? owner = null)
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
            Owner = owner,
        };
        _tasks[taskId] = new Entry { Record = record };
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
            // The first settlement wins, whatever it was. A cancel that raced ahead must not be
            // revived by the (now cancelled) executor's late result, and a Completed or Failed
            // task must not change its answer either: a client polling tasks/get may already
            // have acted on the terminal record it saw, so a second answer would be a silent
            // contradiction rather than a correction.
            if (entry.Record.IsTerminal) return entry.Record;
            var now = time.GetUtcNow();
            entry.Record = entry.Record with
            {
                State = terminal,
                Result = result.Clone(),
                LastUpdatedAt = now,
                TerminalAt = now,
            };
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
            return entry.Record;
        }
    }

    public int SweepExpired()
    {
        var cutoff = time.GetUtcNow() - retention;
        var swept = 0;
        foreach (var (id, entry) in _tasks)
        {
            if (entry.Record is { IsTerminal: true, TerminalAt: { } t } && t <= cutoff && _tasks.TryRemove(id, out _))
            {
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

}
