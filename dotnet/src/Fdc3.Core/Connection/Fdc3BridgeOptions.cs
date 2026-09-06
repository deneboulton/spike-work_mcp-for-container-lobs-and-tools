using System.ComponentModel.DataAnnotations;

namespace Fdc3.Core.Connection;

/// <summary>
/// FDC3 bridge tuning, bound from the "Fdc3" configuration section and validated at the
/// composition root with <c>ValidateDataAnnotations().ValidateOnStart()</c> — the same
/// posture as <c>BridgeOptions</c>, and for the same reason: a nonsensical timeout should
/// kill the process at startup, not surface as a connection that mysteriously will not form.
///
/// Core takes this record directly rather than <c>IOptions&lt;T&gt;</c>; the options framework
/// stays at the composition root.
/// </summary>
public sealed record Fdc3BridgeOptions
{
    public const string SectionName = "Fdc3";

    /// <summary>
    /// Whether the <c>/fdc3</c> endpoint is mapped at all. A surface that speaks an
    /// `@experimental` protocol to any local process deserves an off switch that removes the
    /// route, not one that merely rejects requests on it.
    /// </summary>
    public bool Enabled { get; init; } = true;

    /// <summary>
    /// <c>hello.payload.desktopAgentBridgeVersion</c> — "The version of the Bridge". Ours,
    /// not FDC3's; agents log it.
    /// </summary>
    [Required]
    public string BridgeVersion { get; init; } = "0.1.0";

    /// <summary>
    /// <c>hello.payload.supportedFDC3Versions</c> — "The FDC3 versions supported by the
    /// Bridge". One entry, because the repo implements exactly one revision at a time and the
    /// vendored spec is v2.2.3. An agent reads this to decide whether to proceed.
    ///
    /// <para>Deliberately NOT pre-populated in code, unlike every scalar default on this record.
    /// <c>ConfigurationBinder</c> APPENDS to a collection property that already has elements
    /// rather than replacing it, so an in-code default plus the same key in appsettings.json
    /// emits <c>["2.2","2.2"]</c>, and configuring <c>["2.1"]</c> would emit <c>["2.2","2.1"]</c> —
    /// a value the operator never asked for and cannot remove. Configuration is therefore the
    /// single source of truth here; <c>MinLength(1)</c> with <c>ValidateOnStart</c> turns a
    /// missing key into a startup failure rather than a <c>hello</c> that claims to support
    /// nothing.</para>
    /// </summary>
    [Required, MinLength(1)]
    public IReadOnlyList<string> SupportedFdc3Versions { get; init; } = [];

    /// <summary>
    /// <c>hello.payload.authRequired</c>, and the switch that arms
    /// <see cref="IAgentAuthenticator"/>. Default false = dev-open, matching the existing dev
    /// WebSocket hub's posture and **not fit for production**: loopback admits any local
    /// process, so an open bridge trusts every process on the desktop.
    /// </summary>
    public bool AuthRequired { get; init; }

    /// <summary>
    /// Browser origins permitted to open <c>/fdc3</c>. Empty (the default) applies no origin
    /// restriction at all, matching the dev-open posture of <see cref="AuthRequired"/>.
    ///
    /// <para>This exists because a Desktop Agent need not be a desktop process. The shape we
    /// expect is a web portal page hosting its own JavaScript Desktop Agent on behalf of the
    /// child apps it frames, and such an agent dials this socket from a browser. Loopback does
    /// not contain that: <c>ws://localhost</c> is a potentially-trustworthy origin, so a page
    /// served over <c>https</c> reaches us without tripping mixed-content blocking (measured),
    /// and a WebSocket handshake is not subject to CORS — the browser sends <c>Origin</c> but
    /// enforces nothing on it. Without a list configured, every page the user visits can
    /// therefore complete the connection protocol and raise intents across the desktop.</para>
    ///
    /// <para><b>Native agents are never affected.</b> The rule is applied only to a request that
    /// CARRIES an <c>Origin</c> header, which is a browser behaviour; a native Desktop Agent
    /// opening a raw socket sends none and is admitted whatever this list says. Configuring an
    /// allowlist constrains browser clients without a local desk having to know it exists.</para>
    ///
    /// <para><b>Scoping, not authentication.</b> Precisely because absence means "allow", any
    /// local process can decline to send the header — or send one it does not own — and walk
    /// past this. It stops a random web page in a real browser, which is the threat it is for.
    /// The authorisation boundary is <see cref="AuthRequired"/> and <see cref="IAgentAuthenticator"/>.</para>
    ///
    /// <para>Values are compared as whole origins (scheme, host and port), case-insensitively,
    /// with a trailing slash tolerated: <c>https://portal.example.com</c>. There is no wildcard
    /// support — a pattern language here would invite <c>*</c>, and an allowlist that can be
    /// widened to everything by one careless character is not worth the ergonomics.</para>
    /// </summary>
    public IReadOnlyList<string> AllowedOrigins { get; init; } = [];

    /// <summary>
    /// The name reserved for the OpenFin container's own Desktop Agent. No connecting agent may be
    /// assigned it — see <see cref="AgentNames"/>.
    ///
    /// <para>Note what this bridge is and is not. The container's Desktop Agent is the kernel's
    /// interop broker, running INSIDE the container; it has no socket here and is reached over the
    /// platform bus as this process's local twin. This process is the Bridge, and it answers on that
    /// agent's behalf under this name. The name is therefore claimed before anyone dials in so that
    /// a connecting agent cannot be assigned it and speak as the container.</para>
    /// </summary>
    [Required]
    public string ContainerAgentName { get; init; } = "openfin-container";

    /// <summary>
    /// What to do when a connecting agent requests a name another agent already holds.
    /// "derive" follows the spec ("it should generate a new name which MAY be derived from
    /// the requested name"); "reject" is the stricter local posture for a deployment with a
    /// fixed agent roster, where an unexpected second claimant is a fault worth surfacing.
    /// </summary>
    [Required, AllowedValues("derive", "reject")]
    public string DuplicateNamePolicy { get; init; } = "derive";

    /// <summary>
    /// What the vendored bridging schema's verdict on an inbound frame is FOR
    /// (<see cref="Protocol.BridgingSchemaCatalog"/>).
    ///
    /// <para><c>"warn"</c> (default) evaluates every frame off the receive loop, logs each
    /// violation and counts it (<c>mcpbridge.fdc3.inbound.schema_violations</c>), and changes
    /// nothing about how the frame is then handled. <c>"off"</c> skips the evaluation.</para>
    ///
    /// <para><c>"refuse"</c> is the spec's posture — "when a request message is malformed the
    /// bridge MUST send a bridge error response message with `BridgingError.MalformedMessage`" —
    /// and it costs two things a deployment should choose with its eyes open. First, the
    /// evaluation (≈200 µs per frame) runs ON the receive loop, because a verdict that gates
    /// handling cannot be taken later. Second, forward compatibility: the v2.2.3 schemas close
    /// most payloads with <c>additionalProperties: false</c>, so an agent built for a later FDC3
    /// revision is refused wholesale on the first member it adds. What refusal does, by
    /// exchange (<see cref="Protocol.SchemaRefusals"/>): a request with a response type is
    /// answered <c>MalformedMessage</c> on that type; a Request-only frame (<c>broadcastRequest</c>,
    /// every <c>PrivateChannel.*</c>) on the generic error shape typed as the request, per the
    /// spec; a request with no <c>requestUuid</c> is dropped; a schema-invalid <c>handshake</c>
    /// closes the socket exactly as an unbindable one does; and a response an agent sends to the
    /// bridge's own request is NOT judged here — the waiter that asked applies the
    /// bind-or-MalformedMessage rule. The default stays <c>"warn"</c>: watch the counter go flat
    /// on the agents actually connected, then switch.</para>
    /// </summary>
    [Required, AllowedValues("off", "warn", "refuse")]
    public string InboundSchemaCheck { get; init; } = "warn";

    /// <summary>
    /// How long a socket may sit between <c>hello</c> and <c>handshake</c>. The spec sets no
    /// bound; we do, because an accepted socket that never handshakes is a free slot held by
    /// anyone who can open a TCP connection.
    /// </summary>
    [Range(500, 120_000)]
    public int HandshakeTimeoutMs { get; init; } = 10_000;

    /// <summary>
    /// Silence after which an <c>Active</c> agent is considered possibly-gone and moved to
    /// <c>Degraded</c>. Bridging defines no heartbeat message, so this is a TTL against a
    /// half-open socket (the case a TCP close never reports), not a missed-beat count —
    /// hence generous by default.
    /// </summary>
    [Range(2_000, 600_000)]
    public int AgentTtlMs { get; init; } = 60_000;

    /// <summary>
    /// How long an agent may stay <c>Degraded</c> before it is closed. Separating "slow" from
    /// "gone" is the whole point of the state: flapping an agent's population in and out of
    /// discovery is worse than being a few seconds late to notice a death.
    /// </summary>
    [Range(1_000, 600_000)]
    public int DegradedGraceMs { get; init; } = 30_000;

    /// <summary>How often the sweep runs. Bounds how late any of the timeouts above can fire.</summary>
    [Range(250, 60_000)]
    public int SweepIntervalMs { get; init; } = 5_000;

    /// <summary>
    /// Depth of one session's outbound queue. The bound is the isolation guarantee: a consumer
    /// that stops reading its socket can cost us at most this many queued frames before it is
    /// degraded, so one slow agent cannot grow the bridge's heap on behalf of all the others.
    /// </summary>
    [Range(1, 10_000)]
    public int OutboundQueueDepth { get; init; } = 256;

    /// <summary>Per-frame byte ceiling. 1 MiB matches the platform hub's existing precedent.</summary>
    [Range(1024, 16 * 1024 * 1024)]
    public int MaxFrameBytes { get; init; } = Protocol.BridgingFrameCodec.DefaultMaxFrameBytes;

    /// <summary>
    /// How many socket-origin intent requests one agent may have being answered at once.
    ///
    /// What it bounds: dispatch slots and the background tasks behind them, so one agent cannot
    /// monopolise the bridge's capacity to answer everyone else. What it does NOT bound: memory
    /// (<see cref="MaxFrameBytes"/> and <see cref="OutboundQueueDepth"/> do that), nor the work a
    /// container app performs on the far side of a raise, nor anything an agent sends in REPLY to
    /// a bridge-initiated request — a peer answering a fan-out is doing what we asked of it and
    /// must never be throttled for it.
    ///
    /// 64 because the ceiling has to sit comfortably above the longest-lived legitimate request,
    /// and that is a forwarded raise waiting on a human (<see cref="ForwardRaiseTimeoutMs"/>, a
    /// minute by default). An agent fronting a desktop's worth of apps might plausibly have a
    /// handful of approvals outstanding at once; sixty-four is two orders of magnitude above any
    /// workflow this repo's own reference agent produces, which is the point — a quota that a
    /// well-behaved client can trip is a quota that gets turned off.
    /// </summary>
    [Range(1, 10_000)]
    public int MaxInFlightRequestsPerAgent { get; init; } = 64;

    /// <summary>
    /// How many socket-origin intent requests one agent may start per second. Blunt abuse
    /// control: the ceiling that answers a peer which is not slow, not broken and not
    /// memory-hungry, but simply asking questions faster than the desktop can be worth asking.
    ///
    /// What it does NOT bound: burstiness across a window boundary (the window is fixed — see
    /// <see cref="AgentQuota"/>), and again nothing an agent sends in reply to us. Note the
    /// relationship with <see cref="MaxInFlightRequestsPerAgent"/>: neither implies the other,
    /// because a request can be cheap-and-frequent (discovery) or slow-and-scarce (a raise
    /// awaiting an approval), and a single control would have to be wrong for one of them.
    ///
    /// 200/s because legitimate FDC3 traffic is human-paced — a discovery per user gesture, a
    /// raise per decision — so any agent approaching this number is looping, and a loop is worth
    /// shedding well before it costs every other agent its latency.
    /// </summary>
    [Range(1, 100_000)]
    public int MaxRequestsPerSecondPerAgent { get; init; } = 200;

    /// <summary>
    /// Budget for a graceful drain at host shutdown: stop accepting, let queued frames flush,
    /// then close. Shutdown should be an event agents are told about, not one they infer from
    /// a dead socket.
    /// </summary>
    [Range(0, 60_000)]
    public int DrainTimeoutMs { get; init; } = 2_000;

    /// <summary>
    /// How long the bridge waits for ONE peer agent to answer a fanned-out <c>findIntent</c> or
    /// <c>findIntentsByContext</c> (a forwarded raise has its own, far longer budget — see
    /// <see cref="ForwardRaiseTimeoutMs"/>). The spec RECOMMENDS a maximum of 1500ms for a Desktop Agent to
    /// respond to the bridge, so a non-answering peer becomes an <c>errorSource</c> at that bound —
    /// discovery is never blocked on the slowest peer, and this budget must stay strictly inside
    /// the asking client's own wait (the spec's recommended 3000ms).
    /// </summary>
    [Range(100, 30_000)]
    public int PeerRequestTimeoutMs { get; init; } = 1_500;

    /// <summary>
    /// How long the bridge relays a forwarded <c>raiseIntent</c> before giving up. Much longer
    /// than <see cref="PeerRequestTimeoutMs"/> because a raise's result can wait on a human (an
    /// approval), unlike discovery which must be snappy. A dropped target socket fails it sooner
    /// (bulk eviction), so this only bounds a silently-stuck peer.
    /// </summary>
    [Range(1_000, 600_000)]
    public int ForwardRaiseTimeoutMs { get; init; } = 60_000;

    /// <summary>
    /// How long a chain of remote raises may get before the bridge refuses to extend it
    /// (<c>RemoteRaiseIntentRequest.route</c>). Loop protection has to live on OUR messages and on
    /// bridge-internal state, never as extra fields on FDC3 bridging frames — those shapes are
    /// spec-fixed, and a non-standard field would break conformance for every agent that validates
    /// them. So this bounds the part of a chain the bridge can see; the cycle it cannot see from a
    /// route (an app raising back at the agent whose raise it is currently handling) is
    /// <c>IRaiseLoopGuard</c>'s job instead.
    ///
    /// Small by default because a legitimate desktop workflow does not hop between Desktop Agents
    /// four times: a high ceiling would only make a runaway chain take longer to stop.
    /// </summary>
    [Range(1, 32)]
    public int MaxRemoteHops { get; init; } = 4;
}
