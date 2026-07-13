using System.Text.Json;
using McpBridge.Core.Bridge;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace McpBridge.Server.Mcp;

/// <summary>
/// Runs a task-augmented <c>tools/call</c> the way the SDK's own
/// <c>McpServerImpl.ExecuteToolAsTaskAsync</c> does — but for our fully DYNAMIC tool
/// surface, which the SDK's automatic path cannot serve.
///
/// <para><b>Why manual.</b> The SDK only augments a call whose tool is a registered
/// <c>McpServerTool</c> in the server's tool collection (it keys on
/// <c>RequestContext.MatchedPrimitive</c>). Our tools are provided at runtime by frontend
/// apps and dispatched through a single dynamic <c>WithCallToolHandler</c>, so no
/// <c>McpServerTool</c> exists to match — the SDK would ignore the task metadata entirely.
/// The metadata still deserializes onto <c>CallToolRequestParams.Task</c> and reaches our
/// handler, so we replicate the reference lifecycle here: create the task, return a
/// <c>CreateTaskResult</c> (a <see cref="CallToolResult"/> carrying the task) immediately,
/// and run the real work in the background, storing its terminal result.</para>
///
/// <para>Setting <c>McpServerOptions.TaskStore</c> still buys us the rest for free: the
/// SDK advertises the tasks capability and serves <c>tasks/get|result|list|cancel</c>
/// against the same store (via <see cref="McpTaskStoreAdapter"/>). Cancellation is honoured
/// through the Core store: a <c>tasks/cancel</c> trips the token this executor handed the
/// background work.</para>
/// </summary>
internal sealed class McpTaskExecutor(ITaskStore store, McpTaskStoreAdapter adapter, ILogger<McpTaskExecutor> log)
{
    /// <summary>
    /// Begin a task-augmented call: persist a Working task, kick off <paramref name="run"/>
    /// in the background under a cancellation token the store can trip, and return the
    /// <c>CreateTaskResult</c> the client polls against.
    /// </summary>
    public CallToolResult Begin(RequestContext<CallToolRequestParams> ctx, McpTaskMetadata meta, Func<CancellationToken, Task<CallToolResult>> run)
    {
        var sessionId = ctx.Server.SessionId ?? "unknown";
        var taskId = Guid.NewGuid().ToString("N");
        var record = store.Create(taskId, sessionId, adapter.CapTtl(meta.TimeToLive));
        var token = store.TokenFor(taskId);

        // Fire-and-forget: the response (CreateTaskResult) must go back now; the work
        // continues on a background task and settles the store when it finishes.
        _ = Task.Run(async () =>
        {
            try
            {
                var result = await run(token).ConfigureAwait(false);
                var state = result.IsError == true ? TaskState.Failed : TaskState.Completed;
                store.StoreResult(taskId, state, Serialize(result));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // A tasks/cancel already marked the record Cancelled and tripped the token;
                // there is no result to store. (Distinguished from an app-side cancellation
                // by the token guard, exactly as the SDK reference does.)
                log.LogInformation("task {TaskId} cancelled", taskId);
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "task {TaskId} failed", taskId);
                var error = new CallToolResult
                {
                    IsError = true,
                    Content = [new TextContentBlock { Text = $"task execution failed: {ex.Message}" }],
                };
                store.StoreResult(taskId, TaskState.Failed, Serialize(error));
            }
        }, CancellationToken.None);

        // The immediate reply: a CallToolResult whose `task` field IS the CreateTaskResult
        // the task spec defines — byte-identical to what the SDK's ExecuteToolAsTaskAsync
        // returns, so a task-aware client's CallToolAsTaskAsync sees exactly what it expects.
        return new CallToolResult { Task = McpTaskStoreAdapter.ToMcpTask(record) };
    }

    // tasks/result returns this JsonElement verbatim, and the client deserializes it as a
    // CallToolResult — so it must be serialized with the SDK's own options.
    private static JsonElement Serialize(CallToolResult result) =>
        JsonSerializer.SerializeToElement(result, McpJsonUtilities.DefaultOptions);
}
