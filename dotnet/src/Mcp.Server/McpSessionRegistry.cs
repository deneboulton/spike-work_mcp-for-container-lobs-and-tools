using System.Collections.Concurrent;
using Mcp.Core.Diagnostics;
using ModelContextProtocol.Server;

namespace Mcp.Server;

/// <summary>
/// Tracks live MCP sessions so bridge-side events (registry changes, resource data)
/// can be pushed as notifications. Sessions are added/removed by the HTTP transport's
/// RunSessionHandler.
/// </summary>
public sealed class McpSessionRegistry(McpDiagnostics? diagnostics = null)
{
    // A monotonic connect-sequence rides each entry so consumers can order sessions by
    // recency (the sampling broker picks the most recently connected capable client). A
    // ConcurrentDictionary has no insertion order of its own, so we stamp one explicitly.
    private readonly ConcurrentDictionary<string, (long Sequence, McpServer Server)> _sessions = new();
    private long _sequence;

    public int Count => _sessions.Count;

    public string Add(McpServer server)
    {
        // A server with no session id is a stateless 2026-07-28 request, and RunSessionHandler
        // keeps those out of here. Minting an id for one would create exactly the phantom
        // session the whole design forbids — silently, and counted — so the invariant throws
        // rather than papering over its own violation.
        var id = server.SessionId
            ?? throw new InvalidOperationException("only session-holding (initialize) clients may enter the MCP session registry");
        // Counted on the transition, not derived from Count: an up-down counter of a live
        // population must move on the same events the dictionary does, or a reconnect that
        // reuses a session id silently double-counts.
        if (!_sessions.ContainsKey(id)) diagnostics?.SessionOpened();
        _sessions[id] = (Interlocked.Increment(ref _sequence), server);
        return id;
    }

    public void Remove(string sessionId)
    {
        if (_sessions.TryRemove(sessionId, out _)) diagnostics?.SessionClosed();
    }

    public IReadOnlyCollection<(string SessionId, McpServer Server)> All() =>
        _sessions.Select(kv => (kv.Key, kv.Value.Server)).ToList();

    /// <summary>Every session with its connect-sequence, so callers can pick by recency.</summary>
    public IReadOnlyCollection<(string SessionId, long Sequence, McpServer Server)> AllWithSequence() =>
        _sessions.Select(kv => (kv.Key, kv.Value.Sequence, kv.Value.Server)).ToList();

    public McpServer? Find(string sessionId) =>
        _sessions.GetValueOrDefault(sessionId).Server;
}
