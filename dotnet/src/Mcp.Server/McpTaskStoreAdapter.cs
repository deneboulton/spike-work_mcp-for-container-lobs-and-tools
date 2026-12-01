using System.Collections.Concurrent;
using System.Text.Json;
using Mcp.Core.Bridge;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;
using Platform.Core.Bridge;

namespace Mcp.Server;

/// <summary>
/// The ONLY place SDK task types touch our durable task state — the <c>McpSurfaceMap</c>
/// discipline applied to tasks. The 2026-07-28 revision moved tasks out of the core protocol
/// into the official <c>io.modelcontextprotocol/tasks</c> extension (SEP-2663), and the SDK
/// ships it as <c>ModelContextProtocol.Extensions.Tasks</c>: <c>WithTasks(store)</c> installs
/// an alternate-result call-tool filter that creates the task, returns the handle, runs the
/// rest of the pipeline in the background and settles the store — and serves
/// <c>tasks/get</c>/<c>tasks/update</c>/<c>tasks/cancel</c> against it. This adapter presents
/// our SDK-free <see cref="ITaskStore"/> (Core) through that interface so <c>Mcp.Core</c>
/// keeps its zero MCP-SDK dependency.
///
/// <para><b>The filter wraps the DYNAMIC handler, so there is no manual lifecycle any more.</b>
/// The extension's filter composes outside the ordinary call-tool pipeline rather than keying
/// on a matched <c>McpServerTool</c>, so a fully dynamic surface like ours is augmented like
/// any other. Cancellation is the SDK's too: <c>tasks/cancel</c> settles the record here
/// through <see cref="SetCancelledAsync"/> and, by the extension's contract, signals the
/// handler's own token; what this bridge proves for itself is the store's half — a settled
/// task is never resurrected by a late completion. The only thing the handler still has to
/// work out for itself is whether the client opted this call into tasks, because that is
/// what decides whether a desk's <c>platform.deferredResult</c> is awaited or answered
/// immediately.</para>
///
/// <para><b>Tasks are no longer session-scoped.</b> SEP-2663 addresses a task by id alone and
/// the store interface has no session parameter, so this adapter never filters by one and
/// never asks Core to. The Core record's session field is left empty rather than filled with
/// a fiction; retiring it belongs with the rest of the session-keyed code when the last
/// <c>initialize</c> client goes (TASKS.md Stage 6 phase 3).</para>
///
/// <para><b>Input requests</b> (a task that needs the human mid-flight) are held here rather
/// than in Core: our <see cref="TaskState"/> has no <c>InputRequired</c> member and the
/// pending-question set is an extension concept, not a durable-result one. The contract is
/// implemented faithfully — a task with outstanding requests reports
/// <see cref="McpTaskStatus.InputRequired"/>, and resolving them raises
/// <see cref="InputResponseReceived"/> per entry, "so the originating server [is] notified
/// even if a different server instance processes the <c>tasks/update</c> request".</para>
/// </summary>
internal sealed class McpTaskStoreAdapter : IMcpTaskStore
{
    /// <summary>
    /// SEP-2663 addresses tasks by id with no session; the Core store still records one, so
    /// this adapter writes the empty string rather than inventing a session that does not exist.
    /// </summary>
    private const string NoSession = "";

    // Bound once at options-configuration time (see AddMcpSurface): the SDK's WithTasks takes a
    // store INSTANCE at composition time, before the container exists, while ours is a DI
    // singleton whose retention window comes from bound options. Every tasks/* request is served
    // long after the options are built, so a plain volatile field is enough of a handshake.
    private volatile Binding? _binding;

    // One gate for the whole pending-question set. The three accessors (set, resolve, snapshot
    // for tasks/get) touch the same inner dictionaries, so a per-entry lock would still race a
    // wholesale replacement; the set is tiny and the operations are microseconds, so a single
    // lock is both simpler and correct.
    private readonly object _inputGate = new();
    private readonly Dictionary<string, Dictionary<string, InputRequest>> _inputRequests = new(StringComparer.Ordinal);

    private sealed record Binding(ITaskStore Store, BridgeOptions Options, IHttpContextAccessor Http);

    public event Action<InputResponseReceivedEventArgs>? InputResponseReceived;

    /// <summary>Hand the adapter the DI-resolved store, options and request accessor. Called exactly once, before any request.</summary>
    public void Bind(ITaskStore store, BridgeOptions options, IHttpContextAccessor http) => _binding = new Binding(store, options, http);

    // ---- ownership ------------------------------------------------------------------------------
    //
    // [MCP 2026-07-28] With Bridge:McpAuth=ApiKey a task belongs to the API key whose tools/call
    // created it. SEP-2663 addresses a task by id alone, so without this any client that learned
    // an id (a log line, a shared screen) could read another client's result or cancel its call.
    // The rule: a task created under key K is visible only to requests authenticated as K, and to
    // everyone else it is answered EXACTLY as an unknown task — the same error, from the same code
    // path, at the same cost (a dictionary lookup either way) — so whether a task exists never
    // leaks. With keys off, every owner is null and everything is visible, as before.
    //
    // The caller is read from IHttpContextAccessor, because the extension's store interface carries
    // no request. That makes this adapter the ONE HTTP-aware piece of the task path, kept in Server;
    // Core records the owner and never judges it. It works because the SDK flows each HTTP request's
    // ExecutionContext into the handlers it runs for that request (FlowExecutionContextFromRequests,
    // the default), so the accessor holds the request being served.
    //
    // Only the CLIENT-facing calls judge ownership: tasks/get (GetTaskAsync), tasks/update
    // (ResolveInputRequestsAsync) and tasks/cancel (via the handler wrapper GuardTaskCancel in
    // McpSurfaceExtensions, which must also stop the extension tripping the task's token). The
    // background executor's own calls (SetCompleted/Failed/Cancelled, SetInputRequests) run after
    // the creating request has ended, with no caller to judge, and are never refused.

    /// <summary>The API key id of the request being served, or null when there is none (keys off, or no request).</summary>
    private string? CallerKeyId => McpApiKeyDefaults.KeyIdOf(Bound.Http.HttpContext?.User);

    /// <summary>Whether the request being served may see this task: same owner, where both may be null.</summary>
    public bool IsVisibleToCaller(string taskId) =>
        Bound.Store.Get(taskId) is not { } record || string.Equals(record.Owner, CallerKeyId, StringComparison.Ordinal);

    /// <summary>A task id that names no task, for answering a foreign id exactly as an unknown one.</summary>
    public static string NoSuchTaskId() => "unknown-" + Guid.NewGuid().ToString("N");

    private Binding Bound => _binding ?? throw new InvalidOperationException(
        "the MCP task store was used before AddMcpSurface bound it to the platform task store");

    /// <summary>
    /// The ttl a created task advertises. SEP-2663 has no client-requested ttl any more — the
    /// server states how long the handle stays retrievable — so this is exactly our retention
    /// window (<c>Bridge:TaskRetentionMs</c>), which is the truth about how long a poll will
    /// still find the task.
    /// </summary>
    private TimeSpan Retention => TimeSpan.FromMilliseconds(Bound.Options.TaskRetentionMs);

    // Called inside the tools/call request that asked for a task, so the caller is the creator.
    public Task<McpTaskInfo> CreateTaskAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(ToTaskInfo(Bound.Store.Create(Guid.NewGuid().ToString("N"), NoSession, Retention, owner: CallerKeyId)));

    // null is the extension's "Unknown task" (-32602): a foreign task gets exactly that.
    public Task<McpTaskInfo?> GetTaskAsync(string taskId, CancellationToken cancellationToken = default) =>
        Task.FromResult(Bound.Store.Get(taskId) is { } record && string.Equals(record.Owner, CallerKeyId, StringComparison.Ordinal)
            ? ToTaskInfo(record)
            : null);

    public Task SetCompletedAsync(string taskId, JsonElement result, CancellationToken cancellationToken = default)
    {
        Bound.Store.StoreResult(taskId, TaskState.Completed, result);
        lock (_inputGate) _inputRequests.Remove(taskId);
        return Task.CompletedTask;
    }

    public Task SetFailedAsync(string taskId, JsonElement error, CancellationToken cancellationToken = default)
    {
        Bound.Store.StoreResult(taskId, TaskState.Failed, error);
        lock (_inputGate) _inputRequests.Remove(taskId);
        return Task.CompletedTask;
    }

    public Task<bool> SetCancelledAsync(string taskId, CancellationToken cancellationToken = default)
    {
        // "true if the task was successfully cancelled; false if the task does not exist or was
        // already in a terminal state" — so the verdict is read BEFORE the transition, not from
        // the record it produces (Core's Cancel is idempotent and returns the settled record).
        var before = Bound.Store.Get(taskId);
        if (before is null || before.IsTerminal) return Task.FromResult(false);
        Bound.Store.Cancel(taskId);
        lock (_inputGate) _inputRequests.Remove(taskId);
        return Task.FromResult(true);
    }

    public Task SetInputRequestsAsync(string taskId, IDictionary<string, InputRequest> inputRequests, CancellationToken cancellationToken = default)
    {
        lock (_inputGate)
        {
            _inputRequests[taskId] = new Dictionary<string, InputRequest>(inputRequests, StringComparer.Ordinal);
        }
        return Task.CompletedTask;
    }

    public Task ResolveInputRequestsAsync(string taskId, IDictionary<string, InputResponse> inputResponses, CancellationToken cancellationToken = default)
    {
        // Another key's task: answered as tasks/update answers an unknown id (an empty result),
        // and its answers are delivered to nobody — raising the event would hand this caller's
        // responses to the owner's running call.
        if (!IsVisibleToCaller(taskId)) return Task.CompletedTask;
        lock (_inputGate)
        {
            if (_inputRequests.TryGetValue(taskId, out var pending))
            {
                foreach (var key in inputResponses.Keys) pending.Remove(key);
                if (pending.Count == 0) _inputRequests.Remove(taskId);
            }
        }
        // Raised AFTER the store state is updated, per the interface's contract, and for every
        // entry the client answered rather than only the ones we were still waiting on.
        foreach (var (key, response) in inputResponses)
        {
            InputResponseReceived?.Invoke(new InputResponseReceivedEventArgs
            {
                TaskId = taskId,
                RequestId = key,
                Response = response,
            });
        }
        return Task.CompletedTask;
    }

    /// <summary>Map a Core <see cref="TaskRecord"/> onto the extension's <see cref="McpTaskInfo"/>.</summary>
    private McpTaskInfo ToTaskInfo(TaskRecord r)
    {
        Dictionary<string, InputRequest>? pending;
        lock (_inputGate)
        {
            // Snapshot under the gate: a tasks/get poll overlaps tasks/update in normal use (the
            // extension tells clients to keep polling while they answer), and enumerating the
            // live set while the resolver prunes it would throw out of the handler.
            pending = _inputRequests.TryGetValue(r.TaskId, out var requests) && requests.Count > 0
                ? new Dictionary<string, InputRequest>(requests, StringComparer.Ordinal)
                : null;
        }
        return new McpTaskInfo(
            TaskId: r.TaskId,
            // An outstanding question outranks "working": it is the only status that tells the
            // client there is something for it to do rather than to keep polling.
            Status: pending is not null && !r.IsTerminal ? McpTaskStatus.InputRequired : ToStatus(r.State),
            CreatedAt: r.CreatedAt,
            LastUpdatedAt: r.LastUpdatedAt,
            TimeToLive: r.Ttl,
            // The cadence is the bridge's to state, not the record's to remember: it is a
            // property of how long approvals take here, so it reads live from options and the
            // same value is reported on /readyz as `taskPollIntervalMs`.
            PollIntervalMs: Bound.Options.TaskPollIntervalMs,
            StatusMessage: r.StatusMessage,
            // One Core field carries the terminal payload; which of the extension's two slots it
            // belongs in is decided by the state that produced it.
            Result: r.State == TaskState.Completed ? r.Result : null,
            Error: r.State == TaskState.Failed ? r.Result : null,
            InputRequests: pending);
    }

    private static McpTaskStatus ToStatus(TaskState s) => s switch
    {
        TaskState.Working => McpTaskStatus.Working,
        TaskState.Completed => McpTaskStatus.Completed,
        TaskState.Failed => McpTaskStatus.Failed,
        TaskState.Cancelled => McpTaskStatus.Cancelled,
        _ => McpTaskStatus.Working,
    };
}
