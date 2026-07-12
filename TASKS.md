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

## Deliberate decisions (for reviewers)

- Dev-mode WebSocket hub exists so the entire system is provable without an OpenFin
  install; the OpenFin IAB transport is the same wire protocol behind one interface on
  each side (`Transport` in TS, `IBusTransport` in .NET).
- Tool/resource registration is *bulk + idempotent per app instance*; re-sent on
  bridge session change or transport reconnect. The bridge acks per item.
- The bridge validates tool arguments against the registered JSON Schema *before*
  raising any intent; handler errors travel as structured error envelopes, never hangs.
