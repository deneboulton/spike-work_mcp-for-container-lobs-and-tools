using System.Diagnostics;
using System.Diagnostics.Metrics;
using Platform.Core.Diagnostics;

namespace Mcp.Core.Diagnostics;

// ============================================================================
// McpDiagnostics — the MCP surface's instruments, on the bridge's ONE meter.
//
// Deliberately smaller than its FDC3 sibling, and that asymmetry is the honest one: MCP
// terminates at this process, so there is no multi-hop deadline chain to attribute and no
// peer whose latency has to be told apart from ours. What an operator needs here is the
// pair that makes the two front ends legible SIDE BY SIDE — how many clients are attached,
// and how tool calls are going — sliced by the same tag keys the FDC3 instruments use, so
// "the bridge is slow" can be answered with "for which surface?".
// ============================================================================

/// <summary>
/// Active MCP sessions and tool-call outcomes. Created on
/// <see cref="BridgeDiagnostics.Meter"/>, so it owns nothing disposable of its own.
/// </summary>
public sealed class McpDiagnostics(BridgeDiagnostics platform)
{
    /// <summary>The span covering one <c>tools/call</c>, from argument peel to MCP-shaped result.</summary>
    public const string ToolCallActivityName = "mcpbridge.mcp.tool_call";

    /// <summary>
    /// The API key a <c>tools/call</c> was authenticated by: its public id, never the key or its
    /// hash. A span tag and deliberately NOT a metric tag: users mint and revoke keys whenever they
    /// like, so the set of ids is unbounded over a process's life, and every distinct value of a
    /// metric tag is a time series a collector holds for good. On a span it is one attribute of one
    /// record, which is what an audit question ("what did this key do?") needs.
    /// </summary>
    public const string ClientKeyIdTag = "mcp.client.key_id";

    /// <summary>MCP clients attached right now, over streamable HTTP.</summary>
    public UpDownCounter<long> SessionsActive { get; } = platform.Meter.CreateUpDownCounter<long>(
        "mcpbridge.mcp.sessions.active",
        unit: "{session}",
        description: "MCP sessions currently connected to /mcp.");

    /// <summary>
    /// Named as a constant because the deployment layer subscribes to streams BY NAME: the
    /// cardinality budget in Program.cs is applied per stream, and these two are tagged by the
    /// tool name a caller sent — bounded by registrations once <see cref="ToolCallSettled"/> has
    /// bucketed an unknown one, but still the streams that grow with the deployment. Same reason
    /// <see cref="BridgeDiagnostics.MeterName"/> is a constant — the host never sees this type,
    /// only its names.
    /// </summary>
    public const string ToolCallsMetricName = "mcpbridge.mcp.tool.calls";

    /// <summary>See <see cref="ToolCallsMetricName"/>: same caller-supplied tag, same reason.</summary>
    public const string ToolCallDurationMetricName = "mcpbridge.mcp.tool.duration";

    /// <summary>
    /// Tool calls that reached a verdict, tagged by tool name and outcome. Counted separately
    /// from the duration histogram because a call that fails before dispatch (unknown tool,
    /// ambiguous, schema rejection) has an outcome worth counting and a duration worth nothing.
    /// </summary>
    public Counter<long> ToolCalls { get; } = platform.Meter.CreateCounter<long>(
        ToolCallsMetricName,
        unit: "{call}",
        description: "tools/call invocations, tagged by tool and outcome.");

    /// <summary>
    /// Wall time for a whole <c>tools/call</c> — which, unlike <c>mcpbridge.dispatch.duration</c>,
    /// INCLUDES elicitation think-time and any task-approval window. The two are meant to be read
    /// together: a wide gap between them is a human deciding, not a slow app.
    /// </summary>
    public Histogram<double> ToolCallDuration { get; } = platform.Meter.CreateHistogram<double>(
        ToolCallDurationMetricName,
        unit: "ms",
        description: "End-to-end tools/call latency, including any elicitation or approval wait.");

    private readonly ActivitySource _source = platform.ActivitySource;

    public void SessionOpened() => SessionsActive.Add(1);

    public void SessionClosed() => SessionsActive.Add(-1);

    /// <summary>
    /// Record one settled call. <paramref name="unknownTool"/> is the catalog's verdict that the
    /// name resolved to nothing — passed in rather than inferred, because the outcome vocabulary
    /// (ok / error / cancelled) cannot tell an unknown tool from a registered one that failed,
    /// and only the second may keep its name. The bucket is the same constant the resolution
    /// count uses, so the two streams agree on what "unknown" is called.
    /// </summary>
    public void ToolCallSettled(string tool, string outcome, double elapsedMs, bool unknownTool)
    {
        var toolTag = new KeyValuePair<string, object?>(DiagnosticTags.Tool, unknownTool ? DiagnosticBuckets.Unknown : tool);
        var outcomeTag = new KeyValuePair<string, object?>(DiagnosticTags.Outcome, outcome);
        ToolCalls.Add(1, toolTag, outcomeTag);
        ToolCallDuration.Record(elapsedMs, toolTag, outcomeTag);
    }

    /// <summary>
    /// Start a span on the bridge's shared source. Null when nothing is listening.
    /// <paramref name="parent"/> is the caller's own context when the request carried one —
    /// a W3C <c>traceparent</c> in MCP's <c>_meta</c> — so the bridge's span continues the
    /// agent's trace instead of starting a new one at the bridge's door; default means
    /// "whatever is ambient", which is the ordinary case for a request without one.
    /// <see cref="ActivityContext"/> is a BCL type, so taking it here keeps this assembly
    /// free of any transport or SDK notion of where the context came from.
    /// </summary>
    public Activity? StartActivity(string name, ActivityKind kind = ActivityKind.Internal, ActivityContext parent = default) =>
        parent == default
            ? _source.StartActivity(name, kind)
            : _source.StartActivity(name, kind, parent);
}
