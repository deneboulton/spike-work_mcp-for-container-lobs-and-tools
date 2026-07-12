using System.Collections.Concurrent;

namespace McpBridge.Core.Observability;

/// <summary>
/// The eight MCP logging severities (RFC 5424 order), mirrored as a neutral Core enum
/// so the level-filtering decision can live — and be unit-tested — without dragging the
/// MCP SDK into Core. The Server layer maps this one-to-one onto the SDK's LoggingLevel
/// at the send boundary. Declared in ASCENDING severity so an ordinal compare is the
/// severity compare: Debug is least severe, Emergency most.
/// </summary>
public enum BridgeLogLevel
{
    Debug,
    Info,
    Notice,
    Warning,
    Error,
    Critical,
    Alert,
    Emergency,
}

/// <summary>One forwarded log line, before it is mapped onto the MCP notification wire.</summary>
/// <param name="Logger">Stable dotted source name, e.g. "bridge.registry", "bridge.tools".</param>
/// <param name="Level">Severity of this line.</param>
/// <param name="Message">Human-readable, payload-free narration.</param>
/// <param name="Data">Optional small structured context (names, durations, outcomes — never payloads).</param>
public sealed record BridgeLogRecord(
    string Logger,
    BridgeLogLevel Level,
    string Message,
    IReadOnlyDictionary<string, object?>? Data);

/// <summary>
/// Per-session log fan-out with level filtering — the SDK-free core of the MCP logging
/// channel. It owns two facts: which MCP sessions are alive, and the minimum severity
/// each has asked for (via <c>logging/setLevel</c>). Emitting a record hands it to the
/// injected <c>send</c> for every session whose minimum admits the record's level.
///
/// Kept in Core (not Server) on purpose: the interesting behaviour — level filtering,
/// per-session state, default-until-set — is exactly what wants unit tests, and none of
/// it needs the MCP SDK. The Server-layer forwarder is then a thin adapter that supplies
/// a <c>send</c> mapping <see cref="BridgeLogRecord"/> onto a real MCP notification.
///
/// Delivery is deliberately fire-and-forget and drop-on-pressure: <c>send</c> is
/// expected never to throw or block (a dead session drops, it does not queue), so a
/// stalled client can never back up the lifecycle path that feeds this.
/// </summary>
public sealed class SessionLogRouter(Action<string, BridgeLogRecord> send, BridgeLogLevel defaultLevel = BridgeLogLevel.Warning)
{
    private readonly ConcurrentDictionary<string, BridgeLogLevel> _levels = new();

    /// <summary>The level a session is held to until it sends its own <c>logging/setLevel</c>.</summary>
    public BridgeLogLevel DefaultLevel { get; } = defaultLevel;

    public int SessionCount => _levels.Count;

    /// <summary>A new MCP session; starts at <see cref="DefaultLevel"/>.</summary>
    public void Register(string sessionId) => _levels.TryAdd(sessionId, DefaultLevel);

    /// <summary>Apply a client's requested minimum level for its session.</summary>
    public void SetLevel(string sessionId, BridgeLogLevel level) => _levels[sessionId] = level;

    /// <summary>Session ended — forget it so its filtering state can't leak.</summary>
    public void Forget(string sessionId) => _levels.TryRemove(sessionId, out _);

    /// <summary>Fan a record out to every session whose minimum admits its level.</summary>
    public void Emit(string logger, BridgeLogLevel level, string message, IReadOnlyDictionary<string, object?>? data = null)
    {
        // Snapshot-free iteration is safe on ConcurrentDictionary; a session registered
        // or forgotten mid-emit simply is or isn't seen, which is fine for advisory logs.
        BridgeLogRecord? record = null;
        foreach (var (sessionId, minimum) in _levels)
        {
            if (!Admits(level, minimum)) continue;
            record ??= new BridgeLogRecord(logger, level, message, data);
            send(sessionId, record);
        }
    }

    /// <summary>Emit to a single session (e.g. session-start facts), honouring its level.</summary>
    public void EmitTo(string sessionId, string logger, BridgeLogLevel level, string message, IReadOnlyDictionary<string, object?>? data = null)
    {
        if (_levels.TryGetValue(sessionId, out var minimum) && Admits(level, minimum))
        {
            send(sessionId, new BridgeLogRecord(logger, level, message, data));
        }
    }

    /// <summary>A record at <paramref name="level"/> is delivered iff it is at least as severe as the session <paramref name="minimum"/>.</summary>
    public static bool Admits(BridgeLogLevel level, BridgeLogLevel minimum) => level >= minimum;
}
