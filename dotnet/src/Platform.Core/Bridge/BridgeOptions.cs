using System.ComponentModel.DataAnnotations;

namespace Platform.Core.Bridge;

/// <summary>
/// Bridge tuning, bound from the "Bridge" configuration section.
///
/// Design notes:
/// - This is a plain record with DataAnnotations, validated at the composition root
///   via AddOptions().ValidateDataAnnotations().ValidateOnStart() — misconfiguration
///   fails the process at startup, not on the first request that happens to use it.
/// - Core services take <see cref="BridgeOptions"/> directly rather than
///   IOptions&lt;BridgeOptions&gt;: the domain layer shouldn't depend on the options
///   framework, and nothing here needs hot-reload semantics. The unwrap happens once
///   in Program.cs.
/// - All timing knobs relate to each other: heartbeat &lt; ttl (an app must get several
///   beats in before eviction), sweep &lt; ttl (eviction latency), snapshot &lt; tool
///   timeout (reads should fail faster than interactive calls).
/// </summary>
public sealed record BridgeOptions : IValidatableObject
{
    public const string SectionName = "Bridge";

    /// <summary>"wshub" (dev, bridge hosts the fabric) or "openfin" (container mode).</summary>
    [Required, AllowedValues("wshub", "openfin")]
    public string Transport { get; init; } = "wshub";

    /// <summary>
    /// "app-direct": apps register with the bridge itself and the bridge raises
    /// intents natively. "kernel": registrations aggregate through the container's
    /// kernel window over one link, and every invocation enters via the kernel's
    /// validated satellite ingress. The topology says who the bridge talks to, the
    /// transport says over what — but not every pair exists: on the container's fabric
    /// (<c>Transport=openfin</c>) the bus IS the kernel window's hub, so only "kernel" is
    /// valid there (see <see cref="Validate"/>). App-direct is a dev-hub topology.
    /// </summary>
    [Required, AllowedValues("app-direct", "kernel")]
    public string Topology { get; init; } = "app-direct";

    /// <summary>
    /// The bus identity trusted as the delegated registrar in kernel topology.
    /// Registrations arriving on the kernel link from any other appId are rejected.
    /// </summary>
    [Required]
    public string KernelAppId { get; init; } = "platform-kernel";

    /// <summary>Cadence apps are told to heartbeat at (via bridge.hello).</summary>
    [Range(500, 60_000)]
    public int HeartbeatIntervalMs { get; init; } = 5_000;

    /// <summary>An instance with no heartbeat for this long is evicted from the MCP surface.</summary>
    [Range(2_000, 300_000)]
    public int AppTtlMs { get; init; } = 15_000;

    [Range(500, 60_000)]
    public int SweepIntervalMs { get; init; } = 5_000;

    [Range(1_000, 120_000)]
    public int HelloIntervalMs { get; init; } = 10_000;

    /// <summary>Default deadline for a tool invocation when the tool didn't register one.</summary>
    [Range(1_000, 120_000)]
    public int DefaultToolTimeoutMs { get; init; } = 10_000;

    /// <summary>Deadline for channel snapshot reads (resources/read) before cache fallback.</summary>
    [Range(250, 30_000)]
    public int SnapshotTimeoutMs { get; init; } = 3_000;

    /// <summary>
    /// How long the bridge waits for a connected client's LLM to answer a sampling
    /// (<c>sampling/createMessage</c>) request. Deliberately its OWN clock — a completion can
    /// take many seconds, far longer than a tool raise, so conflating it with
    /// <see cref="DefaultToolTimeoutMs"/> would either time out summaries or give hung intents
    /// a model-length grace. The app's request deadline (and, in kernel topology, the kernel's
    /// forward deadline) are the outer bounds; this is the authoritative one.
    /// </summary>
    [Range(1_000, 300_000)]
    public int SamplingTimeoutMs { get; init; } = 60_000;

    /// <summary>
    /// The <c>maxTokens</c> the bridge puts on a <c>sampling/createMessage</c> when the desk did
    /// not cap its own request. The field is REQUIRED by the MCP schema — "The requested maximum
    /// number of tokens to sample (to prevent runaway completions)" — and it is a request, not a
    /// contract: "The client MAY choose to sample fewer tokens than the requested maximum"
    /// (spec/mcp/2025-11-25 schema.ts, <c>CreateMessageRequestParams.maxTokens</c>). So this is a
    /// cost/latency policy the DEPLOYMENT owns, not a protocol constant — which is why it is an
    /// option rather than the constant it used to be.
    ///
    /// 1024 fits the demo's blotter summary with room to spare. Raising it does not make answers
    /// better, only longer and slower; a desk that genuinely needs more should say so per request,
    /// because it is the one that knows.
    /// </summary>
    [Range(1, 200_000)]
    public int DefaultSamplingMaxTokens { get; init; } = 1024;

    /// <summary>
    /// Per-frame byte ceiling on the dev platform bus hub (<c>ws://…/bus</c>) — a frame larger
    /// than this closes that socket with <c>MessageTooBig</c>.
    ///
    /// Deliberately a SECOND option carrying the same 1 MiB default as
    /// <c>Fdc3BridgeOptions.MaxFrameBytes</c>, not a shared one. They bound two different
    /// transports with two different populations: this one faces the container's own frontend
    /// apps over a dev-mode fabric that does not exist under OpenFin at all, while the FDC3
    /// ceiling faces arbitrary local processes speaking an external standard. A deployment that
    /// wants to let its own desks send bigger snapshots has no business simultaneously widening
    /// what an unauthenticated agent may push at the bridge, and one knob would force it to.
    /// </summary>
    [Range(1024, 16 * 1024 * 1024)]
    public int HubMaxFrameBytes { get; init; } = 1024 * 1024;

    /// <summary>
    /// How often Kestrel sends a WebSocket ping on every socket the host accepts (the bus hub and
    /// the FDC3 endpoint alike). Its job is to keep intermediaries from reaping an idle
    /// connection and to surface a dead peer as a socket error eventually — it is NOT the FDC3
    /// liveness mechanism, which is <c>Fdc3:AgentTtlMs</c> plus the degraded grace, and it must
    /// stay well below any of them or a half-open socket would be reported after the state
    /// machine has already given up on it.
    /// </summary>
    [Range(1_000, 300_000)]
    public int WebSocketKeepAliveMs { get; init; } = 15_000;

    /// <summary>
    /// How long a task-augmented invocation waits for its deferred terminal result — the
    /// human approval window. Deliberately a DIFFERENT clock from
    /// <see cref="DefaultToolTimeoutMs"/>: that budget bounds the app answering the intent
    /// raise (populating the ticket → PENDING_APPROVAL, fast); this one bounds a person
    /// deciding (Approve/Reject), which is minutes, not seconds. Exceeding it fails the task.
    /// </summary>
    [Range(1_000, 3_600_000)]
    public int TaskApprovalTimeoutMs { get; init; } = 300_000;

    /// <summary>
    /// How long a settled task stays retrievable (tasks/get) after it reaches a terminal
    /// state, before the retention sweep drops it. Advertised on every task handle as its
    /// <c>ttlMs</c> — the extension has no client-requested ttl; the server states how long a
    /// poll will still find the task.
    /// </summary>
    [Range(1_000, 3_600_000)]
    public int TaskRetentionMs { get; init; } = 300_000;

    /// <summary>
    /// The polling cadence advertised on every task handle (<c>pollIntervalMs</c>). A task here
    /// is a human deciding, so the honest cadence is seconds, not the sub-second loop a client
    /// would otherwise guess at — the extension has the server say so: a task response carries
    /// "a unique `taskId`, initial status, `ttlMs`, and `pollIntervalMs`", and clients poll
    /// "respecting the `pollIntervalMs` value". Advisory: a client may poll faster; the bridge
    /// answers every poll from memory either way.
    /// </summary>
    [Range(100, 60_000)]
    public int TaskPollIntervalMs { get; init; } = 1_000;

    /// <summary>
    /// Browser origins permitted to call <c>/mcp</c>. Empty (the default) admits no browser origin;
    /// a native MCP client sends no <c>Origin</c> and is admitted either way. Values are whole
    /// origins (scheme, host and port), compared case-insensitively with a trailing slash
    /// tolerated, and there is no wildcard. The rule is <see cref="Admission.OriginPolicy"/>, shared
    /// with <c>/fdc3</c>; the MCP surface applies it because the transport requires it.
    ///
    /// <para>Listing an origin is necessary, not sufficient, for a browser page: the bridge sends no
    /// CORS headers, so an ordinary browser's preflight for a JSON POST fails and the call never
    /// reaches the endpoint. A listed origin admits a client that sends <c>Origin</c> without enforcing
    /// CORS, such as a proxy forwarding a page's request.</para>
    /// </summary>
    public IReadOnlyList<string> McpAllowedOrigins { get; init; } = [];

    /// <summary>
    /// Minimum gap between two <c>notifications/progress</c> the bridge relays to one MCP
    /// session (latest-wins throttle). A second line of defence on top of the router's own
    /// throttling, so a chatty upstream can never flood a session. Progress is advisory, so
    /// frames dropped by this throttle are simply not sent — never queued.
    /// </summary>
    [Range(0, 10_000)]
    public int ProgressThrottleMs { get; init; } = 100;

    /// <summary>
    /// Default minimum MCP log level a session is held to until it sends
    /// <c>logging/setLevel</c>. "warning" keeps the channel quiet (warnings/errors only)
    /// until a client opts into the info/debug hop story. One of the eight MCP severities.
    /// </summary>
    [Required, AllowedValues("debug", "info", "notice", "warning", "error", "critical", "alert", "emergency")]
    public string McpLogLevel { get; init; } = "warning";

    /// <summary>OpenFin runtime version channel used by the .NET adapter (container mode).</summary>
    public string OpenFinRuntimeVersion { get; init; } = "stable";
    /// <summary>Optional OpenFin RVM licence key used when starting the runtime.</summary>
    public string? OpenFinLicenseKey { get; init; }
    /// <summary>Optional OpenFin security realm to join.</summary>
    public string? OpenFinSecurityRealm { get; init; }

    /// <summary>
    /// The bus key the platform provider issued, read from the Interop Router window. Required
    /// when <see cref="Transport"/> is "openfin", and sent as the connect payload <c>{ key }</c> to
    /// the provider's bus hub, which gives this connection the bridge role.
    ///
    /// <para>Why a key and not the runtime's identity: a window or view is identified by the
    /// runtime, but an outside process connects under a uuid it chose itself
    /// (<c>RuntimeOptions.UUID</c>), and the core marks such a connection as an external one
    /// without saying which. So the platform issues a secret and the hub checks it. A key that does
    /// not match is refused outright; the bus connection's reconnect loop backs off and logs it, and
    /// <c>/readyz</c> reports the bus disconnected. The provider mints a new key every time it starts,
    /// so a provider restart needs the bridge to be given the new one.</para>
    ///
    /// <para>Never logged: <c>/readyz</c> reports only whether one is configured, and
    /// <see cref="ToString"/> leaves it out.</para>
    /// </summary>
    public string? BusKey { get; init; }

    public const string McpAuthApiKey = "ApiKey";
    public const string McpAuthNone = "None";

    /// <summary>
    /// How <c>/mcp</c> authenticates its callers: <c>"ApiKey"</c> (every request carries
    /// <c>Authorization: Bearer &lt;key&gt;</c>, a key the user minted in the router window and the
    /// platform provider verifies) or <c>"None"</c> (any local process may call). Unset means the
    /// transport's default: <c>ApiKey</c> on the container's fabric, <c>None</c> on the dev hub, where
    /// it is scaffolding for running the apps in a browser and the assembled-host test suites. Each
    /// default is also the only value its transport accepts (see <see cref="Validate"/>).
    ///
    /// <para>Why the container REQUIRES keys (see <see cref="Validate"/>): the bridge listens on a
    /// loopback port, and every process on the machine can reach a loopback port. Without a key, any
    /// of them could read through <c>/mcp</c> whatever the desks expose to an AI client, which is the
    /// exact privacy boundary the container bus hub was built to hold.</para>
    ///
    /// <para>Not a protocol revision choice: MCP makes authorization optional, and the keys are a
    /// labelled deviation from its OAuth SHOULD (docs/SPEC-COVERAGE.md). This switch decides only
    /// whether the Mcp.Server surface asks for one.</para>
    /// </summary>
    [AllowedValues(McpAuthApiKey, McpAuthNone, null)]
    public string? McpAuth { get; init; }

    /// <summary><see cref="McpAuth"/> with the transport's default applied — the mode the surface runs.</summary>
    public string EffectiveMcpAuth => McpAuth
        ?? (string.Equals(Transport, "openfin", StringComparison.OrdinalIgnoreCase) ? McpAuthApiKey : McpAuthNone);

    /// <summary>
    /// Cross-field rules DataAnnotations cannot express per property. <c>ValidateDataAnnotations</c>
    /// runs this after the property attributes pass, so it shares their <c>ValidateOnStart</c>.
    /// </summary>
    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!string.Equals(Transport, "openfin", StringComparison.OrdinalIgnoreCase))
        {
            // Keys are only as trustworthy as the fabric the verify question crosses. The dev hub
            // routes by topic and applies no bus policy, so any local process on it could ask the
            // provider to mint it a key, or answer the bridge's verify request "valid" itself; and
            // in app-direct there is no provider to ask at all. So ApiKey is a container setting:
            // the container bus admits key management from the router role and verification from
            // the bridge role only, and openfin already implies the kernel topology.
            if (EffectiveMcpAuth == McpAuthApiKey)
            {
                yield return new ValidationResult(
                    "Bridge:McpAuth=ApiKey requires Bridge:Transport=openfin (and so Bridge:Topology=kernel): the dev hub " +
                    "applies no bus policy, so any local process could mint itself a key or forge the provider's verify " +
                    "answer, and app-direct has no provider to ask. Use Bridge:McpAuth=None on the dev hub.",
                    [nameof(McpAuth)]);
            }
            yield break;
        }

        // The container bus is a hub the platform provider (kernel) window hosts, so on that fabric
        // the kernel is always present and always the registration authority: there is no
        // app-direct arrangement for the bridge to join. App-direct remains a dev-hub topology,
        // where the bridge hosts the fabric itself.
        if (!string.Equals(Topology, "kernel", StringComparison.OrdinalIgnoreCase))
        {
            yield return new ValidationResult(
                "Bridge:Transport=openfin requires Bridge:Topology=kernel: the container bus is the bus hub the " +
                "platform provider (kernel) window hosts, so there is no app-direct arrangement to join. " +
                "App-direct runs only on the dev hub (Bridge:Transport=wshub).",
                [nameof(Topology)]);
        }
        if (string.IsNullOrWhiteSpace(BusKey))
        {
            yield return new ValidationResult(
                "Bridge:BusKey is required when Bridge:Transport=openfin: copy the bus key from the Interop Router window.",
                [nameof(BusKey)]);
        }
        if (EffectiveMcpAuth != McpAuthApiKey)
        {
            yield return new ValidationResult(
                "Bridge:Transport=openfin requires Bridge:McpAuth=ApiKey: on the container, /mcp is reachable by every " +
                "process on the machine, so an AI client must present a key minted in the Interop Router window.",
                [nameof(McpAuth)]);
        }
    }

    /// <summary>
    /// The compiler-generated record <c>ToString</c> prints every property, which would put
    /// <see cref="BusKey"/> in any log line that formats the options. This one names the shape and
    /// says only whether a key is set.
    /// </summary>
    public override string ToString() =>
        $"BridgeOptions {{ Transport = {Transport}, Topology = {Topology}, McpAuth = {EffectiveMcpAuth}, BusKeyConfigured = {!string.IsNullOrEmpty(BusKey)} }}";
}
