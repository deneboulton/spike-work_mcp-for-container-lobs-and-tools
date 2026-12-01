using System.Collections.Concurrent;
using Mcp.Core.Diagnostics;
using Microsoft.AspNetCore.Http;
using ModelContextProtocol.Server;

namespace Mcp.Server;

/// <summary>
/// Tracks live MCP sessions so bridge-side events (registry changes, resource data)
/// can be pushed as notifications. Sessions are added/removed by the HTTP transport's
/// RunSessionHandler.
///
/// <para>[MCP 2026-07-28 keys, on a 2025-11-25 session] With <c>Bridge:McpAuth=ApiKey</c> each
/// session also records the API key id that opened it, because revoking a key must end what is
/// already open, not only refuse the next request. A session is a standing channel: its GET stream
/// receives resource updates and log lines, and the sampling broker may pick it to ask a model. So
/// <see cref="CloseKey"/> removes every session of a revoked key from this registry at once (the
/// notifier, the log forwarder and the sampling broker all read it, so none of them can reach it
/// again), ends its run, and aborts its open GET streams. The key is remembered as revoked, which
/// closes the one race left: a session authenticated a moment before the revocation and added a
/// moment after it is closed on arrival instead of slipping in.</para>
/// </summary>
public sealed class McpSessionRegistry(McpDiagnostics? diagnostics = null)
{
    private sealed record Entry(long Sequence, McpServer Server, string? KeyId, Action? Close);

    // A monotonic connect-sequence rides each entry so consumers can order sessions by
    // recency (the sampling broker picks the most recently connected capable client). A
    // ConcurrentDictionary has no insertion order of its own, so we stamp one explicitly.
    private readonly ConcurrentDictionary<string, Entry> _sessions = new();
    private readonly ConcurrentDictionary<string, byte> _revokedKeys = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<HttpContext, string> _openGets = new();
    private long _sequence;

    public int Count => _sessions.Count;

    /// <summary>
    /// Register a session. <paramref name="keyId"/> is the API key it was opened under (null with
    /// keys off); <paramref name="close"/> ends the session's run, and is called if the key is revoked.
    /// </summary>
    public string Add(McpServer server, string? keyId = null, Action? close = null)
    {
        // A server with no session id is a stateless 2026-07-28 request, and RunSessionHandler
        // keeps those out of here. Minting an id for one would create exactly the phantom
        // session the whole design forbids — silently, and counted — so the invariant throws
        // rather than papering over its own violation.
        var id = server.SessionId
            ?? throw new InvalidOperationException("only session-holding (initialize) clients may enter the MCP session registry");
        if (keyId is not null && _revokedKeys.ContainsKey(keyId))
        {
            close?.Invoke();
            return id;
        }
        // Counted on the transition, not derived from Count: an up-down counter of a live
        // population must move on the same events the dictionary does, or a reconnect that
        // reuses a session id silently double-counts.
        if (!_sessions.ContainsKey(id)) diagnostics?.SessionOpened();
        _sessions[id] = new Entry(Interlocked.Increment(ref _sequence), server, keyId, close);
        return id;
    }

    public void Remove(string sessionId)
    {
        if (_sessions.TryRemove(sessionId, out _)) diagnostics?.SessionClosed();
    }

    /// <summary>The API key id a session was opened under, or null (keys off, or no such session).</summary>
    public string? KeyOf(string sessionId) => _sessions.GetValueOrDefault(sessionId)?.KeyId;

    /// <summary>
    /// Hold an open GET (a session's server-to-client stream) under its key, so a revocation can
    /// abort it. The SDK keeps that stream open on its own transport, which ending the session's run
    /// does not close; aborting the HTTP request does. Dispose the result when the request ends.
    /// </summary>
    public IDisposable TrackStream(string keyId, HttpContext context)
    {
        _openGets[context] = keyId;
        if (_revokedKeys.ContainsKey(keyId)) context.Abort();
        return new Untrack(this, context);
    }

    /// <summary>
    /// The key was revoked: every session opened under it leaves this registry now (so nothing in
    /// the bridge can address it again), its run is ended, and its open GET streams are aborted.
    /// Returns how many sessions were closed.
    /// </summary>
    public int CloseKey(string keyId)
    {
        _revokedKeys[keyId] = 0;
        var closed = 0;
        foreach (var (sessionId, entry) in _sessions)
        {
            if (entry.KeyId != keyId || !_sessions.TryRemove(sessionId, out _)) continue;
            diagnostics?.SessionClosed();
            closed++;
            entry.Close?.Invoke();
        }
        foreach (var (context, key) in _openGets)
        {
            if (key == keyId) context.Abort();
        }
        return closed;
    }

    public IReadOnlyCollection<(string SessionId, McpServer Server)> All() =>
        _sessions.Select(kv => (kv.Key, kv.Value.Server)).ToList();

    /// <summary>Every session with its connect-sequence, so callers can pick by recency.</summary>
    public IReadOnlyCollection<(string SessionId, long Sequence, McpServer Server)> AllWithSequence() =>
        _sessions.Select(kv => (kv.Key, kv.Value.Sequence, kv.Value.Server)).ToList();

    /// <summary>The ids of the live sessions opened under one API key.</summary>
    public IReadOnlyList<string> SessionsOf(string keyId) =>
        [.. _sessions.Where(kv => kv.Value.KeyId == keyId).Select(kv => kv.Key)];

    public McpServer? Find(string sessionId) =>
        _sessions.GetValueOrDefault(sessionId)?.Server;

    private sealed class Untrack(McpSessionRegistry owner, HttpContext context) : IDisposable
    {
        public void Dispose() => owner._openGets.TryRemove(context, out _);
    }
}
