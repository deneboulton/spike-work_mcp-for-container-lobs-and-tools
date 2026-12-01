using System.Text.Json;
using Mcp.Core.Observability;
using ModelContextProtocol.Protocol;
using Platform.Core.Bridge;
using Platform.Core.Registry;

// [MCP 2025-11-25] The whole logging channel this file implements is deprecated in the next
// revision: "The Logging feature is deprecated as of specification version 2026-07-28 and may
// be removed in a future version. See SEP-2577" (the SDK's own MCP9005 text), and
// `logging/setLevel` is gone — "Log level is now set per-request via
// `io.modelcontextprotocol/logLevel` in `_meta`" (spec/mcp/2026-07-28 changelog.mdx). It is
// still the right thing to serve to the sessions this bridge still has, and the SDK still
// serves it to them, so the diagnostic is suppressed for this file only — deliberately not
// solution-wide, so it names exactly the code it excuses and cannot hide the next
// deprecation. No modern-era lens replaces this file: the revision that removed the
// session-level API deprecated the whole feature, and the bridge's answer for a stateless
// client is its OpenTelemetry metrics and spans (ARCHITECTURE "Progress narration and the MCP
// logging channel"). This file ends with the sessions it serves.
#pragma warning disable MCP9005

namespace Mcp.Server;

/// <summary>
/// Forwards the bridge's registration/invocation lifecycle to MCP clients as
/// <c>notifications/message</c>, honouring each session's <c>logging/setLevel</c>. It
/// runs ALONGSIDE Serilog — the same events still hit the file/console sinks; this only
/// adds a second, client-facing consumer — and it deliberately covers lifecycle only:
/// the per-envelope hot paths stay silent BY DESIGN (a log line per bus message would
/// swamp both the wire and the client; that decision is recorded in TASKS.md).
///
/// Design:
/// - The SDK-free fan-out and level filtering live in Core's <see cref="SessionLogRouter"/>
///   (unit-tested there). This class is the thin Server adapter: it supplies the router a
///   send that maps a <see cref="BridgeLogRecord"/> onto a real MCP notification, and it
///   translates between our neutral <see cref="BridgeLogLevel"/> and the SDK's LoggingLevel.
/// - Sources are wired the same way <see cref="BridgeNotifier"/> is: subscribe to the
///   registry/control-plane seams with NAMED delegates so Dispose can detach them, plus a
///   few explicit calls at Server-layer lifecycle points (tool calls, resource subs,
///   session start, launch stages) that have no natural Core event to hang off.
/// - Sending is fire-and-forget per session and never throws into the caller; a dead
///   session drops rather than accumulating a queue.
/// </summary>
public sealed class McpLogForwarder : IDisposable
{
    // Stable dotted logger names (MCP `logger` field), so a client can filter by source.
    public const string LoggerRegistry = "bridge.registry";
    public const string LoggerTools = "bridge.tools";
    public const string LoggerResources = "bridge.resources";
    public const string LoggerLaunch = "bridge.launch";
    public const string LoggerSession = "bridge.session";

    private readonly McpSessionRegistry _sessions;
    private readonly ICapabilityRegistry _registry;
    private readonly IControlPlane _controlPlane;
    private readonly ILogger<McpLogForwarder> _log;
    private readonly SessionLogRouter _router;

    // Named delegates: an inline lambda on an event you don't own can never be detached.
    private readonly Action<RegistryLifecycleEvent> _onLifecycle;
    private readonly Action<string> _onResync;

    public McpLogForwarder(
        McpSessionRegistry sessions,
        ICapabilityRegistry registry,
        IControlPlane controlPlane,
        BridgeOptions options,
        ILogger<McpLogForwarder> log)
    {
        _sessions = sessions;
        _registry = registry;
        _controlPlane = controlPlane;
        _log = log;
        _router = new SessionLogRouter(Send, ParseLevel(options.McpLogLevel));
        _onLifecycle = OnLifecycle;
        _onResync = OnResync;
    }

    public void Attach()
    {
        _registry.Lifecycle += _onLifecycle;
        _controlPlane.ResyncRequested += _onResync;
    }

    public void Dispose()
    {
        _registry.Lifecycle -= _onLifecycle;
        _controlPlane.ResyncRequested -= _onResync;
    }

    // ---- session lifecycle (called by RunSessionHandler) -----------------------

    /// <summary>Register a new MCP session and emit the session-start facts to it.</summary>
    public void OnSessionStarted(string sessionId, string transport, string topology)
    {
        _router.Register(sessionId);
        // Info-level facts to that one session; a client at the default (warning) level
        // will not see them until it opts into info/debug, which is the intended demo.
        _router.EmitTo(sessionId, LoggerSession, BridgeLogLevel.Info,
            $"mcp session started (transport={transport}, topology={topology})",
            new Dictionary<string, object?> { ["transport"] = transport, ["topology"] = topology });
    }

    public void OnSessionEnded(string sessionId) => _router.Forget(sessionId);

    /// <summary>Apply a client's logging/setLevel for its session.</summary>
    public void SetLevel(string sessionId, LoggingLevel level) => _router.SetLevel(sessionId, FromMcp(level));

    // ---- explicit Server-layer lifecycle points --------------------------------
    //
    // [MCP 2026-07-28 keys] Narration of ONE caller's activity — its tool calls, its launch stages,
    // its resource subscriptions — goes only to sessions opened under the caller's own API key.
    // Broadcasting it would let every connected client watch every other client: a read-only key's
    // session would learn the names of the write tools another key calls, the apps it launches and
    // what it subscribes to, which is exactly the separation keys exist to make. With keys off the
    // caller's key is null and the narration goes to every session, as before. Registry lifecycle
    // (an app registered or evicted) is nobody's activity and stays broadcast.

    public void ToolDispatched(string tool, string? keyId = null) =>
        EmitForKey(keyId, LoggerTools, BridgeLogLevel.Info, $"tool call dispatched: {tool}",
            new Dictionary<string, object?> { ["tool"] = tool });

    public void ToolCompleted(string tool, string? answeredBy, double durationMs, bool isError, string? keyId = null)
    {
        var outcome = isError ? "error" : "ok";
        // A failed call is a warning (visible at the default level); a success is info.
        var level = isError ? BridgeLogLevel.Warning : BridgeLogLevel.Info;
        EmitForKey(keyId, LoggerTools, level,
            $"tool call {outcome}: {tool}{(answeredBy is null ? "" : $" → {answeredBy}")} in {durationMs:F0}ms",
            new Dictionary<string, object?>
            {
                ["tool"] = tool,
                ["answeredBy"] = answeredBy,
                ["durationMs"] = Math.Round(durationMs),
                ["outcome"] = outcome,
            });
    }

    public void ResourceSubscribed(string uri, string sessionId) =>
        EmitForKey(_sessions.KeyOf(sessionId), LoggerResources, BridgeLogLevel.Info, $"resource subscribe: {uri}",
            new Dictionary<string, object?> { ["uri"] = uri });

    public void ResourceUnsubscribed(string uri, string sessionId) =>
        EmitForKey(_sessions.KeyOf(sessionId), LoggerResources, BridgeLogLevel.Info, $"resource unsubscribe: {uri}",
            new Dictionary<string, object?> { ["uri"] = uri });

    /// <summary>
    /// A launch-on-intent stage, sharing the progress source: the same narration the
    /// client sees as notifications/progress (when it sent a token) is also available as
    /// a log line (when it turned logging up), so either lens tells the hop story.
    /// </summary>
    public void LaunchStage(string message, string? keyId = null) =>
        EmitForKey(keyId, LoggerLaunch, BridgeLogLevel.Info, message);

    /// <summary>To every session when <paramref name="keyId"/> is null (keys off), else only to that key's sessions.</summary>
    private void EmitForKey(string? keyId, string logger, BridgeLogLevel level, string message, IReadOnlyDictionary<string, object?>? data = null)
    {
        if (keyId is null)
        {
            _router.Emit(logger, level, message, data);
            return;
        }
        foreach (var sessionId in _sessions.SessionsOf(keyId))
        {
            _router.EmitTo(sessionId, logger, level, message, data);
        }
    }

    // ---- source handlers -------------------------------------------------------

    private void OnLifecycle(RegistryLifecycleEvent e)
    {
        // Eviction (TTL lapse) is a warning — it means an app vanished without a clean
        // unregister; a normal register/unregister is info.
        var level = e.Kind == RegistryLifecycleKind.Evicted ? BridgeLogLevel.Warning : BridgeLogLevel.Info;
        var verb = e.Kind switch
        {
            RegistryLifecycleKind.Registered => "registered",
            RegistryLifecycleKind.Unregistered => "unregistered",
            _ => "evicted (no heartbeat)",
        };
        _router.Emit(LoggerRegistry, level,
            $"app {verb}: {e.AppId} ({e.ToolCount} tool(s), {e.ResourceCount} resource(s))",
            new Dictionary<string, object?>
            {
                ["appId"] = e.AppId,
                ["event"] = e.Kind.ToString().ToLowerInvariant(),
                ["tools"] = e.ToolCount,
                ["resources"] = e.ResourceCount,
            });
    }

    private void OnResync(string instanceId) =>
        _router.Emit(LoggerRegistry, BridgeLogLevel.Notice,
            "resync requested for a live-but-unknown instance",
            new Dictionary<string, object?> { ["instanceId"] = instanceId });

    // ---- send + level mapping --------------------------------------------------

    private void Send(string sessionId, BridgeLogRecord record)
    {
        var server = _sessions.Find(sessionId);
        if (server is null) return; // dead session: drop, never queue.
        var data = JsonSerializer.SerializeToElement(
            new Dictionary<string, object?>(record.Data ?? new Dictionary<string, object?>())
            {
                ["message"] = record.Message,
            });
        var notif = new LoggingMessageNotificationParams
        {
            Level = ToMcp(record.Level),
            Logger = record.Logger,
            Data = data,
        };
        // Fire-and-forget: a stalled or gone client must never block the lifecycle path.
        _ = SendSafeAsync(sessionId, server, notif);
    }

    private async Task SendSafeAsync(string sessionId, ModelContextProtocol.Server.McpServer server, LoggingMessageNotificationParams notif)
    {
        try
        {
            await server.SendNotificationAsync(
                NotificationMethods.LoggingMessageNotification, notif, cancellationToken: CancellationToken.None)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.LogDebug("mcp log notification to session {Session} dropped: {Error}", sessionId, ex.Message);
        }
    }

    // Neutral BridgeLogLevel ↔ SDK LoggingLevel. Kept explicit (not a cast) so a future
    // divergence in either enum's ordering surfaces here, not as a silent mis-severity.
    private static LoggingLevel ToMcp(BridgeLogLevel level) => level switch
    {
        BridgeLogLevel.Debug => LoggingLevel.Debug,
        BridgeLogLevel.Info => LoggingLevel.Info,
        BridgeLogLevel.Notice => LoggingLevel.Notice,
        BridgeLogLevel.Warning => LoggingLevel.Warning,
        BridgeLogLevel.Error => LoggingLevel.Error,
        BridgeLogLevel.Critical => LoggingLevel.Critical,
        BridgeLogLevel.Alert => LoggingLevel.Alert,
        _ => LoggingLevel.Emergency,
    };

    private static BridgeLogLevel FromMcp(LoggingLevel level) => level switch
    {
        LoggingLevel.Debug => BridgeLogLevel.Debug,
        LoggingLevel.Info => BridgeLogLevel.Info,
        LoggingLevel.Notice => BridgeLogLevel.Notice,
        LoggingLevel.Warning => BridgeLogLevel.Warning,
        LoggingLevel.Error => BridgeLogLevel.Error,
        LoggingLevel.Critical => BridgeLogLevel.Critical,
        LoggingLevel.Alert => BridgeLogLevel.Alert,
        _ => BridgeLogLevel.Emergency,
    };

    private static BridgeLogLevel ParseLevel(string name) =>
        Enum.TryParse<BridgeLogLevel>(name, ignoreCase: true, out var level) ? level : BridgeLogLevel.Warning;
}
