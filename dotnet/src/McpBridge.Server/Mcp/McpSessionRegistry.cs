using System.Collections.Concurrent;
using ModelContextProtocol.Server;

namespace McpBridge.Server.Mcp;

/// <summary>
/// Tracks live MCP sessions so bridge-side events (registry changes, resource data)
/// can be pushed as notifications. Sessions are added/removed by the HTTP transport's
/// RunSessionHandler.
/// </summary>
public sealed class McpSessionRegistry
{
    // A monotonic connect-sequence rides each entry so consumers can order sessions by
    // recency (the sampling broker picks the most recently connected capable client). A
    // ConcurrentDictionary has no insertion order of its own, so we stamp one explicitly.
    private readonly ConcurrentDictionary<string, (long Sequence, McpServer Server)> _sessions = new();
    private long _sequence;

    public int Count => _sessions.Count;

    public string Add(McpServer server)
    {
        var id = server.SessionId ?? Guid.NewGuid().ToString();
        _sessions[id] = (Interlocked.Increment(ref _sequence), server);
        return id;
    }

    public void Remove(string sessionId) => _sessions.TryRemove(sessionId, out _);

    public IReadOnlyCollection<(string SessionId, McpServer Server)> All() =>
        _sessions.Select(kv => (kv.Key, kv.Value.Server)).ToList();

    /// <summary>Every session with its connect-sequence, so callers can pick by recency.</summary>
    public IReadOnlyCollection<(string SessionId, long Sequence, McpServer Server)> AllWithSequence() =>
        _sessions.Select(kv => (kv.Key, kv.Value.Sequence, kv.Value.Server)).ToList();

    public McpServer? Find(string sessionId) =>
        _sessions.GetValueOrDefault(sessionId).Server;
}
