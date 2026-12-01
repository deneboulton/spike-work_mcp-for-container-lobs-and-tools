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
  reach it. Comment: `dotnet/src/Fdc3.Core/Connection/IAgentAuthenticator.cs`. A *browser* page is
  already refused: `/fdc3` and `/mcp` admit a request carrying an `Origin` only if it is listed
  (`Fdc3:AllowedOrigins`, `Bridge:McpAllowedOrigins`; both empty by default), while an absent
  `Origin` (every native client) is admitted. That is scoping, not authentication — a local
  process can omit the header. `/mcp` is the exception under the container: there it requires a
  user-issued API key (`Bridge:McpAuth=ApiKey`; ARCHITECTURE "API keys on /mcp"), a labelled
  deviation from MCP's OAuth SHOULD. Nothing yet binds a key to the client process that presents
  it, so a key copied out of a client's config works from any local process until revoked.
- **Production:** implement `IAgentAuthenticator` against the spec's JWT scheme (`sub` = signing
  key UUID, `iat` = timestamp) and set `Fdc3:AuthRequired=true`. The seam and the
  `authRequired`/`authenticationFailed` path are complete; only the verifier is missing (and it
  **fails closed** if auth is switched on without one, by design).

### Cross-agent isolation: asserted, and the two named gaps are now closed

The isolation claim — one hostile or broken agent must not degrade a healthy one — is proven by
`dotnet/tests/Platform.Server.Tests`, which runs the assembled host on `TestServer` and drives it
with several agents at once. What that suite now establishes, rather than assumes: a healthy agent
completes discovery and a forwarded raise inside its budget while another floods the bridge; a peer
that never answers yields partial results at `Fdc3:PeerRequestTimeoutMs` and is named in
`meta.errorSources` against a `BridgingError.ResponseToBridgeTimedOut` in the positionally paired
`meta.errorDetails`; a peer that dies mid-raise fails the caller immediately with
`BridgingError.AgentDisconnected`; a half-open socket is degraded at the TTL and closed after the
grace, with the departure broadcast; duplicate agent names resolve under both policies; an
oversized frame closes only the socket that sent it; and shutdown closes every agent with
`NormalClosure` and a reason inside a bounded drain. See ARCHITECTURE.md, "What one agent is
guaranteed against another".

**A repeated agent-supplied `requestUuid` is no longer dispatched twice** (2026-07-30). The
`AgentRequestLedger` refuses to dispatch a second time while the first request is in flight, and the
window is exactly that — *"until the request is fully resolved"* is where the spec ends the bridge's
retention obligation, so remembering longer would be policy the standard does not ask for. The
caller is told nothing extra, which is what let this be fixed at all: the vocabulary has no
"duplicate request" member, and none is needed, because the first request is still running under
that very id and answers on it. **One id, one answer.** A repeat arriving *after* resolution is a
fresh request and is dispatched — the spec's own model, since uniqueness is the sender's SHOULD.
`ProtocolAbuseTests.A_repeated_agent_requestUuid_is_not_dispatched_twice` is un-skipped, and its
sibling pins the after-resolution case so a later widening cannot happen quietly.

**Exchanges this bridge does not implement now answer rather than hang** (2026-07-30). `open`,
`findInstances` and `getAppMetadata` are Request/Response exchanges the standard defines and this
bridge deliberately does not serve — each is a second route to something an intent workflow already
holds (`findIntent` candidates *are* `AppMetadata`, and carry `instanceId` when running), and `open`
launches without an intent, which is outside the remit. Dropping them silently cost a conforming
client its entire timeout to learn a fact the bridge knew instantly. They now answer
`ResolveError.ResolverUnavailable`. The **"Request only"** exchanges (`broadcast`, the two
`PrivateChannel` event messages) are still dropped, and that stays correct: the spec defines no
response frame for them, so answering would be the invention.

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

- **Demo-grade:** FDC3 bridging frames are spec-fixed, so no hop record can be carried across a
  socket to a peer agent — and our own bus message carries none either, because only the
  container's provider sends `fdc3.remote.*` requests, so a route could only ever hold the
  container itself, which the self-target refusal already covers. A cycle that leaves through
  agent *A*, is re-emitted by *A* as a fresh raise, and returns is therefore caught only where it
  re-enters this bridge: the in-process guard (`IRaiseLoopGuard`) catches the immediate app↔agent
  re-entry, and nothing but the per-agent quotas bounds a longer cycle through two cooperating
  agents.
- **Production:** the honest fix is a standards-track one (a bridging-level correlation or hop
  field), not a private extension — a non-spec field on a conformant frame would break every agent
  that validates it. Until then the mitigation is the per-agent quotas
  (`Fdc3:MaxInFlightRequestsPerAgent` / `MaxRequestsPerSecondPerAgent`, *"Per-agent quotas"*
  below): they do not detect the cycle, but they bound how fast it can spin and how much of the
  bridge's dispatch capacity it can hold while doing so, which turns an unbounded amplifier into a
  bounded nuisance visible on `mcpbridge.fdc3.requests.rejected`.

### Co-hosted `/fdc3` port, not the scan range

- **Demo-grade:** `/fdc3` shares the bridge's existing listener; agents are pointed at the URL.
- **Production:** the spec RECOMMENDS binding a port in **4475–4575** for discovery-by-scanning.
  Reversible by mapping a second Kestrel endpoint. Recorded in `docs/FDC3-COVERAGE.md`.

## Whole spike

### State is in-memory — a restart loses it

- **Demo-grade:** `CapabilityRegistry`, `InMemoryTaskStore`, `DeferredInvocationRegistry`, the FDC3
  `AgentSessionRegistry`, and the fan-out/forward correlation are all in-process. A bridge restart
  loses pending tasks, deferrals, and connected-agent state (apps re-register on reconnect;
  a `tasks/get` for a lost task is a documented not-found).
- **Production:** back the `ITaskStore` / deferral / registry seams with durable stores if pending
  work must survive a restart. Note what a restart is *not*, as of batch 4b: an unannounced
  disappearance. Host shutdown drains every agent concurrently and closes each socket with
  `NormalClosure` and a stated reason inside `Fdc3:DrainTimeoutMs`, so a connected agent learns the
  bridge is going rather than inferring it — which is what makes a deliberate reconnect possible.

### Request-id correlation is per-process — the thing a hosted bridge would have to move first

Not a shortcut so much as an assumption worth naming before anyone puts this behind a load
balancer. **Bridging is correlation-based end to end**: every exchange is matched by
`meta.requestUuid`, and the spec makes retaining that correlation a bridge obligation rather than a
convenience —

> "a Desktop Agent Bridge implementation MUST retain a record of `requestUuid` fields for request
> message, until the request is fully resolved, allowing them to determine the destination for the
> collated responses and effectively enforcing the routing policy for interactions."
> — `agent-bridging/spec.md`

Four pieces of state implement that today and **all four are in-process, keyed to one socket**:
the fan-out/forward waiter table (`AgentSession.AwaitResponses`, keyed on bridge-minted uuids), the
per-session `AgentRequestLedger` of in-flight ids, `ResultChannelRegistry`'s channel→holder mapping,
and the `AgentSessionRegistry` itself.

- **Demo-grade:** single process, single instance. A bridge that owns every socket can answer "whose
  request was this" from local memory, which is why none of the above is durable or shared.
- **Production, if the bridge is ever hosted or scaled out:** correlation must move with the
  request, not with the process. Two agents in one exchange can land on different instances — the
  asker on A, the answering peer on B — and B's response frame carries a `requestUuid` A minted and
  nothing else, so B has no way to route it. Sticky sessions per socket are necessary but *not*
  sufficient: a fan-out spans several sockets by definition. Options, in the order they get
  expensive: pin all sockets of one desktop to one instance (simplest, and matches bridging's
  one-bridge-per-desktop model); or externalise the correlation tables to a shared store, at which
  point the per-second latency budgets (`PeerRequestTimeoutMs` 1500ms) become a distributed
  deadline. Note also that WebSockets are long-lived and stateful, so an instance restart is an
  agent disconnect — the drain behaviour above is what makes that survivable rather than silent.
- **The related bound to keep:** `AgentRequestLedger` remembers an id only while its request is in
  flight, which is exactly where the spec ends the obligation. Anything that widens it (a replay
  cache, an idempotency window) turns a bounded per-session set into retained *responses*, and that
  is the point at which a shared store stops being optional.

### Per-agent quotas: memory, capacity and rate are all bounded

Every control in the design's limits table is now enforced, and each bounds a different resource:

| Resource | Control | What a breach costs the offender |
|---|---|---|
| Memory, per frame | `Fdc3:MaxFrameBytes` | its socket, closed with `FrameTooLarge` |
| Memory, per socket | `Fdc3:OutboundQueueDepth` | `Degraded`, then closed if sustained |
| Dispatch capacity | `Fdc3:MaxInFlightRequestsPerAgent` | that request, refused; the agent stays connected |
| Request rate | `Fdc3:MaxRequestsPerSecondPerAgent` | that request, refused; the allowance returns next second |
| Time, per peer | `Fdc3:PeerRequestTimeoutMs` / `ForwardRaiseTimeoutMs` | becomes an `errorSource`; the caller is never blocked |
| Cycle through the container | self-target refusal, `IRaiseLoopGuard` | the raise, refused |

- **What the two quotas bound, and what they do not.** Both are **per agent session**, admitted at
  the entry to a socket-origin intent request (`IntentRequestRouter.HandleAsync`) and released in a
  `finally` on every path — success, refusal, exception, deadline, and session teardown. They
  therefore bound one agent's share of *dispatch*, not memory (the two bounds above do that) and
  not the work a container app performs on the far side of a raise. They deliberately do **not**
  apply to frames an agent sends in *reply* to a bridge-initiated request: a peer answering a
  fan-out is doing what we asked of it, and throttling that would turn healthy peers into
  `errorSources`. Comment: the `WHERE THE PER-AGENT QUOTAS SIT` block in
  `dotnet/src/Fdc3.Core/Intents/IntentRequestRouter.cs`.
- **Demo-grade — a refusal is honest about *that* it happened, not about *why*.** FDC3's error
  vocabulary has no member meaning "rate limited": a quota refusal is sent as
  `ResolveError.ResolverUnavailable` ("not currently able to handle the request"), which is also
  what the bridge's internal-error path uses, so an agent cannot tell them apart on the wire. The
  distinguishing sentence goes to the log and to `mcpbridge.fdc3.requests.rejected`, tagged by
  reason. Recorded as a deviation in `docs/FDC3-COVERAGE.md`.
- **Demo-grade — the rate window is fixed, not sliding.** An agent can send up to 2× the ceiling
  across a window boundary. For a control whose stated purpose is blunt abuse control that burst
  does not matter, and the alternative costs a per-request timestamp buffer whose size the abusive
  agent chooses. Comment: `dotnet/src/Fdc3.Core/Connection/AgentQuota.cs`.
- **Production:** the defaults (64 in flight, 200/s) are sized so nothing legitimate trips them,
  which means they shed only runaway loops. A deployment with a known agent roster should tighten
  them towards its measured traffic — they are options, reported live on `/readyz`.

### No TLS story

- **Demo-grade:** loopback HTTP only.
- **Production:** loopback needs no TLS, but any non-loopback exposure does — out of scope here.

### Single-instance assumptions; secrets; licence key

- One bridge process, one container. Secrets and the placeholder OpenFin licence key in manifests
  are demo values. A real deployment provisions these properly and revisits the single-instance
  assumption.

### Health and readiness: `/healthz` is liveness, `/readyz` is a verdict

Two endpoints, and the split is load-bearing: conflating them is how a supervisor restarts a bridge
that was only waiting for its container to start.

- **`GET /healthz`** — pure liveness. `200 {"status":"ok"}` whenever the process is up and its
  request pipeline answers. It consults nothing that can legitimately be not-ready.
- **`GET /readyz`** — a verdict plus the configuration the process is *actually running*. `200` with
  `"status":"ready"`, or `503` with a `status` a script can branch on and a `reason` a human can
  act on. The body is identical either way, because an operator debugging a 503 needs the transport
  and the limits more than one reading a 200 does.

| `status` | Code | Means |
|---|---|---|
| `ready` | 200 | bus joined, no surface objecting |
| `draining` | 503 | shutdown has begun; stop sending work here |
| `bus disconnected` | 503 | no seat on the platform bus — endpoints up, nothing behind them. Under `Transport=openfin` that means the platform provider's bus hub has not admitted the bridge: the provider is not running, the runtime is in another security realm, or `Bridge:BusKey` is not the key the router window shows (the reconnect log names a refusal) |
| `surface not ready` | 503 | a protocol surface reports it cannot serve, prefixed with its name. Today the only such state is `fdc3: requires authentication but no verifier is configured` — `AuthRequired=true` against the fail-closed default authenticator, which accepts sockets and refuses every handshake |

**`/readyz` answers "was I admitted to the fabric", not "is anyone home".** Under `Transport=openfin`
the bridge is connected once the platform provider's bus hub admits its key, so a container with the
provider up and no desks running reports `ready` — correctly: it has a seat and nothing to serve.
Whether the container's apps are actually there is `apps` and `launchable`, and an alert that wants
"the desks are gone" must read those rather than the verdict.

**Degraded agents are `ready`, deliberately.** A degraded agent is one the bridge is still serving:
it stays in fan-out, its grace period is running, and it recovers on its next frame. Flapping the
whole process out of rotation because one peer had a slow second is worse than the condition. The
per-agent states are reported in `fdc3Agents`; they are not the verdict.

**The body reports effective limits**, so config drift is visible rather than assumed — `limits`
(host: heartbeat/TTL/sweep, `hubMaxFrameBytes`, `webSocketKeepAliveMs`, OpenFin runtime/realm, and
`openFinLicenseKeyConfigured` as a **boolean, never the key**), `mcpLimits` (the deadlines, the
sampling token default, and `maxCompletionValues (spec-fixed)` flagged so nobody tries to tune it),
and `fdc3Limits` (frame ceiling, queue depth, both quotas, every timeout, and
`authRequired` as a posture rather than a credential). Everything here is a bound or a boolean;
no key material is reported on an unauthenticated endpoint.

Verdicts are asserted in `dotnet/tests/Platform.Server.Tests/ReadinessTests.cs`.

- **Demo-grade:** the endpoints are unauthenticated, which is right for loopback and wrong for
  anything else — the body names the topology, the connected agents and every tuned limit.
- **Production:** put `/readyz` behind the same boundary as the rest of the surface if the bridge is
  ever exposed beyond loopback, and wire the verdict to whatever supervises the process.

### Observability: instrumented in-process, and the trace reaches the container on our own bus

**What exists.** One `Meter` and one `ActivitySource` (`OpenFin.McpBridge`, owned by
`Platform.Core/Diagnostics/BridgeDiagnostics.cs`), instrumented with the BCL only — no
OpenTelemetry package appears below the composition root. Published today:

| Instrument | Answers |
|---|---|
| `mcpbridge.resolution.count` | which capability is ambiguous, mistargeted or schema-rejected; how often a name matched nothing (as `(unknown)` — the name itself is on the tool-call span and in the warning) |
| `mcpbridge.dispatch.duration`, `mcpbridge.dispatch.active` | how long the container takes, by topology / binding / target app / outcome |
| `mcpbridge.fdc3.agents.connected`, `.connections`, `.disconnections` | who is attached, and why a socket was refused (by reason) |
| `mcpbridge.fdc3.requests.active` | in-flight intent work, per direction (socket-origin vs container-origin) |
| `mcpbridge.fdc3.raise.duration`, `.fanout.duration` | what the caller waited for |
| `mcpbridge.fdc3.peer.answer.duration`, `.peer.failures` | **which hop spent the budget** — per peer agent, by name |
| `mcpbridge.fdc3.requests.rejected` | which per-agent quota is firing (in-flight vs rate) — load shedding, read against `requests.active` |
| `mcpbridge.fdc3.outbound.drops` | what the slow-consumer isolation bound actually cost |
| `mcpbridge.mcp.sessions.active`, `.tool.calls`, `.tool.duration` | the MCP surface, sliceable by the same tag keys |

Spans: `mcpbridge.dispatch`, `mcpbridge.mcp.tool_call`, `mcpbridge.fdc3.raise`,
`mcpbridge.fdc3.fanout`, `mcpbridge.fdc3.raise.forward`.

- **The trace joins the caller's on the way in, and leaves on our own envelope on the way
  out.** An MCP client that sends a W3C `traceparent` in its call's `_meta` (SEP-414) gets the
  bridge's `mcpbridge.mcp.tool_call` span as a child of its own, so an agent's trace continues
  through the bridge rather than restarting at its door. Spans cover bridge → dispatcher → bus
  send (and, on the FDC3 side, agent socket → bridge → dispatcher → bus send; the resolver is
  counted, not spanned — a synchronous routing decision, not a hop that can spend a budget), and
  the `mcpbridge.dispatch` span is stamped on the bus envelope as its `traceparent`
  (`Envelope.Traceparent`, on every request and publish the bridge mints, both topologies; replies carry none — W3C has no response-side propagation) so the kernel, router and app receive
  the bridge's span as the parent to record under. A container-origin FDC3 request carrying one
  is honoured the same way in reverse. **The container legs record under it**: `PlatformBus`
  opens a `SERVER` span per request served and a `CLIENT` span per request sent, so a slow raise
  breaks down into kernel → router → desk beneath `mcpbridge.dispatch`; a page with no SDK
  registered relays the context unchanged instead. **The FDC3 bridging frames carry no
  `traceparent`**, and never will without a standards-track change: they are spec-fixed and a
  non-standard field would break conformance for every agent that validates them — see
  ARCHITECTURE.md, "Why the trace stops at the FDC3 boundary". Pinned end to end by
  `TelemetryTests.A_callers_trace_reaches_the_desk_on_the_bus_envelope_as_a_child_of_the_dispatch_span`
  (bridge → wire) and `packages/kernel/test/tracing.test.ts` (wire → spans, against a real in-memory SDK).
- **Browser-side export is the bridge's posture, by name.** `@platform/telemetry-web` registers
  the OpenTelemetry-JS SDK at a page's boot only when `VITE_CONSOLE_TRACES=true` (spans to the
  page console) or `VITE_OTLP_TRACES_URL` (OTLP/HTTP to a collector) is set; with neither, it
  registers nothing and the libraries' spans stay the API's no-ops. No zone-patching context
  manager is installed: the libraries thread the trace context explicitly, so the ambient context
  only has to survive synchronous code. **Production:** point `VITE_OTLP_TRACES_URL` at the same
  collector as `Telemetry:Otlp`, and the two halves of a call land in one trace.
- **Demo-grade — nothing is exported by default.** `Telemetry:Enabled` builds the OpenTelemetry
  pipeline but no exporter is on: `Telemetry:Otlp` is **off** because a developer machine has no
  collector and an exporter aimed at a closed port spends every interval failing for nothing, and
  `Telemetry:ConsoleMetrics` / `Telemetry:ConsoleTraces` are off because this console is also the
  demo's narration. Turning `ConsoleMetrics` on is the zero-infrastructure way to read the
  numbers (README, "Seeing the numbers"), and `ConsoleTraces` the same for the spans.
- **The sampler is stated for a reason a deployment inherits.** ASP.NET's own unsampled
  `HttpRequestIn` activity is the ambient parent of every span the bridge starts, and the SDK's
  default parent-based sampler drops children of unsampled parents — which suppressed every span
  this process produced until it was stated explicitly (ARCHITECTURE, "The instruments live in the
  core"). Any deployment that swaps in its own sampler needs to keep that distinction: an
  unsampled **local** parent is a hosting artefact, an unsampled **remote** one is an upstream
  decision. Pinned by `dotnet/tests/Platform.Server.Tests/TelemetryTests.cs`, which asserts what
  an exporter actually receives rather than what a listener supplied by a test can see.
- **Tool and capability names are bounded; the agent name is budgeted but not bounded.**
  `mcpbridge.tool` and `mcpbridge.capability` carry the name the caller asked for when it
  matched a registration, and the single bucket `(unknown)` when it matched nothing — so a typo
  loop or a port scanner mints one series in total, not one per attempt, and those values are
  bounded by what apps registered. The verbatim unknown name is not lost: it stays on the
  `mcpbridge.mcp.tool_call` span and in `ToolCatalog`'s WARNING, where an unbounded string costs
  nothing, so "which tool name do clients keep getting wrong" is still answerable. (Pinned by
  `McpDiagnosticsTests` and `DiagnosticsTests`, which assert the bucket on both streams, the
  verbatim name on the span and in the log, and the real name on every other verdict.)
  `mcpbridge.agent` is the remaining open value: it carries the bridge-assigned agent name, whose
  charset and length are bounded by `AgentNames.Sanitize` but whose *value set* is not, so an
  agent reconnecting under fresh names mints fresh series. (`requests.rejected` is deliberately
  NOT tagged by agent for exactly this reason — it is the instrument an abusive client drives
  hardest, so its offender goes to the log instead.) Unbounded values are not an OOM, thanks to
  the SDK's per-stream limit — they are worse to diagnose: once the budget is burned, genuine
  series fold into `otel.metric.overflow` and the instrument quietly stops answering its
  question, `peer.answer.duration` included. **The deployment's backstop**:
  `Telemetry:MetricCardinalityLimit` states the budget as a `MetricStreamConfiguration` view over
  exactly the seven streams tagged by a name (`resolution.count`, the two `mcp.tool.*`, and the
  four FDC3 streams tagged by agent) and over no others, each named by a constant on the type that
  owns the instrument. It defaults to the SDK's own 2000; what it buys is a budget an operator
  chose, per stream, raisable for the streams that need it — on the tool streams, for a
  deployment with more registrations than its collector affords. Pinned by
  `TelemetryControlsTests`, which registers six distinct tools, calls them under a limit of two
  and asserts the fold, then asserts the default holds all six.
- **Production:** run a collector and set `Telemetry:Otlp=true` (leave `OtlpEndpoint` unset to
  honour the standard `OTEL_EXPORTER_OTLP_*` environment variables), and `VITE_OTLP_TRACES_URL`
  on the browser side, so the bridge's span and the container's land in one trace. Two legs
  cannot follow at all: an intent delivered natively (`InteropRouterCore.raiseNative`, the
  container's own FDC3 API has no place for the field), and the FDC3 socket frames, which
  cannot without a standards-track change. One honest gap inside the container: an app's own
  intent handler (`@platform/platform`) does not receive the trace context, so a bus request the
  app makes *from inside a handler* starts a fresh trace rather than nesting — the bus-level
  spans still show the handler's duration, and the seam to close it is the app SDK's handler
  signature, not the bus.
- **Log correlation is wired** (2026-09-09): the rolling file sink stamps `[{TraceId}/{SpanId}]`
  on every line, so a bridge log line joins to the span that produced it — including the MCP
  SDK's own lines, which are logged inside our request's activity. The console sink deliberately
  does **not** carry them: it is the demo's narration, and an id on every line buys nothing to a
  human watching a window. One honest caveat, measured rather than assumed: the ids populate
  even with tracing switched off, because ASP.NET creates its request activity regardless and
  Serilog reads `Activity.Current` without consulting the sampler — so with no exporter running,
  those ids correlate log lines *to each other* and to nothing in a backend.
- **ASP.NET request tracing is available and off** (`Telemetry:AspNetCoreInstrumentation`).
  Off by default for a reason particular to this bridge rather than to taste: an MCP session's
  stream and the modern era's `subscriptions/listen` stream are long-lived, so a request span
  over either stays open — and unexported — for as long as the client is attached, and reads in
  a backend as a stall rather than as a subscription. When it is on, `/healthz` and `/readyz` are
  filtered out with `PathString.StartsWithSegments` rather than string equality — routing matches
  those paths case-insensitively and ignores a trailing slash, so a probe configured as `/readyz/`
  would otherwise have defeated the filter silently — because a deployment polls them forever and
  none of it describes work done for a caller. **HttpClient instrumentation is deliberately absent**: the bridge makes no outbound
  HTTP calls of its own (`grep HttpClient dotnet/src` returns nothing), so the package would
  instrument only whatever the OpenFin adapter does internally.
