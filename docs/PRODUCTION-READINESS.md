# Production readiness — the honest inventory

This repo is a **spike**: it exists to prove a design end to end, not to ship. Rather than
half-build production concerns and leave them looking finished, this document names what is
**demo-grade** and what a **real deployment** would need. The rule (Dene, 2026-07-26): every
shortcut listed here has a matching comment at the point in the code where it is taken, so the
two cannot drift — if you change one, the other is right there.

Legend: **Demo-grade** = what exists and why it is fine for the spike · **Production** = what a
real deployment must add.

## FDC3 bridge

### Discovery is `findIntent` fan-out, not a registry — by design, watch on performance

**FDC3 Desktop Agent Bridging has no `addIntentListener` message.** An agent never declares its
apps to the bridge; the only discovery mechanism the spec defines is **`findIntent` fan-out**,
collated by the bridge (`addIntentListenerRequest` exists only in the *api* schemas, for an app
talking to its own local agent — there is no bridging variant). So remote apps are discovered by
asking every connected agent, never registered into `CapabilityRegistry`.

- **Demo-grade:** fan-out with a per-agent deadline (`Fdc3:PeerRequestTimeoutMs`, 1500ms — the
  spec's recommended max), collated via `meta.sources`/`errorSources`. Correct and idiomatic.
- **Production:** fan-out makes a caller's discovery inherit remote-agent latency. If that bites,
  the fix is a **bridge-side cache** populated from fan-out results and invalidated on
  `connectedAgentsUpdate` (join/leave is already broadcast) — **behind the same wire, not a
  protocol extension.** The seam is deliberately swappable; see the loud comment atop
  `dotnet/src/Fdc3.Core/Intents/IntentRequestRouter.cs`. Do **not** reach for a non-standard
  "declare your apps" message — that was considered and rejected.

### Authentication is dev-open

- **Demo-grade:** `DevOpenAgentAuthenticator` accepts every agent; `Fdc3:AuthRequired=false`. The
  bridge binds loopback, but loopback is **not** an authorisation boundary — any local process can
  reach it. Comment: `dotnet/src/Fdc3.Core/Connection/IAgentAuthenticator.cs`.
- **Production:** implement `IAgentAuthenticator` against the spec's JWT scheme (`sub` = signing
  key UUID, `iat` = timestamp) and set `Fdc3:AuthRequired=true`. The seam and the
  `authRequired`/`authenticationFailed` path are complete; only the verifier is missing (and it
  **fails closed** if auth is switched on without one, by design).

### Cross-agent isolation: asserted, with two named gaps

The isolation claim — one hostile or broken agent must not degrade a healthy one — is proven by
`dotnet/tests/McpBridge.Server.Tests`, which runs the assembled host on `TestServer` and drives it
with several agents at once. What that suite now establishes, rather than assumes: a healthy agent
completes discovery and a forwarded raise inside its budget while another floods the bridge; a peer
that never answers yields partial results at `Fdc3:PeerRequestTimeoutMs` and is named in
`meta.errorSources`; a peer that dies mid-raise fails the caller immediately with
`BridgingError.AgentDisconnected`; a half-open socket is degraded at the TTL and closed after the
grace, with the departure broadcast; duplicate agent names resolve under both policies; an
oversized frame closes only the socket that sent it; and shutdown closes every agent with
`NormalClosure` and a reason inside a bounded drain. See ARCHITECTURE.md, "What one agent is
guaranteed against another".

- **Demo-grade — `meta.errorDetails` carries prose, and the schema does not allow it.** The
  bridge writes human strings ("no response before the peer deadline", "no app registers intent
  'X'") into `meta.errorDetails` on every error path in `PeerIntentBroker` and
  `IntentRequestRouter`. The vendored schema constrains those items to
  `common.schema.json#/$defs/ErrorMessages` — a `oneOf` over the ChannelError / OpenError /
  ResolveError / ResultError / BridgingError enums — and `agent-bridging/ref/findIntent.md` says the
  same thing in prose: *"the appropriate error (`ResolveError.DesktopAgentNotFound`,
  `BridgingError.ResponseTimedOut` or `BridgingError.AgentDisconnected`) should be added to
  `meta.errorDetails`"*. An agent that validates bridging frames rejects our error responses today.
  The fix is a wire change touching both languages' golden tests and the reference agent; the
  assertion for it exists and is skipped, in
  `McpBridge.Server.Tests/AgentFailureTests.A_timed_out_peer_is_reported_with_the_specs_own_error_literal`.
- **Demo-grade — a repeated agent-supplied `requestUuid` is dispatched twice.** The bridge treats
  an agent's `requestUuid` as an opaque value to echo, so a duplicate produces two responses on one
  correlation id. Nothing about it corrupts the bridge — its own waiters are keyed on uuids it
  minted, and a peer replaying a *response* finds no waiter and is dropped — so this is a
  caller-facing idempotency gap, not a security hole. Closing it needs a decision the spec does not
  make for us: there is no FDC3 error member meaning "duplicate request". Skipped assertion:
  `ProtocolAbuseTests.A_repeated_agent_requestUuid_is_not_dispatched_twice`.

### Post-connection policy refusal has no clean FDC3 mapping (open)

- Bridging has no "refused by policy" error member. A post-connection `UNAUTHORIZED` currently maps
  to `ResolveError.IntentDeliveryFailed` (least-wrong). Revisit when attested-registration refusals
  become reachable for remote agents. Comment: `dotnet/src/Fdc3.Core/Protocol/Fdc3ErrorMap.cs`.

### A reloaded kernel window stops delivering intents, silently

- **Measured 2026-07-28** by controlled experiment in the real container. On a freshly launched
  container a desk's `fdc3.raiseIntent` at a container app delivers and its
  `IntentResolution.getResult()` settles with the handler's result. Reload the kernel's provider
  window (`location.reload()`) and the identical raise is **never delivered**: no handler runs, no
  broker activity is logged, and `getResult()` hangs. Relaunching the container restores it.
- **Why it is more than a dev annoyance:** the interop broker is installed once, by
  `fin.Platform.init({ interopOverride })`, and every app's interop client is bound to that
  installation. A provider window that reloads — or crashes and is restarted by the runtime — leaves
  apps holding clients wired to a broker that is no longer the live one. Nothing reports this; the
  raise simply resolves and then nothing happens, which is the least diagnosable failure shape
  there is.
- **Production:** apps need to detect a provider restart and re-attach (the runtime's platform
  lifecycle events are the hook), and the kernel should refuse to serve — loudly — if it finds it is
  a second broker for a platform that already had one. Neither is built; the demo's answer is
  "relaunch the container", recorded here and in CLAUDE.md's run gotchas so it is not rediscovered
  as a phantom bug in whatever feature happens to be under test.
- **How it was found:** as a phantom bug, exactly as predicted. A reloaded kernel made a *local*
  `getResult()` look permanently broken, and that non-finding was briefly written into this file
  before a fresh-container run disproved it.

### The container's agent name is configured in two places

- **Demo-grade:** the bridge owns it (`Fdc3:ContainerAgentName`) and the kernel's broker holds its
  own default (`DEFAULT_CONTAINER_AGENT_NAME`) to decide whether a target's `desktopAgent` is
  "us". Rename the container agent on one side only and the two disagree.
- **Why it is safe today:** the failure is a refusal, not a loop — a raise the kernel wrongly
  believes is remote is refused by the bridge's self-target guard, and one it wrongly believes is
  local fails to find a window. Comment: `KernelBrokerHooks.containerAgentName`.
- **Production:** the bridge should tell the kernel its assigned name on the kernel↔bridge link
  (an additive field on the hello it already sends), so the name has one source.

### Remote-raise loop protection cannot span a peer agent

- **Demo-grade:** the `route` hop history rides OUR bus message only. FDC3 bridging frames are
  spec-fixed, so a route cannot be carried across a socket to a peer agent — a cycle that leaves
  through agent *A*, is re-emitted by *A* as a fresh raise, and returns is bounded by
  `Fdc3:MaxRemoteHops` only for the hops this bridge can see. The in-process guard
  (`IRaiseLoopGuard`) catches the immediate app↔agent re-entry, and nothing catches a longer cycle
  through two cooperating agents.
- **Production:** the honest fix is a standards-track one (a bridging-level correlation or hop
  field), not a private extension — a non-spec field on a conformant frame would break every agent
  that validates it. Until then, per-agent in-flight caps and rate limits (below) are the mitigation.

### Co-hosted `/fdc3` port, not the scan range

- **Demo-grade:** `/fdc3` shares the bridge's existing listener; agents are pointed at the URL.
- **Production:** the spec RECOMMENDS binding a port in **4475–4575** for discovery-by-scanning.
  Reversible by mapping a second Kestrel endpoint. Recorded in `docs/FDC3-COVERAGE.md`.

## Whole spike

### State is in-memory — a restart loses it

- **Demo-grade:** `CapabilityRegistry`, `InMemoryTaskStore`, `DeferredInvocationRegistry`, the FDC3
  `AgentSessionRegistry`, and the fan-out/forward correlation are all in-process. A bridge restart
  loses pending tasks, deferrals, and connected-agent state (apps re-register on reconnect;
  MCP tasks surface a documented "task not found").
- **Production:** back the `ITaskStore` / deferral / registry seams with durable stores if pending
  work must survive a restart. Note what a restart is *not*, as of batch 4b: an unannounced
  disappearance. Host shutdown drains every agent concurrently and closes each socket with
  `NormalClosure` and a stated reason inside `Fdc3:DrainTimeoutMs`, so a connected agent learns the
  bridge is going rather than inferring it — which is what makes a deliberate reconnect possible.

### No rate limiting or per-agent quotas beyond the structural bounds

- **Demo-grade:** per-agent frame-size (`MaxFrameBytes`) and outbound-queue (`OutboundQueueDepth`)
  bounds give memory isolation, and both are now asserted at the assembled host — the frame ceiling
  is enforced twice (mid-message at the transport, and again at the codec for a frame that arrives
  whole), and a refused enqueue demotes the session wherever it happens. Nothing caps request rate
  or in-flight count per agent, so **a hostile agent's remaining leverage is CPU and fan-out slots,
  not memory**: it can keep every peer answering questions it invented for as long as it can send
  them.
- **Production:** add requests/sec and max-in-flight quotas per agent. This is the one control from
  the design's limits table that batch 4 did not close, and it is the mitigation the
  remote-raise loop note below leans on.

### No TLS story

- **Demo-grade:** loopback HTTP only.
- **Production:** loopback needs no TLS, but any non-loopback exposure does — out of scope here.

### Single-instance assumptions; secrets; licence key

- One bridge process, one container. Secrets and the placeholder OpenFin licence key in manifests
  are demo values. A real deployment provisions these properly and revisits the single-instance
  assumption.

### Observability: instrumented in-process, but the trace stops at the .NET boundary

**What exists.** One `Meter` and one `ActivitySource` (`OpenFin.McpBridge`, owned by
`Platform.Core/Diagnostics/BridgeDiagnostics.cs`), instrumented with the BCL only — no
OpenTelemetry package appears below the composition root. Published today:

| Instrument | Answers |
|---|---|
| `mcpbridge.resolution.count` | which capability is unroutable, and why (ambiguous / not found / schema) |
| `mcpbridge.dispatch.duration`, `mcpbridge.dispatch.active` | how long the container takes, by topology / binding / target app / outcome |
| `mcpbridge.fdc3.agents.connected`, `.connections`, `.disconnections` | who is attached, and why a socket was refused (by reason) |
| `mcpbridge.fdc3.requests.active` | in-flight intent work, per direction (socket-origin vs container-origin) |
| `mcpbridge.fdc3.raise.duration`, `.fanout.duration` | what the caller waited for |
| `mcpbridge.fdc3.peer.answer.duration`, `.peer.failures` | **which hop spent the budget** — per peer agent, by name |
| `mcpbridge.fdc3.outbound.drops` | what the slow-consumer isolation bound actually cost |
| `mcpbridge.mcp.sessions.active`, `.tool.calls`, `.tool.duration` | the MCP surface, sliceable by the same tag keys |

Spans: `mcpbridge.dispatch`, `mcpbridge.mcp.tool_call`, `mcpbridge.fdc3.raise`,
`mcpbridge.fdc3.fanout`, `mcpbridge.fdc3.raise.forward`.

- **Demo-grade — the trace stops at the .NET boundary.** Spans cover agent socket → bridge →
  dispatcher → bus send, and no further (the resolver is counted, not spanned — it is a
  synchronous routing decision, not a hop that can spend a budget). **Our bus envelopes and the FDC3 bridging
  frames carry no `traceparent`,** so the container legs (kernel → router → app) are absent from
  the span tree and are correlated only by invocation id in the logs. A raise that is slow
  *inside the container* therefore shows up as one long `mcpbridge.dispatch` span with no
  breakdown. This is a decision, not an oversight — see ARCHITECTURE.md, "Why the trace stops at
  the .NET boundary"; bridging frames are spec-fixed and a non-standard field would break
  conformance for every agent that validates them.
- **Demo-grade — nothing is exported by default.** `Telemetry:Enabled` builds the OpenTelemetry
  pipeline but no exporter is on: `Telemetry:Otlp` is **off** because a developer machine has no
  collector and an exporter aimed at a closed port spends every interval failing for nothing, and
  `Telemetry:ConsoleMetrics` / `Telemetry:ConsoleTraces` are off because this console is also the
  demo's narration. Turning `ConsoleMetrics` on is the zero-infrastructure way to read the
  numbers (README, "Seeing the numbers").
- **Demo-grade — three tag values are caller-supplied and unbounded.** `mcpbridge.tool` and
  `mcpbridge.capability` carry the name the caller asked for *verbatim*, including one that
  matched nothing (the unknown-tool path counts too, deliberately — "which tool name do clients
  keep getting wrong" is worth answering); `mcpbridge.agent` carries the bridge-assigned agent
  name, whose charset and length are bounded by `AgentNames.Sanitize` but whose *value set* is
  not, so an agent reconnecting under fresh names mints fresh series. The OTel SDK's default
  per-stream cardinality limit means this is not an OOM — it is worse to diagnose: once a typo
  loop or a port scanner has burned the budget, genuine series fold into `otel.metric.overflow`
  and the instrument quietly stops answering its question, `peer.answer.duration` included. A
  real deployment sets explicit `MetricStreamConfiguration` cardinality limits per stream, or
  records `(unknown)` for a name that resolved to nothing and accepts the lost detail.
- **Production:** run a collector and set `Telemetry:Otlp=true` (leave `OtlpEndpoint` unset to
  honour the standard `OTEL_EXPORTER_OTLP_*` environment variables). The gap worth closing first
  is **trace propagation onto the bus** — an additive trace-context field on our own envelope
  would put the kernel and router legs in the same span tree; the FDC3 socket legs cannot follow
  without a standards-track change. Log correlation (stamping trace/span ids into Serilog) and
  ASP.NET/HttpClient auto-instrumentation are also not wired.
