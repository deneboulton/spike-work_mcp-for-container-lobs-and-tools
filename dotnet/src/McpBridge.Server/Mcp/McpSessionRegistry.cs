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
    private readonly ConcurrentDictionary<string, McpServer> _sessions = new();

    public int Count => _sessions.Count;

    public string Add(McpServer server)
    {
        var id = server.SessionId ?? Guid.NewGuid().ToString();
        _sessions[id] = server;
        return id;
    }

    public void Remove(string sessionId) => _sessions.TryRemove(sessionId, out _);

    public IReadOnlyCollection<(string SessionId, McpServer Server)> All() =>
        _sessions.Select(kv => (kv.Key, kv.Value)).ToList();

    public McpServer? Find(string sessionId) =>
        _sessions.GetValueOrDefault(sessionId);
}
