using System.Text.Json;
using Mcp.Core.Bridge;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using Platform.Core.Bridge;

namespace Mcp.Server;

/// <summary>
/// The ONLY place SDK task types touch our durable task state — the McpSurfaceMap
/// discipline applied to tasks. The SDK auto-wires <c>tasks/get</c>, <c>tasks/result</c>,
/// <c>tasks/list</c> and <c>tasks/cancel</c> against whatever <see cref="IMcpTaskStore"/>
/// is set on <c>McpServerOptions.TaskStore</c>, and advertises the tasks capability; this
/// adapter presents our SDK-free <see cref="ITaskStore"/> (Core) through that interface so
/// <c>Mcp.Core</c> keeps its zero MCP-SDK dependency.
///
/// <para>The manual task lifecycle (create → run → store result) lives in
/// <see cref="McpTaskExecutor"/> and drives the Core store directly; this adapter therefore
/// exists mostly to serve the read/cancel endpoints the SDK owns. <c>CreateTaskAsync</c> /
/// <c>StoreTaskResultAsync</c> / <c>UpdateTaskStatusAsync</c> are implemented faithfully for
/// completeness, but the bridge never routes a tool call through the SDK's own
/// task-augmentation path (that requires a registered McpServerTool; our surface is fully
/// dynamic — see the spike note in the task docs).</para>
///
/// <para>Migration seam: the final 2026-07-28 revision moves tasks to an official extension
/// (SEP-2663, shipped as <c>ModelContextProtocol.Extensions.Tasks</c> with a narrower store
/// interface). That reshapes THIS adapter and the surface wiring — the Core
/// <see cref="ITaskStore"/> and the deferral machinery are untouched.</para>
/// </summary>
internal sealed class McpTaskStoreAdapter(ITaskStore store, BridgeOptions options) : IMcpTaskStore
{
    private TimeSpan Retention => TimeSpan.FromMilliseconds(options.TaskRetentionMs);

    /// <summary>Cap a client-requested ttl at our retention window (and default to it when absent).</summary>
    public TimeSpan CapTtl(TimeSpan? requested) =>
        requested is { } r && r < Retention ? r : Retention;

    public Task<McpTask> CreateTaskAsync(McpTaskMetadata taskParams, RequestId requestId, JsonRpcRequest request, string? sessionId = null, CancellationToken cancellationToken = default)
    {
        var record = store.Create(Guid.NewGuid().ToString("N"), sessionId ?? "unknown", CapTtl(taskParams.TimeToLive));
        return Task.FromResult(ToMcpTask(record));
    }

    public Task<McpTask?> GetTaskAsync(string taskId, string? sessionId = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(store.Get(taskId, sessionId) is { } r ? ToMcpTask(r) : null);

    public Task<McpTask> StoreTaskResultAsync(string taskId, McpTaskStatus status, JsonElement result, string? sessionId = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(Require(store.StoreResult(taskId, ToState(status), result), taskId));

    public Task<JsonElement> GetTaskResultAsync(string taskId, string? sessionId = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(store.GetResult(taskId, sessionId) ?? NullResult);

    public Task<McpTask> UpdateTaskStatusAsync(string taskId, McpTaskStatus status, string? statusMessage, string? sessionId = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(Require(store.UpdateStatus(taskId, ToState(status), statusMessage), taskId));

    public Task<ListTasksResult> ListTasksAsync(string? cursor = null, string? sessionId = null, CancellationToken cancellationToken = default) =>
        // No pagination: the desk's task volume is tiny and a cursor would be theatre.
        Task.FromResult(new ListTasksResult { Tasks = [.. store.List(sessionId).Select(ToMcpTask)] });

    public Task<McpTask> CancelTaskAsync(string taskId, string? sessionId = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(Require(store.Cancel(taskId, sessionId), taskId));

    private static McpTask Require(TaskRecord? record, string taskId) =>
        record is not null ? ToMcpTask(record) : throw new McpException($"task not found: '{taskId}'");

    private static readonly JsonElement NullResult = JsonDocument.Parse("null").RootElement.Clone();

    /// <summary>Map a Core <see cref="TaskRecord"/> onto the SDK's wire <see cref="McpTask"/>.</summary>
    public static McpTask ToMcpTask(TaskRecord r) => new()
    {
        TaskId = r.TaskId,
        Status = ToStatus(r.State),
        StatusMessage = r.StatusMessage,
        CreatedAt = r.CreatedAt,
        LastUpdatedAt = r.LastUpdatedAt,
        TimeToLive = r.Ttl,
    };

    private static McpTaskStatus ToStatus(TaskState s) => s switch
    {
        TaskState.Working => McpTaskStatus.Working,
        TaskState.Completed => McpTaskStatus.Completed,
        TaskState.Failed => McpTaskStatus.Failed,
        TaskState.Cancelled => McpTaskStatus.Cancelled,
        _ => McpTaskStatus.Working,
    };

    private static TaskState ToState(McpTaskStatus s) => s switch
    {
        McpTaskStatus.Completed => TaskState.Completed,
        McpTaskStatus.Failed => TaskState.Failed,
        McpTaskStatus.Cancelled => TaskState.Cancelled,
        _ => TaskState.Working, // Working / InputRequired both map to our Working
    };
}
