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

## Deliberate decisions (for reviewers)

- Dev-mode WebSocket hub exists so the entire system is provable without an OpenFin
  install; the OpenFin IAB transport is the same wire protocol behind one interface on
  each side (`Transport` in TS, `IBusTransport` in .NET).
- Tool/resource registration is *bulk + idempotent per app instance*; re-sent on
  bridge session change or transport reconnect. The bridge acks per item.
- The bridge validates tool arguments against the registered JSON Schema *before*
  raising any intent; handler errors travel as structured error envelopes, never hangs.
