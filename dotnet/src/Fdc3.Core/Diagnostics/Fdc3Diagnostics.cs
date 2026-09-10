using System.Diagnostics;
using System.Diagnostics.Metrics;
using Platform.Core.Diagnostics;

namespace Fdc3.Core.Diagnostics;

// ============================================================================
// Fdc3Diagnostics — the FDC3 surface's instruments, on the bridge's ONE meter.
//
// This type creates instruments on BridgeDiagnostics.Meter rather than a meter of its own,
// which is the whole reason the meter name lives down in the neutral core: an operator
// subscribes to one name and gets both front ends, and the shared tag keys mean an FDC3
// raise and an MCP tool call can be sliced by the same dimensions.
//
// The instruments here answer the questions cross-agent bridging actually raises in
// production, and one above all: with a multi-hop deadline chain, WHICH HOP SPENT THE
// BUDGET? A single end-to-end latency number cannot answer it. So the fan-out is measured
// twice — once as collation latency (what the asking client waited for) and once per peer,
// tagged by agent name (who made it wait) — and a peer that never answered is not merely
// absent from the second histogram, it increments a failure counter with its reason. Those
// three together turn "discovery was slow" into "agent `bloomberg` timed out, twice".
// ============================================================================

/// <summary>Which side originated a piece of intent work — the <see cref="DiagnosticTags.Direction"/> vocabulary.</summary>
public static class IntentDirections
{
    /// <summary>An agent asked, over its own socket (<c>IntentRequestRouter</c>).</summary>
    public const string Socket = "socket";

    /// <summary>The container asked, over the platform bus (<c>RemoteIntentGateway</c>).</summary>
    public const string Container = "container";
}

/// <summary>The <see cref="DiagnosticTags.Operation"/> vocabulary — the FDC3 request types this bridge answers.</summary>
public static class IntentOperations
{
    public const string FindIntent = "findIntent";
    public const string FindIntentsByContext = "findIntentsByContext";
    public const string RaiseIntent = "raiseIntent";
}

/// <summary>
/// Why a socket never became a connected agent — the <see cref="DiagnosticTags.Reason"/>
/// vocabulary for <c>mcpbridge.fdc3.connections</c>. Every member corresponds to a refusal the
/// connection layer actually takes; there is no "other".
/// </summary>
public static class ConnectionRejectReasons
{
    /// <summary>A frame exceeded <c>Fdc3BridgeOptions.MaxFrameBytes</c>.</summary>
    public const string FrameTooLarge = "frame_too_large";

    /// <summary>Undecodable frame, or a non-handshake frame sent before handshaking.</summary>
    public const string ProtocolError = "protocol_error";

    /// <summary>A handshake that did not match the schema.</summary>
    public const string MalformedHandshake = "malformed_handshake";

    /// <summary><c>IAgentAuthenticator</c> refused the credentials.</summary>
    public const string AuthFailed = "auth_failed";

    /// <summary>The requested name was taken and <c>DuplicateNamePolicy</c> is "reject".</summary>
    public const string DuplicateName = "duplicate_name";

    /// <summary>The socket sat between <c>hello</c> and <c>handshake</c> past <c>HandshakeTimeoutMs</c>.</summary>
    public const string HandshakeTimeout = "handshake_timeout";
}

/// <summary>
/// Why an agent's own request was refused admission — the <see cref="DiagnosticTags.Reason"/>
/// vocabulary for <c>mcpbridge.fdc3.requests.rejected</c>. Distinct from
/// <see cref="ConnectionRejectReasons"/> on purpose: those end a socket, these end a request and
/// leave the agent connected and welcome to try again.
/// </summary>
public static class RequestRejectReasons
{
    /// <summary>The agent already held <c>Fdc3:MaxInFlightRequestsPerAgent</c> requests.</summary>
    public const string InFlightLimit = "in_flight_limit";

    /// <summary>The agent had spent <c>Fdc3:MaxRequestsPerSecondPerAgent</c> for the current second.</summary>
    public const string RateLimit = "rate_limit";

    /// <summary>
    /// The agent re-sent a <c>requestUuid</c> it already had in flight, so the request was not
    /// dispatched a second time. Unlike the two ceilings above this one sends nothing back — the
    /// first request answers on that id — so the counter is the ONLY outward sign it happened, which
    /// is exactly why it is counted rather than only logged.
    /// </summary>
    public const string DuplicateRequestUuid = "duplicate_request_uuid";
}

/// <summary>Why a peer failed to contribute to a fan-out or a forwarded raise.</summary>
public static class PeerFailureReasons
{
    /// <summary>Silent past the per-peer deadline — the errorSource case that matters most.</summary>
    public const string Timeout = "timeout";

    /// <summary>The peer's outbound queue was full, so the request was never sent (slow consumer).</summary>
    public const string QueueFull = "queue_full";

    /// <summary>The peer answered with a <c>bridgeErrorResponse</c>.</summary>
    public const string Error = "error";

    /// <summary>The peer answered, but its payload could not be understood.</summary>
    public const string Malformed = "malformed";
}

/// <summary>
/// The FDC3 surface's instruments. A singleton alongside <see cref="BridgeDiagnostics"/>,
/// registered by <c>AddFdc3Surface()</c>. Not <see cref="IDisposable"/>: it owns no
/// disposable — the meter and the activity source belong to <see cref="BridgeDiagnostics"/>,
/// and disposing that disposes the instruments created on it.
/// </summary>
public sealed class Fdc3Diagnostics(BridgeDiagnostics platform)
{
    /// <summary>The span covering one socket-origin raise, from frame to settled answer.</summary>
    public const string RaiseActivityName = "mcpbridge.fdc3.raise";

    /// <summary>The span covering a fan-out to every peer.</summary>
    public const string FanOutActivityName = "mcpbridge.fdc3.fanout";

    /// <summary>The span covering the forwarded leg of a raise — the hop into another agent.</summary>
    public const string ForwardActivityName = "mcpbridge.fdc3.raise.forward";

    // The four streams tagged by AGENT NAME, named as constants so the deployment layer can put
    // an explicit cardinality budget on each. The name is bridge-assigned and its charset and
    // length are bounded by AgentNames.Sanitize, but its VALUE SET is not: an agent that
    // reconnects under a fresh name each time mints a fresh series each time. Note which stream
    // is deliberately NOT here — requests.rejected is the instrument an abusive client drives
    // hardest, so it carries no agent tag at all and sends its offender to the log instead.

    /// <summary>Outbound frames dropped for a slow consumer, by agent.</summary>
    public const string OutboundDropsMetricName = "mcpbridge.fdc3.outbound.drops";

    /// <summary>Settled raise latency, by direction, agent and outcome.</summary>
    public const string RaiseDurationMetricName = "mcpbridge.fdc3.raise.duration";

    /// <summary>Per-peer answer latency during a fan-out, by agent and operation.</summary>
    public const string PeerAnswerDurationMetricName = "mcpbridge.fdc3.peer.answer.duration";

    /// <summary>Per-peer failures during a fan-out, by agent, operation and reason.</summary>
    public const string PeerFailuresMetricName = "mcpbridge.fdc3.peer.failures";

    /// <summary>Agents connected right now. Up on join, down on departure — a gauge, not a rate.</summary>
    public UpDownCounter<long> AgentsConnected { get; } = platform.Meter.CreateUpDownCounter<long>(
        "mcpbridge.fdc3.agents.connected",
        unit: "{agent}",
        description: "Desktop Agents currently connected to the bridge.");

    /// <summary>
    /// Every socket that reached a verdict, tagged <see cref="DiagnosticTags.Outcome"/>
    /// "accepted" or "rejected" and, when rejected, <see cref="DiagnosticTags.Reason"/> from
    /// <see cref="ConnectionRejectReasons"/>. Attempts are the sum; the split by reason is what
    /// separates "an agent is misconfigured" from "something is scanning our port".
    /// </summary>
    public Counter<long> Connections { get; } = platform.Meter.CreateCounter<long>(
        "mcpbridge.fdc3.connections",
        unit: "{connection}",
        description: "Connection attempts that reached a verdict, tagged by outcome and (on rejection) reason.");

    /// <summary>Agents that left, tagged by the close reason the teardown used.</summary>
    public Counter<long> Disconnections { get; } = platform.Meter.CreateCounter<long>(
        "mcpbridge.fdc3.disconnections",
        unit: "{connection}",
        description: "Agent departures, tagged by close reason.");

    /// <summary>
    /// Intent work in flight, tagged by direction and operation. The direction split is the
    /// point: socket-origin and container-origin requests share the peer machinery but not the
    /// failure modes, and a queue that only ever backs up in one direction says which.
    /// </summary>
    public UpDownCounter<long> RequestsActive { get; } = platform.Meter.CreateUpDownCounter<long>(
        "mcpbridge.fdc3.requests.active",
        unit: "{request}",
        description: "Intent-surface requests currently being answered, by direction and operation.");

    /// <summary>
    /// Requests refused admission by a per-agent quota, tagged by operation and
    /// <see cref="RequestRejectReasons"/>. This is the load-shedding signal: read against
    /// <see cref="RequestsActive"/> it says whether the bridge is at its ceilings or merely busy.
    ///
    /// Deliberately NOT tagged with the agent name, unlike most instruments here. The agent name
    /// is caller-supplied and its value set is unbounded (the known cardinality gap recorded in
    /// docs/PRODUCTION-READINESS.md), and this is precisely the instrument an abusive client
    /// drives hardest — an agent that reconnects under a fresh name on every rejection would mint
    /// a fresh series per attempt and burn the meter's cardinality budget with the very behaviour
    /// the quota exists to shed. So the counter answers "is a ceiling firing, and which one"; the
    /// WARNING log at the rejection site names the offender, once per rejection, where an
    /// unbounded string is free.
    /// </summary>
    public Counter<long> RequestsRejected { get; } = platform.Meter.CreateCounter<long>(
        "mcpbridge.fdc3.requests.rejected",
        unit: "{request}",
        description: "Socket-origin intent requests refused by a per-agent quota, by operation and reason. "
            + "Not tagged by agent (unbounded cardinality) — the rejection log names the agent.");

    /// <summary>End-to-end raise latency, tagged by direction, target (local/remote) and outcome.</summary>
    public Histogram<double> RaiseDuration { get; } = platform.Meter.CreateHistogram<double>(
        RaiseDurationMetricName,
        unit: "ms",
        description: "Time to settle a raiseIntent, by direction, target and outcome.");

    /// <summary>
    /// How long the WHOLE fan-out took — i.e. what the asking client waited for. Bounded by the
    /// slowest peer inside the per-peer deadline, which is exactly why the next instrument exists.
    /// </summary>
    public Histogram<double> FanOutDuration { get; } = platform.Meter.CreateHistogram<double>(
        "mcpbridge.fdc3.fanout.duration",
        unit: "ms",
        description: "Time to collate a fanned-out discovery request across every peer.");

    /// <summary>
    /// Per-peer answer latency, tagged by agent name. THE instrument for "which hop spent the
    /// budget": a peer that consistently answers at 1400ms of a 1500ms budget is the one to
    /// chase, and no aggregate latency number would ever name it.
    ///
    /// Two recording rules, both stated in the exported description because an operator reading a
    /// p99 in a backend has nothing else to go on. A peer that never answers is recorded at the
    /// FULL budget — it genuinely held the fan-out that long, and omitting it would let the
    /// worst peer look like the fastest; pair it with <see cref="PeerFailures"/> to subtract the
    /// non-answers. A peer whose outbound queue was full is recorded not at all — nothing was ever
    /// asked of it, so a near-zero sample would drag its distribution down and hide the very
    /// slowness that filled the queue.
    /// </summary>
    public Histogram<double> PeerAnswerDuration { get; } = platform.Meter.CreateHistogram<double>(
        PeerAnswerDurationMetricName,
        unit: "ms",
        description: "Time one peer agent took to answer a bridge-initiated request, by agent and operation. "
            + "A peer that never answered is recorded at the full budget; a peer whose queue refused the "
            + "request is not recorded here (see mcpbridge.fdc3.peer.failures).");

    /// <summary>
    /// Peers that became an <c>errorSource</c>, tagged by agent and
    /// <see cref="PeerFailureReasons"/>. Counted separately from the latency histogram because a
    /// non-answer is not a measurement: <see cref="PeerAnswerDuration"/> records a silent peer at
    /// its full budget so it cannot masquerade as fast, and this counter is what lets an operator
    /// tell "answered slowly" from "did not answer" once they are both in the same distribution.
    /// </summary>
    public Counter<long> PeerFailures { get; } = platform.Meter.CreateCounter<long>(
        PeerFailuresMetricName,
        unit: "{failure}",
        description: "Peer agents that timed out, refused or answered unusably during a fan-out or forwarded raise.");

    /// <summary>
    /// Frames the bridge could not queue for an agent because its outbound queue was full or
    /// the session was gone. The slow-consumer isolation signal in its rawest form: the bound
    /// held, and this is what it cost.
    /// </summary>
    public Counter<long> OutboundDrops { get; } = platform.Meter.CreateCounter<long>(
        OutboundDropsMetricName,
        unit: "{frame}",
        description: "Frames not queued for an agent because its bounded outbound queue rejected them.");

    /// <summary>
    /// Inbound frames that failed the vendored bridging schema for their <c>type</c>, tagged by
    /// that type — a bounded set, because a type the protocol does not define is tagged
    /// <c>unknown</c> rather than with the caller's string. The conformance signal an operator
    /// reads before turning refusal on: a series that is flat is a desktop whose agents speak the
    /// schema, and a series that is not names the exchange to look at. Not tagged by agent, for
    /// the same cardinality reason <see cref="RequestsRejected"/> is not; the warning log names it.
    /// </summary>
    public Counter<long> InboundSchemaViolations { get; } = platform.Meter.CreateCounter<long>(
        "mcpbridge.fdc3.inbound.schema_violations",
        unit: "{frame}",
        description: "Inbound frames that violated the vendored bridging schema for their type (warn-only), by type. "
            + "Not tagged by agent (unbounded cardinality) — the warning log names the agent.");

    private readonly ActivitySource _source = platform.ActivitySource;

    // --- recording helpers ---------------------------------------------------
    //
    // The call sites get one-line, allocation-light methods rather than raw Add/Record calls
    // with tag lists spelled out inline. That is not sugar: a tag list written at the call site
    // is a tag list that gets a key wrong, and a mistyped key produces a silently separate time
    // series rather than an error.

    public void ConnectionAccepted() =>
        Connections.Add(1, new KeyValuePair<string, object?>(DiagnosticTags.Outcome, "accepted"));

    public void ConnectionRejected(string reason) =>
        Connections.Add(1,
            new KeyValuePair<string, object?>(DiagnosticTags.Outcome, "rejected"),
            new KeyValuePair<string, object?>(DiagnosticTags.Reason, reason));

    public void AgentJoined() => AgentsConnected.Add(1);

    /// <summary>
    /// One announced agent left. The close reason is projected to a stable snake_case literal
    /// rather than <c>ToString()</c>'d: a metric dimension is a published name, and renaming an
    /// internal enum member should not silently split a dashboard's time series in two.
    /// </summary>
    public void AgentLeft(Connection.AgentCloseReason reason)
    {
        AgentsConnected.Add(-1);
        Disconnections.Add(1, new KeyValuePair<string, object?>(DiagnosticTags.Reason, reason switch
        {
            Connection.AgentCloseReason.Normal => "normal",
            Connection.AgentCloseReason.ProtocolError => "protocol_error",
            Connection.AgentCloseReason.FrameTooLarge => "frame_too_large",
            Connection.AgentCloseReason.Unauthorized => "unauthorized",
            _ => "unresponsive",
        }));
    }

    public void RequestRejected(string operation, string reason) =>
        RequestsRejected.Add(1,
            new KeyValuePair<string, object?>(DiagnosticTags.Operation, operation),
            new KeyValuePair<string, object?>(DiagnosticTags.Reason, reason));

    public void OutboundDropped(string agent) =>
        OutboundDrops.Add(1, new KeyValuePair<string, object?>(DiagnosticTags.Agent, agent));

    /// <summary><paramref name="type"/> must already be bounded by the caller — a defined protocol type, or <c>"unknown"</c>.</summary>
    public void InboundSchemaViolation(string type) =>
        InboundSchemaViolations.Add(1, new KeyValuePair<string, object?>("mcpbridge.fdc3.frame_type", type));

    public void PeerAnswered(string agent, string operation, double elapsedMs) =>
        PeerAnswerDuration.Record(elapsedMs,
            new KeyValuePair<string, object?>(DiagnosticTags.Agent, agent),
            new KeyValuePair<string, object?>(DiagnosticTags.Operation, operation));

    public void PeerFailed(string agent, string operation, string reason) =>
        PeerFailures.Add(1,
            new KeyValuePair<string, object?>(DiagnosticTags.Agent, agent),
            new KeyValuePair<string, object?>(DiagnosticTags.Operation, operation),
            new KeyValuePair<string, object?>(DiagnosticTags.Reason, reason));

    public void FanOutCollated(string direction, string operation, double elapsedMs) =>
        FanOutDuration.Record(elapsedMs,
            new KeyValuePair<string, object?>(DiagnosticTags.Direction, direction),
            new KeyValuePair<string, object?>(DiagnosticTags.Operation, operation));

    /// <summary>
    /// One settled raise. <paramref name="agent"/> is the Desktop Agent that handled it — the
    /// target agent for a forwarded raise, the container's own name for a local one — so
    /// "raises to agent X are slow" is one query rather than a join.
    /// </summary>
    public void RaiseSettled(string direction, string agent, string outcome, double elapsedMs) =>
        RaiseDuration.Record(elapsedMs,
            new KeyValuePair<string, object?>(DiagnosticTags.Direction, direction),
            new KeyValuePair<string, object?>(DiagnosticTags.Agent, agent),
            new KeyValuePair<string, object?>(DiagnosticTags.Outcome, outcome));

    /// <summary>
    /// Track one in-flight request for as long as the returned scope lives. A scope rather than
    /// a matched pair of Add(+1)/Add(-1) calls, because the -1 is the one an early return forgets
    /// and an up-down counter that leaks is worse than no counter at all. Returned as
    /// <see cref="IDisposable"/> so a call site can write <c>using var _ = diag?.TrackRequest(…)</c>
    /// — the null case then simply disposes nothing.
    /// </summary>
    public IDisposable TrackRequest(string direction, string operation)
    {
        var tags = new TagList
        {
            { DiagnosticTags.Direction, direction },
            { DiagnosticTags.Operation, operation },
        };
        RequestsActive.Add(1, tags);
        return new InFlight(RequestsActive, tags);
    }

    /// <summary>Decrements the in-flight counter it was handed, exactly once.</summary>
    private sealed class InFlight(UpDownCounter<long> counter, TagList tags) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            counter.Add(-1, tags);
        }
    }

    /// <summary>
    /// Start a span on the bridge's shared source. Null when nothing is listening.
    /// <paramref name="parent"/> is the container's context when a request arrived on the bus
    /// carrying one (the envelope's <c>traceparent</c>) — so a container-origin raise or
    /// discovery continues the desk's trace instead of starting a new one at the bridge's
    /// door; default means "whatever is ambient", which is right for the socket-origin paths
    /// whose spans nest under a span the bridge already opened. Same shape as its MCP
    /// sibling, and BCL for the same reason: this assembly knows nothing about where the
    /// context came from.
    /// </summary>
    public Activity? StartActivity(string name, ActivityKind kind = ActivityKind.Internal, ActivityContext parent = default) =>
        parent == default
            ? _source.StartActivity(name, kind)
            : _source.StartActivity(name, kind, parent);
}
