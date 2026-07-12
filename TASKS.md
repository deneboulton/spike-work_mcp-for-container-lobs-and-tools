# Task Tracker

Working file for build progress. Statuses: `[ ]` todo · `[~]` in progress · `[x]` done.

## Core build

- [x] **@platform/interop** — envelope bus, WebSocket + OpenFin + memory transports,
  FDC3-like router (intents/channels/broadcast), retry/backoff/timeout utilities,
  error taxonomy, typed emitter. 23 vitest tests green.
- [x] **@platform/platform** — capability registration API (`connectPlatform`,
  `registerIntentTool`, `registerRequestTool`, `registerResource`), debounced idempotent
  registration sync with retry, heartbeats, bridge-session tracking, resource host
  lifecycle (0→1 start / →0 stop). 5 vitest tests green.
- [x] **fx-trader app** — React 19 + Vite; order ticket driven by CreateFxOrder intent,
  pricer (request tool), blotter (channel resource + sim flow), platform activity feed,
  status chips. Typechecks + production build green.
- [x] **McpBridge.Core (.NET 10)** — wire protocol mirroring the TS contracts, BusConnection
  (reconnect/correlation/queueing), BusHub + LocalHubTransport (dev fabric),
  CapabilityRegistry (validation, TTL, liveness), ToolCatalog (schema validation,
  intent/request routing, multi-provider targetAppId), ResourceCoordinator
  (subscribe lifecycle, cache, snapshot reads). 29 xunit tests green.
- [x] **McpBridge.Server (.NET 10)** — MCP streamable HTTP via ModelContextProtocol.AspNetCore
  (official Microsoft/Anthropic C# SDK): dynamic list/call tool handlers, resource
  read/subscribe/unsubscribe, listChanged + resources/updated notifications, WS hub
  endpoint `/bus`, OpenFin.Net.Adapter transport (container mode), health endpoints.
- [x] **Manifests & docs** — OpenFin app manifest, ARCHITECTURE.md, README walkthrough,
  .claude/launch.json.

## Verified end-to-end (dev mode, real MCP client over streamable HTTP)

- [x] initialize → tools/list → resources/list against the live bridge
- [x] `get-fx-quote` served headlessly by the app (request-bound tool)
- [x] `create-fx-order` with bad args → **rejected at the bridge** by the registered
  JSON Schema before any intent fired
- [x] `create-fx-order` valid → intent raised → ticket populated with agent banner →
  `PENDING_APPROVAL` returned → trader approved → FILLED row in blotter (AGENT badge)
- [x] resources/subscribe `fx://blotter` → producer started (0→1), 4×
  `notifications/resources/updated` streamed, read returned rows, unsubscribe stopped
  the producer (→0)
- [x] resilience observed live: bridge restart → app re-registered on new session id
  automatically; app tab killed → TTL eviction + resource channel dropped
- [x] **Idiomatic .NET pass** — options pattern (`AddOptions().BindConfiguration()
  .ValidateDataAnnotations().ValidateOnStart()`), domain layer kept free of the options
  framework, DI factories per transport mode, structured logging throughout.
- [x] **Educational comments** — design-rationale comments across the .NET bridge and
  TS internals (transports are dumb / bus owns policy; no-loopback contract; why
  registration is bulk+idempotent; options validation at the composition root; etc.)

## Round 2 (2026-07-12): responses, output contracts, graceful deregistration

- [x] **Correlated responses confirmed as the invocation model** — intent raises are
  request-kind envelopes; handler results return as response envelopes correlated by
  the request id to the bridge's private reply inbox (FDC3 IntentResolution-style),
  becoming the MCP tool result. Documented in ARCHITECTURE.md.
- [x] **Output-schema enforcement at the bridge** — a handler response violating the
  tool's registered outputSchema is rejected before reaching the MCP client
  (tested: contract-breaking app → isError with explanation).
- [x] **Stretch 2: graceful deregistration** — all verified live over streamable HTTP:
  - ad-hoc `unregisterTool`/`unregisterResource` in the platform API (full-set
    idempotent re-sync; handlers unwired; re-registration of the same name allowed);
    fx-trader pricer online/offline toggle demos it in the UI;
  - automatic unregister on `pagehide` (bridge surface updates in ~1s, no TTL wait)
    plus **suspension** of the dormant page (heartbeats + syncs stop) and deliberate
    resume on `pageshow(persisted)` — prevents back/forward-cache zombies
    re-registering themselves;
  - **MCP subscriptions survive provider loss**: reads fail fast with "offline;
    subscriptions stay armed", a resources/updated nudge is sent on the transition,
    and when the app returns the replayed listener count restarts the producer —
    the client's stream resumes with no resubscribe;
  - **bridge.resync protocol message** — heartbeat from an unknown instance (app
    evicted while alive: frozen tab, pause, partition) triggers a directed
    re-registration request; `bridge.hello` can't cover this case (same session id).
- [x] **Kernel adaptation notes** — ARCHITECTURE.md section on slotting the demo into
  the production container's always-on "kernel" orchestrator (registration
  aggregation, optional native-FDC3 `fdc3` binding, container-side policy).

### Production bugs found by live e2e (and fixed with regression tests)

1. **WS transport reconnect death-spiral** — the dying socket's close event landed in
   the new session's handlers, killing each fresh connection (surfaced when the
   browser froze a background tab). Fix: socket-scoped event guards.
2. **listChanged spam** — the registry raised Changed on every idempotent
   re-registration. Fix: structural comparison; notify only on real surface change.
3. **Missing `type` discriminators on C#-originated messages** (register/heartbeat/
   unregister records) — invisible while only TS originated them; caught by new
   ControlPlane tests. Same class as the earlier ChannelData bug.
4. **Zombie resurrection via resync** — a bfcache'd page's stray heartbeat re-registered
   a surface nobody could see. Fix: suspend on pagehide, resume on pageshow.

## Stretch goals

- [x] **Late-loaded second app (fx-sales)** — VERIFIED: MCP session opened first, then
  fx-sales loaded → bridge pushed `notifications/tools/list_changed` to the live
  session → merged `create-fx-order` gained `targetAppId` enum `["fx-sales","fx-trader"]`
  → ambiguous call failed fast with candidates → targeted call returned `QUOTED`
  (sales desk auto-quotes; trader desk requires approval) → `fx://sales/rfqs`
  appeared and served the RFQ.
- [x] **Broadcast interop demo** — clicking an RFQ row in fx-sales broadcasts
  `demo.fx.instrument`; fx-trader's pricer re-pointed to GBPUSD (verified on screen).
- [x] **Container-mode smoke test** — manually verified (2026-07-12) against a real
  OpenFin runtime: bridge run with `--Bridge:Transport=openfin`, apps riding the
  InterApplicationBus. Both OpenFin transports (TS `fin.InterApplicationBus` and
  .NET OpenFin.Net.Adapter) confirmed speaking the shared envelope protocol —
  the dev-mode WS hub and container mode are now both proven paths.

## Stage 2 (2026-07-12): kernel topology (v0.2)

Branch `kernel-topology`. The production container's shape — always-on hidden
"kernel" (registration authority + validated satellite ingress) and "Interop
Router" (delivery + launch-on-intent) — built and verified. Acceptance criterion
held: **zero app-code changes** — fx-trader/fx-sales run the same build in both
topologies and cannot tell which one they're in.

- [x] **Protocol additions** — `platform/kernel/bridge` (aggregation link),
  `platform/kernel/ingress` (validated satellite entry), `platform/router/route`,
  `platform/kernel/query`; messages `kernel.ingress` (invocation union),
  `router.route`, `kernel.query.handlers`, `kernel.registry` (launch metadata).
  Mirrored TS (zod) + C#; golden-JSON wire-compat tests both ways.
- [x] **@platform/kernel package** — KernelControlPlane (answers `platform/control`
  exactly as the bridge did → apps unchanged; forwards register/heartbeat/unregister
  over ONE bridge link with delegated identity; replays all registrations on every
  bridge hello — lost forwards heal within one interval; serves bridge.resync from
  its own store without waking the app), KernelRegistry (TTL liveness),
  AllowAllIngressGate (stub — doc'd discussion of the real API-key check and why
  credentials belong to the transport session, not message bodies), AppDirectory
  (hosted app-registry JSON), InteropRouterCore (kernel-queried liveness, targeted
  raises, launch-on-intent with post-launch wait for LIVE registration),
  launchers (browser tab / OpenFin window). 11 vitest tests.
- [x] **Bridge kernel mode** — `--Bridge:Topology=kernel`: ControlPlane swaps to the
  kernel link and inverts anti-spoof into delegation (only KernelAppId may register,
  on behalf of anyone); LaunchDirectory absorbs `kernel.registry` pushes;
  IInvocationDispatcher seam (Direct = old raise path extracted verbatim,
  KernelIngress = one request through the validated ingress); ToolCatalog adds
  launchable apps to targetAppId enums ("not running — will be launched on demand")
  and dispatches launch targets with a null instance. Registry, coordinator,
  resource lifecycle untouched — the "no re-architecture" claim held. 47 xunit tests.
- [x] **platform-services app** — Vite multi-page (kernel.html / router.html)
  diagnostic windows with live activity feeds; `public/app-registry.json` is the
  hosted registry; OpenFin manifests for both (hidden in prod, shown for demo).
- [x] **Convenience scripts** — `npm run demo` (app-direct), `npm run demo:kernel`
  (bridge + all three dev servers via concurrently), `npm run openfin:kernel`
  (three-manifest container launch), .claude/launch.json entries.
- [x] **Verified live (dev mode, real MCP client, kernel topology)**:
  - readyz: `topology: kernel`, launchable list from the registry push;
  - fx-trader registered *through the kernel* (register → forward observed in the
    kernel feed) — same app build as app-direct;
  - `get-fx-quote` via bridge → ingress → router → request topic → app: answered;
  - `create-fx-order` targeted at live fx-trader: ticket populated, PENDING_APPROVAL;
  - targetAppId enum `["fx-trader","fx-sales"]` with fx-sales NOT running;
  - launch-on-intent at latent fx-sales: dev-browser popup-block surfaced as an
    actionable MCP error in 26ms; app opened + registered through the kernel; the
    repeat call returned QUOTED in 27ms (in OpenFin the launch is fully automatic —
    `fin.Window.create` needs no user gesture; single-call path is unit-tested);
  - fx://blotter subscribe → 4 streamed updates → read → unsubscribe: data plane
    (channels/snapshots/listener counts) never touches the kernel by design;
  - TTL evict + resync recovery observed live under the kernel (frozen background
    tab) — round-2 resilience machinery works unchanged one tier up.

### Lifetime & interface audit (2026-07-12, after review feedback)

Sweep of the .NET side for resource lifetimes and seam discipline:

- **Fixed — undisposed timers**: BridgeWorker's two `PeriodicTimer`s now `using`-scoped.
- **Fixed — undetachable event handlers**: ControlPlane (`bus.Connected`),
  ResourceCoordinator (`registry.Changed`) and BridgeNotifier (three handlers) all
  attached inline lambdas to events they don't own — a subscription with no
  unsubscribe. Each now keeps named delegates and detaches them on Dispose
  (BridgeNotifier became IDisposable).
- **Fixed — BusConnection disposal**: DisposeAsync is now idempotent, flips
  IsConnected before cancelling so racing calls fail fast at the gate, and disposes
  its lifetime CTS (token captured up front — a token outlives its disposed source;
  `_lifetime.Token` does not).
- **Fixed — OpenFinTransport stale-runtime race**: a discarded runtime's
  `Disconnected` event could fire after reconnect and tear down the NEW session
  (the down-once flag was transport-level and reset per connect). The guard is now
  per-session (`DownOnce` captured in the handler closure), so a late event can only
  down the session it belonged to — and BusConnection's epoch check drops it.
- **Documented — deliberate non-disposals**: the two `SemaphoreSlim`s
  (BusConnection connect gate, per-socket send lock) are intentionally not disposed:
  neither ever touches `AvailableWaitHandle`, so no kernel handle exists and Dispose
  would reclaim nothing while racing in-flight holders at shutdown. Cargo-cult
  disposal there would *add* a failure mode.
- **Interfaces at every Core seam**: `IBusConnection`, `ICapabilityRegistry`,
  `IResourceCoordinator`, `IToolCatalog`, `ILaunchDirectory`, `IControlPlane` join
  the existing `IBusTransport`/`IInvocationDispatcher`. All Core/Server consumers and
  DI registrations now depend on the interfaces; concretes are named only at the
  composition root. Deliberately NOT interfaced: options records, protocol/wire
  records, and composition-root-local helpers (BusHub, McpSessionRegistry,
  BridgeNotifier) — seams belong where behaviour varies or tests substitute, not on
  every noun.
- TS parity fix: the kernel's `bus.events.on('connected')` listener is now tracked
  and removed by `stop()`.

Suites after the pass: 47 xunit + 42 vitest green.

### Logging provider: Serilog (2026-07-12)

`AddSimpleConsole` was the last non-prod-like piece of the hosting story. Replaced
with Serilog (canonical two-stage bootstrap: minimal logger from line one so even
ValidateOnStart failures get captured, then the config-driven logger via
`AddSerilog(ReadFrom.Configuration)`), console + rolling file sinks
(`logs/mcp-bridge-<date>.log`, 7-day retention), levels/sinks owned by
appsettings.json so ops can change them without a recompile, and
`Log.CloseAndFlush()` on the way out so tail-of-life events — the ones that explain
an exit — actually hit the file. Verified live: structured file written, readyz
healthy, apps re-registered through the kernel onto the new session.

The point worth noticing: **zero Core changes**. Every class takes `ILogger<T>`;
the provider swap happened entirely in the composition root — which is the whole
argument for logging against the abstraction. Related deliberate decision: the
per-envelope hot paths do not log at all (by design), so `[LoggerMessage]`
source-generated logging would buy nothing here; it becomes worth it the day a
per-message log is unavoidable.

### Known dev-mode caveat

Browser popup blockers eat `window.open` launches that have no user gesture (an
MCP call never does). The Interop Router window surfaces a click-to-launch card
(the click IS the gesture), and the MCP error tells the caller exactly that. Some
embedded browsers navigate the router's own tab instead of opening a new one —
reopen router.html if so. OpenFin has no such problem; window creation is a
platform API.

## Stage 3 (planned 2026-07-12): the rest of the MCP spec, end to end

Adopt every 2025-11-25 MCP feature that earns its keep desktop-side, each proven
end to end (app → kernel → bridge → MCP client) — because in this repo "end to end"
means the feature exercises the topology, not just the bridge's HTTP edge.

### ⚠️ Spec landscape — read before building any item below

The current stable spec is **2025-11-25**; our `ModelContextProtocol.AspNetCore`
**1.4.1** supports it fully. The **2026-07-28 revision is a locked release
candidate** (final 28 July 2026) and reshapes two things this plan builds:

- **tasks** move from experimental core to an official extension
  (`io.modelcontextprotocol/tasks`, SEP-2663);
- server-initiated flows (**elicitation**, **sampling**) are rebuilt as stateless
  **Multi Round-Trip Requests** (SEP-2322): the server returns an
  `InputRequiredResult` + opaque state and the client re-issues the call, instead
  of the server calling the client.

The C# SDK already tracks the RC as `v2.0.0-preview.1`. **House rule for every
item**: build on 1.4.1 now, but keep the feature behind our own seam (the
`IInvocationDispatcher` discipline) so the wire migration is a leaf change — and
say so in that item's docs. This warning is mirrored prominently in README
("MCP spec status") and ARCHITECTURE.md; keep all three in sync as the RC finals.

### Definition of done — applies to every item

1. Wire contracts mirrored TS (zod) + C#, with golden-JSON compat tests both ways.
2. Verified live end to end over streamable HTTP (MCP Inspector or scripted client).
3. **Docs shipped with the feature, not after it**: a FLOWS.md sequence diagram
   (with a "what to notice" line), a worked example use case in the README's
   "things to try" (real calls, expected output), and — where a design decision
   was made — an ARCHITECTURE.md note recording why.

### Items (suggested order: cheap wins → progress → elicitation → tasks → templates → sampling)

**Batch 1 (annotations + icons + resource links) verified live 2026-07-12**, kernel
topology, real MCP client over streamable HTTP: annotations surfaced on tools/list;
merged `create-fx-order` carried BOTH desk monograms with fx-sales cold (registry-push
path); order → `resource_link fx://blotter` → subscribe → human approve → FILLED AGENT
row read back; targeted fx-sales call returned QUOTED + `resource_link fx://sales/rfqs`
(after the documented dev-browser router-tab caveat, which reproduced and recovered
exactly as written up). Suites: 52 vitest / 55 xunit.

- [x] **Tool annotations** — `registerIntentTool`/`registerRequestTool` accept
  `annotations {readOnlyHint, destructiveHint, idempotentHint, openWorldHint}`;
  they ride the existing registration wire through the kernel and surface on
  `Tool` in tools/list. `get-fx-quote` = readOnly + idempotent; `create-fx-order`
  = neither. Docs: registration section update + README note on how client UIs
  use hints for permission decisions.
- [x] **Icons (SEP-973)** — icons on tools/resources at registration, and on
  *launchable* apps via `app-registry.json` → `kernel.registry` → LaunchDirectory
  → tool metadata (desk branding follows the capability). Data-URI icons so the
  demo stays self-contained. Docs: example use case showing branded tools in
  Inspector.
- [x] **ResourceLink in tool results** — `create-fx-order` returns a
  `resource_link` content block pointing at the desk's blotter/RFQ resource, so
  the agent can subscribe for the fill without knowing URIs a priori. Ties the
  two primitives together in one hop. Docs: FLOWS.md tool-call diagram gains the
  link on the return leg + README use case ("place order → follow the returned
  link → watch the fill land").
- [ ] **MCP logging channel** — forward the correlated hop story to the client
  via `notifications/message`, honouring `logging/setLevel` per session. Source
  is the same lifecycle events Serilog already captures (seam: an
  `IMcpLogForwarder` fed alongside — NOT instead of — the Serilog pipeline).
  Deliberate scope: registration/invocation lifecycle only; per-envelope hot
  paths stay silent by design (see the Serilog decision above). Docs: README
  "watch the hops from inside the client" example.
- [ ] **Progress — upstream hop narration** — when the client sends a
  `progressToken`, stream `notifications/progress` for multi-second calls;
  launch-on-intent is the showcase ("launching fx-sales… waiting for live
  registration… raising intent…"). This is a genuinely new message class: an
  *upstream* correlated `invocation.progress` flowing router → kernel → bridge →
  client along the ingress correlation. Progress is advisory, never load-bearing:
  bounded + throttled, dropped (not queued) under pressure. Docs: FLOWS.md
  launch-on-intent diagram gains progress arrows + README example.
- [ ] **Elicitation — ambiguity + launch consent** — (a) `AMBIGUOUS_HANDLER`
  stops being fail-fast when the client declares the elicitation capability: the
  bridge elicits a titled single-select enum of candidates ("fx-trader (running)",
  "fx-sales (launchable)" — SEP-1330 shapes) and proceeds with the pick;
  capability-gated so headless clients keep today's fail-fast with candidates.
  (b) Consent before launch-on-intent ("fx-sales isn't running — launch it?").
  Bridge↔client only — no app/kernel wire changes. Seam note: 2026-07-28 replaces
  this wire shape with MRTR; the elicitation call sits behind one interface so the
  swap is contained. Docs: FLOWS.md diagram of the round trip *inside* a
  tools/call + README use case; ARCHITECTURE note on capability-gated degradation.
- [ ] **Tasks — durable approval lifecycle** (headline) — `create-fx-order` on
  the trader desk currently returns `PENDING_APPROVAL` and the agent must watch
  the blotter for the outcome. As a task-augmented call, **Approve ▸ Fill**
  completes the task with the true terminal result (FILLED/REJECTED) and the
  client retrieves it via `tasks/get`/`tasks/result`. Build: platform API grows a
  deferred-resolution shape for intent handlers (return "pending" now, resolve by
  correlation later); a late-completion wire message travels app → kernel →
  bridge correlated to the original invocation; the bridge holds durable task
  state behind an `ITaskStore` seam (in-memory impl, explicit retention window).
  SDK support is experimental and 2026-07-28 moves tasks to an extension — the
  seam is mandatory here. Verify: approve path AND expiry path AND bridge-restart-
  with-pending-task (document the loss semantics honestly). Docs: FLOWS.md
  "deferred results" diagram (approve + expiry) + README walkthrough +
  ARCHITECTURE section on why approval is task-shaped.
- [ ] **Resource templates + completions** — `fx://orders/{orderId}` as a
  resource template (`resources/templates/list`); `completion/complete` for
  `orderId` answered **live from the app's blotter** through the standard
  invocation path — autocompletion served by a running frontend app. Design
  decision to record: completions ride the ingress like any invocation (they are
  requests, not control traffic). Docs: diagram + README party-trick example.
- [ ] **Sampling with tools (SEP-1577) — stretch** — the arrow inverts: a
  "Summarise blotter ▸" button in fx-trader → platform API → bridge →
  `sampling/createMessage` (optionally with tools) → the connected client's LLM →
  answer rendered in the desk UI. New wire message class (app-initiated,
  bridge-bound request). Gated on client support (Inspector/VS Code yes; Claude
  clients historically no): capability-check with an honest in-UI error
  otherwise; demo behind Inspector. Also reshaped by MRTR in 2026-07-28 — same
  seam rule. Docs: FLOWS.md "reverse flow" diagram + README use case.
- [ ] **2026-07-28 migration readiness (standing watch item)** — track
  `csharp-sdk` v2 previews; when the revision finals: adopt the new protocol
  version negotiation, migrate tasks to the official extension and
  elicitation/sampling to MRTR, and evaluate **MCP Apps** (`ui://` server-rendered
  UI — the order ticket embedded *inside* the MCP client) as a Stage 4 headline.
  Docs: keep the "MCP spec status" callouts in README/ARCHITECTURE/this file in
  lockstep — they are the first thing a reviewer should hit.

## Stage 4 candidates (not committed — recorded for deliberation)

> Open design thinking that feeds these lives in **ARCHITECTURE.md → "Design
> feedback (open — awaiting a decision)"** — read that section first; it is the
> queue this list draws from.

- [ ] **MCP Apps (`ui://` embedded UI) — headline candidate.** When the 2026-07-28
  revision finals: the order ticket rendered *inside* the MCP client. (Carried from
  the Stage 3 migration-watch item.)
- [ ] **Native container interop as the delivery plane — design note + spike.**
  Dene's proposal (2026-07-12): app teams use the container's own intents/context
  channels for invocation/data; the platform API reduces to *schema registration*,
  and the registered contract is what the kernel shares with the .NET satellite.
  Assessment recorded in ARCHITECTURE.md Design feedback #1 (delivery plane swaps;
  registration/control plane — validation, error taxonomy, liveness, launch — stays
  ours; satellite never speaks FDC3). **Spike first**: the demand-driven resource
  lifecycle — compare FDC3 PrivateChannels (`onAddContextListener`/`onUnsubscribe`,
  portable) against OpenFin Channels (`client-connected`/`client-disconnected` with
  per-client identity, proprietary) — the one mapping with a real unknown. The wider
  OpenFin feature mapping (attested identity, interop-broker override, lifecycle
  liveness, manifest intents as launch directory, snapshots for compound launch) is
  in ARCHITECTURE.md Design feedback #1. Acceptance sketch: InteropRouterCore grows an
  `fdc3` raise binding behind the existing seam; app-direct and kernel-bus modes keep
  working unchanged; targetAppId targeting survives (no resolver UI on headless
  calls); bridge-side input/output validation demonstrably still gates every call.

## Design feedback resolutions (2026-07-12)

Two audit findings accepted by Dene and fixed (queue contract honoured: both moved
to ARCHITECTURE.md → Design feedback → "Decided"):

- [x] **Output schemas required for intent tools** — fx-sales now registers an
  output contract like fx-trader; APP-TEAMS.md guidance changed from optional to
  required ("declare an output schema; the bridge enforces results against it").
- [x] **Published order-status vocabulary** — new workspace package
  `@demo/fx-contracts` (`packages/fx-contracts`) publishes `OrderStatus`
  (`PENDING_APPROVAL | QUOTED | FILLED | REJECTED`) and the single
  `create-fx-order` output contract both desks register. Forcing function: the
  bridge advertises the primary provider's outputSchema on a merged tool while
  validating against the answering provider's — same-named tools must share an
  output shape. Input schemas deliberately stay app-local. SKILL.md now teaches
  one status lifecycle.
- Verified live over streamable HTTP (app-direct): merged tool advertises the
  4-value enum; `targetAppId: fx-sales` → `QUOTED` (+rate) and
  `targetAppId: fx-trader` → `PENDING_APPROVAL`, both bridge-validated against the
  shared contract. Suites: 58 vitest (6 new contract tests) / 55 xunit.

## Audience docs (added 2026-07-12): platform-consumer documentation

Two documents for the people who *consume* the platform rather than build it.
Both live in `docs/`, are versioned with the code, and must be updated in the
same commit as any Stage 3 item that changes the surface they describe.

- [x] **Doc 1 — App-team integration guide** (`docs/APP-TEAMS.md`) — audience:
  developers on other teams who write apps/views hosted in our container and
  integrate via the platform API (`@platform/platform`). We own the container;
  they own the app. Covers: connecting (`connectPlatform`), registering
  intent-backed tools, request-backed tools, and channel resources; annotations,
  icons, resource links (and later: deferred/task-shaped results, progress,
  completions — extend as Stage 3 items land); graceful deregistration and the
  pagehide/pageshow lifecycle contract; what the platform guarantees (schema
  validation at the bridge, liveness/TTL, re-registration on reconnect) vs what
  the app must do. Style: concise copy-paste snippets per capability, one
  "minimal complete app" example, a "contract with the platform" checklist —
  NOT an architecture tour (link to ARCHITECTURE.md for that).
- [x] **Doc 2 — End-user agent walkthrough** (`docs/USING-WITH-CLAUDE.md`) —
  audience: end-users of an app (received via the container) who want to drive
  it through an agentic MCP client, assumed Claude (Claude Desktop / Claude
  Code). Written as the doc an app team would ship with their app; use the most
  feature-rich desk — fx-trader (order ticket + approval flow + pricer +
  blotter resource), with fx-sales for launch-on-intent and RFQs. Covers:
  connecting Claude to the bridge endpoint, discovering the desk's tools, a
  worked conversation (quote → place order → approval → watch the fill via the
  blotter), what the human still controls (the approval), and troubleshooting
  (desk not running → launch-on-intent behaviour).
- [x] **Doc 2 sibling — Claude Skill file** (`docs/skills/fx-trader/SKILL.md`) —
  the skill an app team would distribute alongside Doc 2: name/description
  frontmatter tuned for triggering ("FX orders", "blotter", "quote"), tool-use
  guidance (always quote before ordering; never assume an order filled —
  follow the resource link / task result; respect PENDING_APPROVAL as a human
  gate), and the desk's URI/tool vocabulary. Update as Stage 3 lands tasks and
  elicitation, since those change the interaction contract.

- [x] **Doc 3 — MCP spec coverage map** (`docs/SPEC-COVERAGE.md`) — audience:
  this repo's readers/reviewers. A concise table-of-features walk of the MCP
  **2025-11-25** spec: each spec feature (tools, resources, subscriptions,
  listChanged, annotations, icons, resource links, logging, progress,
  elicitation, tasks, templates/completions, sampling, …) → one-line status
  (✅ showcased / 🔜 planned Stage 3 item / ❌ deliberately out of scope, with
  why) → pointer to the exact demo feature, file(s), and the README/FLOWS
  section that proves it. Include the 2026-07-28 RC deltas column where a
  feature's wire shape is about to change. This is the "start here" index for
  anyone auditing spec fidelity; must be updated in the same commit as any
  item that changes coverage (same rule as Docs 1–2).

## Deliberate decisions (for reviewers)

- Dev-mode WebSocket hub exists so the entire system is provable without an OpenFin
  install; the OpenFin IAB transport is the same wire protocol behind one interface on
  each side (`Transport` in TS, `IBusTransport` in .NET).
- Tool/resource registration is *bulk + idempotent per app instance*; re-sent on
  bridge session change or transport reconnect. The bridge acks per item.
- The bridge validates tool arguments against the registered JSON Schema *before*
  raising any intent; handler errors travel as structured error envelopes, never hangs.
