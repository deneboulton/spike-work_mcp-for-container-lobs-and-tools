# Task Tracker

Working file for build progress. Statuses: `[ ]` todo · `[~]` in progress · `[x]` done.

## Start here — picking up this repo cold (2026-10-25)

**Everything committed is green**: 629 xunit + 290 vitest (+22 skipped without a live
bridge), zero warnings, `main` clean. Nothing is half-finished, so nothing below is a rescue job —
each item is a fresh piece of work.

Read in this order:

1. **`CLAUDE.md`** — house rules, and they bind agents and orchestrator equally. The two that catch
   people out: *spec fidelity* (never write a wire shape, field name or timeout from memory — quote
   the vendored copy under `spec/`, and vendor it first if it is not there) and *target end state*
   (the repo presents one coherent current design; update every in-repo app and test in the same
   commit, and never write docs that narrate history).
2. **`README.md` → `ARCHITECTURE.md`** — what the system is and why the seams fall where they do.
3. **`docs/CAPABILITIES.md`** — the per-component lookup: what each component owns, refuses, does
   not own, and where its gaps are. Written to be trusted, so it is also the file most likely to
   need updating when you change a boundary.

**All three briefs** in
[Ready to hand to a Fable agent](#ready-to-hand-to-a-fable-agent-written-2026-09-09) are
implemented, and each entry is now the record of its decisions:
- **Brief 1**, trace context on our own envelope (PR #68).
- **Brief 3**, bounding the metric tag value (PR #70).
- **Brief 2**, MCP Apps (PR #74).

### Next up (ranked, 2026-10-26)

The single list of what to do next. It is ranked library-first, per the ranking rule in
CLAUDE.md. Tick an item here in the same commit that does the work, and move its detail into
the section it belongs to.

**Ready now: library and repo hygiene, no decision needed**

1. [x] **Registry: a JSON `null` in a required member is refused per item, not thrown.** (Done in A8 below.)
   `CapabilityRegistry.ValidateTool` calls `ToolNamePattern().IsMatch(tool.Name)`, and a tool
   whose `"name"` arrives as `null` makes that throw. The exception fails the whole
   registration instead of refusing one tool in the ack. A `null` `binding` would throw in the
   same way. Resources and templates have the same exposure on their required members. Views
   were hardened in PR #74 (`ViewRegistrationTests.A_view_whose_name_arrives_as_json_null…`), so
   that is the pattern to copy. Test-first, one case per required member, in
   `CapabilityRegistryTests`.
2. [ ] **`.gitattributes`: put `spec/** -text` after `* text=auto eol=lf`.** In gitattributes the
   later matching line wins, so today `git check-attr -a spec/…` reports `text: auto` and the
   rule protecting vendored bytes does nothing. No vendored file has CRLF line endings yet, so
   nothing has broken. Verify with `git check-attr` (expect `text: unset`), the MANIFEST
   SHA-verify one-liner in `spec/README.md` for every `spec/*/*/MANIFEST.json`, and
   `git add --renormalize spec`, which should show no changes.
3. [ ] **A kernel-topology test for view reads.** `McpAppsTests` run app-direct only. A view
   read takes the same `KernelIngressDispatcher` path as a template read, but nothing pins that
   for views. One assembled-host case under `--Bridge:Topology=kernel` with a fake kernel seat,
   or a `ViewCatalog` unit test over `KernelIngressDispatcher`, closes it.
4. [ ] **Dependency refresh, recurring.** Check `dotnet list dotnet/Platform.slnx package
   --outdated` and `npm outdated` at the start of each working session, and follow the
   stay-current rule and its recipe in CLAUDE.md.

**Needs you (Dene)**

5. [ ] **Demonstrate MCP Apps on a rendering host** (orchestrator's half of Brief 2). Use Claude
   Desktop, claude.ai or MCPJam; Claude Code is not one. It needs a machine with that host and
   the bridge reachable. Until then the docs say "implemented, not demonstrated".
6. [ ] **Decide how app handlers receive trace context.** Either extend `meta`, or add a third
   handler argument. It is an app-facing contract change, so it is the app SDK's call. Once
   decided, it is a small change with one vitest in `packages/platform` (detail under
   [Smaller than a brief](#smaller-than-a-brief-open-2026-09-11)).
7. [ ] **Point the browser OTLP export at a real collector** (OTel Collector or Jaeger on
   `:4318`). Check that one trace holds the bridge's and the container's spans. This is a live
   check, and the day a collector is available is the day to run it.

**Demo, ranked below library work**

8. [ ] **Something for an MCP Apps host to render.** A gallery rung 10, plus the fx-trader ticket
   as a view with its approve button still on the desk (the demo-policy note in Brief 2).

**Waiting on outside events or a decision**

9. Stage 6 Phase 3 (stateless-only) waits on the client population. The Stage 4+ candidates
   (the wider OpenFin feature mapping) and the ARCHITECTURE design-feedback queue wait on a
   decision.

Gates before any commit: `dotnet test dotnet` and `npm test`. Build gotchas — a running bridge
locks DLLs, and a zero-byte `rpswa.dswa.cache.json` breaks every later build — are in `CLAUDE.md`.

### Review-found defects (opened 2026-11-29, branch `fix/review3-defects`)

Found by the third independent review of the build guide; every item was re-checked against code, spec, SDK 2.3.0
or the OpenFin 44.146.101.5 runtime bundle. Dene: "Always fix". Decisions below are made; implement test-first.

**Batch A — small .NET fixes (orchestrator, inline) — DONE.** Unit and assembled-host tests for each; live against a
real bridge with the official TypeScript client in both eras (missing-resource codes, `/mcp` Origin 403, `/bus`).
- [x] A1 `McpSurfaceWorker`: attach the notifier and log forwarder in an overridden `StartAsync`, not in
  `ExecuteAsync`. .NET 10's `BackgroundService.StartAsync` runs the whole body via `Task.Run` (9.0 ran the prelude
  inline), so registration order no longer guarantees attach-before-bus-connect. Test: assembled host, a probe
  hosted service registered last records whether the notifier had subscribed to `registry.Changed`, and on which thread.
- [x] A2 Resource read of a URI no app serves (`NO_HANDLER`): throw `McpProtocolException` with `InvalidParams`
  (-32602) for 2026-07-28, `ResourceNotFound` (-32002) for 2025-11-25 — the SDK's own default handler does exactly this
  (`UseInvalidParamsForMissingResource`). Era decision goes in `McpSurfaceMap`. Other codes stay -32603.
- [x] A3 `TaskStore.StoreResult`: guard every terminal state, not only `Cancelled` (first settlement wins).
- [x] A4 `findIntentsByContext`: answer `NoAppsFound` when no intents and no error sources (FDC3 API "should").
- [x] A5 .NET reads an unknown error code from a peer as `INTERNAL` (message kept), matching `errors.ts`.
- [x] A6 Map `/bus` only when `Bridge:Transport=wshub`.
- [x] A7 Remote-intent coordinator: refuse a request whose envelope source is not `Bridge:KernelAppId`
  (`UNAUTHORIZED`). Still attached in every topology and with bridging off (the code review showed gating it would
  stall every container discovery on the broker's own deadline, including the app-direct-beside-a-kernel recipe).
- [x] A8 Bridge per-item validation aligned with the zod item schemas (`timeoutMs` positive ≤ 120 000, and every other
  rule zod enforces that `CapabilityRegistry` does not); fold in Next-up item 1 (JSON `null` in required members);
  refuse a tool whose result channel id equals a resource channel id in the same registration.
- [x] A9 A reply with no payload (handler returned nothing), and a `task.complete` with no `result`, read as JSON
  `null` at the bridge (`PlatformJson.NullIfAbsent`, applied at the bus connection and the control plane).
- [x] A10 Origin: move `OriginPolicy` to `Platform.Core`; empty allowlist admits only an absent `Origin`. Apply to
  `/fdc3` and add the MCP transport's MUST to `/mcp` (new `Bridge:McpAllowedOrigins`, 403 on a present, unlisted
  Origin). Quote the vendored transport text first.
- [x] A11 Delete the inert remote-intent `route` field and `Fdc3:MaxRemoteHops` (nothing ever fills the route; the
  self-target refusal and loop guard stay), TS and C# shapes and every doc in the same commit.

- [x] **Batch B — provider, router and client: DONE** as
[Brief 4](#brief-4--the-native-plane-and-the-provider-as-the-runtime-actually-behaves-written-2026-11-29) (B1–B6),
implemented by an opus agent (Fable unavailable), reviewed, and verified live under OpenFin on a fresh container:
a handler fault reaches the MCP caller as `HANDLER_ERROR: <message>` and the next call still delivers; result-typed
discovery is filtered for both calls; a bad registration item is refused alone; a parked raise delivered after its
deadline is refused without running the handler; a failed handover retries with backoff and recovers without
re-subscribing. The review also caught two more native listeners that threw into the runtime (the broker's proxy
listener, the resource plane's channel creation); both now answer no result instead.
- [x] **Two live instances of one app flap the surface.** (Fixed: `RegisteredApp.RegisteredAt`, kept across re-registration, chooses the instance.) `CapabilityRegistry.LiveByApp` picks the instance with the
  latest `LastSeen`, which every heartbeat bumps, so with two windows of one app the visible instance flips each
  heartbeat (found live: a tool listed, then "which no app registers" four seconds later). Decision: pick the most
  recently REGISTERED instance (a registration time on `RegisteredApp`), so a restarted app still wins over its dying
  predecessor but two live windows no longer alternate. Test-first in `CapabilityRegistryTests`.
- [x] **A second window of an app closes the first window's result channels.** (Fixed: a creator is judged by its own
  instance, `FindInstance`, still registered as the same app.)
- [x] **A raise that launches its app ignored the app's result-channel binding.** As recorded, the bug was "a channel
  minted on the launch path is filed under the app id". Reading the code showed the real defect was worse:
  `IntentCatalog.Accept` read the channel spec from the providers *before* the dispatch. A launch target is a latent
  with no registration, so the spec was always null, and a launched app's `channel<X>` was answered with its handler's
  plain value. (No channel was ever minted, so the recorded symptom could not occur.) Fixed: `DispatchThenResolveAsync`
  reads the launched app's provider back after the dispatch, waiting up to 2 s for the registry to catch up, and mints
  the channel for that real instance. If the instance never appears, the answer names the app id and is shaped without
  a binding, never with a channel no lookup would find. Tests: `IntentCatalogTests.A_launched_app_that_declares_a_result_channel…`
  and `…has_not_registered_yet_is_waited_for…`, both seen red first. Review follow-ups, also done: the readback matches by intent, not tool name (`…found_by_intent_even_under_a_different_tool_name`, which fails against a single-group read), and the clock is injected, so the never-registers fallback is tested (`…never_registers_is_answered_without_a_channel…`).
- [x] **The bus delivers by topic, not by recipient, so nothing on it is private (found 2026-11-30).** Both transports
  are topic fan-out with no check on who subscribes: `OpenFinTransport` (TS) publishes with `iab.publish(topic, …)` and
  subscribes with `iab.subscribe({ uuid: '*' }, topic, …)`; the .NET transport uses `Publish`/`Subscribe(topic)`; the
  dev hub (`BusHub.MutateTopics`) adds any member's `sub` unchecked. So any realm participant (any local process on
  the hub) can subscribe to `platform/replies/<instanceId>` and read another participant's tool arguments, results and
  progress, or to `platform/channels/<channelId>` (the id is public in every registration) and read resource data.
  That includes a PrivateChannel stream: it is private from the app to the router, then the native resource bridge
  republishes each datum as `channel.data` on the topic. `/mcp` being unauthenticated is the same exposure at the
  other end and is tracked separately.
  The fix is **Brief 5** under *"Ready to hand to a Fable agent"*: a bus hub in the platform provider window that
  delivers per recipient under a policy. **Delivered (2026-11-30, PR #82):**
  - built through four Opus review rounds, with all unit suites green;
  - the live run in a fresh container passed all six checks:
    - the hub runs;
    - MCP tools, resources, streams and an approval task work end to end;
    - a desk's subscribe to another desk's inbox is refused;
    - a foreign desk subscribed to a channel received nothing in 14 s while the bridge got updates, and its snapshot
      request was refused;
    - a wrong bus key is refused;
    - apps keep registering with the bridge down;
    - launch-on-intent works through the ledger;
  - the router window's runtime identity is `{ uuid: "interop-router", name: "interop-router" }`, matching D4's
    default. The script is `design-transfer/local-only/live-brief5.mjs`.

## Core build → tagged `v0.1-app-direct`

The app-direct foundation: `@platform/interop` (envelope bus over WebSocket + OpenFin +
memory transports, FDC3-like intents/channels/broadcast router, retry/backoff/timeout,
error taxonomy); `@platform/platform` (capability registration — `connectPlatform`,
`registerIntentTool`/`registerRequestTool`/`registerResource`, idempotent sync,
heartbeats, resource-host 0→1/→0 lifecycle); the fx-trader React app (order ticket,
pricer, blotter); and the .NET bridge — `Platform.Core` (wire protocol, BusConnection,
CapabilityRegistry with TTL/liveness, ResourceCoordinator) + `Mcp.Core` (ToolCatalog) plus
`Platform.Server` (MCP streamable HTTP via `ModelContextProtocol.AspNetCore`, dev WS
hub, OpenFin.Net.Adapter, health endpoints). OpenFin manifests + docs.

**Verified end-to-end** over streamable HTTP: initialize → list; `get-fx-quote` served
headlessly; `create-fx-order` rejected at the bridge on bad args, and on valid args
populating the ticket → PENDING_APPROVAL → trader approval → FILLED in the blotter;
`fx://blotter` subscribe/stream/read/unsubscribe with demand-driven producers; bridge
restart re-registration and tab-kill TTL eviction. Idiomatic-.NET (options pattern,
DI factories, structured logging) and educational-comment passes landed here.

## Round 2 → folded into `v0.1-app-direct`

Correlated responses confirmed as the invocation model (FDC3 IntentResolution-style);
output-schema enforcement at the bridge; graceful deregistration (ad-hoc unregister,
`pagehide` unregister + bfcache suspend/resume, MCP subscriptions surviving provider
loss, `bridge.resync`); and the first kernel-adaptation notes. Four production bugs
surfaced by live e2e and fixed with regression tests — socket-scoped reconnect guards,
structural `listChanged` comparison, serialized C# discriminators, bfcache-zombie
suspension — now stated as invariants in ARCHITECTURE "Lessons encoded in the wire
design".

## Stretch goals → folded into `v0.1-app-direct`

Late-loaded second desk (fx-sales) with merged `create-fx-order` gaining a `targetAppId`
enum + fail-fast disambiguation (sales auto-quotes, trader requires approval) and
`fx://sales/rfqs`; broadcast interop (RFQ click re-points the trader pricer); and a
container-mode smoke test against a real OpenFin runtime — both OpenFin transports
(TS `fin.InterApplicationBus`, .NET OpenFin.Net.Adapter) confirmed on the shared
envelope protocol.

## Stage 2: kernel topology → tagged `v0.2-kernel-topology` / merged PR #1

The production container's shape — always-on hidden "kernel" (registration authority +
validated satellite ingress) and "Interop Router" (delivery + launch-on-intent) — built
and verified, with **zero app-code changes** (fx-trader/fx-sales run the same build in
both topologies). Delivered: the protocol additions (`platform/kernel/{bridge,ingress,
query}`, `platform/router/route`; `kernel.ingress`/`router.route`/`kernel.query.handlers`/
`kernel.registry`, mirrored TS+C# with golden-JSON parity); `@platform/kernel` (control
plane answering `platform/control` unchanged, delegated-identity forwarding with
replay-on-hello healing, TTL registry, stubbed ingress gate, app directory, Interop
Router core, browser/OpenFin launchers); bridge kernel mode (`--Bridge:Topology=kernel`:
delegated-trust ControlPlane, LaunchDirectory absorbing `kernel.registry`,
`IInvocationDispatcher` seam, launchable `targetAppId` candidates — registry/coordinator/
resource lifecycle untouched); and the platform-services diagnostic app. Verified live
in kernel topology (registration through the kernel, bridge→ingress→router→app
invocation, launch-on-intent, bus-plane resource data staying off the kernel, TTL+resync recovery).
A .NET lifetime/interface audit (timer/handler disposal, idempotent BusConnection
disposal, per-session transport guards, interfaces at every Core seam, documented
deliberate `SemaphoreSlim` non-disposals) and the Serilog logging swap (zero Core
changes) landed here.

## Stage 3: the rest of the MCP spec, end to end

Adopt every 2025-11-25 MCP feature that earns its keep desktop-side, each proven
end to end (app → kernel → bridge → MCP client) — because in this repo "end to end"
means the feature exercises the topology, not just the bridge's HTTP edge.

### ⚠️ Spec landscape — as it stood when Stage 3 was built

Stage 3 was built against **2025-11-25** on `ModelContextProtocol.AspNetCore` **1.4.1**,
while **2026-07-28** was a locked release candidate. Every item was built behind its own
seam on the stated expectation that the migration would be a leaf change. That
expectation held for elicitation and tasks and **did not** for sampling, resource
subscriptions and logging — the final revision (now vendored in `spec/mcp/2026-07-28/`)
deprecates sampling and logging and replaces `resources/subscribe` with a
`subscriptions/listen` stream. The current status and the adoption plan are **Stage 6**
below; the "MCP spec status" callouts in README and ARCHITECTURE.md carry the same facts.

### Definition of done — applies to every item

1. Wire contracts mirrored TS (zod) + C#, with golden-JSON compat tests both ways.
2. Verified live end to end over streamable HTTP (MCP Inspector or scripted client).
3. **Docs shipped with the feature, not after it**: a FLOWS.md sequence diagram
   (with a "what to notice" line), a worked example use case in the README's
   "things to try" (real calls, expected output), and — where a design decision
   was made — an ARCHITECTURE.md note recording why.

### Items

Done and tagged:

- **Cheap wins — annotations, icons, resource links** → merged PR #2 (no tag;
  first tagged state including it is `v0.3-stage3-observability`). Tool annotations
  (`{readOnlyHint, destructiveHint, idempotentHint, openWorldHint}`) and SEP-973 icons
  ride the registration wire and surface on `Tool`/`Resource`; launchable-desk icons
  travel via `kernel.registry`. `create-fx-order` returns a `resource_link` to the
  desk's blotter/RFQ so the agent can subscribe for the fill without knowing the URI.
  Verified live in kernel topology. Design notes: ARCHITECTURE "Tool annotations,
  icons, resource links".
- **Observability — progress + logging** → `v0.3-stage3-observability` (merged PR #3).
  Upstream hop narration on a new non-terminal `progress` envelope kind (bounded,
  throttled, dropped-not-queued; launch-on-intent is the showcase; app-direct emits
  none), and the MCP logging channel forwarding registration/invocation lifecycle as
  `notifications/message` per `logging/setLevel`, alongside Serilog. Verified live.
  Design notes: ARCHITECTURE "Progress narration and the MCP logging channel".

- **Elicitation — ambiguity + launch consent** → `v0.4-stage3-elicitation`
  (merged PR #5). Ambiguous multi-provider calls elicit a SEP-1330 titled
  single-select of candidates (live + launchable) and proceed with the pick;
  launch-on-intent asks consent first. Capability-gated per session: clients
  without the elicitation capability keep fail-fast-with-candidates and
  auto-launch, byte-identical. Core seam `IInteractionGate`; SDK mapping only in
  `McpElicitationGate` (the MRTR migration point). Human think-time excluded from
  the invocation deadline. Verified live: pick/decline/no-capability/consent
  accept+decline. Design notes: ARCHITECTURE "Elicitation: ambiguity and launch
  consent".

Still open:

- **Tasks — durable approval lifecycle** (headline) → `v0.5-stage3-tasks`
  (merged PR #6). Task-augmented `create-fx-order` returns `CreateTaskResult`
  immediately; **Approve ▸ Fill** / **Reject** completes the task with the true
  FILLED/REJECTED via `tasks/get`/`tasks/result`. Late completion rides a
  source-verified `task.complete` control frame keyed by app-minted
  `deferralId` (the settled original correlation cannot carry it);
  `platform.deferredResult` wrapper + `deferredResult`/`resolveDeferred`
  platform API; Core `ITaskStore` + `DeferredInvocationRegistry` behind
  SDK-free seams (SEP-2663 migration containment); Server `McpTaskExecutor`
  drives the lifecycle manually (SDK augmentation ignores dynamic handlers —
  spike-verified). Two clocks: raise deadline ≠ approval window. Non-augmented
  calls byte-identical. Verified live BOTH topologies: approve→FILLED,
  reject→REJECTED (kernel), expiry→failed, cancel, restart→"task not found"
  (documented in-memory loss), handler-error→failed, plain-call compat. Design
  notes: ARCHITECTURE "Why approval is task-shaped".
- **Resource templates + completions** → `v0.6-stage3-templates` (merged PR #7).
  `fx://orders/{orderId}` registered as a template (new optional
  `resourceTemplates` on the registration wire), listed via
  `resources/templates/list`; expansion reads and `completion/complete` ride the
  ordinary `IInvocationDispatcher` seam — completions answered live from the
  desk blotter, capped at 100 bridge-side. Offline = template drops from the
  list, completion degrades empty, read fails fast NO_HANDLER. Verified live
  both topologies (incl. bogus-id clean error). Design notes: ARCHITECTURE
  "Resource templates and completions".
- **Sampling (SEP-1577, stretch) — the arrow inverts** → `v0.7-stage3-sampling`
  (merged PR #8). fx-trader's "Summarise blotter ▸" → new app-initiated,
  bridge-bound `sampling.createMessage` request (kernel forwards along both
  correlations) → bridge picks the most-recently-connected sampling-capable
  session → `McpServer.SampleAsync` → answer renders on the desk. No capable
  client → honest in-UI error. Own `SamplingTimeoutMs` clock; Core
  `ISamplingBroker` seam (MRTR containment = `McpSamplingBroker` only).
  Tools-in-sampling exists in 1.4.1 but deliberately not carried (recorded
  choice). Verified live both topologies with a scripted sampling client as
  the LLM. Design notes: ARCHITECTURE "Sampling: the inverted arrow".
- [x] **2026-07-28 migration readiness (standing watch item)** — closed 2026-09-06:
  the revision finalled on 28 July 2026 and the C# SDK went stable (2.0.0 the same
  day, 2.2.0 on 13 August). The watch's actions became **Stage 6** below; MCP Apps
  stays a Stage 4+ candidate, now as the official `io.modelcontextprotocol/ui`
  extension.

## Demo spectrum (added 2026-07-13): the capability ladder

Dene's observation: MCP support grew across Stage 3 but the app-side surface
stayed concentrated in the two full-fat desks — `create-fx-order` now
demonstrates links + tasks + elicitation + multi-provider merging all at once,
and nothing shows the *floor* of the platform API. App authors don't always
need the most complex functionality; the demo must show a spectrum, from the
registration-methods point of view.

- [x] **Capability Gallery app (`apps/gallery`)** — a third app that is a
  graduated ladder: one small self-contained rung module per registration
  method, each with a banner comment stating what you register, what the agent
  gets, and when it's fine to stop here. Rungs: (1) `registerRequestTool`
  minimum — headless, no output schema; (2) `registerIntentTool` — the call
  drives UI; (3) + output schema; (4) + annotations & icons; (5)
  `registerResource` — subscribable stream, demand-driven lifecycle; (6)
  `toolResult` + resource links; (7) `registerResourceTemplate` +
  completions; (8) `deferredResult`/`resolveDeferred` — task-shaped outcome;
  (9) `requestSampling`. Small gallery UI listing rungs + a live activity
  feed; registry entry + manifests + launch.json so it runs in both
  topologies. Existing desks unchanged (they stay the integrated showcase).
- [x] **APP-TEAMS.md restructured around the ladder** — "start at rung 1;
  climb only when you need the next thing"; every section points at the real
  runnable rung file. README's demo section gains the spectrum framing.
- [x] **Presenter assets** (added 2026-07-14) — the repo is explorable but not
  presentable: no sequencing, live JSON typing on stage, no stagecraft for the
  known dev caveats, no reset story. Build (a) `docs/demo/PRESENTER.md` — the
  act-by-act runbook (say this / run this / audience sees this), pre-flight
  checklist, per-act fallbacks (router-tab caveat, popup block, orphaned
  ticket), timings, reset procedure; (b) `npm run present` — a press-enter
  demo driver (MCP client) that fires each act's calls and prints the talking
  point; declares elicitation (presenter picks in-terminal) and sampling
  (scripted completion) so the round trips happen live without hand-typed
  JSON. Linked from the README presentation-material callout.
- [x] **Registration-API hardening** (added 2026-07-14, done 2026-07-16) — resolve the three
  ergonomic warts (ARCHITECTURE Design-feedback #3) + icon-`src` validation
  (#2): (a) `registerIntentTool` gains an optional `handler` so the intent
  string is declared once, not duplicated across `addIntentListener` +
  `registerIntentTool`; (b) `input` becomes optional (defaults to the empty
  object schema) so a zero-arg tool needn't pass `z.object({})`; (c)
  template-literal typing so `read`/`complete` callback keys are inferred from
  the `uriTemplate` string; (d) registration rejects icon `src` that isn't
  `data:`/`https:` (defense-in-depth at the boundary the platform owns; full
  SVG sanitization stays the rendering client's job). Migrate all in-repo apps
  to the cleaner API in the same change; typecheck is the acceptance proof.

## Stage 4: native container interop as the delivery plane (committed 2026-07-17)

Dene's proposal (2026-07-12), committed after the channel-lifecycle spike: app
teams keep using the container's own intents/channels for invocation/data; the
platform API's registration surface is unchanged (the hardened `handler`-on-spec
API is what makes the swap invisible to apps); the kernel/router owns brokering,
crash translation, and attestation. Standing constraints (ARCHITECTURE Design
feedback #1): schema validation, the error taxonomy, and result conventions stay
ours; the satellite never speaks FDC3; live registration stays authoritative;
MCP-originated raises resolve programmatically (no resolver UI). Spike evidence:
[docs/spikes/resource-lifecycle-channels.md](docs/spikes/resource-lifecycle-channels.md) —
neither channel primitive detects ungraceful death (entity-lifecycle semantics;
a killed renderer stays a counted connection for the whole ~60s observation
window); the runtime's `view-crashed` fires in ~12ms; a bare platform cannot
route intents (`handleFiredIntent` unimplemented), so kernel-as-broker is a
prerequisite. Prototype on PrivateChannels (listener-granular demand) with
kernel-side attestation at handover.

- [x] **4A — Native intent delivery** (done 2026-07-17). The kernel becomes an OpenFin *platform
  provider* whose `interopOverride` broker implements `handleFiredIntent`
  (honour the explicit `AppIdentifier` target via `setIntentTarget`; no target →
  fail fast, never a resolver UI). The router's `raise()` seam gains a native
  binding: when a native FDC3 fabric is attached, deliver via
  `fdc3.raiseIntent(intent, context, { appId })` instead of the bus intent
  topic. The platform client opportunistically attaches to the broker
  (`fin.Interop.connectSync` → FDC3 2.0 handle) and wires each
  `handler`-carrying intent-tool spec as a REAL fdc3 intent listener alongside
  the bus listener — same validation, same disposer; apps cannot tell which
  plane delivered. Dev/browser and app-direct modes byte-identical (no broker →
  bus only; attach failure is non-fatal). No wire-schema changes. Verified live
  under real OpenFin in kernel topology: MCP `create-fx-order` → router raise
  "(native fdc3)" → kernel broker `setIntentTarget` → desk's spec-wired fdc3
  listener ("AGENT REQUEST VIA NATIVE") → PENDING_APPROVAL → Approve → FILLED;
  bus-plane regression (dev browser, kernel topology) byte-identical; 107
  vitest + 132 xunit. Rode along: fixed the .NET OpenFin transport's publish
  (adapter 44.146.0 funnels messages through `JsonValue.Create`, which rejects
  JsonElement/JsonNode — envelopes now publish as a plain CLR tree, keys immune
  to serializer naming policy), broken since the adapter bump.
- [x] **4B — PrivateChannel resources** (done 2026-07-17). The demand-driven
  resource lifecycle over FDC3 PrivateChannels: a reserved per-channel intent
  (`platform.GetResourceStream:<channelId>`, broker-resolved from the kernel's
  live registry — no new wire shape) hands a PrivateChannel back as the intent
  result; its lifecycle drives the app's SAME `start`/stop contract via an
  injectable `DemandSource` (exclusive arbitration — bus counts logged and
  ignored under the native plane); the ROUTER is the native consumer
  (`NativeResourceBridge`: the kernel's own code never handles a datum, though each one
  crosses the kernel window inside the broker-run PrivateChannel provider; the bridge stays
  the only MCP-side subscriber-count authority) and republishes the single bus
  copy per datum. Restart-healing discovery (unseen heartbeat → `bridge.resync`).
  Verified live under real OpenFin: subscribe `gallery://ticks` → router
  "stream gallery.ticks → native" → producer runs only while subscribed, exactly
  one notification per tick (a double-publish and a router-restart discovery gap
  were both found and fixed by the live run); bus mode byte-identical. 121
  vitest + 132 xunit. Crash translation deferred to 4C by design (spike
  finding: PCs are blind to renderer death).
- [x] **4C — Lifecycle liveness + attested registration** (done 2026-07-26). Split in
  two; both halves landed.
  - [x] **4C-1 — Container lifecycle as liveness** (done 2026-07-25). A
    `ContainerLifecycleWatcher` in the kernel window turns `fin.System` events into
    immediate evictions, with heartbeat/TTL **demoted to a backstop** (dev-browser
    mode, unattested instances, deaths the runtime never reports) rather than
    deleted. Identity is captured where it cannot be forged: the IAB stamps the
    sender's `(uuid, name)` on every message, so `OpenFinTransport` attaches it to
    the parsed envelope as `attested` — a field deliberately absent from
    `EnvelopeSchema` (zod strips a forged one at the boundary) and stripped by every
    transport on send, so it exists only in process. Crash events also best-effort
    destroy the corpse, which the spike proved is the only thing that releases the
    container's own channel primitives. `window-not-responding` gets a bounded grace
    timer (cancelled by `window-responding`, uuid-tolerant so a missed cancel cannot
    evict a relaunched app) instead of an instant eviction. Rode along: eviction now
    fans `capabilities.unregister` out to **both** the kernel↔bridge link and
    `platform/control`, closing the crash-translation hole 4B deferred — the router's
    `NativeResourceBridge` snoops the control plane, so without it a dead app's native
    PrivateChannel stayed engaged. No wire shape changed; no C# change needed.
    Verified live under real OpenFin: a task-manager kill of a desk fires
    **`window-crashed`** (our desks are classic apps — entity type `window`, NOT the
    `view-crashed` the 4B spike measured on a views harness), one death arriving as a
    cascade of four events of which only the first evicts; kill → eviction ~106ms,
    kill → tool gone from a connected MCP client ~290ms, against the 15s TTL. With a
    native `gallery://ticks` stream live, ticks stopped on the same edge and a fresh
    subscription re-engaged natively afterwards, proving the router's watch was torn
    down. The live run also caught a real bug: the IAB delivers
    `(message, {uuid, name})`, not the positional `(message, uuid, name)` the docs
    describe, which first recorded `[object Object]` as the attested identity.
    156 vitest + 132 xunit. Design notes: ARCHITECTURE "Lifecycle liveness (Stage 4C)".
  - [x] **4C-2 — Attested registration** (done 2026-07-26). The kernel now refuses a
    registration whose claimed `appId` the container contradicts, via one
    `attestationVerdict` helper shared by all three authority-bearing app→kernel
    messages: registration (mints MCP surface), `task.complete` (its payload becomes
    the authoritative task result) and `capabilities.unregister` (destroys an app's
    surface and tears down its native streams — reachable by any app in the container,
    since registrations ride the shared control plane and expose peers' instanceIds).
    Heartbeats stay ungated by design. Unattested planes stay permissive: the dev
    WebSocket and in-memory transports can attest nothing, so enforcement is exactly as
    strong as the plane a message arrived on — this is a **kernel-topology** property,
    since in app-direct the bridge sits outside the container's attestation entirely.
    The rule accepts `attested.uuid === appId` (manifest-launched app) and, from an
    explicit allow-list of platform-shipped hosts, `attested.name === appId` — the
    launch-on-intent case, where the router opens a desk as a child window of its OWN
    application, so a uuid-only rule would have rejected exactly the apps the platform
    launched itself. Registry-side companion: `register` refuses an upsert whose
    instanceId belongs to a different app, the one claim attestation cannot catch (a
    rogue telling the truth about itself and lying only about which instance it is).
    New `UNAUTHORIZED` code in the taxonomy (mirrored TS + C#), also replacing the
    overloaded `VALIDATION_FAILED` in the satellite ingress gate. Verified live in
    kernel topology: all three manifest desks accepted on the uuid rule; a
    launch-on-intent fx-sales accepted as `[container interop-router/fx-sales]` with
    the order then quoted end to end; and a spoof published from the fx-trader window
    claiming `fx-sales` — with a self-consistent `env.source` so the old check passed —
    refused, leaving the genuine registration untouched. 170 vitest + 132 xunit.
    Design notes: ARCHITECTURE "Attested registration (Stage 4C-2)".

## Stage 5: FDC3 agent bridge — external apps at the FDC3 level (committed 2026-07-26)

Dene's ask: apps **outside** the OpenFin container that already think in FDC3 terms should
interact with the apps inside it, at the FDC3 level rather than through MCP. A WebSocket
server hosted by the .NET side, speaking FDC3 **Desktop Agent Bridging**. Intent-based
workflows only. Full design, diagrams and open questions:
[docs/plans/fdc3-agent-bridge.md](docs/plans/fdc3-agent-bridge.md).

Two facts shape everything: **one connection is one Desktop Agent fronting many apps**, and
many agents may connect at once; and it is **bidirectional** — container apps must reach out
as well as external apps reaching in.

⚠️ **FDC3 Agent Bridging is `@experimental`** — exempt from FDC3's versioning and deprecation
policies, optional for compliance, breaking changes permitted between versions. Same
containment rule as the MCP RC: `Fdc3.Core` owns every spec-shaped type, nothing outside it
depends on a bridging message shape. The spec is vendored at `spec/fdc3/v2.2.3/`.

### Decisions taken (Dene, 2026-07-26)

- **The FDC3 bridge does NOT extend the MCP surface.** The mechanism turned out to be
  structural rather than a gate in the projection: bridging has no `addIntentListener`, so a
  remote agent never declares its apps and they are never registered into `CapabilityRegistry`
  at all — there is no remote-provider filter in `ToolCatalog` because nothing reaches it to
  filter. Discovery of remote apps is `findIntent` fan-out, collated per call.
- **Schema declaration is FDC3-native, not ours.** Remote agents declare `intent` +
  *context type* pairs the way `interop.intents.listensFor` does; validation runs against the
  **standard context schemas already vendored** (`packages/fdc3-context/schemas/context/`),
  with unknown types degrading to the base `context.schema.json`. This supersedes the earlier
  plan to require bespoke JSON Schemas from remote handlers — the spec's own SHOULD is to
  "enforce compliance with the expected behavior of intents… where enforceable by schema".
  *Partly shipped: a bridged raise is checked against the base `context.schema.json` rule and
  then the target's own registered `inputSchema`. Per-type standard-context validation is the
  open item "Standard-context per-type validation for a bridged raise" below.*
- **One server, shared.** `/fdc3` is co-hosted on the bridge's existing listener rather than
  binding in the spec's recommended 4475–4575 range; agents are pointed at a URL instead of
  discovering by scanning. Recorded as a knowing deviation in `docs/FDC3-COVERAGE.md`.
- **We host the bridge**, rather than joining another agent's bridge if one is running.
- **Auth stays dev-open for now** — the seam exists and requiring JWT is a config switch;
  production expectations get written down rather than half-built (see the readiness item).

### Batches

- [x] **−1 — Vendor the spec + the spec-fidelity rule** (done 2026-07-26, merged PR #18).
  274 files from `finos/FDC3@v2.2.3`, SHA-verified, `.gitattributes` guarding byte fidelity;
  CLAUDE.md house rule that protocol claims are quoted from `spec/` and never recalled.
- [x] **0a — `IProviderResolver` extracted** (merged PR #19). Routing rules — targeting,
  ambiguity, schema validation — moved out of `ToolCatalog` so both front ends share them.
  The resolver *returns* ambiguity as a verdict rather than resolving it, so a pre-targeted
  surface reuses the rules without inheriting MCP's elicitation.
- [x] **0b — `Platform.Core` / `Mcp.Core` split** (merged PR #20). The arrow points one way and
  the compiler enforces it. `IInteractionGate` sits in `Platform.Core` — review caught it on
  the MCP side, which would have forced `Fdc3.Core → Mcp.Core` one batch later.
- [x] **1 — The Bridge Connection Protocol** (merged PR #21). `Fdc3.Core` (references
  `Platform.Core` only) + the `/fdc3` endpoint: `hello` → `handshake` → bridge-assigned name →
  `connectedAgentsUpdate` fan-out on join and leave, frame codec, bounded outbound queues,
  idle TTL, bulk teardown. Connection layer only — nothing can be raised yet. 202 xunit.
- [x] **1.5 — Protocol surfaces become their own server libs** (done 2026-07-27). Extracted
  `Mcp.Server` (the dynamic MCP server + `/mcp` + per-session lifecycle + `McpSurfaceMap`) and
  `Fdc3.Server` (`/fdc3` + socket handler + idle sweep), each owning its DI (`AddMcpSurface()` /
  `AddFdc3Surface()`), endpoint mapping and runtime lifecycle behind one contract — the
  `IProtocolSurface` seam, which lives in a new tiny `Platform.Hosting` assembly so the two
  surface libs implement it **without referencing each other** (compiler-enforced siblings, as
  `Mcp.Core`/`Fdc3.Core` are). The host reduced to composition: Kestrel + Serilog, the bus
  (transport, dev `/bus` hub, its seat), the neutral core services, and health endpoints; it
  mounts surfaces via `foreach (IProtocolSurface) MapEndpoints` and names neither protocol. Two
  placement calls the split forced: the MCP `listChanged`/logging forwarders + task-store sweep
  moved from the host's neutral `BridgeWorker` into an `Mcp.Server`-owned hosted service (tasks
  are `Mcp.Core`), and `/readyz` gains per-surface contributions (`mcpSessions`/`fdc3Agents`) so
  the host stops naming surface registries. No wire change. **202 xunit unchanged** (the
  acceptance proof) + full-solution build clean (0 warnings); live-verified: bridge boots,
  `/mcp` serves initialize→tools/list (caps incl. tasks), `/fdc3` route mapped, `/readyz` shape
  byte-preserved. Design notes: ARCHITECTURE "Each protocol surface is its own server library".
- [x] **2 — Outside → in** (live OpenFin both-topology run done 2026-07-28 — the last thing it
  was waiting on). An external agent (`packages/fdc3-agent`, no code shared with the bridge) on
  `/fdc3` discovered and raised into the REAL desks in the container, in **both** topologies:
  `findIntent` returned both live desks stamped `desktopAgent: openfin-container` with their real
  `instanceId`s; a raise at `fx-trader` populated ticket `ORD-…` on the actual OpenFin window and
  came back as a two-phase `IntentResolution` → `IntentResult` carrying the desk's deferred
  envelope and its `fx://blotter` resource link; a raise at `fx-sales` returned a quoted RFQ; and
  an unknown app answered `TargetAppUnavailable`. Kernel topology and app-direct behaved
  identically from the agent's side, which is the claim the two topologies exist to make.
  Delivered: `IntentCatalog` (`dotnet/src/Fdc3.Core/Intents/`) — the FDC3 projection over the
  SAME `IProviderResolver` + `IInvocationDispatcher` the MCP surface uses (no second registry,
  no second dispatcher, no own ambiguity policy); `findIntent`/`findIntentsByContext` as registry
  reads; `raiseIntentRequest` → `raiseIntentResponse` (`IntentResolution`, early for a live
  provider) → `raiseIntentResultResponse` (`IntentResult`, Context + void arms); `IntentRequestRouter`
  as the wire face (clones context out of the frame, drives the two-phase on a background task,
  stamps `meta.sources`); context validation against the target's registered `inputSchema` +
  minimal structural `type` check; phase-split `Fdc3ErrorMap`. Key insight: an external raise hits
  the IDENTICAL container handler with IDENTICAL bytes as an MCP `tools/call` (strip FDC3 `type` →
  validate → dispatcher re-stamps), so **the desks needed no change**. `raiseIntentRequest`
  **requires** `app`, so the bridge never resolves ambiguity. Decisions recorded (FDC3-COVERAGE):
  UNAUTHORIZED→IntentDeliveryFailed (open-Q2); launch-on-intent resolution rides
  the result; standard-context per-type validation deferred; result context delivered
  as-is (no app output reshape). *(Both deferrals originally named batch 3 as the revisit point.
  Batch 3 shipped without either — they are carried as their own items below rather than left
  pointing at a batch that has landed.)* Wire mirrored TS zod (`packages/fdc3-agent/src/wire.ts`) with
  golden-JSON parity both ways (`IntentWireGoldenTests` ↔ `wire.test.ts`). **Independent TS
  reference agent** (`packages/fdc3-agent`) proves the wire is FDC3-shaped, not C#-shaped, and its
  headless e2e (`e2e.live.test.ts`) raises into a real bridge + registered desk asserting the
  two-phase — no browser, no OpenFin. 76 xunit (17 new) + 6 vitest golden + 4 vitest e2e. Docs:
  FDC3-COVERAGE (surface + decisions), FLOWS ("FDC3 raiseIntent from outside"), ARCHITECTURE ("The
  intent surface is a projection"). **Still open:** live run in both topologies under real OpenFin;
  the earlier "declared populations with provenance" clause belongs to batch 3 (inside → out) and
  is not needed for outside → in.
- [x] **3 — Inside → out** (done 2026-07-28, all four sub-batches live-verified under OpenFin).
  (discovery model revised — Dene, 2026-07-27). **Spec finding:** FDC3
  bridging has **no `addIntentListener` message** — the plan's declared-populations model (remote
  apps registering into `CapabilityRegistry` under the bridge's instanceId) relied on a message
  that does not exist in v2.2.3. The bridging spec's only discovery mechanism is **`findIntent`
  fan-out** (the bridge asks every connected agent and collates via `meta.sources`/`errorSources`).
  **Decision: go spec-idiomatic — fan-out, not declared populations.** So batch 3 becomes: a
  container app's discovery consults the bridge, which fans `findIntent`/`findIntentsByContext` out
  to connected agents (per-agent deadlines strictly inside the caller's, partial-result disclosure,
  a slow agent recorded against its own health — never blocking the container on the slowest peer);
  a pre-targeted raise at a remote `{appId, desktopAgent}` is forwarded as a `raiseIntentBridgeRequest`
  over the owning socket, with the two-phase result collated back; the inverted error mapping
  (remote `ResultError` → our taxonomy); and loop protection (bidirectional routing makes cycles
  reachable — hop count / route history). Remote apps are therefore **not** in `CapabilityRegistry`
  and never reach the MCP surface — which satisfies the "FDC3 bridge doesn't extend MCP" decision
  structurally rather than by an exclusion filter. Verified live with a second reference agent.
  - [x] **3a — the bridge as a multi-agent hub** (done 2026-07-27). The bridge can now INITIATE
    requests to agents (batch 2 only had agents initiating): `AgentSession.AwaitResponses`/
    `TryRouteResponse`/`FailAllPending`, the registry routing response-type frames to waiters and
    implementing `IAgentPeers`. On it: `findIntent`/`findIntentsByContext` **fan-out** (container-local
    + every peer in parallel, per-agent `PeerRequestTimeoutMs`, collated `meta.sources`/`errorSources`,
    a silent peer an errorSource not a stall) and **forwarded `raiseIntent`** (pre-targeted remote →
    down the socket → two-phase relayed back; `DesktopAgentNotFound` / `AgentDisconnected` / self-target
    guard). 81 xunit (+5 `IntentFanoutTests`). Docs: FDC3-COVERAGE (loud "no `addIntentListener`" note
    + cache-not-wire framing), PRODUCTION-READINESS.
  - [x] **3b — agent-to-agent proven live** (done 2026-07-27). `packages/fdc3-agent` gained a
    **provider mode** (`provides: { apps, onRaise }`) that answers what the bridge forwards, making a
    true two-agent test possible: `two-agent.live.test.ts` connects TWO independent agents to the real
    bridge and one discovers + raises at an app the other fronts — fan-out discovery (with the peer's
    `desktopAgent`/`instanceId` stamped), the two-phase forwarded raise, a relayed
    `IntentHandlerRejected`, `DesktopAgentNotFound`, and `findIntentsByContext`. 5 live tests; 15
    vitest total in the package. This is the conformance proof for 3a's hub machinery over real
    sockets, with no code shared with the bridge.
  - [x] **3c — container app initiates** (done 2026-07-27; live-verified under OpenFin the same
    day, and the one gap that run found is closed by 3d below). The container is
    now a first-class asker: a new bus link `platform/fdc3/remote` (`fdc3.remote.findIntent` /
    `…findIntentsByContext` / `…raiseIntent`), TS zod (`packages/interop/src/protocol/fdc3Remote.ts`)
    ↔ C# (`Fdc3.Core/Protocol/RemoteIntentMessages.cs`) with golden parity both ways, served by
    `RemoteIntentCoordinator` (the FDC3 sibling of `SamplingCoordinator`). The fan-out and forwarded
    raise moved behind `IPeerIntentBroker` so **one implementation serves two origins** — a socket
    asker and the container — with the agent-origin bytes unchanged. Kernel: `handleInfoForIntent` /
    `handleInfoForIntentsByContext` **merge** its own registry with the bridge's peer fan-out, and
    `handleFiredIntent` routes a target naming another `desktopAgent` out instead of calling
    `setIntentTarget`; the bus plumbing lives in the composition root, so the kernel package stays
    clean. Loop protection is deliberately **never a field on an FDC3 frame** (spec-fixed shapes):
    a self-target refusal, a bounded `route` on our own message (`Fdc3:MaxRemoteHops`), and
    `IRaiseLoopGuard` for the cycle a route cannot see (keyed on the (app, agent) *pair*, so an
    unrelated raise at a busy agent is not refused). **Review caught a real spec gap** that predates
    this batch: the bridge collated peers' `AppMetadata` without adding `desktopAgent`, which
    `agent-bridging/ref/findIntent.md` assigns to the bridge — our reference agent self-stamps, which
    had masked it, so an unstamped-peer fixture now covers both origins. The two-phase raise
    collapses to one bus response (the bus settles once and `invocation.progress` is advisory —
    recorded as a knowing deviation in FDC3-COVERAGE). 246 xunit (+22) + 196 vitest, incl. a new
    live `packages/kernel/test/remoteIntents.live.test.ts` proving the leg against a real bridge and
    a real independent agent. Docs: FLOWS ("Container app raises at a remote agent"), README worked
    example, ARCHITECTURE ("The container as an asker"), FDC3-COVERAGE, PRODUCTION-READINESS.
    **Live OpenFin run done 2026-07-27** (kernel topology, bridge on the IAB, real `fx-trader` desk
    driven through its own FDC3 2.0 handle, independent `zenith` agent on `/fdc3`): discovery merges
    correctly — the desk's `fdc3.findIntent` returns nothing before the agent connects and
    `{ appId: zenith-charts, instanceId: chart-1, desktopAgent: zenith }` the moment it does — and
    the raise resolves correctly against the remote instance with the handler reached. **The one
    thing that does NOT work: `IntentResolution.getResult()` never settles.** OpenFin settles it
    from intent-result plumbing keyed on a LOCAL intent listener, and the remote branch returns
    before `setIntentTarget`; the result exists on `resolution.result` but not where FDC3 says to
    look. Not a bridge or wire fault — the same raise over the bus link returns both phases. Fix
    (its own item below): a kernel-owned proxy listener fronting the remote app for the duration of
    the raise, never a private accessor taught to desks.
  - [x] **3d — `getResult()` settles for a remote raise** (done 2026-07-28, live-verified). The
    kernel's broker holds an interop client to its own broker and registers a **proxy intent
    listener**: a remote-targeted raise is answered over the bridge first, then targeted at the
    kernel's own identity via `setIntentTarget`, and the proxy listener returns the relayed remote
    result — which is what OpenFin settles the raising desk's `getResult()` from. Answering before
    targeting is deliberate: the `IntentResolution` can then carry the remote instance's real
    `source.instanceId`, which the spec requires. Concurrent raises of the same intent are
    correlated by a token stamped on the *copy* of the context handed to `setIntentTarget` (base
    `context.schema.json` is `"additionalProperties": true`, and that copy reaches nothing but the
    kernel's own listener), so the shared intent name is never load-bearing. The non-standard
    `result` key is gone from the resolution — `getResult()` is the only route, as FDC3 says.
    **Live under OpenFin:** `getResult()` returns the remote handler's actual payload; four
    concurrent same-intent raises each got their own correct result; a rejecting remote handler
    surfaces `IntentHandlerRejected` and an unconnected agent `DesktopAgentNotFound`; the local
    raise path is unchanged (verified against a stashed baseline). 209 vitest (+4) + 246 xunit.
    Remaining deviation, recorded in FDC3-COVERAGE: a post-resolution remote failure rejects
    `raiseIntent` rather than `getResult()`, because a failed answer carries no `IntentResolution`
    to hand back and `source.instanceId` MUST be set.
- [x] **A reloaded kernel window stops delivering intents, silently** (done 2026-07-29,
  live-verified). The mechanism turned out to be nameable, which is what made it fixable:
  `fin.Platform.init` delegates to `fin.Interop.init`, whose first act is
  `Channel.create('interop-broker-' + uuid)`, so the broker **is** an IAB channel provider and an
  app's handle is bound to that provider *instance*, not to the uuid. A reload leaves every app
  talking to a channel nobody serves — no handler, no throw, no log, a `getResult()` that never
  settles.
  Naming the channel turns both halves into facts the runtime already publishes. **Presence**
  answers "is a broker already installed", so the kernel probes before `init` and refuses loudly
  (log + activity feed + banner) instead of appearing to succeed; the probe is deliberately
  tri-state, because collapsing "I could not look" into "nothing is there" would reintroduce the
  silent failure at the exact spot meant to end it. **Creation** is the runtime announcing that
  every client bound to the previous provider is now bound to a corpse, so apps re-attach on it —
  new handle, intent listeners and resource planes rewired. The rebind ladder is bounded, not
  infinite, because the signal is edge-triggered.
  **Live under a real container** (kernel topology, bridge on the IAB, `fx-trader` driven through
  its own FDC3 handle over CDP): the kernel window was reloaded four times, and each following
  raise delivered, settled, and put a **new ticket on the desk's own DOM** — the assertion that
  separates a real delivery from a response that merely looked successful. Recovery measured at
  ~4s. The signal was confirmed directly rather than assumed: a raw recorder in the desk saw
  `disconnected` then `connected` for `interop-broker-platform-kernel` across a reload.
  **Honest residual, in CLAUDE.md and ARCHITECTURE:** a raise issued *inside* the reconnection
  window still fails, and fails the old silent way — so a freshly launched container is still the
  right basis for anything you intend to report.
  *(This replaced an earlier "a local raise's `getResult()` never settles" item, which was this
  same reload artifact measured on a poisoned container.)*
- [x] **4 — Cross-agent hardening** (all three sub-batches done 2026-07-28, each live-verified).
  Metrics and tracing across the hop chain, the isolation/chaos suite, the `/readyz` surface and
  tunable limits. The batch earned its name: every one of 4a/4b/4c found production defects that
  only a cross-agent view could surface, and the design's limits table is now closed apart from the
  duplicate-`requestUuid` row (its own item under "Open, still", blocked on the FDC3 vocabulary
  rather than on effort).
  - [x] **4a — observability** (done 2026-07-28, live-verified). The repo had **zero**
    instrumentation before this. One `Meter` + one `ActivitySource` (`OpenFin.McpBridge`), owned by
    `Platform.Core/Diagnostics/BridgeDiagnostics.cs` and instrumented with the **BCL only** — the
    OpenTelemetry SDK appears in `Platform.Server.csproj` and nowhere else, subscribing by name.
    That split is the same posture that keeps `Platform.Core` free of the MCP SDK: the core states
    facts about itself, the composition root decides who hears them. Neutral instruments at the
    shared seams (resolution verdicts, dispatch duration/in-flight by topology/binding/target);
    FDC3 gets the cross-agent set that justifies the batch — connections and rejections **by
    reason**, per-direction in-flight, raise and fan-out collation latency, outbound-queue drops,
    and **`mcpbridge.fdc3.peer.answer.duration` tagged by agent name**, which is the instrument
    that answers *which hop spent the budget*; MCP gets sessions and tool calls on the same tag
    keys. Spans stop at the .NET boundary by decision (Dene, 2026-07-28) — **no `traceparent` on
    our envelopes or on FDC3 frames**, because bridging shapes are spec-fixed and a non-standard
    field breaks conformance for every agent that validates them, so the container legs stay
    correlated by invocation id. Export is OTel + OTLP (Dene's call), with a console exporter as
    the zero-infrastructure way to read the numbers; nothing exports by default. Review caught two
    real defects: cancellation was recorded as `error` on both surfaces (an MCP `tasks/cancel` is
    the ordinary shape of a human-gated approval, so it would have made an error-rate alert
    useless — now a distinct `cancelled` outcome, span left `Unset`), and the container-origin
    raise measured straight-line rather than in a `finally`, so a raise that threw was the one
    raise the histogram never heard about. 267 xunit (+15) + 195 vitest unchanged, 0-warning
    build. **Live-verified:** OTLP on with no collector listening ran 45s with zero error lines
    (the thing that decides whether this is safe to leave on); and with real agent traffic the
    instruments emitted real values — `peer.answer.duration{agent=zenith,operation=findIntent}`
    2.6ms, `resolution.count{capability=create-fx-order,outcome=resolved}` — with all 15
    `fdc3-agent` and all 90 `kernel` live tests green against the instrumented bridge. Known gap,
    recorded in PRODUCTION-READINESS: three tag values (`tool`, `capability`, `agent`) are
    caller-supplied and unbounded-cardinality. Docs: PRODUCTION-READINESS (instrument table + the
    honest gaps), ARCHITECTURE (instruments in the core / SDK at the root, and why the trace
    stops), README ("Seeing the numbers").
  - [x] **4b — the isolation/chaos suite** (done 2026-07-28). The repo's first server-level test
    project, `dotnet/tests/Platform.Server.Tests`, drives the assembled host through
    `WebApplicationFactory<Program>` and its real `WebSocketClient` with several wire-speaking fake
    agents connected at once. Nine scenarios: hostile agent alongside a healthy one (**the isolation
    claim, now asserted rather than assumed** — the healthy caller completes discovery and a
    forwarded raise inside its budget while another floods the bridge), slow consumer hitting the
    queue bound, half-open socket via `FakeTimeProvider`, agent dying mid-raise (fails the caller
    fast with `BridgingError.AgentDisconnected`), a peer that never answers (partial results at the
    deadline, named in `errorSources`), duplicate agent name under **both** policies, duplicate
    `requestUuid`, oversized frame, and an announced, bounded shutdown drain.
    **Writing it found two production bugs, which is what the batch is for.** The outbound queue's
    liveness verdict existed only on the connection-broadcast path, so an agent that kept *talking*
    while never *reading* was never demoted — still in every fan-out, caught only by the silence TTL
    it was busy refreshing; the verdict moved into `AgentSession.TrySend` so all four callers draw
    it. And `MarkSeen` recovered a queue-overflow degradation on any inbound frame, which would have
    let that same agent flip itself back to `Active` forever.
    **Review then caught that the first fix introduced a liveness regression** — `Broadcast` closed
    a session out of band on a refusal-while-degraded, which was safe only while the two refusals
    were far apart in time; once every path demotes, a fan-out storm briefly overrunning a *healthy*
    agent plus a join landing in the same window would close a live agent with none of its grace.
    The out-of-band escalation is gone: **the sweep's `DegradedGraceMs` is the single closer.** The
    sweep also now *recovers* an overflow-degraded session whose queue has drained, guarded by
    `LastSeen` inside the TTL — which distinguishes overflow-degradation from silence-degradation
    without tracking a cause, so a half-open socket still dies on schedule. That guard is
    mutation-checked: removing it turns two tests red.
    284 xunit + 2 skipped (was 267), 0-warning build; the chaos suite ran 11× green across the
    batch. Live re-verified after the liveness changes: 15 `fdc3-agent` + 90 `kernel` live tests
    against a real bridge, clean log.
    **Two findings deliberately left for you to schedule**, each carrying a skipped test that
    asserts the CORRECT behaviour: (1) `meta.errorDetails` carries prose where the vendored schema
    requires an FDC3 error literal (`BridgeResponseErrorDetails.items` → `ErrorMessages`, a `oneOf`
    over the error enums — verified verbatim), so **an agent that validates bridging frames rejects
    every error response we send**; the fix is a wire change touching both languages' golden tests
    and the reference agent. (2) A repeated agent-supplied `requestUuid` is dispatched twice —
    caller-facing idempotency, not a security hole, blocked on the fact that FDC3 has no error
    member meaning "duplicate request". Docs: ARCHITECTURE ("What one agent is guaranteed against
    another"), PRODUCTION-READINESS, FDC3-COVERAGE.
    Known harness limit, stated in the test and the docs: `TestServer`'s WebSocket has an unbounded
    in-memory receive buffer, so the slow-consumer scenario's drops come from the bridge
    out-producing one session's pump rather than from a stalled far end. The stalled-peer form stays
    proven at unit level against a blocking channel.
  - [x] **4c — operational surface** (done 2026-07-28, live-verified). Closes batch 4 by making the
    bridge's operational face honest in three places.
    **Per-agent quotas** — the last two open rows of the design's limits table (`docs/plans`
    lines 478–486), decided in this batch rather than left as a documented gap: an in-flight
    ceiling (64) and a fixed-window requests/sec ceiling (200), options-bound with `[Range]` +
    `ValidateOnStart`, in a new `AgentQuota` owned by `AgentSession`. Both sit at
    `IntentRequestRouter.HandleAsync` rather than at frame delivery, and the reasoning is in the
    code: the only OTHER frames an Active agent sends are responses to requests the bridge itself
    made, so throttling at the frame layer would turn a cooperative peer into an `errorSource`
    while protecting nothing — and a quota refusal must be *answered* on a matching `requestUuid`,
    where the frame layer's only remedy is a close, which says "never again" when a quota means
    "later". State is per **session**, not per agent name, so a reconnect cannot reset an
    allowance nor a healthy agent inherit a dead session's. Slots are leases released on every
    path (both `Task.Run` scheduling tokens became `CancellationToken.None` — a pre-cancelled
    token skips the delegate and would strand one), with a generation counter making late
    disposals no-ops; a leaked slot would permanently shrink a healthy agent's capacity, which is
    worse than the DoS it prevents. **The spec has no rate-limit member**, so the refusal is
    `ResolveError.ResolverUnavailable` — *"if the FDC3 desktop agent implementation is not
    currently able to handle the request"* — with `ResolverTimeout` ruled out by the spec's own
    redirect (*"Please use `ResolverUnavailable` instead"*). The resulting deviation is recorded:
    a quota refusal is wire-indistinguishable from the internal-error path, so the distinguishing
    sentence goes to a WARNING log and to `requests.rejected{reason}`.
    **`/readyz` is now a verdict, not a listing.** `IProtocolSurface.ContributeReadiness` returns a
    `SurfaceReadiness` so a surface can declare itself unable to serve without the host learning
    its internals; verdicts are `ready`, `draining` (a new `IHostDrainSignal`, checked first — a
    draining host's dead bus is a consequence, not the cause), `bus disconnected`, and
    `surface not ready` prefixed with the surface's name. The body reports the **effective**
    options-bound limits so config drift is visible, with the OpenFin licence key as a boolean and
    never the key. Degraded agents stay `ready` deliberately: flapping the process out of rotation
    for one slow peer is worse than the condition.
    **The remaining hard-coded knobs** are options-bound — `DefaultSamplingMaxTokens`,
    `HubMaxFrameBytes`, `WebSocketKeepAliveMs` — while `ResourceTemplateCatalog.MaxCompletionValues`
    stays a `const` with a much louder "spec-fixed, do not bind" doc.
    The **MCP spec was not vendored** and the batch could not proceed honestly without it:
    `spec/mcp/2025-11-25/` now holds the normative schema plus the specification prose, 27 files
    pinned at commit `c4c367f` with per-file blob SHAs and a re-verification command.
    Review caught three defects, all fixed: the FDC3 surface named itself in a reason the host
    already prefixes (`"fdc3: fdc3 requires…"` on the wire, with the README documenting a form no
    run produced — the test now pins the whole string), a `BridgeHost.overrides` doc claiming one
    scenario where there are two, and a comment cross-referencing the wrong frame-ceiling option.
    311 xunit + 1 skipped (was 290), 201 vitest + 15 skipped unchanged (no new wire shape),
    0-warning build.
    **Live-verified** against a real bridge: all 19 `fdc3-agent` and all 90 `kernel` tests green
    with quotas active (the defaults never trip the reference agent), `/readyz` returning its full
    effective-limits body, and `--Fdc3:AuthRequired=true` producing exactly the documented 503
    while `/healthz` stayed 200. **The live run corrected a claim the docs had made**: under
    `Transport=openfin` the .NET adapter launches a runtime itself and joins the IAB, so a bridge
    with no container running reports **ready**, not `bus disconnected` — that verdict catches a
    runtime that failed to start or a realm mismatch. `/readyz` answers *"can I reach the fabric"*;
    *"is anyone home"* is `apps`/`launchable`. Docs: PRODUCTION-READINESS (quota section rewritten
    to the end state, verdict table, the two states that stay `ready`), ARCHITECTURE, FDC3-COVERAGE,
    README worked example, FLOWS, SPEC-COVERAGE, APP-TEAMS, PRESENTER.
- [x] **5 — Channel intent results (`IntentResult` = Channel)** (done 2026-07-30, live-verified —
  **three of four directions**; the fourth is the open item below). The third arm of
  `IntentResult`: a handler returns a **PrivateChannel** and a remote agent subscribes and reads a
  stream, over the same demand-driven primitive the resource plane already uses.
  The schema drove the design rather than intuition. `IntentResult` is an `anyOf` of three arms,
  each `additionalProperties: false`, so the arms are **exclusive** — a channel result carries no
  context. `Channel` is `{id, type}` and nothing else, so a channel crosses a bridge as an id with
  no route and no owner, which forces the mapping to be bridge-side state — exactly what bridging
  demands: *"the `AppIdentifier` with `desktopAgent` field MUST be tracked against the private
  channel's id … retained until the receiving application sends a `disconnect` message"*.
  `ResultChannelRegistry` is that sentence.
  Channel messaging rides the **spec's** shapes, not ours. Our own shape exists on
  `platform/fdc3/remote` because bridging defines no `addIntentListener` and there was nothing to
  conform to; channel messaging is fully specified, so a private dialect would make every
  conforming agent unable to speak it. The rule settled: our shape where the spec is silent, the
  spec's where it is not.
  **It also settles the debt the `resultType` work left.** That batch refused channel result types
  at registration as unverifiable claims. The refusal is lifted — but by making the feared thing
  impossible rather than by trusting apps: a channel result type is registrable only *together
  with* the app-hosted channel it streams over, and the catalog answers such a raise with a minted
  PrivateChannel read off the **binding**, so handler code is not on that path and a registered
  `channel<X>` cannot be dishonoured by it. What is still not guaranteed (that anything is
  published; that contexts really are `X`) is written down in FDC3-COVERAGE rather than implied.
  The widening rule that batch deliberately left as dead code is now live and pinned to the spec's
  conformance table — a `channel` query returns both plain and typed registrations, `channel<X>`
  returns only the typed one, and widening is one-way.
  Every ending is an **event, never a timeout**: holder disconnect, holder unsubscribe, either
  socket closing, and creating-app eviction driven off registry **level** rather than the advisory
  lifecycle event, so a missed notification cannot strand a channel on a dead instance. Result
  channels are one-way, and PrivateChannel frames bypass the per-agent quotas on purpose — a
  "Request only" exchange has no response frame to refuse on, so shedding would be silent data
  loss; the outbound queue bounds them instead.
  388 xunit + 1 skipped / 235 vitest + 17 skipped, 0 warnings, typecheck clean. **Live:** an
  external agent discovers the streaming desk by a widened `channel` query, raises, receives a
  PrivateChannel and reads quotes off it — with the desk logging *first subscriber; starting
  producer* and *last subscriber left; stopping producer* around it, which is the demand-driven
  lifecycle working rather than a stream that merely carried data.
  *(Deliberately not modelled: `eventListenerAdded`/`Removed`, which only let a DA suppress events
  nobody listens for — this bridge always forwards. Reversible without a wire change.)*
- [x] **A remote agent's result channel is consumable by a container app** (done 2026-07-30,
  live-verified — **all four directions now work**). The kernel fronts the remote channel with a
  PrivateChannel it mints on its own broker, which is the same trick its proxy *intent listener*
  plays for the Context arm: OpenFin settles a desk's `getResult()` from something local, so give
  it something local.
  The missing piece was not the arm but the **traffic**. `platform/fdc3/remote` carried only the
  three intent messages, so the bridge had no way to deliver a remote channel's broadcasts inward
  or carry the holder's lifecycle outward. That leg is ours to shape — the socket side must use the
  spec's frames because channel messaging is fully specified, whereas this link has no counterpart
  to conform to — so it is a new message set on our own link with golden parity both ways. It also
  **answers**, which the socket side cannot: a "Request only" exchange has nowhere to put a
  refusal, and the kernel needs to learn the bridge has stopped tracking a channel so it can
  retire the proxy.
  Correlation is keyed on **(creating desktopAgent, channelId)**, not the id alone: FDC3 requires
  ids unique only within the minting agent, while agent names are minted by the bridge and unique
  desktop-wide, so the pair is unique where the id is not. The delimiter is safe rather than merely
  unlikely — `AgentNames.Sanitize` cannot admit a colon.
  **Two pre-existing defects had to be fixed for this to work at all.** The bridge relayed every
  broadcast "to the creator" *including one arriving from the creator*, so a remote creator's
  stream was echoed at itself and reached no holder — which the spec explicitly forbids, and which
  means the remote→remote direction had been ✅ on unit evidence that never exercised a creator
  broadcast. And the container-origin relay never recorded the creating agent, so even the id was
  unroutable.
  404 xunit + 1 skipped / 250 vitest + 18 skipped, 0 warnings, typecheck clean.
  **Live under a real container** (kernel topology, bridge on the IAB, `fx-trader` over CDP, a real
  external agent fronting the stream): discovery returned `zenith-charts@zenith`, the resolution
  carried the real remote instance, and `getResult()` returned **a real PrivateChannel of type
  `private`** where it previously returned nothing — six `demo.fx.quote` contexts arrived, and
  unsubscribing stopped the producer. The remote producer logged *LISTENER ARRIVED* and *PRODUCER
  STOPPED*, so the demand contract round-tripped across both dialects rather than the stream merely
  existing. Teardown was proven by **killing the agent mid-stream**: the bridge dropped to zero
  agents and the desk's own `onDisconnect` fired. Note the desk sees the **proxy's** id, not the
  remote channel's — the mapping is bridge-side, exactly as the spec's retention rule requires.
  *(Known residual: the bridge's own channel table is keyed on the id alone, because an inbound
  socket frame carries nothing else, so two agents minting the same id collide there. The container
  leg is immune. No spec field exists to carry the agent without breaking conformance.)*

### Conformance defects found by batch 4b (both fixed)

Writing the chaos suite surfaced two places where the bridge did not match the vendored spec.
Neither was a bug in the suite; both were live defects an agent that validates its frames would
have hit. Recorded here rather than under "Open, still" because they are closed.

- [x] **`meta.errorDetails` carries an FDC3 error literal, not prose** (done 2026-07-28,
  live-verified). Found by batch 4b's chaos suite. The bridge wrote human sentences ("no response
  before the peer deadline") into `meta.errorDetails`, where the vendored schema requires a member
  of the error vocabulary — `BridgeResponseErrorDetails.items` → `ErrorMessages`, a `oneOf` over
  ChannelError/OpenError/ResolveError/ResultError/BridgingError, which the spec's own generator
  flattens into the closed 24-member `ResponseErrorDetail` union (`BridgingTypes.ts:121`). **Any
  agent that validates bridging frames rejected every error response the bridge sent.**
  The fix makes prose unwritable rather than discouraged: a new `ResponseErrorDetail` record with a
  private constructor, no implicit string conversion, `From`/`TryFrom`/`FromPeer` as the only
  entry points, and a `JsonConverter` that refuses to bind a non-member in either direction. It
  types **both** `payload.error` and `errorDetails`, because the spec types them identically —
  and `payload.error` was already correct via `Fdc3ErrorMap`, so this reuses that mapping rather
  than inventing a second vocabulary. The human explanation was not discarded: it goes to the log
  at every emission site, and to the `errorDetail` field of our own non-spec remote-intent
  messages, whose shape we own.
  Transcription is machine-checked in all three languages' copies — the C# `Fdc3ErrorLiteralParityTests`
  and new vitest parity suites in `packages/fdc3-agent` and `packages/interop` each re-derive the
  union from the vendored `api.schema.json` at run time, so the three pin to the spec rather than
  to each other. The reference agent's `errorDetails` schema went from permissive to a **rejecting**
  enum, which is what makes it evidence. Both parity tests are mutation-checked.
  **The spec contradicts itself here and it is worth knowing:** the timeout member's TS enum key is
  `ResponseTimedOut` but its wire value is `ResponseToBridgeTimedOut` (`spec.md:843`), the bridging
  prose cites the *key*, and `api/ref/Errors.md:632`'s Go binding gives `"ResponseTimedOut"` as the
  value. The normative JSON Schema carries only `ResponseToBridgeTimedOut`; a test pins the value
  and asserts the key is not a member.
  290 xunit + 1 skipped / 201 vitest + 15 skipped, 0 warnings. The previously-skipped
  `A_timed_out_peer_is_reported_with_the_specs_own_error_literal` is un-skipped and passing.
  **Live-verified:** all 19 `fdc3-agent` tests (including the 9 live ones) green against a real
  bridge *with the strict validating agent* — which is the actual proof, since that agent now
  rejects what the bridge used to send. Review follow-ups also fixed: a peer-supplied non-string
  `errorDetails[0]` could throw out of the receive loop; the queue-full path logged a deadline that
  never ran (the wire literal is unchanged and correct — only the diagnosis was wrong).
- [x] **Malformed forwarded-raise responses are refused, not relayed** (done 2026-07-28,
  live-verified). `spec.md:861`: *"It is the Bridge's responsibility to validate all messages that
  flow to and from Desktop Agents"*, and `:863`: *"Where responses to requests from other agents are
  malformed, the bridge MUST send a bridge error response message with `BridgingError.MalformedMessage`
  to the sender and record `BridgingError.MalformedMessage` as the error response from the responder
  that sent the malformed message"*. The fan-out path already honoured this through its `onSuccess`
  bind; the forwarded-raise path relayed the target's payload on the strength of its `type` alone,
  so a malformed frame was pushed onto the ORIGIN — the agent that behaved correctly was the one
  whose parser failed, which is the exact fault a bridge exists to absorb. `ForwardRaiseAsync` now
  binds `intentResolution` and `intentResult` before relaying either phase, answering
  `MalformedMessage` (with the responder recorded as the error source) when either fails. The
  relay still forwards the peer's ORIGINAL JSON rather than a re-serialised copy of our record, so
  binding is a validity check and never a filter that drops a field we do not model; `JsonException`
  is caught rather than propagated because this runs on the peer's receive loop, where an escape
  would cost an unrelated agent its socket. Two tests, both mutation-checked (disabling the checks
  turns exactly them red), and phase-split because the two arms fail into different FDC3 error
  spaces. 292 xunit + 1 skipped. Live: 19 `fdc3-agent` + 90 `kernel` green — the two-agent live
  test performs a real forwarded raise, which is what proves the new bind does not reject
  well-formed traffic.

### Found and fixed while doing other work

Items that were opened and closed without a batch of their own. Recorded here rather than under
"Open, still" because they are done.

- [x] **Conformance audit of `docs/FDC3-WIRE-SPEC.md` against the vendored FDC3** (done
  2026-07-30). Dene's ask: does the wire doc stand up against the standard, *given* that FDC3 does
  not define a hosted bridge and that we are intents-only for now. Both framings turned out to be
  the audit's most productive part — they are the two places the doc was weakest, precisely because
  they were assumed rather than stated.
  **Machine-checked what could be.** All **36** phrases the doc attributes to the standard verify
  verbatim against `spec/` (whitespace-normalised script over the whole vendored tree), all **12**
  documented limits match the options defaults, every exchange-type classification matches the ref
  pages' own *Message Exchange Type* lines, and all **41** internal anchors resolve.
  **The hosted-bridge framing was the real gap.** `spec.md:78` is explicit — *"This Standard assumes
  that Desktop Agent Bridging is implemented via a **standalone** 'bridge' which each agent connects
  to"* — and ours is not standalone: the same process is the bridge and the front door of the
  `openfin-container` Desktop Agent. No wire byte differs, so no amount of frame validation reveals
  it; what differs is what a client may **infer**. Measured and now documented up front: the
  container's agent name **never appears in `allAgents`** (it has no socket, so it never handshakes)
  even though it is the `desktopAgent` on most candidates a client receives — so a client that
  models "agents = allAgents" and looks candidates up in it is broken. Also measured: asking to be
  called `openfin-container` gets you **`openfin-container-2`**, which is close enough to mislead,
  so the doc now says not to pattern-match agent names.
  **A real conformance violation — since fixed.** The generic `agentRequest` meta requires
  `["requestUuid","timestamp"]`, which is what the doc said, but `raiseIntentAgentRequest` tightens
  its meta to `["requestUuid","timestamp","destination","source"]` and we accepted a raise with
  neither. I first recorded that as "leniency, a decision". **That was wrong**, and Dene pushed on
  it: `spec.md:861` makes validating *"all messages that flow to and from Desktop Agents"* a **MUST**
  with `MalformedMessage` as the required answer, so accepting a frame its own schema rejects is a
  MUST violation, not tolerance. The old reasoning — the bridge can route from
  `payload.app.desktopAgent` and does not need `source` — answers the wrong question: the bridge
  validates because the standard says it must, not because it personally needs the field. Now
  enforced, and it cost nothing to enforce: the reference agent already sent `source` on every
  message, and its raise now always sends `destination` too rather than only when `app` named an
  agent. Only in-repo test fixtures were non-conformant, which is itself the finding — nothing was
  checking. Presence is checked, not shape, so the `oneOf` arms and the SHOULD on
  `destination.desktopAgent` are all still honoured.
  **A near-miss worth the checking.** `findIntentAgentRequest`'s meta carries
  `unevaluatedProperties: false` while listing only `requestUuid`/`timestamp`/`source`, which reads
  as forbidding the `meta.destination` that targeted discovery depends on. It does not: the file
  declares draft-07, where the keyword does not exist, and under later drafts the `allOf` against
  `agentRequest.schema.json` evaluates it anyway. The reasoning is in the doc so the next reader
  does not have to redo it.
  **The response side is now verified too** (second Dene push, and correct: the doc exists for
  client *implementors*, and responses are what they parse — verifying only requests audited the
  half they never write). Every response envelope checked against its schema: `bridgeResponse` and
  `bridgeErrorResponse` are closed on both frame and `meta`, the latter additionally requiring
  `errorSources`/`errorDetails` and having **no `sources` member at all**; `bridgeRequest` — what we
  send *you* — requires `source`, always bridge-stamped. All match what the doc said; the doc now
  states the closedness explicitly, because "you may parse strictly" is a fact an implementor should
  be given rather than left to infer. One schema subtlety documented because a reader would hit it:
  `connectionStep4AuthenticationFailed`'s own base declares `required: ["type","meta"]`, reading as
  though `payload` were optional — it is not, because the file `allOf`s `connectionStep.schema.json`
  whose list includes `payload`, and the intersection binds. (The code had already reasoned that out
  correctly in a comment; my first audit script had not.)
  **The framing was too container-centric** (third Dene push). The bridge serves all agents
  symmetrically and an external implementor needs to be told *that* first; the co-hosted agent is one
  exception to one list, not the subject. Section rewritten to lead with "every agent is served
  identically", state the single consequence (`allAgents` reports socket-connected agents, so a
  co-hosted one is absent from it while appearing everywhere else), and give two rules that are good
  practice against **any** bridge — trust the `desktopAgent` on a candidate, use `findIntent` for
  liveness — rather than describing our container at length.
  **The intents-only scope was only stated in §7**, 2100 lines in, after a reader has formed their
  model. It now opens the document as a nine-row inventory of all twelve exchanges — served, refused
  (⛔, fails you fast), dropped (🔇, silent because the standard defines no response frame) — with
  the PrivateChannel rows noting they exist *only* for a channel handed back as an intent result,
  since there is no `getOrCreateChannel` here.
- [x] **Everything the wire doc still owed a client** (done 2026-07-30, live-verified). Three open
  items closed together because they were all "FDC3-WIRE-SPEC says X; is X true?", and answering that
  question properly is what found a fourth.
  **The raise backstop.** `MeasureRaiseAsync` had no catch, so an exception escaping the broker cost
  the origin its response *entirely* — the one outcome a request/response protocol must never
  produce. It looked covered because both branches answer on their own paths; the gap was *between*
  them. Now a `SocketRelay.EnsureAnswered()` in the `finally`, deliberately not in the catch: a raise
  can also finish without throwing **and** without answering (a cancelled run on shutdown), and both
  are the same fact to the agent waiting on the socket. A settle latch, claimed by every terminal
  path including the local one, is what lets the backstop be unconditional. The related metric bug
  went with it — `RunLocalRaiseAsync` no longer swallows cancellation silently, so
  `raise.duration` stops recording `outcome=ok` for a raise nobody answered.
  **The reference agent's result-type filter.** `appsFor` ignored the query's `resultType`, so a peer
  answered result-typed discovery with apps that do not match. Fixed in both discovery exchanges,
  with the widening rule restated rather than imported — this package shares no code with the bridge
  on purpose, so agreeing is evidence rather than a tautology.
  **The two inferred claims, now captured.** Timestamps: ISO 8601 with an explicit `+00:00` (never
  `Z`) and **seven** fractional digits — the doc's inference was right, and the seven digits are a
  real hazard the doc now names, because a milliseconds-only parser breaks on them. Close codes: all
  five confirmed with their exact reason texts (1002 from junk bytes *and* a pre-handshake frame,
  1009 from an oversized frame, 1008 from a refused duplicate name — preceded by an
  `authenticationFailed` frame — 1001 from silence past TTL + grace, and 1000 from the drain, which
  `ShutdownTests` drives through the real shutdown path). A **sixth** turned up that was not in the
  doc: a *killed* bridge gives a client `1006` with an empty reason, which is a different operational
  fact from `1000` and now documented as such.
  **The fourth thing, found by checking rather than by a test.** The doc promised `fdc3Limits`
  reports every bound in its limits table, and `sweepIntervalMs` was missing — the one that explains
  why a 60s TTL closes you at 63s. Added to the readiness body, and the promise is now asserted as a
  *set* by `ReadinessTests`, so a future bound that is added without being surfaced fails a test
  rather than quietly making the published spec wrong.
  424 xunit + 0 skipped / 253 vitest, 0 warnings, typecheck clean. The backstop is mutation-checked
  (removing `EnsureAnswered` turns exactly the new test red). Live: 32 `fdc3-agent` + 103 `kernel`.
  *A live run also corrected one of my own assumptions, which is recorded in the doc rather than
  quietly fixed: a **targeted** discovery whose sole agent has no match returns a success with an
  empty `apps` array, not `NoAppsFound` — the collation rule does not special-case one destination.*
- [x] **The result-channel table is keyed on the (creating agent, id) pair** (done 2026-07-30,
  live-verified). `Channel` is `{id, type}` with no owner field, so the obvious table key is the id
  — and it is wrong, because FDC3 scopes id uniqueness to the *minting agent*. Two agents choosing
  `quotes-1` are both conforming, and the id-keyed table let the second **silently destroy the
  first**: no misbehaviour by anyone, and the first creator's holders left addressing a channel the
  bridge believed belonged to somebody else.
  The interesting half is where the missing key half comes from, since a socket frame carries only
  the id: **the sender's own identity**, supplied differently by the two entitled parties. A creator
  names its channel exactly, its assigned name being the first half of the key. A holder cannot — it
  knows an id another agent minted — but it can only have been handed channels it holds, so the
  search is over its own holdings. Which makes "which channel is this?" and "may you touch it?" the
  same lookup, subsuming the standing gate added the day before; a check that is a separate step is
  one some path can skip, which is exactly how that bug happened.
  The API change is the part that makes it stick: `MintForContainerApp` and `RecordAgentCreated`
  return a `ResultChannelKey`, and the `BindHolder`/`BindContainerHolder` overloads take it, so
  binding a holder "to whichever channel currently answers to that id" is no longer expressible.
  The compiler found all five call sites.
  **Residual, and it is the standard's rather than ours:** a holder handed the same id by two
  creators can address neither — one id, no field to say whose, and it could not express the
  distinction even if the bridge tracked it perfectly. Refused rather than guessed, since picking
  one would drive a stranger's producer half the time. The container leg is immune throughout:
  `fdc3.remote.channelEvent` is our own shape and carries `desktopAgent`, the field bridging lacks.
  424 xunit + 0 skipped (was 422) / 252 vitest, 0 warnings. **Mutation-checked at both levels:**
  reintroducing last-writer-wins turns exactly the two new unit tests red, and — rebuilt and re-run
  against a real bridge — the new live test too, which is what stops it being decoration.
  **Live:** four agents, two creators minting the identical id and two separate holders; each
  creator sees exactly its own holder's demand edge and each holder receives only its own quotes.
  Stable across four consecutive runs. 31 `fdc3-agent` + 103 `kernel` green.
  Docs: FDC3-WIRE-SPEC §3.4 (providers told they need not coordinate ids, holders told the one case
  to avoid), FDC3-COVERAGE, CAPABILITIES (the "keyed on the id alone" gap is now the design),
  ARCHITECTURE.
- [x] **A stranger could inject channel traffic into someone else's result channel** (done
  2026-07-30, live-verified). Found by auditing the open items against `docs/FDC3-WIRE-SPEC.md`,
  which is the useful part of the story: the doc **already promised** the correct behaviour —
  *"frames for a channel you do not hold are dropped with a log line"* — and the code did not do it,
  so writing a client-facing spec turned an invisible defect into a checkable claim.
  The check existed but sat in the wrong place. It lived inside `SetDemand`, the natural home for it
  and the wrong one: a stranger's frame was refused for **demand** and then relayed to the creating
  agent on the very next line, correctly stamped by the bridge with the stranger's own identity — so
  it reached every handler the creator had registered, looking like a genuine subscriber. The half
  that was refused was invisible; the half that was not was the one anybody could see. `broadcast`
  on an agent-created channel had no holder check at all.
  Now one gate at the top of `Route`, covering all four frame types: only a channel's **creator**
  (streaming outward) or one of its **holders** may send on it. That brings the socket plane into
  line with the container leg, which has always refused an event naming a non-creating agent. The
  refusal is silent by necessity rather than choice — every PrivateChannel exchange is "Request
  only", so there is no frame to refuse on — and is logged bridge-side. `SetDemand`'s own guard
  stays as defence in depth, since the container leg also reaches it and an invariant that holds
  only because one caller remembers is not an invariant.
  The general lesson, recorded in ARCHITECTURE: **an authorisation check belongs at the boundary the
  frame crosses, not inside whichever effect happened to be written first** — the effects multiply
  and only the first stays guarded.
  422 xunit + 0 skipped (was 417) / 251 vitest, 0 warnings, typecheck clean. **Mutation-checked:**
  removing the gate turns exactly the new 4-row Theory red (one row per frame type, because the leak
  was one unguarded call shared by all four paths). A companion test pins the regression the gate
  could plausibly have caused — a creator is *not* one of its own holders, so a "holders only" gate
  would have silently stopped every agent-created stream at its source.
  **Live under real sockets:** a third agent (`interloper`) handed a real channel id subscribes and
  the creating agent's producer never sees its demand edge — exactly one `listen` reaches it, the
  genuine holder's — and the stranger receives no data, with the holder's own copy as the barrier.
  The bridge log carries the refusal, which is what proves the frame reached the bridge rather than
  being no-opped client-side. 30 `fdc3-agent` + 103 `kernel` green, the channel-arm stream test
  among them. Docs: FDC3-WIRE-SPEC §3.4 (the claim is now precise *and* true), FDC3-COVERAGE,
  CAPABILITIES, ARCHITECTURE.
- [x] **Silence replaced by an answer where the spec defines a response; duplicate `requestUuid`
  suppressed** (done 2026-07-30, live-verified). Two items, closed together because they are the same
  mistake from two ends — treating "we do not do that" as a reason to say nothing — and because both
  had been parked on the belief that they needed an error literal FDC3 does not have.
  **The unimplemented exchanges.** The distinction that resolves it is not *implemented vs not* but
  what the exchange promises: `broadcast` and the two `PrivateChannel` event messages are **Request
  only**, so dropping them is conformant and they still are dropped. `open`, `findInstances` and
  `getAppMetadata` are **Request/Response** — a caller waits, and silence is not merely slow but
  undiagnosable, being byte-identical to an overloaded bridge. They now answer
  `ResolveError.ResolverUnavailable`, which works for all three only because that member sits in
  **both** `OpenError` and `ResolveError` (each exchange's error payload verified against
  `schemas/api/*Response.schema.json`). Not building them stays right and is a scope decision, not a
  gap: a `findIntent` candidate **is** an `AppMetadata` and carries `instanceId` when running, and
  `open` launches without an intent. Recorded deviation: a client cannot tell "never implemented"
  from a genuine refusal or a quota rejection.
  **The duplicate id.** The premise that this was blocked turned out to be wrong, and the spec is
  what showed it: retention is bounded at *"until the request is fully resolved"* (`:788`),
  uniqueness is the **sender's** SHOULD (`:743`), and the only invalidity rule is about **omission**
  (`:745`), never repetition. Together they describe suppressing a repeat while the first is in
  flight and **saying nothing** — the first request is still running under that id and answers on
  it. One id, one answer; no literal needed. `AgentRequestLedger` is per session and needs no size
  bound of its own, since ids are recorded only after quota admission. A repeat after resolution is
  a fresh request, pinned by its own test so a later widening into a replay cache cannot happen
  quietly.
  417 xunit and — for the first time — **0 skipped**: `A_repeated_agent_requestUuid_is_not_dispatched_twice`
  is un-skipped and rewritten so its duplicate arrives *in flight*, since the version written against
  the old assumption fired after resolution. 250 vitest + 18 skipped, 0 warnings.
  **Mutation-checked:** disabling either control turns exactly the four new assertions red, while the
  two that assert unchanged behaviour (Request-only silence, reuse-after-resolution) stay green.
  **Live against a real bridge** over a real socket: all three exchanges answered
  `ResolverUnavailable` with this bridge as the sole `errorSource`, `broadcastRequest` stayed silent,
  a reused id produced exactly one answer, and the log shows both controls firing. 29 `fdc3-agent` +
  103 `kernel` green alongside. Docs: FDC3-WIRE-SPEC (§5.2 fourth ambiguity, §5.9 rewritten, §7 split
  into refused vs dropped), FDC3-COVERAGE, CAPABILITIES, PRODUCTION-READINESS (both gaps closed, plus
  a new entry on **request-id correlation being per-process** — the first thing a hosted or scaled-out
  bridge would have to move, since a fan-out spans sockets so sticky sessions are necessary but not
  sufficient), ARCHITECTURE "Silence is only an answer where the spec defines no response".
- [x] **`meta.destination` is the routing key, and the single-destination branch is implemented**
  (done 2026-07-30, live-verified). The spec decides between the bridge's two forwarding branches on
  one field (`agent-bridging/spec.md:887`) and we read neither — routing came from
  `payload.app.desktopAgent`, so only the `else` arm existed.
  It hid because the two fields agree for a conformant raise (`:531` makes the sender copy `app` into
  `meta.destination`) **and because our own reference agent never sent the field**, which made it
  structurally unable to detect a bridge that ignored it. That is fixed too, and it is the same move
  as the earlier `.strict()` one: an implementation that only ever sends the redundant copy is not
  evidence about the field that matters. `packages/fdc3-agent` now sets `meta.destination` on a
  targeted raise and takes an optional `desktopAgent` on `findIntent`/`findIntentsByContext`.
  **Discovery is where the branches genuinely part company** — those payloads have no `app` member,
  so `destination` is the only way to say "ask just this agent", and fanning such a request out
  returns candidates from agents the caller excluded while spending the caller's budget on them.
  `RouteDiscovery` resolves a destination into one of three things: the container's registry alone
  (the container is an addressable agent), one named peer alone, or a refusal
  (`ResolveError.DesktopAgentNotFound` — the literal a pre-targeted raise already answers for the
  same fact) rather than a silent widening back to a fan-out. A destination naming an app but no
  agent reads as **absent** and is answered locally, which is the reading the spec gives its sender.
  The single-destination branch deliberately applies **no source exclusion**: that clause exists only
  in the `else` arm, so an agent naming itself is asked — useless, harmless, and refusing it would
  need an error member the closed 24-member vocabulary does not have.
  411 xunit + 1 skipped (was 405) / 250 vitest + 18 skipped, 0 warnings, typecheck clean. Five of the
  six new C# tests are **mutation-checked** — stubbing the destination read to null turns exactly
  those red; the sixth asserts the unchanged local-fallback behaviour on purpose, so it stays green.
  **Live against a real bridge:** 29 `fdc3-agent` (incl. all live) + 103 `kernel` green, with a new
  two-agent case where a **third** agent fronting the same intent is what makes the targeted answer
  evidence rather than a coincidence — untargeted returns both agents' apps, targeted returns only
  the named one, and an unconnected name is refused. Docs: FDC3-WIRE-SPEC (§2.2, §3.1, §3.2, §3.3
  routing table, the error table, and the deviation row deleted from §7), FDC3-COVERAGE, CAPABILITIES,
  FLOWS (the fan-out diagram now shows both branches), ARCHITECTURE "The routing key is
  `meta.destination`, and the fan-out is only the `else` arm".
- [x] **A capabilities doc: what each component provides** (done 2026-07-29).
  `docs/CAPABILITIES.md` — 28 entries across the seven .NET assemblies, the TS packages (finer
  than one per package, because that is where their distinct owners actually sit) and the four
  demo apps, plus a "where a thing lives" index covering 33 of the most-searched concepts. Every entry
  has the same five parts, and the last three are the point: **refuses** names the condition and
  exactly what the caller observes (with silent refusals marked as silent — the hardest behaviour
  to find in code and the most expensive to rediscover in an incident), **does not own** points at
  the component that does, and **gaps** carries the honest limitations in place rather than in a
  footnote. The TS entries name each wire shape's C# twin, since "who owns this shape" has two
  correct answers. Discoverable from README's Layout and ARCHITECTURE's Projects; CLAUDE.md now
  requires the affected entry to move with any change to a component's surface or boundaries.
  **Writing it found seven stale doc claims**, all fixed in the same commit: ARCHITECTURE
  documented an app registration API (`registerCapabilities`, a bulk manifest with `inputSchema`/
  `binding` fields) that does not exist — the real surface is one call per capability with
  `input`/`output`, and the binding is derived, not written; ARCHITECTURE claimed "bulk and single
  registration are both supported" where there is one message and a debounce window; ARCHITECTURE
  attributed remote-app isolation to an `ext:<agent>/<appId>` prefix that no production path calls
  (the isolation is real but structural — bridging has no `addIntentListener`, so remote apps are
  never registered at all); the Stage 5 decisions block said the opposite of that same fact and
  described standard-context validation as decided when it is still an open item; the
  PRODUCTION-READINESS recap still listed per-agent quotas as missing; and ARCHITECTURE/README
  both undersold `Fdc3.Core` as "spec-shaped types, frame codec, connection registry".
- [x] **A `required`-member payload throws instead of answering `MalformedMessage`** (found
  2026-07-28 by batch 4c, fixed the same day). `System.Text.Json` returns null for a JSON `null`
  but **throws** for a missing `required` member, so every `payload is null` guard on this wire
  looked like coverage while missing the only malformation that matters. On the request side the
  throw unwound through `DeliverAsync` and killed the socket, so an agent that omitted a required
  member got a dead connection instead of the `BridgingError.MalformedMessage` that
  `agent-bridging/spec.md:861` makes a MUST — a conformance failure in the very branch written to
  answer someone else's.
  The fix is one defensive bind, `Fdc3Json.TryBind`, sited next to the wire conventions so it is
  the default rather than a call-site precaution. `PeerIntentBroker.Binds` had already worked this
  out privately in batch 4b; that local copy now delegates, and the **six** other raw
  `Deserialize` calls that had the same bug are converted — three request binds in
  `IntentRequestRouter`, two fan-out collation callbacks, and four in `RemoteIntentGateway` (the
  container-origin path, where an unbindable peer answer could fail a fan-out that had other
  peers' good answers in hand). Only `JsonException` is caught: that is a verdict about the peer,
  and anything else is a fault in us.
  314 xunit + 1 skipped (was 311), 0 warnings. Mutation-checked — disabling the catch turns six
  tests red, including the two pre-existing response-direction conformance tests that now route
  through the shared helper. New `IntentFanoutTests` Theory covers all three request types (the
  bug was identical in each, so a fix applied to the noticed one would have left the others) and
  asserts the socket stays usable afterwards. Docs: FDC3-COVERAGE.

## FDC3 conformance hardening (added 2026-07-30, after the wire-doc audit)

**Read this framing first — it decides whether these are urgent.** `docs/FDC3-WIRE-SPEC.md` is
**publishable as it stands**: every claim in it was checked against the vendored spec (36/36 quotes
verbatim, 12/12 limits, exchange types, request *and* response schemas, all anchors), and the one
real violation the audit found — the raise's `meta.source`/`meta.destination` — is fixed and
enforced. Nothing below blocks handing the doc to an integrating team.

What the audit actually exposed is narrower and more interesting: **our conformance is reviewed,
not mechanical.** The raise-meta bug existed because a schema said `required`, our C# record did not
model it, and nothing in the build compared the two. That is a *class*, and the fix so far closed
one instance of it by hand. These items close the class.

Two facts to save the next session time, because both are counter-intuitive and both were checked:
`DesktopAgentImplementationMetadata` (what rides `allAgents`) requires `desktopAgent` and **not**
`appMetadata`, and is `additionalProperties: false` over five members — our
`DesktopAgentImplementationMetadata.From` correctly *projects* rather than echoing, so an agent
sending extra members cannot make our frame non-conformant. Do not "fix" either; they are right.

- [x] **Browser-hosted Desktop Agents, and the origin allowlist they force** (done 2026-07-31,
  live-verified). Dene's scenario: a rich web portal hosting its own JavaScript Desktop Agent and
  fronting the child apps it frames — so the connecting peer is a browser page, not a desktop
  process. The standard never contemplates this and loopback stops containing it. Both halves were
  **measured rather than recalled**: `ws://localhost` is a potentially-trustworthy origin, so from
  `https://example.com` a socket to `/fdc3` connects and receives `hello` with no mixed-content
  block; and a WebSocket handshake ignores CORS, so before this change any page the user visited
  could have completed the connection protocol and raised intents across their desk.
  Delivered: `Fdc3:AllowedOrigins` + `OriginPolicy` (`Fdc3.Core`, a pure function so the
  interesting cases are unit-testable), applied in `Fdc3ProtocolSurface` **before the upgrade** so a
  refusal is a readable `403` rather than an opaque socket close, logged with the origin named.
  **The design turns on an asymmetry Dene specified: absence of the `Origin` header admits
  unconditionally**, because browsers always send it and native agents never do — enabling the
  allowlist therefore costs no local desk its connection. That is also why it is scoping and not
  authorisation (a native process can simply omit the header); the boundary remains JWT auth.
  Deliberately not ASP.NET's `WebSocketOptions.AllowedOrigins`, which is Kestrel-wide and would
  have applied the FDC3 policy to the dev bus on `/bus`. No wildcards, and matching is whole-origin
  so `https://portal.example.com` cannot admit `https://portal.example.com.attacker.test`.
  **Found while proving the above, and worse than the feature:** every `hello` this bridge had ever
  sent advertised `supportedFDC3Versions: ["2.2","2.2"]`, contradicting `docs/FDC3-WIRE-SPEC.md`.
  `Fdc3BridgeOptions` carried an in-code default that appsettings.json also configured, and
  `ConfigurationBinder` **appends** to a pre-populated collection rather than replacing it — so
  configuring `["2.1"]` would have emitted `["2.2","2.1"]`, a value no operator asked for and none
  could remove. Every unit suite missed it because they construct the record directly and never
  bind configuration; it took a live capture from a browser to see it. Fixed by making
  configuration the single source of truth, with `MinLength(1)` + `ValidateOnStart` turning a
  missing key into a startup failure. *The lesson worth keeping: the doc's `hello` example was
  hand-written rather than captured, and a captured one would have caught this years earlier.*
  449 xunit (+9) / 250 vitest, 0-warning build. Live: allowlist configured, a real browser at
  `https://example.com` refused (`403`, warning logged naming the origin), a node client sending no
  `Origin` connected, and one sending the allowed origin connected — all three against the running
  bridge, with `/readyz` reporting the policy in force. Docs: FDC3-WIRE-SPEC (new
  "If your Desktop Agent lives in a browser page" under 1.1, failure variant (g), `allowedOrigins`
  in the readiness section), FDC3-COVERAGE (new ➕ "local addition" status), CAPABILITIES,
  ARCHITECTURE ("A Desktop Agent need not be a desktop process").
- [x] **The wire doc's examples are now captured, not written** (done 2026-07-31). The
  `["2.2","2.2"]` defect above was not a one-off: it survived because an example *claiming* to be
  "exact bytes as the bridge sends them" had been typed by hand, and the doc's audit compared this
  document against the **standard** rather than against the **process**. That is the same class as
  the raise-meta bug — a claim nothing in the build could falsify.
  Delivered: `scripts/capture-wire-examples.mjs` (`npm run capture:wire`), which drives a running
  bridge with two raw-socket agents and the real fx-trader desk, and writes every frame in both
  directions to `docs/wire-capture.json`. Two agents because a whole class of frames only exists
  with an audience — the arrival/departure broadcasts, and the fan-out where the **bridge** is the
  asker. `-- --check` re-reads FDC3-WIRE-SPEC.md, extracts every JSON example and fails if one shows
  a member the bridge never sent; it compares key paths against the best-matching captured frame,
  because one type carries either arm of a union and a success example measured against an error
  capture disagrees about everything while both are correct.
  **Two more inventions found, both reader-visible:** a `demo.fx.orderAck` result context no desk
  ever sends (the demo's `CreateFxOrder` is approval-gated, so the real answer is a
  `platform.deferredResult` naming a pending ticket — now the captured example, with a note that
  the payload shape is the app's and only the envelope is fixed); and the timestamp precision,
  documented as **exactly seven** fractional digits when trailing zeros are trimmed, so ~1 frame in
  8 carries six and a client pinning `\.\d{7}` fails intermittently in a way that looks like a
  bridge fault.
  The doc gained a **Provenance** section stating which examples are verbatim captures and which are
  composites staging something one run cannot produce (5.4 shows two agents failing two ways); both
  kinds are structurally checked, so a composite may name agents that never existed but cannot
  invent a field. Capturing also had to be made honest about itself: the harness flushes its capture
  on failure (an unhandled rejection was killing the process and leaving a stale file that read as a
  successful run) and warns when a raise captured `IntentHandlerRejected` because the desk was left
  dirty by the previous run.
  *Standing rule: run `npm run capture:wire -- --check` after changing anything on the wire.*
- [x] **Validate inbound bridging frames against the vendored schemas, not just against our
  records.** (done 2026-09-06 as a **warn-only report**, resolution at the end of this item.) Today `Fdc3Json.TryBind<T>` is the whole check: it catches a missing member that our
  record marks `required` and a type mismatch, and it catches nothing else. It cannot catch a member
  the schema forbids (`additionalProperties: false` appears throughout, and unknown members are
  silently ignored by `System.Text.Json`), a constraint we did not model, or — the raise-meta case —
  a `required` our record simply got wrong. `spec.md:861` makes validating *"all messages that flow
  to and from Desktop Agents"* a MUST, so this is conformance, not belt-and-braces.
  **The machinery already exists and is the model to copy:** `ContextSchemaCatalog`
  (`Fdc3.Core/Protocol/`) embeds the vendored *context* schemas as assembly resources, resolves
  `$ref` through a private registry whose fetcher refuses the network, and is built eagerly at
  `AddFdc3Surface` so a missing schema kills the process at startup rather than degrading to no
  validation per message. Do the same for `schemas/bridging/*.schema.json`.
  Three things to decide rather than assume: (1) whether a schema failure is `MalformedMessage` for
  every message type or whether the connection steps close the socket as they do now (the
  pre-`Active` asymmetry in FDC3-WIRE-SPEC §5.3 is deliberate and must survive); (2) the cost — a
  schema evaluation per inbound frame, on the receive loop, needs measuring against
  `PeerRequestTimeoutMs`; (3) the `$ref`s reach `../api/*.schema.json`, so the embedded set is
  larger than the bridging directory alone. Definition of done: a frame that violates any bridging
  schema is refused with the same literal the hand-written checks use today, every existing test
  still passes unchanged (they send conformant frames), and at least one test proves a
  previously-accepted malformation is now refused.
  **Resolution.** The machinery landed in full — `Fdc3.Core.csproj` embeds all three schema
  directories as one set (`Fdc3SpecSchemas.Embedded`, keyed `directory/file` because two directories
  each have a `common.schema.json`), `Fdc3SchemaDialect` rewrites the three draft-07 constructs
  JsonSchema.Net cannot honour, `BridgingSchemaCatalog` maps every `type` to its schema in BOTH
  directions and is built eagerly at `AddFdc3Surface` — and the three decisions were taken as: (1)
  **no refusal yet.** `Fdc3:InboundSchemaCheck` is `warn` (default) or `off`; a violation is logged
  with agent, type and the first violations, and counted on
  `mcpbridge.fdc3.inbound.schema_violations` by type (`unknown` for an undefined type, so a scanner
  cannot mint series). The hand-written binds remain the refusal gate, so the pre-`Active` close
  asymmetry is untouched. (2) **Cost:** measured at ≈180 µs per frame (Debug build, this machine) —
  enough that evaluating on the receive loop tipped the host-level outbound-bound test, whose burst
  could no longer outrun a pump. So the evaluation runs OFF the loop: `InboundSchemaReporter` takes a
  clone (microseconds) onto a bounded, drop-oldest queue and one consumer evaluates and logs, with
  any dropped reports counted on the next warning. The receive loop's cost is unchanged by the
  posture. (3) The `$ref`
  reach is settled by embedding all of `bridging/`, `api/` and `context/`. `InboundSchemaCheckTests`
  proves a violation is counted and the frame's outcome unchanged. The DoD's "refused with the same
  literal" is therefore NOT met and is now its own item:
- [x] **`Fdc3:InboundSchemaCheck=refuse`.** (done 2026-09-06.) `SchemaRefusals` builds the
  `MalformedMessage` refusal on the exchange's own response type for the six Request/Response
  exchanges; `AgentSessionRegistry.RefuseAsync` takes the verdict synchronously (the ≈200 µs is the
  posture's price) and: answers a request that has a `requestUuid` — on the exchange's response
  type, or for a Request-only exchange on the generic `bridgeErrorResponse` typed as the request,
  which is spec.md's explicit instruction for exactly that case (the first draft dropped those and
  called it the spec's silence; the review quoted the sentence that says otherwise); drops uuid-less
  requests; closes on a schema-invalid `handshake` exactly as an
  unbindable one; and passes responses through to the waiter that asked, which already applies
  bind-or-`MalformedMessage` — refusing them at the registry would only turn a named verdict into
  a silent timeout. `InboundSchemaCheckTests` covers each consequence with a malformation only the
  schema can see (a stray member the binds ignore), so the tests prove the gate and not the bind.
  Default stays `warn`; the forward-compatibility decision is now the deployment's, stated in the
  option's docs and FDC3-WIRE-SPEC §5.3's table.
  **Second live finding of the warn check (2026-09-06, while wiring the live suites into CI):** the
  reference TypeScript agent's provider-mode error responses carried `meta.errorDetails`, which
  `agentErrorResponse.schema.json` closes against (its meta is `AgentResponseMeta`: three members,
  `additionalProperties: false`) — the member belongs to the bridge's error response, paired with
  `errorSources`. Fixed in `agent.ts`; the bridge's log detail now falls back to `payload.error`,
  the only word a conforming peer gets; the one C# fixture that sent the member is conformant too.
  The "independent second implementation" had the bridge's own shape in its head, and only a
  schema said so.
- [x] **Validate our OUTBOUND frames against the vendored schemas, in tests.** (done 2026-09-06)
  Not one test per frame type but every frame of every test: `FakeAgentChannel` evaluates each send
  against the bridge-direction schema for its `type` (`BridgingSchemas` in `TestHelpers.cs`, loaded
  from `spec/` on disk through the production `SpecSchemaSet`), and a type with no such schema is a
  violation. `OutboundFrameSchemaTests` covers the map's integrity, the unsupported-exchange refusal
  (the one builder no `Fdc3.Core.Tests` scenario drives over a socket), the stray-`type` mutation and a
  non-date-time timestamp. **It found four defects on day one**, all fixed in the same commit: forwarded
  `meta.source` replaced the origin's app identity with an agent-only stamp (spec.md:537 says augment);
  forwarded `raiseIntentRequest` omitted the `meta.destination` its base schema requires; a
  destination-routed raise forwarded `payload.app` without the `desktopAgent` that `AppDestination`
  requires; and channels a remote handler created were recorded by agent only, so every
  `PrivateChannel.*` frame attributed to the creator lacked the `AppRequestSource` app identity. The
  container-origin direction needed `source` on `fdc3.remote.findIntent`/`findIntentsByContext`
  (TS+C#, golden parity, kernel sends it) to be conformant on the socket.
  **Gotchas for the inbound item below, learnt here:** JsonSchema.Net 9 evaluates every document under
  2020-12 rules regardless of `$schema: draft-07`, and three vendored constructs then reject conformant
  frames — `unevaluatedProperties` (not a draft-07 keyword; evaluated, it makes the schema's own
  `allOf [DesktopAgentIdentifier, AppIdentifier]` unsatisfiable), `oneOf` unions with overlapping
  branches (`ErrorMessages`, `BridgeParticipantIdentifier`), and the tuple-form `items: [S]` on
  `BridgeResponseSources`, which the library refuses to build at all. `BridgingSchemas.Normalise`
  rewrites all three at load, with a test pinning that each is still present in the raw text. An
  inbound validator must do the same or it will refuse the spec's own examples.
  **Capture refreshed live (2026-09-06)** against the dev bridge and a browser desk; `capture:wire
  --check` passes. The raw capture agent sends discovery requests with no `meta.source`, so the
  forwarded frames there still show the agent-only stamp — legal on `findIntent`. The same run was
  the warn-only inbound check's first live outing, and it found the harness's own raise sending an
  agent-only `meta.destination` where the raise schema wants `AppDestination` (`appId` +
  `desktopAgent`); the harness, the wire doc's raise table and its request example were all
  corrected. The first thing the check found in the wild was our own fixture — which is the point.
  **One flake introduced and removed in the same session, recorded because the shape recurs:** the
  first frame any test sent paid for loading ~150 schema files and resolving their `$ref` graph,
  inside a send pump and under the set's lock, while every other class's pump queued behind it — on a
  cold run that outlived a `WaitForSendsAsync` budget in a queue-bound test that never mentions
  schemas. `BridgingSchemas.WarmUp` is a module initializer now, so the cost is paid at assembly load
  where no timer runs. Anything else that lazily builds something expensive on a pump thread will
  flake the same way. A second, older member of the family was fixed on the same day: the two
  refusal tests (strict duplicate-name policy, auth-required-with-no-verifier) asserted that the
  `authenticationFailed` frame arrives before the close while running with the suite's zero drain
  budget — under which teardown cancels the pump immediately and the frame's escape is a race.
  They now set `DrainTimeoutMs`, which against a reading channel returns as soon as the pump has
  flushed and never touches the fake clock. The rule: a test that asserts a frame beats a close
  needs a drain budget, because the drain IS that promise.
  **And CI's two-core Linux runner found two more on its first run** (PR #59): (a) every
  blocked-channel test assumed the pump had already parked in `hello` when the handshake arrived;
  on a slow box it had not, so `hello` still sat in the depth-1 queue, the announcement was refused
  as overflow, and every count was off by one — `FakeAgentChannel.WaitForParkAsync` now makes the
  precondition explicit, and the queue filler is a conformant `hello` rather than a `noop` the
  schema check rightly refuses when it reaches the wire; (b) `SlowConsumerTests` reached the
  outbound bound only by out-producing a pump that TestServer's backpressure-free socket never
  slows (measured: 40 KB frames 5 ms apart, zero drops), which a two-core runner loses — so
  `IAgentChannelFactory` is now a seam and the test parks the wedged agent's channel for real.
  Both are the same lesson: a test that relies on "the background task got there first" is a
  test of the scheduler, not of the code.
  **A third, found by CI on the diagrams PR** (2026-09-06):
  `A_slow_consumer_hitting_the_queue_bound_is_degraded_then_closed` connects six healthy agents
  against `OutboundQueueDepth = 4` and awaited only each NEWCOMER's two frames — but every join
  fans out to everyone, so by the seventh join an agent that joined early held six undrained
  broadcasts against a bound of four, degraded, and failed the isolation assertion describing a
  leak that never happened. It now waits for every connected healthy channel to take delivery of
  each join's announcement, which is the last frame that iteration produces and therefore an
  emptiness barrier. **The reproduction recipe is the durable part** — see CLAUDE.md's gotchas:
  pinning the test process to one core reproduced it 5 times in 6, and the fix then passed 8 of 8.
  Guessing at these from a green multi-core run is what let three of them ship.
- [x] **Decide whether to enforce `additionalProperties: false` inbound, and record the answer.**
  (decided 2026-09-06: **reported, not enforced** — every inbound violation, closed-payload or
  otherwise, is logged and counted under `Fdc3:InboundSchemaCheck=warn`, and refusal is the item
  above. Recorded in FDC3-COVERAGE as "permissive on purpose, and visible".)
  Falls out of the first item and is a genuine judgement call rather than a bug: strictly, a frame
  carrying an undeclared member is malformed and MUST be refused; pragmatically, refusing unknown
  members makes this bridge brittle against agents built for a later FDC3 revision. The standard
  gives no forward-compatibility guidance for bridging. Whatever is chosen, it belongs in
  FDC3-COVERAGE as a stated posture — right now we are permissive **by omission**, which is the
  worst version of either answer.
- [x] **Precision: `findInstances` is "Request Response (collated) *or* (single)".** (closed
  2026-09-06) Its ref page offers both. Checked every in-repo mention: ARCHITECTURE, CAPABILITIES,
  FDC3-COVERAGE and PRODUCTION-READINESS all say "Request/Response" without the qualifier, so
  nothing misclassifies it and nothing needed changing.
- [x] **Close code `1000`: the claim was fixed rather than the capture** (closed 2026-09-09). The
  item existed because `docs/FDC3-WIRE-SPEC.md` told app teams every numeral and reason in its
  close-code table came from a real close frame, and `1000` alone had not been hand-captured —
  provoking it needs a *graceful* stop of a detached bridge, and killing one yields `1006`, a
  different row. Chasing the capture would have bought nothing the code did not already prove, so
  the table now says what each row's evidence actually is, and `ShutdownTests` was extended to make
  that honest: it already asserted the bridge's own drain (`bridge shutting down`), and now also
  asserts the agent-initiated half (`bye`) — an agent that closes its own half is answered with a
  normal closure and a reason rather than left to time out. `FakeAgent` grew `CloseOutputAsync`,
  and its receive loop now continues in `CloseSent` so a half-closed socket can still read the
  bridge's answering frame; without that the polite departure was unobservable.

### Open, still

*Conformance gaps first, ordered by how much a consuming client would care; most were found by
writing `docs/FDC3-WIRE-SPEC.md` against the code — a client's-eye read of our own behaviour.*

*Picking this up cold: read `CLAUDE.md` (house rules and the live-verification recipe), then
`docs/CAPABILITIES.md` to find who owns what. What is left below is smaller than what has been
closed: no item still needs a decision about the FDC3 error vocabulary — the two that did were
resolved by reading the spec rather than by choosing a literal, and that is worth imitating. The
first item is the largest genuinely-decided piece of work. Note the standing discipline: a claim
about the container is not proven by unit tests, so anything touching intent delivery, `getResult()`
or channels needs the live OpenFin run.*

*If you are here to work on FDC3 conformance specifically, start at
[FDC3 conformance hardening](#fdc3-conformance-hardening-added-2026-07-30-after-the-wire-doc-audit)
above rather than in this list, and read its framing paragraph before deciding anything is urgent —
the wire doc ships as it stands, and those items are about making conformance mechanical rather
than about closing known gaps. Three habits from the sessions that produced them, in order of how
much time they saved: **quote the vendored spec, never recall it** (every claim in FDC3-WIRE-SPEC
is a verbatim quote for this reason); **check the premise before accepting that an item is
blocked** — two items sat open for batches on error-vocabulary decisions that reading the spec
dissolved; and **mutation-check every new test**, because several of these fixes were in code paths
where nothing failed when the guard was removed.*

- [x] **`e2e.live.test.ts`'s `NoAppsFound` assertion is fragile against any concurrently connected
  agent.** (fixed 2026-09-06: the widened-result-type test now asserts "no candidates" in either
  shape the bridge's rule can produce — the `NoAppsFound` rejection when nobody else is connected,
  or a success with an empty `apps` when another agent became an `errorSource`. The raise-side
  `NoAppsFound` at line 140 is targeted at the container and never fans out, so it stays literal.) Noticed while live-verifying the result-channel keying, and recorded rather than fixed
  because it is a different test's design. The bridge answers `NoAppsFound` only when there are **no
  candidates AND no failed peers**; any other connected agent that does not answer a fan-out becomes
  an `errorSource`, which turns the same request into a success-with-empty-apps. The reference agent
  in **client mode ignores forwarded requests entirely** (`agent.ts`, the `else if (type &&
  this.opts.provides)` branch), so every client-mode agent connected by a concurrently running test
  file is exactly such a peer. It passes today — verified stable across four consecutive runs with
  the new four-agent test present — but it passes because of timing, not because of a barrier. Fix
  by asserting on what makes the claim (no candidates for that intent) rather than on a literal that
  encodes an assumption about the rest of the desktop.
- [x] **Cosmetic: an orphaned doc-comment block in `AgentSession.cs`.** (fixed 2026-09-06)
  `DemoteOnRefusal`'s `<summary>` sat immediately above `TryRecoverDrainedQueue`'s; it now sits on
  its own member.

- [x] **A production-grade integration spec for the localhost FDC3 API** (done 2026-07-30).
  `docs/FDC3-WIRE-SPEC.md` — 2100 lines, 8 Mermaid diagrams (6 sequence, a connection state
  diagram, an error/retry flowchart), for a team outside the container with no access to this repo.
  Written from the server's side: *this is what we serve and what we require*.
  It opens by correcting the likeliest wrong assumption — a WebSocket carrying bridging envelopes,
  not an HTTP API; the only HTTP is `/healthz`, `/readyz`, `/mcp` and `/fdc3`'s single `400` on a
  non-upgrade request — and quotes the `@experimental` status before anything else.
  The unhappy paths are the bulk, as asked: every literal the bridge emits with what provokes it,
  the closed 24-member union and why prose is never valid there, the **three ambiguities a client
  cannot branch on**, malformed frames split by what you actually observe (close vs error frame vs
  silence), partial fan-out with its per-agent verdicts, quota refusals with a backoff recipe, a
  15-row table of every timeout and limit with **who owns it** (marking which implement the
  standard's recommended 1500 ms / 3000 ms and which are purely local), and a section for what we
  do **not** send or implement — because a client built against the standard rather than against us
  will go looking.
  **Writing it against the code found a real conformance defect, fixed in the same commit.**
  `PrivateChannelBroadcastPayload` carried a serialized `type` alongside `channelId`/`context`, but
  that payload is closed with `"additionalProperties": false` — the discriminator belongs on the
  envelope. Every broadcast we emitted was one a strictly validating agent would reject. It survived
  because the golden test round-tripped *inbound* bytes and never asserted what we emit, and because
  the reference client's permissive `z.object` stripped the extra key rather than complaining. Both
  halves are fixed: the payload is exactly the two members the schema allows, pinned by a
  **serialising** test that is mutation-checked, and the reference client's schema is now `.strict()`
  so it is evidence rather than a launderer. Its two sibling payload records were always correct.
  Three consumer-visible deviations that had lived only in code comments are now documented:
  `meta.destination` is accepted and **ignored** (routing is from `payload.app.desktopAgent`), a
  frame-level malformation gets a **close** rather than `MalformedMessage` because no correlation
  exists yet, and an unimplemented message type gets **silence**.
  405 xunit + 1 skipped / 250 vitest + 18 skipped, 0 warnings, typecheck clean.
- [x] **The cold-run flake in the per-peer latency test** (found and fixed 2026-07-29). Not a
  timing fragility after all: the wait condition was **under-specified relative to the
  assertions**. It advanced the clock until the collated `FindIntentResponse` reached the asker,
  then asserted on the two per-peer latency measurements — which are recorded on a different path,
  released by the deadline in no guaranteed order. The test could proceed with the silent peer's
  measurement still in flight and read a one-entry dictionary. Invisible warm, open cold, so it
  failed once and passed on rerun; it cost two false alarms while verifying other work. Fixed by
  waiting on the facts asserted rather than a proxy for them — the rule `BridgeHost` already
  states — and verified across three cold builds, the condition that produced both failures.
- [x] **`npm run typecheck` passes in a clean tree** (done 2026-07-29). It reported errors on a
  clean checkout, so nobody could use it as a gate and a real new error would have hidden in the
  noise. `@types/node` was never a dependency, and installing it was not sufficient — the two
  packages needed `types: ["node"]`, which the compiler's own diagnostic had been suggesting.
  Those `node:fs`/`path`/`url` imports are load-bearing: they are how each package's FDC3 error
  vocabulary is pinned to the vendored schema at run time rather than to a transcription, so the
  fix supports the tests rather than narrowing them.

### Done 2026-07-29

- [x] **Let an intent binding declare its result type** (done 2026-07-29, live-verified). Optional
  `resultType` on the intent binding (TS zod + C# record, golden parity both ways), declared by
  apps, stamped on `AppMetadata`, and used for the `findIntent` filter — replacing the blanket
  "match nothing" that made result-typed discovery unable to see this container at all.
  The filter is ordinal string equality, and that is **sourced rather than assumed**: the prose
  never says "exact", so the rule comes from the spec's own conformance table
  (`api/conformance/Intents-Tests.md`), where app C is `cTestingIntent(testContextX) =>
  testContextZ` and the result-typed query expects "only C". The same table settles the harder
  half — app G shares an intent and declares no result type, and no result-typed query ever
  returns it, so "undeclared is excluded" has a source and not just an argument from caution.
  A binding may **not** declare a channel result type: refused at registration in both languages
  with a per-item ack error, because the `Channel` arm of `IntentResult` is unsupported here and
  `channel<X>` would be exactly the unverifiable claim this item exists to end. The spec's
  widening rule is deliberately not coded — with no such declaration able to exist it would be
  dead code behind an unfireable test.
  Hand-declared, not derived from the tool's `output` schema: a schema is a *shape*, a result type
  is a *name* from a shared vocabulary, and deriving one would invent a claim no app team made.
  A regression test pins the derivation as absent. Also closed a live MUST violation the change
  would have widened — the kernel forwarded `resultType` to the peer fan-out but ignored it for
  container apps, so a container app and an external agent gave different answers about the same
  desks. **Live:** two tools on one intent, one declaring `probe.out` and one declaring nothing —
  unfiltered returns both, `probe.out` returns only the declared one with the type stamped, a
  wrong type and a `channel<…>` query both return `NoAppsFound`.
- [x] **Standard-context per-type validation for a bridged raise** (done 2026-07-29,
  live-verified). `ContextSchemaCatalog` embeds the vendored standard context schemas straight
  from `spec/` as resources of `Fdc3.Core`, so there is no second copy and "deployed without its
  schemas" is unrepresentable; it is built eagerly at `AddFdc3Surface`, so a missing base schema
  or a duplicate `$id` kills the process at startup rather than silently degrading to no
  validation per raise. Two JsonSchema.Net facts made that non-trivial and are worth knowing: it
  resolves `$ref` at **build** time, and given a fetcher it will **download** an unresolved `$id`
  — and every `$id` here is a live `https://fdc3.finos.org` URL, so the catalog uses a private
  registry that resolves only out of the embedded set.
  The gate is a **floor**: `context.schema.json` sets `"additionalProperties": true` and the
  context spec says the standard types "define the minimum set of fields … but this can always be
  extended with custom fields", so extra fields pass; unknown types degrade to the base schema
  because the vocabulary is open by design. Applies to all three raise origins so a container app
  and an external agent get the same answer; for a container target both gates run, for different
  questions, distinguished in the log rather than on the wire (the spec has one member).
  **Found invalid `fdc3.instrument` fixtures throughout the repo** — `id` is required and we were
  sending `{ type, ticker }` — corrected in both live suites, the C# tests and the TS tests.
  **Live:** missing `id` refused naming the standard schema; valid passes; standard-context-plus-a-
  custom-field passes; unknown type passes; no `type` refused by the base rule.
- [x] **How a post-connection policy refusal is expressed on the wire** (done 2026-07-29). Carried
  as open on the premise that it "becomes decidable when attested-registration refusals are
  reachable"; checking that premise is what closed it — `UNAUTHORIZED` is reachable **today**,
  because in kernel topology every bridged raise enters through the kernel's ingress gate, which
  refuses with it. The answer stays `ResolveError.IntentDeliveryFailed`, now sourced: the
  near-misses are category errors, not close calls (the only admissible `AccessDenied` is
  `ChannelError`'s, scoped to `joinUserChannel`/`getOrCreateChannel`; `AgentError` is not in the
  closed union at all), and `IntentDeliveryFailed`'s "for example because it has not added an
  intent handler within a timeout" states the fact without fixing the cause. The deviation — a
  policy refusal is wire-indistinguishable from a genuine delivery failure — is now **asserted by
  a test**, so a change that made them differ surfaces rather than silently improving a recorded
  conformance claim.
- [x] **`McpBridge.Server` renamed to `Platform.Server`** (done 2026-07-29). The host mounts two
  surfaces through `IProtocolSurface` and names neither, so the old name described the composition
  root by one of the two things it composes; the new one completes the `Platform.Core` /
  `Platform.Hosting` / `Platform.Server` family. Mechanical: directories, csproj, slnx, namespaces,
  project references, npm scripts, `scripts/up.mjs`, every doc path. **Deliberately not renamed:**
  the `OpenFin.McpBridge` meter/ActivitySource and the `mcpbridge.*` instrument names — those are
  an observable contract (dashboards, alerts, collector config), so renaming them is a breaking
  change for someone downstream and a separate decision. Verified the renamed entry points
  actually run, not just that they compile.

## Production readiness (added 2026-07-26)

- [x] **`docs/PRODUCTION-READINESS.md` — the honest inventory** (created 2026-07-27; grows with the
  spike). Covers the known shortcuts (dev-open FDC3 auth, in-memory state, no TLS,
  co-hosted port, single-instance, observability gaps) plus the loud **fan-out vs. `addIntentListener`**
  entry (fix is a bridge-side cache, not a wire extension). Living doc — extend as new shortcuts land.
  Original instruction: rather
  than half-building production concerns, write down what is demo-grade and what a real
  deployment needs, and put a matching comment at each shortcut in the code so the two cannot
  drift. Covers the whole spike, not just FDC3. Known entries: dev-open FDC3 auth (JWT seam
  exists, unused); in-memory task/deferral/registry state that does not survive restart; no TLS
  story (loopback only); the co-hosted `/fdc3` port; single-instance assumptions throughout;
  secrets and the placeholder OpenFin licence key; metric tag cardinality. (Per-agent rate and
  in-flight quotas were on this list and are now implemented — batch 4c.)

## Architecture diagrams (added 2026-07-26)

Dene's observation: the repo has good *per-feature* sequence diagrams in FLOWS.md, but
nothing that shows the whole system at once — every process, every library, and which
concern each one owns — and nothing that goes below component level into how a request is
actually handled as it crosses the libraries.

- [x] **Diagram 1 — the whole system, all pieces.** (done 2026-09-06, [docs/DIAGRAMS.md](docs/DIAGRAMS.md):
  processes, libraries, the concern each owns in a table, and three kinds of line for the three
  kinds of boundary — loopback socket, platform bus, in-process.) One diagram (plus supporting prose)
  covering: **processes** (OpenFin container — kernel provider window, Interop Router, app
  windows; the .NET host; external MCP clients; and, once built, external FDC3 agents);
  **libraries on both sides** — .NET `Platform.Core` / `Mcp.Core` / `Platform.Server`, and
  the TypeScript packages, which no diagram currently covers at all (`@platform/interop`,
  `@platform/platform`, `@platform/kernel`, `@demo/fx-contracts`); **the concern each owns**
  (registry, resolution, dispatch, transports, protocol, projections, session lifecycle);
  and **the boundary types** — what is in-process, what crosses a process, what rides the
  IAB, what crosses a loopback socket. The boundary distinction is the part usually lost,
  and it is what makes the trust and liveness stories legible.
- [x] **Diagram 2 — how FDC3/interop concerns are mapped inside the container** (done 2026-07-28,
  [docs/DIAGRAMS.md](docs/DIAGRAMS.md)). Names the three vocabularies (native FDC3, bridged FDC3,
  our envelopes), colours who holds which, and marks the four translation boundaries: T1 the
  platform client's dual-wiring of one tool spec onto both planes, T2 the kernel broker (including
  3d's proxy listener and the `fdc3.remote.*` bus leg), T3 the bridged dialect stopping at
  `Fdc3.Core` by compiler-enforced assembly graph, T4 FDC3 → `Invocation` before anything goes
  inward. Includes the visual reading of "the satellite never speaks FDC3": no arrow from the .NET
  host reaches an app window or the native fabric. (Diagrams 1 and 3 followed on 2026-09-06;
  all three now live in that file.)
  Original spec: The
  container already speaks native FDC3 (Stages 4A/4B), and that mapping lives in several
  places without ever being drawn: the kernel's `interopOverride` broker
  (`handleFiredIntent` → `setIntentTarget`), the router's native raise binding, the platform
  client's dual-wiring of one intent-tool spec onto both a bus listener and a real
  `fdc3.addIntentListener`, and `NativeResourceBridge`'s PrivateChannel handover. Show which
  components own FDC3 vocabulary versus our envelope protocol, and exactly where the
  translation boundary sits — this is the visual answer to the standing "the satellite never
  speaks FDC3" rule and its directionality.
- [x] **Diagram 3 — request/response through library internals.** (done 2026-09-06,
  [docs/DIAGRAMS.md](docs/DIAGRAMS.md): 3a an MCP `tools/call`, 3b an FDC3 `raiseIntent`, both
  through resolver → dispatcher → ingress gate → router → app and back, with every validation gate
  and error mapping named by class; checked against the code, file by file.) FLOWS.md's sequences stop
  at component granularity (kernel → router → app). This one goes inside: frame codec →
  session registry → catalog/projection → `ProviderResolver` → `IInvocationDispatcher` →
  bus → `kernel.ingress` → router → app, and the return leg including where validation and
  error mapping happen. Both directions once the FDC3 surface is bidirectional.

Constraints: diagrams are **checked against the code, not drawn from memory** — the same
discipline as the spec-fidelity rule, since a diagram asserting a call path that does not
exist is the same class of error. And they must not draw unbuilt things as built: the
system diagram shows what exists (ARCHITECTURE.md/FLOWS.md), while FDC3 internals stay in
`docs/plans/fdc3-agent-bridge.md` until that surface lands, moving into FLOWS.md as part of
the batch that builds it.

## Stage 6: MCP 2026-07-28 adoption (opened 2026-09-06)

**Where we stand.** The bridge runs on SDK 2.3.0 and serves both eras on one endpoint
(Phase 1 done 2026-09-06, bar one human-driven session against Claude Code itself): a
2025-11-25 `initialize` client gets a session, a 2026-07-28
client is served statelessly per request — `HttpServerSessionMode.StatefulForInitializeClients`
"tracks a long-lived session for clients that use the `initialize` handshake and serves
clients using the `2026-07-28` or later protocol revision statelessly on the same
endpoint". The 2026-07-28 revision is vendored (44 files, blob-SHA verified). A modern
client also gets resource updates and change notifications through the
`subscriptions/listen` stream it holds open, and its `traceparent` parents the bridge's
tool-call span. The per-request log level is deliberately not built (Deprecated feature;
OpenTelemetry is the migration path); sampling and the logging channel are Deprecated and
served to sessions only. Phase 2 is complete; Phase 3 waits on the client population.

**Rules for this stage.** TDD: the assembled-host MCP suite goes red before any
production code moves, and `Mcp.Server` / `Mcp.Core` / `Platform.Core` change only behind
green. Every wire claim is quoted from `spec/mcp/2026-07-28/`. Docs ship with each phase
(SPEC-COVERAGE deltas table, FLOWS, README, CAPABILITIES entry). The orchestrator runs the
live e2e; implementation agents run unit suites only.

### Phase 0 — make the migration measurable
- [x] **Vendor the final 2026-07-28 spec** (2026-09-06): `spec/mcp/2026-07-28/` — the
  normative `schema.ts`/`schema.json`, the specification prose, and the extension pages
  the revision moved tasks and MCP Apps into (`docs/extensions/`). Per-type JSON examples
  deliberately excluded. MANIFEST records tag, commit and every blob SHA.
- [x] **Correct the stale "release candidate" callouts** (2026-09-06) in README,
  ARCHITECTURE (the callout and six per-feature migration notes), CLAUDE.md,
  SPEC-COVERAGE, CAPABILITIES, this file, and the seven source doc-comments at the seams
  (`McpSamplingBroker`, `ISamplingBroker`, `ITaskStore`, `McpElicitationGate`,
  `IInteractionGate`, `McpTaskStoreAdapter`, the surface wiring) — including withdrawing
  the two claims the final revision falsified (sampling and resource subscriptions as leaf
  changes). Comment-only in `dotnet/src`; no behaviour change.
- [x] **Assembled-host MCP conformance suite** (2026-09-06; 25 tests in `McpToolTests`,
  `McpResourceTests`, `McpInteractionTests` over a shared `McpHarness` — 71 in the server
  suite, 507 xunit overall; five guard tests mutation-checked against `src/`; run six times
  pinned to one core without a flake; no `dotnet/src` change) —
  `dotnet/tests/Platform.Server.Tests/Mcp*Tests.cs`: the SDK's own `McpClient` over
  streamable HTTP against the real composition root, a fake app seated on the in-process
  bus. Pins every ✅ row of SPEC-COVERAGE as a client-observable behaviour: list/call,
  argument validation before dispatch, outputSchema enforcement, resource links, the
  scalar-degrade rule, resources list/read/subscribe/updated/unsubscribe and session
  drop, templates + completions (the spec-fixed 100), the logging channel, elicitation
  pick/decline/no-capability, tasks (immediate value un-augmented; working → completed via
  `task.complete`; spoof ignored; cancel), sampling (handler reached; `NO_HANDLER` with no
  capable client), readiness session count. Mutation-checked where a guard is asserted.

### Phase 1 — SDK 2.2.0, hybrid mode, one handler shape
- [x] **Tag `v0.11-mcp-2025-11-25`** on `931087b` — the last complete single-revision
  state, tagged before the upgrade commit (the single-revision policy's tag-then-migrate
  rule).
- [x] **Upgrade** (2026-09-06) `ModelContextProtocol.AspNetCore` 1.4.1 → 2.2.0 plus
  `ModelContextProtocol.Extensions.Tasks` 2.2.0; `SessionMode =
  StatefulForInitializeClients`. Test-first: the Phase 0 suite on the 2.2.0 client pinned
  to 2025-11-25 went red on exactly the three task tests (no tasks bridge exists for
  sessions), green on the other 22 with no assertion changes; the three moved to the new
  2026-07-28 configuration (`McpModernEraTests`, 20 tests, 1 skipped as the Phase 2 red
  test). 523 xunit; six single-core runs clean; seven guards mutation-checked. A
  2026-07-28 request runs `RunSessionHandler` per request with no session id and is
  kept out of the session registry, the log forwarder and the coordinator (`/readyz`
  `mcpSessions` counts sessions only).
- [x] **Elicitation as MRTR** (2026-09-06), one handler shape for both eras: the gate
  answers from the retry's `inputResponses` when present, otherwise raises the neutral
  `InteractionRequiredException` (Platform.Core) that the call handler converts to the
  SDK's `InputRequiredException`; the SDK's backward-compatibility resolver serves
  2025-11-25 sessions from the same code. The capability is read from the session for
  `initialize` clients and from `_meta` client capabilities per request otherwise
  (`ClientCapabilities` is null for a 2026-07-28 request). **`requestState` is used**,
  contrary to the first draft of this item: a retry carries only the round it answers, so
  the answers gathered so far ride as plain-JSON state or a pick-then-consent call loops to
  the SDK's ten-round limit (measured). The picked id is never trusted from state — it is
  re-resolved against live candidates. The two-round flow (pick a closed desk → launch
  consent) is pinned in both eras (`Picking_a_closed_desk_…` in `McpModernEraTests` and
  `McpInteractionTests`, the test playing kernel by seeding `ILaunchDirectory`) and
  mutation-checked: dropping the carried state fails both.
- [x] **Review-driven fixes** (2026-09-06, reviewer pass over the diff): a `tasks/get` poll
  racing `tasks/update` could enumerate the pending-question set while it was pruned —
  one gate now guards the whole set; `ITaskStore.TokenFor` and the store's cancellation
  sources deleted (the SDK signals the handler's token; the store's contract is "never
  resurrect a settled task", which is what the suite proves); the inner provider order
  made ordinal like the outer; a session registry entry with no session id now throws
  rather than minting a phantom; a fabricated 2025-11-25-era quotation in a modern test
  replaced by the extension page's sentence.
- [x] **Tasks on `Extensions.Tasks`** (2026-09-06): the SDK's extension augments the
  dynamic call handler itself ("implemented as an alternate-result call-tool filter"), so
  `McpTaskExecutor` is gone; `McpTaskStoreAdapter` fronts the unchanged Core `ITaskStore`
  through the 2.x `IMcpTaskStore`; opt-in is `_meta` client capabilities
  `extensions["io.modelcontextprotocol/tasks"]` per request. No compatibility bridge: a
  2025-11-25 client's task-augmented call is an ordinary call and gets the immediate
  `PENDING_APPROVAL` synchronously. The handle carries `ttlMs` (= `Bridge:TaskRetentionMs`)
  and `pollIntervalMs` (new `Bridge:TaskPollIntervalMs`, default 1000, on `/readyz`) —
  the latter added test-first after the live run showed a handle without one.
- [x] **Result plumbing the revision requires** (2026-09-06): `ttlMs: 0` + `cacheScope`
  on `tools/list`, `resources/list`, `resources/templates/list` (`public`) and
  `resources/read` (`private`) — "A server **MAY** advertise `listChanged: true` **and**
  provide `ttlMs`"; `tools/list` sorted ordinally; the SEP-2106 `structuredContent` rule
  decided per era at `McpSurfaceMap.ToStructuredContent`; `resultType` is the SDK's.
- [x] **Live e2e, app-direct** (2026-09-06, orchestrator): a C# SDK 2.2.0 client on
  2026-07-28 (no session) — tools/list, `get-fx-quote`, schema refusal, `resources/read`,
  a task-augmented `create-fx-order` polled through `tasks/get` to `FILLED` after Approve
  on the real desk (fill visible in the desk's blotter), and an ambiguous order resolved
  by `input_required` → pick → retry; a TS SDK 1.20 client on 2025-11-25 (session) —
  list, quote, synchronous `PENDING_APPROVAL` with resource link, `fx://blotter`
  subscribe → `resources/updated` on approval, and the same ambiguous order resolved by
  `elicitation/create`. Both eras on one running bridge.
- [x] **Live e2e, kernel topology** (2026-09-06, scripted sonnet run in a worktree at
  `d2dc6e3`): both clients against the kernel bridge with kernel.html + router.html open
  and fx-sales closed-but-launchable. Proven: the two-round flow on both eras (pick
  fx-sales → "'fx-sales' isn't running. Launch it…?" → accept — `input_required` twice for
  the modern client, `elicitation/create` twice on the session), tools/list with the
  launchable annotation, quote, schema refusal, a task polled to `FILLED` after Approve
  on the real desk, blotter read, and the legacy `resources/subscribe` → two
  `resources/updated` on approval. **Not provable in the automated browser:** the launch
  itself — `window.open` from the router is popup-blocked without a user gesture and the
  block navigates the router's own tab (the CLAUDE.md gotcha, reproduced 3/3), so the
  QUOTED result from a freshly launched fx-sales needs a human click — supplied by hand on
  2026-09-08, next item but one. **New finding:** a
  task-augmented call that also needs elicitation gets a task handle that fails at once
  (error `-32600 "MRTR and tasks cannot be composed via [McpServerTool] yet"`) before any
  desk is raised — SDK 2.2.0 does not compose the two patterns — so in the kernel topology,
  where `create-fx-order` always has two candidates, a task call must name `targetAppId`.
  Pinned by `McpModernEraTests.A_task_augmented_call_that_would_need_the_human_is_refused_by_the_SDK_rather_than_hung`
  (goes red the day the SDK lifts it); recorded in CAPABILITIES gaps and SPEC-COVERAGE.
- [x] **Live e2e against Claude Code's v2 runtime itself** (2026-09-08, human-driven by
  Dene against the kernel bridge; `claude-code 2.1.260` added with
  `claude mcp add --transport http fx-desk http://localhost:7346/mcp`). What a real modern
  client does, none of which the scripted runs could tell us:
  - **It negotiates by `server/discover`** — the method appears in the bridge log before
    anything else, which is the era on the wire rather than inferred from a session count.
  - **It is served statelessly.** `mcpSessions` stayed 0 for the whole session.
  - **It opens a `subscriptions/listen` stream immediately on connect**, before being asked
    to do anything, and **re-opens it by itself after a bridge restart**.
  - **It subscribes to list changes only.** The bridge granted `tools=True resources=True
    uris=0`, so it is told when the tool and resource lists change and is **never** told
    when `fx://blotter` changes. It never becomes a listener on the desk's producer, and
    re-reads instead. The demand count is untouched by it.
  - **It does not declare the tasks extension.** `create-fx-order` came back as a
    synchronous `PENDING_APPROVAL` with the blotter resource link, not a task handle.
  - **It declines elicitation without rendering it.** The ambiguity pick was refused 3/3
    with nothing shown to the human. The bridge's side is correct throughout — the request
    goes out, a valid answer comes back, the decline produces a clean "no order placed" —
    but a human cannot answer it through this client today.
- [x] **Launch-on-intent, completed by a human** (2026-09-08, MCP Inspector on a
  2025-11-25 session, because the elicitation prompt had to be renderable): pick
  **fx-sales** (closed, launchable) → consent to launch → the Interop Router's
  `window.open` **succeeded unblocked** with pop-ups allowed for the router's own origin
  `http://localhost:5175`, so the manual launch card was never needed → the desk opened in
  a new tab, registered (1 tool, 1 resource) and answered the held call as
  `structuredContent` (an object, so the 2025-11-25 rule passes it through):
  `{"orderId":"RFQ-MTT6KY1Q","status":"QUOTED","deskMessage":"Sales desk quoted SELL
  500,000 USDJPY @ 157.257 (no approval needed).","rate":157.257}` — a desk that did not
  exist when the call was made, pricing the trade it was launched to handle. The dev-browser popup block and the router-tab hijack are artefacts of an
  automated browser with no user gesture, not of the design. Also observed, and the best
  single piece of evidence for the whole stage: `mcpSessions: 1` (Inspector) and
  `mcpListenStreams: 1` (Claude Code) **at the same moment on one endpoint** — both
  revisions served concurrently to two independent third-party clients.
- [x] **Defect: `--Telemetry:ConsoleTraces=true` printed nothing** (fixed 2026-09-08).
  **Cause:** ASP.NET opens an unsampled `Microsoft.AspNetCore.Hosting.HttpRequestIn` activity
  around every request, and the SDK's default `ParentBased(AlwaysOn)` sampler drops any child
  of an unsampled parent — so every `mcpbridge` span was created, marked not-recorded, and
  discarded before any exporter saw it. Metrics were untouched because a metric has no parent
  to inherit a verdict from, which is exactly why the two switches disagreed. **Fix:**
  `Program.cs` states a `ParentBasedSampler` whose local-parent-not-sampled arm is AlwaysOn (a
  hosting artefact does not veto our spans) while remote-parent-not-sampled stays AlwaysOff (an
  upstream `-00` is a decision, and is obeyed). **Why the unit suites were green throughout:** a
  test that supplies its own `ActivityListener` proves a span is *created*, never that anyone
  *receives* it. `dotnet/tests/Platform.Server.Tests/TelemetryTests.cs` closes that class of gap
  — an observer that samples `PropagationData` so it cannot mask the SDK's verdict, plus an
  assertion that the advertised console switch actually prints. Mutation-checked: restoring the
  default sampler fails both, and leaves the remote-opt-out test passing, which is the arm that
  proves the fix is a distinction rather than "always record". Docs updated: ARCHITECTURE
  ("The instruments live in the core"), PRODUCTION-READINESS, CAPABILITIES.
- [x] **Correct what the docs promise current clients** (2026-09-08). Three claims the
  session disproved: `docs/USING-WITH-CLAUDE.md` told the reader that Claude Code gets the
  task path and "the real fill handed back", and that current clients get live blotter
  updates; it and README both said Claude Code shows the elicitation prompt. All three are
  now written as what the bridge **offers** versus what a named client, at a stated
  version and date, **takes** — because on this revision the client decides, and the honest
  frame is measurement rather than capability.
- [x] **Why Claude Code declines the pick — answered, and it is not the schema**
  (2026-09-08). The **desktop app does not implement elicitation at all**: it answers in
  milliseconds with nothing rendered, a known gap tracked as
  [claude-code#56243](https://github.com/anthropics/claude-code/issues/56243), while the
  Claude Code **CLI** does render the same request (the capability landed there in 2.1.76).
  Our request was checked against the vendored schema and is the form the spec tells
  implementers to *prefer*: SEP-1330's titled single-select, with the labelled alternative
  explicitly deprecated and the only simpler form a bare list of ids. **Decision: change
  nothing about the shape.** Dropping the labels would lose "fx-sales (not running — will be
  launched)" and would fix nothing, because a client that implements no elicitation renders
  no schema. Not verified first-hand on the CLI: `claude -p` cannot authenticate as a
  subprocess in this environment, so the CLI half rests on Anthropic's own issue tracker and
  the MCP client-capability docs rather than a measurement here.
- [x] **Stop reporting a refusal as the user's decision** (2026-09-08). Fallout from the
  above, and the part that was ours. The protocol offers `accept`/`decline`/`cancel` with no
  "I could not ask", so a client that cannot render the prompt refuses like a person who
  said no — and the bridge was telling the caller "the user declined", which a human was
  shown as fact when they had never been asked. Both refusal messages now state only what
  the wire supports and carry a route that needs no human: the pick names its candidates and
  the `targetAppId` retry, the launch refusal offers opening the app or targeting a running
  one. Asserted in all four suites (`ToolCatalogElicitationTests`, and both eras of the
  assembled-host tests) as `DoesNotContain("the user declined")` alongside the retry route.

### Phase 2 — the modern era served properly
- [x] **`subscriptions/listen`** (2026-09-06, test-first: seven red tests over a raw
  listen-stream client in the harness, since the SDK's 2.2.0 client has no API for the
  stream) — the bridge owns the stream end to end through `WithSubscriptionsListenHandler`
  (`dotnet/src/Mcp.Server/McpListenStreams.cs`): grant only what it can deliver (no
  prompts; unknown URIs left out of the ack rather than failing the stream), acknowledge
  first, tag every frame with the subscription id, deliver `resources/updated` and the
  granted `*/list_changed` kinds, release the desk's demand when the stream closes, and
  answer the listen request with an empty result on host shutdown. Chosen over the SDK's
  built-in handler because that one leaves resource subscriptions as a TODO and drops the
  `listChanged` capability flags for modern clients (measured). `ResourceCoordinator`'s
  subscriber keying renamed from session id to subscriber key — one demand count shared
  by sessions and streams (pinned: 1→2→3→2→1→0 across a session and two streams).
  `/readyz` gains `mcpListenStreams`. Mutation-checked: dropping stream delivery and
  dropping demand release each fail the suite (96 server tests at that run, none skipped).
- [x] **Per-request log level — decided, not built** (2026-09-06). The revision that adds
  `io.modelcontextprotocol/logLevel` deprecates the Logging feature it belongs to: "New
  implementations **SHOULD NOT** adopt it; existing implementations **SHOULD** migrate to
  logging to `stderr` for stdio transports, or to OpenTelemetry for structured
  observability" (`server/utilities/logging.mdx`). A request-scoped lens would be a new
  implementation of a deprecated feature with a twelve-month clock already running. The
  bridge already publishes the same lifecycle as metrics and spans; a modern client joins
  the trace via `traceparent` instead (next item). `logging/setLevel` stays session-only,
  `[MCP 2025-11-25]`, and ends with the sessions. Decision note in ARCHITECTURE "Progress
  narration and the MCP logging channel"; SPEC-COVERAGE row ❌ with the quotation.
- [x] **The presenter driver on the TypeScript SDK 2.x** (2026-09-06, sonnet). The
  TypeScript SDK split at 2.0.0 into scoped packages (`@modelcontextprotocol/client` 2.0.0;
  the old `@modelcontextprotocol/sdk` is frozen at 1.30.0), so the root dependency moved to
  `@modelcontextprotocol/client`. `scripts/present.mjs` now holds two connections: a
  2025-11-25 session for the session-only acts (sampling, logging, `resources/subscribe`)
  and a 2026-07-28 connection for act 5, whose elicitation rides MRTR through the SDK's
  own auto-fulfilment (one handler, no glue). **Finding:** that client has no runtime for
  the tasks extension on either era (its `tools/call` result schema has no task member;
  a `resultType: "task"` reply throws `UNSUPPORTED_RESULT_TYPE`), so act 4 speaks the
  tasks wire directly with a small raw-request helper — the C# SDK 2.2.0 client, by
  contrast, drives the same task end to end (proven live). `docs/demo/PRESENTER.md` act 4
  lost its caveat and gained "Verifying the driver after an SDK change", a scripted
  procedure. Run live twice (sonnet): the first run found three driver defects — the raw
  `tasks/get` poll sent no `Mcp-Name` header (the C# SDK 2.2.0 server requires it there
  even though the transport page lists the header only for `tools/call`, `resources/read`
  and `prompts/get`), a shutdown race that aborted the sampling reply's own POST (the
  desk timed out; not an SDK gap — reproduced identically on `@modelcontextprotocol/sdk`
  1.30 and fixed with a short grace before `close()`), and `q` not stopping before the
  next act ran. All three fixed and re-verified: act 4 polls to `FILLED`, act 7 renders
  the scripted summary on the desk, `q` quits cleanly; `pollUntil` now prints the last
  error it swallowed when it times out.
- [x] **Trace context in** (2026-09-06, test-first): a red test sent the spec's own example
  `traceparent` and found the bridge's span unparented — the SDK does not read `_meta`
  trace keys — so `McpSurfaceMap.TraceContextOf` parses `traceparent`/`tracestate` (W3C,
  malformed = absent) and `ToolCatalog.CallAsync` starts `mcpbridge.mcp.tool_call` under it
  through a new `ActivityContext` parameter on `McpDiagnostics.StartActivity` (BCL type;
  `Mcp.Core` stays SDK-free). The client half of the propagation gap in
  PRODUCTION-READINESS is closed; the container half (our envelopes, FDC3 frames) is the
  standards-track question it always was.
- [x] **Sampling, honestly** (2026-09-06): `[MCP 2025-11-25]` label on `McpSamplingBroker`
  and the file-scoped MCP9005 suppression; served on sessions only, `NO_HANDLER` otherwise
  (pinned: a modern-only client → `NO_HANDLER`; a legacy session beside it answers);
  deprecation and the spec's migration path in the README worked example and ARCHITECTURE
  "Sampling: the inverted arrow". Decision: the demo **keeps the button** — it is the one
  live demonstration of the inverted arrow and works for every session-holding client
  (Inspector, the presenter's legacy connection); it ends with the sessions rather than
  being rebuilt as a provider-backed tool, which would be a different feature.

### Phase 3 — single-revision again
- [ ] When the clients this bridge serves no longer open with `initialize`:
  `SessionMode = Stateless`, delete the session-keyed paths and the sampling broker,
  retire the 2025-11-25 anchor to its tag. Earliest removal of the deprecated features
  is "First revision released on or after 2027-07-28"; the client population, not the
  calendar, decides.

## Production telemetry hardening (closed 2026-09-09)

*The small tier of `docs/PRODUCTION-READINESS.md`'s telemetry gaps — the ones that are deployment
policy rather than bridge behaviour. Written test-first against the assembled host
(`dotnet/tests/Platform.Server.Tests/TelemetryControlsTests.cs`, 4 tests).*

- [x] **An explicit per-stream cardinality budget** (`Telemetry:MetricCardinalityLimit`, default
  2000 — the SDK's own, so nothing moved when the knob appeared). Applied as a
  `MetricStreamConfiguration` view to exactly the seven streams carrying a caller-chosen tag and
  to no others; each is now a named constant beside its instrument, because the SDK subscribes by
  name and the host must never see the type. Pinned by driving six distinct tool names under a
  limit of two and asserting the fold into `otel.metric.overflow`, with the default as the control
  arm — the knob is proven *connected*, not merely bound.
- [x] **ASP.NET request tracing, opt-in** (`Telemetry:AspNetCoreInstrumentation`, default off),
  with `/healthz` and `/readyz` filtered out. Off by default for a reason particular to this
  bridge: an MCP session's stream and a `subscriptions/listen` stream are long-lived, so a request
  span over either stays open — and unexported — for as long as the client is attached. Turning it
  on does not make the stated sampler redundant; it changes the request activity from unsampled to
  sampled, and `TelemetryTests` + `TelemetryControlsTests` now pin the sampler correct in *both*
  worlds. The filter matches with `PathString.StartsWithSegments` (ordinal-ignore-case) rather than
  by string equality, because that is how ASP.NET decides what those endpoints are: `/Healthz` and
  `/readyz/` are served by the same handlers, and a probe configured either way would otherwise
  have defeated the filter silently. Pinned by requesting all three spellings.
- [x] **Log correlation** — the rolling file sink stamps `[{TraceId}/{SpanId}]`; the console
  template deliberately does not, being the demo's narration. Verified against a running bridge
  rather than assumed: bridge and MCP-SDK log lines both carry the ids. Measured caveat recorded
  in PRODUCTION-READINESS — the ids populate even with tracing off, because ASP.NET creates its
  request activity regardless, so without an exporter they correlate lines to each other and to
  nothing in a backend.
- [x] **HttpClient auto-instrumentation: closed as not applicable.** It was listed as a gap; the
  bridge makes no outbound HTTP calls of its own, so the package would instrument only whatever
  the OpenFin adapter does internally. PRODUCTION-READINESS and CAPABILITIES now say so rather
  than carrying it as an open item.
- [x] **Bound the tag VALUE, not just the budget** (2026-10-25, Brief 3) — a tool/capability
  name that resolved to nothing records `(unknown)` (`DiagnosticBuckets.Unknown`) on
  `mcpbridge.capability` and on both `mcpbridge.tool` streams; the verbatim name stays on the
  tool-call span and in `ToolCatalog`'s warning, the split `mcpbridge.fdc3.requests.rejected`
  already made. Details under **Brief 3** below.

## Ready to hand to a Fable agent (written 2026-09-09)

*All three are library work. Read `CLAUDE.md` first — house rules, the spec-fidelity rule, and the
live-verification recipe — then `docs/CAPABILITIES.md` to find who owns what. No brief may be
started from a summary of the spec: quote the vendored copy.*

**Why these are handed over at all, given CLAUDE.md.** The house rules reserve complex production
code and every architecture decision for the main session, and agents get scripted runs and
mechanical docs passes. These briefs are a **stated exception** (Dene, 2026-09-09): complex coding
now goes to a Fable agent the user invokes deliberately. What did *not* move is the design
authority — every architecture decision in these three is already made and recorded here, so the
brief is an instruction to implement, not an invitation to re-decide. If a brief turns out to be
under-specified, say so and stop rather than choosing for the repo.

**Live end-to-end verification is still the orchestrator's**, per CLAUDE.md: an implementation
agent runs `dotnet test dotnet` and `npm test` and must not start the bridge, the dev servers or an
MCP client. Each *Done when* below is therefore split — what the agent can finish alone, and what
has to be confirmed against a real client afterwards.

### Brief 1 — trace context on our own envelope — DELIVERED, both phases (PR #68, merged 2026-09-10 as `97f3c43`)

- [x] **Phase A, the wire** (Fable, 2026-09-10; branch `feat/trace-context-on-envelope`).
  `Envelope.Traceparent` / `EnvelopeSchema.traceparent`, optional, every `MessageKind`, golden-JSON
  parity both ways. `Platform.Core/Diagnostics/TraceContext` (BCL only: `Current()` renders
  `Activity.Id`, `Parse()`/`Of(envelope)` go through `ActivityContext.TryParse`, malformed =
  absent) — and `McpSurfaceMap.TraceContextOf` now parses through it, so the process has one
  parser. `BusConnection` stamps the ambient span on every request and publish it mints — the
  kinds that start work at the receiver — so `mcpbridge.dispatch` leaves as the container's
  parent on both topologies; replies, errors and progress are deliberately unstamped (reviewer
  finding: on the ws hub the receive path runs inside the peer's socket request activity, so
  the ambient there is a connection-lifetime, unsampled span that is nobody's unit of work). Honoured on the way in: `RemoteIntentCoordinator` hands `TraceContext.Of(env)` to
  the gateway (`IRemoteIntentGateway` gained `ActivityContext trace = default` on its three
  operations, `IPeerIntentBroker.FanOutAsync` a trailing `parent`, `Fdc3Diagnostics.StartActivity`
  a `parent`), so a container-origin raise and fan-out continue the desk's trace; the bridging
  frame that leaves for the peer carries nothing, and a test says so. TS: kernel ingress and the
  router relay the inbound value **unchanged** (`PlatformBus.request/publish` take `traceparent`),
  which is what the W3C rules ask of an uninstrumented hop. Docs amended in the same commit:
  ARCHITECTURE "Why the trace stops at the FDC3 boundary" (retitled — half of the old section
  stopped being true), README, PRODUCTION-READINESS, CAPABILITIES, SPEC-COVERAGE, FLOWS (new
  sequence). Suites: 563 xunit / 250+ vitest (110 interop, 98 kernel), zero warnings. New tests:
  `TraceContextTests`, `RemoteIntentCoordinatorTests`, and additions to `ProtocolJsonTests`,
  `BusConnectionTests`, `DiagnosticsTests` (both dispatchers), `RemoteIntentTests`,
  `TelemetryTests` (the end-to-end chain through the real host), `protocol.test.ts`,
  `bus.test.ts`, `kernel.test.ts` (relay across both binding kinds).
- [x] **Orchestrator's half — live run** (2026-09-10, kernel topology, ws transport, browser-hosted
  kernel and router, real fx-trader desk, TS SDK client over streamable HTTP). A `tools/call` with
  `_meta.traceparent = 00-4bf92f35…4736-00f067aa0ba902b7-01` produced, observed by a raw probe
  socket on `/bus` subscribed to all three hop topics: `platform/kernel/ingress` from the bridge
  carrying `00-4bf92f35…4736-ffd5f6f2475408da-01` (the caller's trace id, the bridge's own dispatch
  span id, sampled), then `platform/router/route` from the kernel and `platform/intents/CreateFxOrder`
  from the router carrying the **identical** string — relayed unchanged, as designed. The ticket
  appeared in the desk's DOM (`ORD-MTW2SMVC`). Probe technique worth keeping: a second WebSocket to
  `ws://localhost:7346/bus` from any browser tab, `{type:'sub', topics:[…]}`, sees every envelope on
  those topics without disturbing the call.
- [x] **Phase B — the container side records spans** (2026-09-10; direction from Dene: "do the
  idiomatic dotnet thing", i.e. mirror the .NET posture). Decisions, as taken: the libraries
  (`@platform/interop`, `@platform/kernel`) depend only on `@opentelemetry/api` (the BCL
  `ActivitySource` analogue); `PlatformBus` opens a `bus.serve` `SERVER` span per request served
  and a `bus.request` `CLIENT` span per request sent, and a publish carries the context with no
  span (heartbeats); the W3C string is hand-rendered/parsed in `tracing.ts` because the API's
  global propagator is a no-op until an SDK registers one; context is threaded **explicitly**
  (handlers receive `(payload, env, ctx)`, `request`/`publish` take `{ context }`) rather than
  through a zone-patching context manager the bus must not impose; the SDK is wired only at
  composition roots by the new `@platform/telemetry-web` (`enableWebTracingFromEnv`, switched by
  `VITE_CONSOLE_TRACES` / `VITE_OTLP_TRACES_URL`, registering nothing otherwise) — the bridge's
  two switches, by name; hops replace the relayed value with their own span once they record, and
  relay it unchanged when they don't (pinned both ways: `bus.test.ts` + `kernel.test.ts` no-SDK,
  `bus.tracing.test.ts` + kernel `tracing.test.ts` against a real in-memory SDK). Kernel and router
  annotate the served span with `platform.intent` / `platform.target.app_id`; the router's
  liveness query nests under the route. Still out of reach: native delivery (`raiseNative`), the
  FDC3 socket frames, and — recorded as an honest gap in CAPABILITIES — app handlers in
  `@platform/platform`, which do not yet receive the context. The apps' `traceparent` string
  option from phase A was removed in favour of `context` (target end state, no duality).
  **Live-verified 2026-09-10** (kernel topology, ws hub, `VITE_CONSOLE_TRACES=true` on the
  kernel, router and desk pages, TS SDK client over streamable HTTP): one traced `tools/call`
  produced, in the caller's trace id, `bus.serve platform/kernel/ingress` on the kernel (parent =
  the bridge's dispatch span, annotated `platform.intent`/`platform.target.app_id`) →
  `bus.request platform/router/route` → `bus.serve` on the router → `bus.request
  platform/kernel/query` and `bus.request platform/intents/CreateFxOrder` beneath it → `bus.serve`
  on the desk, every span parented to the one before, all OK; a second call refused by the desk
  ("ticket already awaiting approval") carried the ERROR status back up every hop. OTLP export
  was NOT exercised (no collector on this machine) — only the console exporter.

The decisions below are kept as the record of *why the wire looks the way it does*; they were
implemented as written.

**The decisions that are already made, because they are the ones parity tests police and there is
no existing convention to infer them from — `Envelope` is a flat record with no `_meta` bag:**

- The member is named **`traceparent`**, lower-case on the wire in both languages, matching the
  W3C header name exactly. Optional (`string?` / `.optional()`); absent is the normal case and
  must stay legal, since every existing producer omits it.
- **`tracestate` does not travel.** It is vendor-routing state whose value is meaningless without
  the vendor that wrote it, and nothing in this repo reads it. Carrying an unread field on every
  envelope would be cargo. Revisit only if a real backend asks for it.
- `Envelope.Create` gains a **trailing optional parameter** (`string? traceparent = null`) rather
  than a new overload or post-construction mutation, so every existing call site compiles
  unchanged and the record stays immutable.
- It rides **every `MessageKind`**, not just request/response. A publish is a hop too, and
  restricting it would mean a span tree that silently loses its broadcast legs.
- **A malformed value is treated as absent**, never an error. Trace context is an operator's
  convenience riding on a caller's request and must never cost the caller its call — the rule
  `McpSurfaceMap.TraceContextOf` already follows on the way in.

**Constraints that are not negotiable.**

- **Wire discipline**: the shape exists twice, C# record and TS zod, with golden-JSON parity tests
  both ways. A field added to one and not the other is the exact drift those tests exist to catch.
- **`Platform.Core` takes no OpenTelemetry dependency.** Carry the W3C *string*; parse with
  `ActivityContext.Parse`, which is BCL. `McpSurfaceMap.TraceContextOf` is the existing precedent
  for reading one off the wire — read it before writing a second parser.
- **Nothing goes on the FDC3 bridging frames.** They are spec-fixed, and a non-standard field
  breaks every agent that validates them — the same argument that keeps the remote-raise `route`
  off the socket. ARCHITECTURE "Why the trace stops at the .NET boundary" states this; that
  section needs *amending*, not deleting, since half of what it explains stops being true.
- **Target end state**: update every in-repo app and test in the same commit.

**Honest phasing, because the payoff is not in phase A.** Phase A is the wire: the field, the
parity tests, the bridge stamping it on the way out and honouring it on the way in. Phase B is
where an operator sees anything — the TS kernel/router/app boot has to *start spans* from the
propagated context and export them, which means an OpenTelemetry-JS pipeline on that side that
does not exist today. Phase A alone carries a context nobody consumes. Scope both, and say which
one is being delivered.

**Done when** (phase A) the field round-trips in both languages with golden-JSON parity tests both
ways; a tool call carrying a client `traceparent` stamps the same trace on the outbound envelope;
a malformed or absent value is treated as absent and never costs the caller its call; the FDC3
socket frames are demonstrably unchanged; `ARCHITECTURE.md` "Why the trace stops at the .NET
boundary" is amended rather than deleted, since half of what it explains stops being true; and
`docs/PRODUCTION-READINESS.md` no longer nominates this as the first gap. Both suites green,
zero warnings.

### Brief 2 — MCP Apps (`ui://` embedded UI) — IMPLEMENTED (2026-10-25); live demonstration open

- [x] **The agent's half, done by the main session** (Dene's go-ahead). Neutral wire
  (`ViewDefinition`/`ViewCsp`/`ViewPermissions`/`ViewReadRequest`/`ViewContent`, `ToolDefinition.View`
  and `.Visibility`, zod twins and golden parity both ways). Registry validation (a bad view is
  stripped and takes its tools with it; a dangling `view` or a bad `visibility` is refused per
  tool). `Mcp.Core`: `ViewCatalog` (`ui://mcp-bridge/{appId}/{name}`, reads as invocations, reply
  checked), and `ToolCatalog` per client, i.e. links and app-only tools only for a client that
  renders views, with app-only tools refused to one that does not. `Mcp.Server`: `McpSurfaceMap`
  writes `_meta.ui` in the spec's shape, gates on the spec's own `mimeTypes` check over the
  request-scoped capabilities (both eras, one code path), advertises the extension, and sends
  caller-dependent lists `private`. `@platform/platform`: `registerView`/`unregisterView`, and
  `view`/`visibility` on tool specs. A view's call passes the same schema gate as any call,
  pinned in both eras. Docs: ARCHITECTURE "MCP Apps: views on the neutral wire", FLOWS "MCP Apps
  view", README worked example, SPEC-COVERAGE rows, CAPABILITIES, APP-TEAMS rung 10,
  USING-WITH-CLAUDE. While checking the new diagram, 11 of FLOWS.md's 25 existing diagrams turned
  out not to parse (10 had a `;` in message text, 1 a chained arrow). All 26 now render, verified
  with mermaid-cli (the recipe is in CLAUDE.md).
- [x] **Review fixes before the PR** (opus review of `df51f3b`):
  - **Two crashes.** A UI capability whose settings were not an object threw on every list and
    call. A `null` permission or visibility member was admitted, and then broke
    `resources/list` for every UI client.
  - **An app-only tool hidden from a client was still put to it as an ambiguity** before being
    refused. It is now refused before resolution.
  - **`"app"` visibility is per server, not per app** (the spec's "same server connection"), so
    the docs now say so and tell desks to check in the handler.
  - **The app id moved from the URI authority into the path** (`ui://mcp-bridge/{appId}/{name}`),
    because `System.Uri` lowercases an authority and rejects an escaped one.
  - **`registerView` validates before it wires a handler**, and `close()` disposes views.
  - **TS/C# parity:** a blank CSP origin and an empty permissions list are refused on both sides.
  - **Cache scope** is computed from the UI client's own list, so the second read cannot race.
  - Plus a misquoted spec source and stale counts. Codex's P2 on PR #71 is fixed here too: the
    "Done when" no longer asks for a `[MCP 2026-07-28]` label.
- [x] **Wire check against a running bridge** (orchestrator). A real `@platform/platform` client
  registered a view, a presented tool and an app-only tool on the dev hub. The TS reference MCP
  client (`@modelcontextprotocol/client` 2.4) then connected over streamable HTTP twice:
  - **Declaring the UI extension**, it got `_meta.ui.resourceUri`, `_meta.ui.visibility`, the
    `ui://mcp-bridge/fx-probe/ticket` listing, and the read with `baseUriDomains` and
    `permissions: { camera: {} }` exactly as the spec spells them. A bad app call was refused by
    the schema and a good one answered.
  - **Declaring nothing**, it saw only the presented tool and was refused the app-only one by
    name.

  This proves the wire, not a rendering host.
- [ ] **The orchestrator's half: drive a real rendering host** (Claude Desktop, claude.ai or
  MCPJam; Claude Code is not one). Until then the feature is implemented, not demonstrated, and
  the docs say so.
- [ ] **Something for that host to render** (demo, not library, so it ranks below library
  work). A gallery rung 10, plus the fx-trader ticket as a view with its approve button still on
  the desk, per the demo-policy note below.

*The brief as written, with the decisions vendoring forced:*


**Decisions added 2026-10-25, after vendoring — these supersede the bullets they name below.**

- [x] **Step 0 done.** `spec/mcp-apps/v2.0.3/` (ext-apps tag `v2.0.3`, commit `82221c0`): the
  Stable spec `specification/2026-01-26/apps.mdx` (SEP-1865) is the revision implemented against;
  `specification/draft/apps.mdx` is vendored beside it for diffing; `src/spec.types.ts` is the
  TypeScript source of truth and `src/generated/schema.json` its JSON Schema. 5 files, all blob
  SHAs verified.
- **Both eras, not `[MCP 2026-07-28]`** (Dene). The Stable spec negotiates the extension in
  `initialize` — its own example sends `"protocolVersion": "2024-11-05"` with
  `capabilities.extensions["io.modelcontextprotocol/ui"]` (apps.mdx, *Client\<\>Server Capability
  Negotiation*) — so a session-era host is a real MCP Apps host. The surface is gated on the
  CLIENT having declared the extension, read from the session's capabilities for 2025-11-25 and
  from the request's `_meta` client capabilities for 2026-07-28 (the `DeclaresTasksExtension`
  pattern). SPEC-COVERAGE's Era column says "both".
- **`visibility` is in scope now** (Dene). *"`"app"`: Tool is callable by the app from the same
  server connection only"* and *"Host MUST NOT include tools in the agent's tool list when their
  visibility does not include `"model"`"* (apps.mdx, *Visibility*). It rides the tool's link to
  its view on the neutral wire. Enforcement is the HOST's; what the bridge owes is the
  degradation: a client that did not declare the extension gets no `_meta.ui`, no `ui://`
  resource, and **no app-only tool** — otherwise a host that cannot render the view would hand
  an iframe-only action to the model.
- **No `ModelContextProtocol.Extensions.Apps` dependency.** Both 2.2.0 and 2.3.0 serialize the
  resource CSP's base-URI list as `baseUris` and permissions as `allow: string[]`; the Stable spec
  and `spec.types.ts` say `baseUriDomains` and an object of `{ camera?: {}, microphone?: {},
  geolocation?: {}, clipboardWrite?: {} }`. Shipping the package's types would put a
  non-conformant shape on the wire, so `McpSurfaceMap` writes `_meta.ui` itself from the vendored
  spec. Revisit when a package version matches; the decision and the evidence belong in
  ARCHITECTURE.md with the feature.


**Step 0, and it is a real blocker: vendor the spec.** `spec/mcp/2026-07-28/docs/extensions/apps/`
has the overview and the getting-started guide, and both defer the actual protocol to
`apps.extensions.modelcontextprotocol.io` / the `modelcontextprotocol/ext-apps` repository. The
house rule forbids writing a field name from memory or from a guide's prose, so the extension's
machine-readable schema and specification must be vendored (verbatim files plus a MANIFEST with
source, tag, date and git blob SHAs — `spec/README.md`) before any code is written.

**The architecture decision is settled; do not re-open it.** A UI surface rides the **neutral
registration wire**, exactly as tools, resources and templates do:

- `Platform.Core/Protocol/Capabilities.cs` gains a neutral view declaration — a name, a
  **`ReadTopic`** the HTML is fetched from, a mime type, and the optional CSP/permissions the
  extension defines — and `ToolDefinition` gains a link to it. `ResourceTemplateDefinition` is the
  precedent to copy: a read is a *request answered by the app*, not a channel subscription.
- The placement test passes: a non-MCP front end would still want to know a capability has a
  renderable view served from a topic. `IconDefinition` is the existing proof that an
  MCP-motivated field belongs on the neutral wire when the *registration wire* carries it.
- `Mcp.Core` mints the `ui://` URI and projects `_meta.ui.resourceUri` on the tool — the `ui://`
  namespace is MCP's, so it is created in the MCP projection and never on the neutral wire.
- `Mcp.Server` maps to the SDK in `McpSurfaceMap` only. *(Superseded: no Apps package — see the
  2026-10-25 decisions above.)*
- The desks supply the HTML. The bridge never holds app content — same as every other resource.
- ~~Label it `[MCP 2026-07-28]`~~ *(superseded: both eras — see above)*; `docs/SPEC-COVERAGE.md`
  still gains an Era row, reading "both".

**Two things to know before promising a demo.**

- **The approval gate is demo policy, not library policy.** The amber ticket's *approve* button
  lives on the FX desk today, and that separation is the safety story the whole project tells. The
  library must be capable of either arrangement; the recommendation is that the app renders the
  ticket as a **view** and the approve button stays on the desk. It does not block the library
  work either way.
- **Verification needs a different client from our baseline.** The vendored
  `docs/extensions/client-matrix.mdx` lists Claude web, Claude Desktop, VS Code Copilot, Goose,
  Postman, MCPJam and others — **not** Claude Code, which is the client every measurement in this
  repo was taken against. An e2e demonstration means a custom connector on Claude Desktop or
  claude.ai, or MCPJam.

**A genuine opportunity, worth designing for rather than discovering.** A client that renders no
elicitation may still render a `ui://` app, so the pick-a-desk question that the Claude Code
desktop app currently answers without showing anyone (see the honest-decline work, PR #65) could
become a two-button panel instead of a refusal. That reframes a measured limitation as a design
driver.

**Smaller than it looks.** The app iframe's callbacks arrive as ordinary `tools/call` through the
host, so nothing new touches dispatch and the existing input/output validation gate still stands
in front of every call — but that is a claim to *pin with a test*, not to assume.

**Done when — the agent's half**: the extension's spec is vendored under `spec/` with a MANIFEST
naming source, tag, date and blob SHAs; an app can declare a view on the neutral registration wire
and the MCP projection turns it into a `ui://` resource plus `_meta.ui` on the tool, pinned by the
assembled-host suite; a call originating from the app is shown to pass the same input/output
validation as any other; the surface reaches both eras, with a "both" row in
`docs/SPEC-COVERAGE.md`'s Era column; `docs/CAPABILITIES.md` and `docs/USING-WITH-CLAUDE.md`
describe it in the same commit. Both suites green, zero warnings.

**Then the orchestrator's half**, which the agent must not attempt: driving a real client until one
outside the Claude Code family has actually rendered the view. Until that happens the feature is
implemented, not demonstrated, and the docs should say which.

### Brief 3 — bound the metric tag VALUE, not just the budget — DELIVERED (2026-10-25)

- [x] **Done, by the main session rather than a Fable agent** (Dene's go-ahead, 2026-10-25).
  `BridgeDiagnostics.RecordResolution` buckets on the `not_found` verdict;
  `McpDiagnostics.ToolCallSettled` takes an explicit `unknownTool` flag. **One deviation from the
  brief's recommended starting point, recorded here so it is not re-litigated:** option (1),
  asking `_resolver.Groups()` for membership in `CallAsync`, was not taken — it races an app
  closing mid-call and would bucket a genuine tool. Instead the verdict leaves `CallCoreAsync`
  as an *internal* `ToolCallOutcome.UnknownTool`, set at its single not-found exit — option (2)'s
  exactness at one touched site rather than eight, with no seam change. That exit also gained
  the WARNING that keeps the verbatim name (`tools/call named {Tool}, which no app registers`),
  because before this no operator log carried an unknown tool name at all. Pinned by
  `DiagnosticsTests.A_name_that_resolved_to_nothing_is_counted_under_one_bucket_rather_than_as_itself`,
  `McpDiagnosticsTests.An_unknown_tool_is_counted_under_one_bucket_while_its_span_and_its_log_keep_the_name`
  and `...A_registered_tool_that_fails_before_dispatch_keeps_its_own_name_on_the_metric`; the
  cardinality test is rebuilt on six registered request-bound tools, and was shown both to fail on
  its old unknown-name shape and to fail with the views removed. No live e2e: nothing on the
  wire or in a client-visible surface moved.

*The brief as written, kept as the record of the decision:*

**Why it is worth doing at all**, given the budget landed in September 2026: a budget bounds the
damage, it does not stop unbounded series being minted. Past the limit, the series that fold into
`otel.metric.overflow` include the *genuine* ones, so a typo loop or a port scanner does not
merely waste the budget — it silently disables the instrument for everyone else.

**The decision is made; it is the implementation that is handed over.** Record a bucket instead of
the verbatim name *only where the name resolved to nothing*, and keep the verbatim name on the
span and in the log, where cardinality costs nothing and "which tool name do clients keep getting
wrong" is still answerable. The existing precedent to follow is
`mcpbridge.fdc3.requests.rejected`, which already carries no agent tag for exactly this reason and
sends its offender to the log.

**Two places, and they are asymmetric — that asymmetry is the whole job.**

- `BridgeDiagnostics.RecordResolution` is nearly free: it *already* takes the outcome, so bucket
  the capability tag when that outcome is `ResolutionOutcomes.NotFound` and leave every other
  verdict verbatim (`target_not_found`, `ambiguous` and `validation_failed` all mean the name
  matched something registered, so those values are bounded by what apps registered).
- `McpDiagnostics.ToolCallSettled` is the awkward one: its outcome vocabulary is
  ok/error/cancelled, which cannot tell an unknown tool from a tool that failed. The verdict lives
  in `ToolCatalog.CallCoreAsync`, and the metric is recorded in `CallAsync`'s `finally`. Options,
  in the order they were considered: (1) ask `_resolver.Groups()` in `CallAsync` for membership —
  one extra projection per call, one added line, no seam change, and the recommended starting
  point; (2) have `CallCoreAsync` return a private verdict record carrying the flag — cleaner in
  principle, but it touches roughly eight `return Error(...)` sites in a sacrosanct file; (3) add
  a membership query to `IProviderResolver` — a seam change, and a bigger commitment than the
  problem warrants. Do **not** call `Resolve` a second time: it records a resolution metric, so
  the count would double.
- Put the bucket spelling in one place (a constant in `Platform.Core`, e.g. `(unknown)`) so the
  two streams cannot disagree.

**Knock-on you must plan for, because it will look like a regression.**
`TelemetryControlsTests.A_stated_cardinality_limit_reaches_the_stream_it_names` currently mints its
six distinct series by calling six *unknown* tool names — which is exactly what this change stops.
That test will go red, correctly, and must be rebuilt on six *registered* tools (a `FakeApp` with
six tool definitions via `Registrations.For`). Rebuilding it is part of this task, not a surprise
found halfway through.

**Docs that must move in the same commit** (each currently states the open half explicitly, so
each is a one-line narrowing): `docs/PRODUCTION-READINESS.md` telemetry section,
`docs/CAPABILITIES.md` entries for `mcpbridge.capability` and `mcpbridge.tool`, the shortcut
comment on `BridgeDiagnostics.RecordResolution`, and `ARCHITECTURE.md` "The instruments live in
the core", whose closing paragraphs are written around this being the half that had not landed.

**Done when** a name that resolved to nothing records the bucket on both metric streams while the
span and the log still carry it verbatim — asserted, not asserted-about; every other resolution
verdict still records the real name; the cardinality test is rebuilt on registered tools and still
discriminates (it must fail if the views are removed); and the four docs above state only the part
that is still open. Both suites green, zero warnings.

### Brief 4 — the native plane and the provider, as the runtime actually behaves (written 2026-11-29)

*Library work in `packages/kernel` (provider and router), `packages/platform` (client) and `packages/interop`.
Found by the third independent review of the build guide and re-checked against code and the OpenFin 44.146.101.5
runtime bundle (`%LOCALAPPDATA%\OpenFin\runtime\44.146.101.5\OpenFin\resources\app.asar`, readable with
`grep -a` or `npx @electron/asar extract`). Every decision below is made; if one turns out wrong against the
runtime, stop and say so rather than choosing. TS only: no C# shape changes (`platform.nativeResult` and the
provider's ack are TS↔TS or already twinned). Agent's half: `npm test` green, `npx tsc` clean for each package,
tests written first. Orchestrator's half: the live OpenFin run in CLAUDE.md for B2–B5.*

**B1 — the provider acknowledges and forwards per item.** Today `KernelControlPlane.handleControlRequest`
(`packages/kernel/src/controlPlane.ts`) parses the whole payload with `RegisterCapabilitiesSchema` and throws
`PROTOCOL_ERROR` if any item fails, so one bad tool costs the app its whole surface, and `connectPlatform` re-sends
forever (`client.ts` sync loop). Decision: parse the envelope and the registration header strictly (type, appId,
instanceId, appTitle, and that each item list is an array), then each tool, resource, template and view with its own
item schema. Refused tools and resources appear in the ack as `{ name, accepted: false, error }` (the first zod
issue's message; `name` falls back to `"(unnamed)"`/`"(no uri)"` as the bridge does); refused templates and views are
dropped and only clear `accepted`, matching the bridge (`CapabilityRegistry`). Forward only the items that parsed. A
malformed header still refuses the whole message with `PROTOCOL_ERROR`. Tests in `packages/kernel/test`: one bad
tool among good ones is refused alone, the forward carries only the good ones, the ack's per-item shape.

**B2 — container discovery reads what the runtime actually sends.** Runtime facts (main.js): FDC3 2.0
`findIntent(intent, context, resultType)` sends `getInfoForIntent({ name, context, metadata: { resultType } })`;
`findIntentsByContext(context, resultType)` sends `context` alone, or `{ context, metadata: { resultType } }` when a
result type is given. The override (`interopBroker.ts` `handleInfoForIntent`, `handleInfoForIntentsByContext`)
reads a top-level `resultType` and the argument's own `type`. Decision: read `metadata.resultType` (keep the
top-level read as a fallback only if a test shows the runtime ever uses it; otherwise drop it), unwrap the by-context
wrapper when the argument has an object `context` and a `metadata` member, pass the result type to
`localIntentsForContext` (extend `KernelRegistry.liveIntentsForContextType(contextType, resultType)` with the same
per-app `resultTypeMatches` rule `liveHandlersOf` uses), and send the bridge the real context plus `resultType`
(`RemoteFindIntentsByContextSchema` already has it). Launchable apps stay out of container discovery on purpose: a
container raise cannot launch (the broker parks a raise at a closed app, see B4), so listing them would advertise
apps a container caller cannot reach. Tests: the two runtime payload shapes, by fixture.

**B3 — a handler's fault never reaches the runtime.** Runtime facts: the FDC3 2.0 listener wrapper publishes
`{ error: true }` on the result topic when the handler throws, `getResult()` then rejects with
`IntentHandlerRejected` (the handler's message and code are lost: an MCP caller sees `INTERNAL:
IntentHandlerRejected`, a bridging caller `IntentDeliveryFailed`), and the broker's `setIntentTarget` catches the
rejected delivery and marks that listener NOT READY, so every later raise of that intent at that app parks until the
listener registers again. Decision: the client's native intent listener (`packages/platform/src/client.ts`, the
`native.fdc3.addIntentListener` wiring) catches every fault (validation included) and RETURNS
`{ type: 'platform.nativeResult', fault: <SerializedError> }` instead of throwing (the member is NOT `error`: the
runtime's `getResult()` rejects any result with a truthy `error` as `IntentHandlerRejected` before the router sees it); `wrapNativeResult`/
`unwrapNativeResult` (`packages/interop/src/transport/nativeFdc3.ts`) gain the error arm, and the router's unwrap
throws `PlatformError.fromSerialized(error)`, so `HANDLER_ERROR` and `VALIDATION_FAILED` arrive with their message.
Extend the zod/doc for the envelope; add the A.2 row in docs. Tests: client and router units for both arms.

**B4 — a parked raise cannot run after its caller gave up.** Runtime facts: `setIntentTarget` matches the target by
window NAME only and never rejects; with no ready listener it parks the intent and `intentHandlerRegistered` later
delivers the last parked one. So a raise at an app with no ready native listener answers `TIMEOUT` at the router's
deadline and can still run afterwards. Decision: the router stamps the invocation's absolute deadline on the context
of a native raise as the reserved member `"platform.deadline"` (epoch ms); the client's native listener strips that
member before validation and the handler, and if `Date.now()` is past it, returns the B3 error envelope with
`TIMEOUT` without running the handler. Remove the uuid-only retry in `targetIntent` (unreachable against this
runtime) and say in its comment that the runtime targets by name. Tests: stamping in the router, the drop and the strip
in the client.

**B5 — a failed resource handover is retried.** Today a failed engage in `NativeResourceBridge` (raise or
`getResult` past the 3 s handover, a channel that cannot be joined) is logged and nothing retries until the bridge's
count leaves zero again, while a natively attached app's producer stays stopped (its resource host takes demand from
the native plane only). Decision: retry with backoff (1 s doubling to a 15 s cap, jittered with the existing `backoff`
helper) while the channel's last count is above zero; cancel on count 0, disengage, rebind or stop. Tests with fake timers.

**B6 — the client refuses a result channel that is also a resource's channel.** The bridge now refuses such a tool per
item (both publish an absolute `channel.listeners` count on the channel, so they would overwrite each other).
Decision: `registerIntentTool` with `resultChannel.channelId` equal to a registered resource's `channelId`, and
`registerResource` with a `channelId` already hosting a result channel, throw `PlatformError` `VALIDATION_FAILED`
at registration, like the icon rule. Tests in `packages/platform/test`.

**Done when** (agent): all six with tests, `npm test` and `dotnet test dotnet` green, docs updated in the same change
(APP-TEAMS for B3/B4/B6, FLOWS for B3/B4, CAPABILITIES for every boundary that moved, FDC3-WIRE-SPEC A.2 envelope).
(Orchestrator): fresh OpenFin container per CLAUDE.md, then: a handler that throws reaches an MCP caller as
`HANDLER_ERROR` with its message, and a SECOND call of the same intent still delivers; a result-typed
`findIntentsByContext` from a desk is filtered; a raise at a desk with no native listener times out and does NOT run
when the listener appears; a resource handover forced to fail recovers without the subscriber re-subscribing.

### Brief 5 — a bus that delivers per recipient (written 2026-11-30) — DELIVERED (PR #82, live run passed 2026-11-30)

*Library work in `packages/kernel` (the hub and its policy), `packages/interop` (the TS transport and the wire),
`dotnet/src/Platform.Core` (the wire twin) and `dotnet/src/Platform.Server/OpenFin` (the .NET transport), plus the
router window's UI. It fixes the review-found defect "the bus delivers by topic, not by recipient". Every decision below
is made. If one turns out wrong against the runtime or the adapter, stop and say so rather than choosing. Agent's half:
tests written first, then `npm test` green, `npx tsc` clean for each package, and `dotnet test dotnet` green. The agent
never starts the bridge, the dev servers, OpenFin or an MCP client. Orchestrator's half: the live OpenFin run at the end.*

**The problem.** Both OpenFin transports are topic fan-out with no check on who receives. TS `OpenFinTransport`
(`packages/interop/src/transport/openfin.ts`) sends with `iab.publish(topic, …)` and listens with
`iab.subscribe({ uuid: '*' }, topic, …)`, and the .NET `OpenFinTransport` uses `Publish`/`Subscribe(topic)`. Any
participant in the security realm can therefore subscribe to another's reply inbox `platform/replies/<instanceId>`
(tool arguments, results, progress) or to `platform/channels/<channelId>` (resource data). Channel ids are public in
every registration. That exposure includes a PrivateChannel stream once the router's native resource bridge republishes
it as `channel.data`. Attestation says who *sent* a message; nothing limits who *receives* it. And the sender side
is weaker than it looks: the provider's attested registration trusts the IAB sender's uuid and name, and R3 shows an
outside process can present any of those. The marker check in D5 closes that too, once registration flows through
the hub.

**Decisions (Dene, 2026-11-30).**
- **The hub lives in the platform provider window** (`packages/kernel`). Registration, the router and launch must not
  depend on the bridge, which is a separate process that may be down. The provider window lives for the session and is
  already the identity authority. The bridge becomes one client.
- **Container-only.** The target always runs in a container. `BusHub` and `/bus` (dev scaffolding) are untouched and do
  not get the policy; their existing gap stays stated in docs.
- **Broadcast stays open**, by declaration and not by default. Most traffic is intra-app.
- **Views prove identity by the runtime, outside processes by a platform-issued key.** This mirrors the container's
  API-key concept: a key the platform issues and verifies, checked out from the container's UI.

**Runtime and adapter facts the design rests on** (OpenFin 44.146.101.5, `app.asar` → `out/browser-process.js` and
`node_modules/@openfin/renderer-injectables/out/main.js`; `OpenFin.Net.Adapter` 44.146.0 by reflection).
- **R1. A connection's identity is the runtime's, not the client's.** In `browser-process.js`,
  `connectToChannel(e, t, …)` reads only `channelName`, `payload`, `offer` and `connectionUrl` from the client's
  message `t`, and builds the identity it hands the provider as `{ ...e, endpointId: generateGUID(), connectionUrl }`,
  where `e` is the core's own record of the sender. So `uuid` and `name` cannot be set by the client, and `endpointId` is
  minted by the core. `connectionUrl` is client-supplied: never trust it. The renderer's provider then receives that
  identity as `processConnection(senderIdentity, payload)`, and the runtime's own interop broker authorises on it
  (`isConnectionAuthorized`).
- **R2. A view's name is chosen by whoever created it.** A launched desk is a child window of the router, attested as
  `{ uuid: 'interop-router', name: <appId> }`, which is why `controlPlane.ts` trusts a name only when the uuid is in
  `DEFAULT_HOSTING_UUIDS`. Consequence: **the router role must match uuid AND the router window's own name, never the
  uuid alone**, or every desk the router launched would hold the router role.
- **R3. An outside process names itself.** The bridge connects with `RuntimeOptions.UUID = $"mcp-bridge-{Guid…}"`
  (`OpenFinTransport.cs`), so any local process can present any uuid. Runtime identity proves nothing for one: hence
  the key. The core marks such a connection. In `browser-process.js` an external connection's identity is
  `{ uuid, name: uuid, entityType: "external connection" }`, unless its message carries `requestingIdentity`, in which
  case the core uses that and sets `runtimeUuid` on it. Either way the identity carries a marker, and
  `connectToChannel` spreads it into what the provider receives. Because the `requestingIdentity` path lets an outside
  process present any `uuid`/`name`, **a connection with `entityType === "external connection"` or any `runtimeUuid`
  is an outside process, whatever its uuid and name say.**
- **R4. The JS Channel API.** Provider: `onConnection(identity, payload)` (throw to refuse), `onDisconnection`,
  `register(action, handler)`, `dispatch(identity, action, payload)` to one endpoint (by `endpointId`; rejects if not
  connected), and `publish(action, payload)` to all. Client: `connect(name, { wait, payload })` defaults to
  `wait: true` and retries until a provider exists, plus `dispatch(action, payload)`, `register` and
  `onDisconnection`.
- **R5. The .NET adapter.** `IInterApplicationBus` has no directed send (only `Publish`/`Subscribe`). The Channel API
  does: `IChannels.CreateClient(ChannelConnectOptions)`, where `ChannelConnectOptions(channelName, payload)` has
  `Wait` and `Payload`, and `IChannelClient` has `ConnectAsync`, `DispatchAsync(topic, payload)`,
  `RegisterTopic(…)` and `DisconnectAsync`. Finding how an `IRuntime` exposes `IChannels` is the agent's to do from the
  adapter. If it is not reachable from a connected runtime, stop.

**The design.**
- **D1. Hub vs router.** The hub (`packages/kernel/src/busHub.ts`) is delivery only. It knows connections,
  subscriptions, inbox claims and a policy, and never interprets a payload. The router stays a participant: it sends and
  receives through the hub like an app.
- **D2. Wire.** Channel name `platform-bus`. The connect payload is `{ key?: string }`. Client→hub actions:
  `sub { topics: string[] }`, `unsub { topics: string[] }`, `env { envelope }`. Hub→client action:
  `env { envelope, sender: { uuid, name } }`, where `sender` is the hub's record of the sending connection, so the
  receiver's attestation input is the same as today's IAB sender. The action name is the discriminator, so these
  payloads carry no `type`. Twin them as zod in `packages/interop/src/protocol/busChannel.ts` and records in
  `dotnet/src/Platform.Core/Protocol/BusChannel.cs`, with golden-JSON parity tests both ways.
- **D3. Policy seam.** `BusPolicy` (`packages/kernel/src/busPolicy.ts`) has three questions, all injected into the
  hub:
  - `maySubscribe(conn, topic)` refuses only *categorically* (the answer can never change for this connection);
  - `maySend(conn, envelope)`;
  - `mayDeliver(conn, envelope)` answers anything that depends on the registry. It is checked at delivery time, so an
    app may subscribe before its registration lands, and an unregistered app stops receiving with no extra code.
  
  A connection's attested app id comes from `controlPlane.ts`'s existing rule (`attestationVerdict`: the uuid, or the
  name when the uuid is a hosting uuid). Extract it to a shared function rather than copying it.

  | Topic | Subscribe | Send | Delivered to |
  |---|---|---|---|
  | `platform/replies/<id>` | The first subscriber claims `<id>`; refused while another live connection holds it. | Anyone. | The claimant only. |
  | `platform/control` | Anyone. | Anyone. | Every subscriber. |
  | `platform/broadcast/<type>` | Anyone. | Anyone. | Every subscriber. |
  | `platform/tools/<appId>/…`, `platform/templates/<appId>/…`, `platform/views/<appId>/…` | Connections attested as `<appId>`. | Platform roles. | Subscribers attested as `<appId>`. |
  | `platform/intents/<intent>` | App connections. | Platform roles. | Subscribers whose app's live registration binds `<intent>`. |
  | `platform/channels/<id>` | App connections and roles. | The same. | Roles, and subscribers attested as the app whose live registration declares channel `<id>` (resource or result channel). |
  | `platform/sampling` | The provider only. | App connections. | The provider. |
  | `platform/kernel/bridge`, `platform/kernel/ingress`, `platform/kernel/query`, `platform/router/route`, `platform/fdc3/remote`, `platform/fdc3/remote/channel` | Platform roles only. | Platform roles only. | Role subscribers. |
  | anything else | Refused. | Refused. | — |

  The topic strings come from `Topics` (`protocol/envelope.ts`), `KernelTopics` (`protocol/kernel.ts`),
  `Fdc3RemoteTopics` (`protocol/fdc3Remote.ts`) and the derived topics in `packages/platform/src/client.ts`
  (`toolRequestTopic` and siblings). Match on those builders' prefixes, never on hand-written strings.
- **D4. Platform roles.**
  - The **provider** is the hub's in-process member: its own `PlatformBus` gets a transport that calls the hub
    directly.
  - The **router** is the connection whose uuid AND name equal configured values: default uuid `interop-router`, and
    the name of its startup window, which the orchestrator confirms live (R2).
  - The **bridge** is a connection whose connect payload carries the valid key (D5); its uuid is ignored.
  
  A role connection is exempt from the app-id checks in D6, not from the inbox rule.
- **D5. The key.** `packages/kernel/src/busKey.ts`:
  - The provider generates 32 bytes from `crypto.getRandomValues` at start, encodes them as base64url, keeps them in
    memory only, and compares them in constant time.
  - The key is checked out in the router window's UI (`apps/platform-services/src/router/RouterApp.tsx`, a field with a
    copy button), fetched over a role-only request on `platform/kernel/query`.
  - The bridge takes `Bridge:BusKey`, which is required when `Bridge:Transport=openfin` (options validation,
    `ValidateOnStart`), and sends it as the connect payload `{ key }`. It is never logged; `/readyz` reports only
    whether a key is configured.
  - An outside connection (R3's marker) never gets an app id or the router role, whatever its uuid and name. With the
    valid key it gets the bridge role. With no key it is admitted with no role, so it can use only the open topics and
    its own inbox. A connect that *presents* a key that does not match is refused outright (`onConnection` throws), and
    the bridge's existing reconnect loop backs off and logs it. A view (no marker) never gets the bridge role, key or
    not.
  - A provider reload mints a new key, and the bridge must be given it. That is acceptable because a provider reload is
    already an unsupported state; say so in docs.
- **D6. Sender binding.**
  - An `env` from an app connection must carry a `source.instanceId` that connection has claimed, and a
    `source.appId` equal to its attested app id.
  - A role connection must carry a claimed `source.instanceId`.
  - Anything else is refused. This ends `source` spoofing on the bus.
- **D7. Refusals are loud to the actor and quiet to bystanders.**
  - A refused `sub` or `env` makes the client's dispatch reject with `PlatformError(UNAUTHORIZED)` naming the topic, and
    the transport surfaces it: a refused send throws, and a refused subscribe fails the bus's subscribe.
  - A delivery withheld by `mayDeliver` is silent to the would-be recipient. It is counted, and logged at most once per
    connection and topic per minute as a provider activity entry ("withheld").
  - The hub never delivers to the sending connection, so no-loopback is structural. Keep the transports' existing
    filter anyway; it is cheap.
- **D8. Lifecycle.**
  - On disconnect: drop the connection's subscriptions and release its claims.
  - A provider reload kills the hub. Every client's `onDisconnection` fires `onDown`, and the bus's existing reconnect
    loop reconnects with `wait: true` and finds the new hub. Say in docs that this is the CLAUDE.md reload gotcha moving
    from the broker to the bus too.
- **D9. Transports, end state.**
  - Rewrite TS `OpenFinTransport` as a Channel client: `connect` = `Channel.connect('platform-bus', { wait: true,
    payload: {} })`, `subscribe`/`unsubscribe`/`send` = `dispatch`, inbound = `register('env', …)`, and `onDown` from
    `onDisconnection`.
  - Rewrite the .NET `OpenFinTransport` the same way on R5, keeping its runtime connect and down-once guard.
  - **Delete** the IAB topic paths in both languages in the same change, and update every in-repo test.
  - Apps' code does not change; `connectInterop` still picks the transport.

**Out of scope, recorded:**
- `/mcp` authentication (a separate item; check the vendored MCP spec's HTTP authorization section before choosing
  anything).
- Whether a reply into an inbox must come from the party the request targeted (a reply from anyone is still accepted).
- The dev hub.

**Done when** (agent):
- **Kernel tests:** every row of the D3 table, allowed and refused; inbox claim and release on disconnect; delivery
  after a late registration; delivery stopping after unregistration; sender binding; the router role needing both uuid
  and name; an outside-marked connection (either marker) claiming an app's uuid and name gets no app id; the key
  (match, mismatch refused, absent admitted without a role, presented by a view ignored).
- **Transport tests:** against a fake `fin` Channel.
- **Parity:** golden JSON both ways for D2.
- **.NET:** options validation for `Bridge:BusKey`; the .NET transport behind a fake channel seam if the adapter allows
  one.
- **Suites:** `npm test`, `npx tsc` and `dotnet test dotnet` green.
- **Docs in the same change:**
  - FLOWS: the hub on the container path.
  - CAPABILITIES: the bus and provider entries.
  - ARCHITECTURE: a decision note covering the hub-in-provider reasoning and the key vs runtime identity split.
  - SPEC-COVERAGE wherever it describes the IAB.
  - CLAUDE.md's live recipe: the bridge now needs `--Bridge:BusKey`, read from the router window.

**Done when** (orchestrator), on a freshly launched container per CLAUDE.md:
- A desk's `sub` to another desk's inbox is refused with `UNAUTHORIZED`.
- A desk subscribed to another app's channel topic receives nothing while the stream flows to the bridge.
- A tool call, a resource subscription stream and an approval task all still work end to end.
- A bridge with a wrong key is refused, and `/readyz` shows it down.
- With the bridge stopped, apps still register with the provider.
- The router window's runtime name is confirmed and written into D4's default.

### Brief 6 — the `/mcp` front door: user-issued API keys (written 2026-12-01)

The main privacy gap left after Brief 5: `/mcp` does not authenticate callers, so anything private on the bus can
still be read through the front door. Brief 6 lands in four small phases, each its own PR:
- **6a** — keys, verification, scopes, task ownership. **Ready to hand over; below.**
- **6b** — process binding and revoke-on-misuse. Outline.
- **6c** — the provider launches the bridge, replacing the copied bus key. Outline.
- **6d** — pairing and TLS. Outline.

#### Phase 6a — user-issued API keys on `/mcp` (ready to hand to a Fable agent)

*Library work in `packages/kernel` (the key service), `packages/interop` (wire), `apps/platform-services` (the router
window's UI), `dotnet/src/Platform.Core` (wire twin, options), `dotnet/src/Mcp.Server` (the authentication scheme, the
scope gate, task ownership) and `dotnet/src/Mcp.Core` (the task store's owner). Every decision is made. If one turns
out wrong against the SDK, the runtime or the vendored spec, STOP and report. Agent's half: tests first, then
`npm test`, `npm run typecheck` and `dotnet test dotnet` green. The agent never starts the bridge, the dev servers,
OpenFin or an MCP client. Orchestrator's half: the live run at the end.*

**Spec position (quote these, verbatim, from `spec/mcp/2026-07-28/docs/specification/2026-07-28/basic/authorization/index.mdx`):**
- "Authorization is **OPTIONAL** for MCP implementations. When supported: Implementations using an HTTP-based transport
  **SHOULD** conform to this specification."
- "Invalid or expired tokens **MUST** receive a HTTP 401 response."
- The status table maps 401 to "Authorization required or token invalid" and 403 to "Invalid scopes or insufficient
  permissions". A runtime insufficient scope "**SHOULD**" get "`HTTP 403 Forbidden`" with `WWW-Authenticate: Bearer
  error="insufficient_scope"` and a `scope` parameter.

A key the user pastes in is not an OAuth 2.1 token: there is no authorization server, no protected-resource metadata
and no audience. So 6a is a **labelled deviation from that SHOULD**. It keeps every MUST and SHOULD that still
applies: the `Authorization: Bearer` header on every request, 401 for a missing or invalid key, and 403 with
`insufficient_scope` for a scope refusal. Responses omit `resource_metadata`, because there is no metadata document;
say so where the header is written. Label it `[MCP 2026-07-28]`. In code, docs and SPEC-COVERAGE, call it a
deviation, never conformance.

**SDK facts (ModelContextProtocol.AspNetCore 2.3.0, from the decompiled `StreamableHttpHandler`):**
- `GetUserIdClaim` takes `context.User`'s `NameIdentifier` (else `sub`, else `upn`) when the identity is
  authenticated.
- A 2025-11-25 session remembers that claim, and a later request from a different user is refused with 403
  "the currently authenticated user does not match the user who initiated the session".
- So an authentication scheme that sets `context.User` binds sessions to keys with no code of ours.

**Decisions.**
- **D1. Key format and storage.**
  - Format: `mcpk_` plus 32 random bytes in base64url, so log scanners can spot one.
  - The provider (`packages/kernel/src/apiKeys.ts`, a new `ApiKeyService`) generates keys and stores only
    `{ keyId, label, scope, createdAt, lastUsedAt?, sha256 }`. `keyId` is 8 random hex chars, distinct from the
    secret.
  - Storage is the provider window's `localStorage` under `platform.apiKeys`, so keys survive a container restart.
  - A 256-bit random secret needs no salt: hashing it only means the stored form is not the key.
  - The full key is shown once, at creation. Comparison is constant time on the hash.
- **D2. Scopes.** `read` or `read-write`.
  - A `read` key sees, in `tools/list`, only tools whose annotations say `readOnlyHint: true`.
  - A `read` key's `tools/call` of any other tool is refused at HTTP level: 403 with
    `WWW-Authenticate: Bearer error="insufficient_scope", scope="read-write"`, decided from the request body's method
    and tool name.
  - Resource reads and listen streams are allowed for both scopes.
  - State honestly in docs: `readOnlyHint` is the app's own declaration, so a `read` key is only as strict as the apps'
    annotations. Writes still wait for approval on the app's screen.
- **D3. Verification.**
  - The bridge hashes the presented key (SHA-256) and asks the provider `kernel.query.apiKeyVerify { sha256 }` on
    `platform/kernel/query`. The provider answers `{ valid: true, keyId, label, scope }` or `{ valid: false }`.
  - The bus policy admits that query **only from the bridge role** (the hub already sets `role` on the sender record).
    `create`, `list` and `revoke` (D5) are admitted only from the router role.
  - The provider updates `lastUsedAt` at most once a minute per key.
- **D4. Cache and revocation.**
  - The bridge caches a verdict by hash: 30 s for valid, 5 s for invalid *(tuning)*.
  - On revoke, the provider publishes `kernel.apiKeyRevoked { keyId }` on `platform/kernel/bridge`, and the bridge
    drops every cached entry for that key at once. The cache bound is only the backstop for a lost push.
  - On reconnect, the bridge clears the whole cache, because pushes may have been missed.
- **D5. UI.**
  - The router window gets an "API keys" panel beside the bus-key panel.
  - **Create:** label and scope, then the full key shown once with Copy and a "you won't see this again" line.
  - **List:** label, scope, created, last used.
  - **Revoke.**
  - The router talks to the provider with `kernel.query.apiKeyCreate { label, scope }` → `{ keyId, key }`,
    `kernel.query.apiKeyList` → `{ keys: [...] }` (no hashes) and `kernel.query.apiKeyRevoke { keyId }`.
- **D6. The authentication scheme** (`dotnet/src/Mcp.Server`, an ASP.NET `AuthenticationHandler`, scheme `McpApiKey`,
  run by `/mcp`'s own request wrapper after the existing Origin check, not by `RequireAuthorization`, because the
  authorization middleware runs before endpoint code and would turn a bad Origin into 401 where the transport requires
  403):
  - It reads `Authorization: Bearer <key>` and verifies through an `IApiKeyVerifier` seam (the hub-backed
    implementation in Server, a fake in tests).
  - On success it sets `context.User` with `NameIdentifier = keyId` and claims `mcp.key.label` and `mcp.key.scope`.
  - No header: 401, `WWW-Authenticate: Bearer`.
  - A wrong key: 401, `WWW-Authenticate: Bearer error="invalid_token"`.
  - Provider unreachable (bus down): **503** with `Retry-After: 5`, not 401. A 401 would tell the client its key is bad
    and send the user to regenerate a good one.
  - The scope gate (D2) is an endpoint filter after authentication. It may buffer the body, and must restore it for the
    SDK.
- **D7. Options.**
  - `Bridge:McpAuth` = `ApiKey` | `None`.
  - `Transport=openfin` requires `ApiKey`, enforced by validation at start.
  - The development hub defaults to `None`, as scaffolding. The assembled-host suites run with `None` unless a test
    opts in.
  - `/readyz` reports `mcpAuth`.
- **D8. Task ownership.**
  - A task records the creating key's `keyId` (Core `TaskStore`/`TaskRecord` gains an optional owner).
  - `tasks/get`, `tasks/update` and `tasks/cancel` from a different key, or from no key while auth is on, behave
    exactly as for an unknown task (same error, same timing), so a task's existence never leaks.
  - The adapter reads the current key from `IHttpContextAccessor`. That is the only HTTP-aware piece, and it stays in
    Server.
- **D9. Audit.**
  - The tool-call span gets `mcp.client.key_id`.
  - Not a metric tag: keys are user-created and unbounded over time.
  - Logs carry `keyId` and label, never the key or its hash.
- **D10. Wire discipline.**
  - The new `kernel.query.apiKey*` messages and `kernel.apiKeyRevoked` are twinned TS zod ↔ C# records, with golden
    JSON both ways, where the bridge is a party: verify and revoked.
  - The router-only create, list and revoke stay TS-only, like `kernel.query.busKey`.

**Done when** (agent):
- **Kernel tests:**
  - create, verify, revoke;
  - persistence through a reload of `localStorage`;
  - the hash, never the key, at rest;
  - the bus policy admitting verify only from the bridge, and create/list/revoke only from the router.
- **.NET tests:**
  - every 401, 403 and 503 case, with its header;
  - the cache, and the revoke push clearing it;
  - a 2025-11-25 session refused when presented a different key;
  - the read scope's list filter and 403 on a write call;
  - task ownership: a different key gets the unknown-task answer;
  - options validation;
  - parity for D10.
- **Docs in the same change:**
  - SPEC-COVERAGE: an authorization row, labelled a deviation;
  - CAPABILITIES: the MCP surface, the kernel and the router window;
  - ARCHITECTURE: a decision note on keys over OAuth for loopback, why 503 and not 401, and annotations as scope;
  - FLOWS: a sequence for key creation and a verified call;
  - README and `docs/USING-WITH-CLAUDE.md`: how to give a client its key;
  - CLAUDE.md: the live recipe.

**Done when** (orchestrator), on a freshly launched container:
- a real MCP client with no key gets 401;
- with a `read-write` key, tools, resources, a stream and an approval task work;
- with a `read` key, write tools are hidden and a direct call gets 403 `insufficient_scope`;
- revoking in the router window gets the next call 401 within a second;
- a task created under one key is unknown to another.

#### Phases 6b–6d — outline (to be briefed after 6a lands)

- **User-issued keys.** The user generates a key in the container UI (label, scope: read-only or read and write),
  copies it and puts it where the AI client reads it. The client sends `Authorization: Bearer <key>` on every request.
  The vendored 2026-07-28 spec (`basic/authorization/index.mdx`) makes authorization OPTIONAL. HTTP implementations
  "SHOULD conform", which means OAuth 2.1, and a pasted key does not. So this is a labelled deviation from a SHOULD,
  using the spec's own header form ("authorization MUST be included in every HTTP request").
- **The provider is the authority.** The bridge verifies a key with the provider's key service over the hub (bridge
  role) and caches the verdict briefly. Revoking in the container UI locks the client out once the cache expires.
  Keys also give MCP tasks an owner, scopes, and per-key audit in telemetry.
- **Bound to one client; misuse revokes.** The first use binds a key to the client's declared
  `io.modelcontextprotocol/clientInfo` and to the OS process that owns the loopback connection (executable and
  Authenticode signer). A later use from a different process or client is refused, the key is revoked, and the
  container UI alerts the user. To decide: the signer allowlist (firm-signed apps on firm desktops; known AI-client
  vendors on external ones); handling `node.exe`-hosted clients. To verify: that the bridge's host exposes the remote
  loopback port needed for the process lookup.
- **Stretch: pre-bind the key to a client the user picks** (Dene, 2026-11-30). This removes the trust-on-first-use
  window. OpenFin cannot list the machine's processes: `getProcessList` in `browser-process.js` covers only the
  runtime's own applications and Electron metrics, and `get-all-external-applications` lists runtime connections, not
  arbitrary programs. The bridge can (native .NET). Preferred shape is *pairing from real attempts*: a request to
  `/mcp` with no key, or an unbound key, is held. The container UI shows "claude.exe (signed by <vendor>) wants to
  connect". The user picks it, and the key is generated already bound to that executable and signer. A full process
  dropdown is the fallback.
- **Firm vs external desktops.** On firm desktops, add TLS on `/mcp` with a firm-PKI certificate, so a process that
  squats the port cannot harvest keys. On external desktops the firm cannot install a CA, so port squatting stays a
  stated residual: those keys default to read-only and short-lived, and writes still wait for approval on the app's own
  screen.
- **Not in scope, but the ideal for external users:** a firm-hosted MCP endpoint with OAuth through the firm's identity
  provider, relayed to the user's container over an outbound link. Nothing would listen on a machine the firm does not
  manage. We cannot build it yet; record it as the target in docs, not as work.
- **Replace the copied bus key: the intended design (Dene, 2026-11-30).** The bridge needs a credential, because it is
  an outside process that names itself, but not a key the user manages. The API keys cannot stand in, because they
  identify the AI client, not the bridge, and the bridge must hold its bus role with no client calling. Design:
  - the provider launches the bridge with OpenFin's signature check (`launchExternalProcess` checks
    `publicKey`/`serial`/`subject`/`thumbprint`/`trusted`, seen in `browser-process.js`);
  - it hands the bridge a one-time token for its first hub connect;
  - each admission issues a fresh token for the next reconnect (a rolling credential);
  - a provider reload relaunches the bridge.
  
  Brief 5's copied `Bridge:BusKey` stays only as the development fallback for starting the bridge by hand.
  **Researched (2026-11-30, `browser-process.js` + decompiled adapter):**
  - the launch API's only hand-over is its arguments;
  - the caller gets a process uuid (it may choose it) but not the pid;
  - afterwards there are `external-process-started`/`external-process-exited` events (with exit code), terminate, and
    a `lifetime` tie to the launcher, plus outside-connection connect/disconnect events by uuid;
  - the runtime does NOT link the launched process to its later outside connection. The .NET adapter always
    authenticates with `file-token` (it writes a core-given token to a core-named file in the user profile) and sends a
    self-reported pid. The sponsored path (`registerExternalConnection` issuing a token) is unusable, because the
    adapter never sends a token;
  - the core holds a connection uuid for one live outside connection at a time, and a borrowed identity carries
    `runtimeUuid`.
  
  Resulting design:
  - the bridge connects as a provider-chosen uuid;
  - the hub admits the bridge role only for that uuid, with no `runtimeUuid` and with the rolling token;
  - the role is withdrawn on the process's exit or the uuid's disconnect;
  - the argv race is loud: the real bridge is refused because the uuid is taken, exits with a distinct code, and the
    provider alarms.
  
  Open: whether a newer adapter can use the sponsored-token path.
- **Port squatting: the squatter never reaches the container** (agreed 2026-11-30). An AI client may send a request to
  a process that holds the `/mcp` port, because off-the-shelf clients verify a server only through TLS. But the
  squatter holds no launch nonce, so it cannot join the hub as the bridge, reach any tool or resource, or verify an API
  key (only the bridge role may ask the provider). A key it harvests is refused and revoked when used, through the
  process binding. The residual is the request contents the client sent it. Container-side measures to add:
  - the bridge reports to the provider whether it bound its port; if not, the container alerts the user, keeps the
    bridge not-ready and suspends the user's keys;
  - the bridge starts with the container and binds exclusively (to verify: an exclusive bind on the bridge's host);
  - the bridge never falls back to another port.
  On firm desktops, TLS closes the residual. **Responsibility boundary for external desktops** (Dene, 2026-11-30): what
  a user's own AI client sends to a squatter on their own machine is that user's and their organisation's exposure, not
  ours. That holds even when it echoes data our apps returned earlier, because by then the data was in their
  authorised client's custody, like anything else on their screen. Our duty ends at: nothing leaves the container
  except to an authenticated, bound client; a squatter gets no access; and we alert when we detect one.

## Dependency refresh (2026-10-25)

- [x] **Everything to current** (Dene: stay current unless an upgrade needs discussing). .NET:
  `ModelContextProtocol.AspNetCore` and `.Extensions.Tasks` 2.2.0 → 2.3.0, OpenTelemetry 1.17 →
  1.20.1, `JsonSchema.Net` 9.5, Microsoft.Extensions 10.0.14 / 10.11, and on the test side
  `Microsoft.NET.Test.Sdk` 18, `xunit.runner.visualstudio` 4, `coverlet.collector` 10. npm: zod
  4.6, vite 8.3, vitest 5, `@vitejs/plugin-react` 6, React 19.3, concurrently 10,
  `@modelcontextprotocol/client` 2.4. Three SDK-behaviour claims the
  docs made of 2.2.0 were re-checked in the 2.3.0 source before being relabelled, and all three
  still hold: the resource-subscription TODO (`McpServerImpl.cs`), the MRTR-and-tasks refusal
  (`McpTasksBuilderExtensions.cs`), and no client API for `subscriptions/listen`. OpenTelemetry JS
  moved to its 3.0 line, which folded `sdk-trace-base`/`sdk-trace-web` (both deprecated) into
  `@opentelemetry/sdk-trace`: `@platform/telemetry-web` now installs its context manager and
  provider explicitly instead of calling `register()`, and the two tracing suites build a
  `TracerProvider` (CLAUDE.md, *Build / test / run gotchas*). Review also found that CI's live
  step piped `npm test` into `tee` without `pipefail`, so a failing live suite read as green.
  It now states `shell: bash`. `engines` matches vitest 5's Node range. Verified with both suites, typecheck, all
  four app builds, the fdc3-agent and kernel live suites against a running bridge, and an MCP
  handshake plus `tools/call` from the 2.4 TS client.

## Smaller than a brief (open, 2026-09-11)

Follow-ons from Brief 1 that are recorded as honest gaps in `docs/CAPABILITIES.md` and
`docs/PRODUCTION-READINESS.md` rather than briefed, because each needs one decision first.

- [ ] **App handlers do not receive the trace context.** `@platform/platform`'s wrappers hand an
  app `(input, meta)`, so a bus request an app makes from inside a handler starts a fresh trace
  instead of nesting under the desk's `bus.serve` span (the span still covers the handler's
  duration). Decision needed: extend `meta` with the context, or add a third argument — either
  is a change to the app-facing contract the ladder's rung 1 promises, so it is the app SDK's
  call, not the bus's. Once decided it is a small change with one vitest in
  `packages/platform`.
- [ ] **OTLP export from the browser pages has not been exercised against a collector.** The
  console exporter was verified live; `VITE_OTLP_TRACES_URL` is wired but unproven. An
  orchestrator live check the day a collector (e.g. an OTel Collector or Jaeger on `:4318`) is
  available: point both `Telemetry:Otlp` and `VITE_OTLP_TRACES_URL` at it and confirm one trace
  shows the bridge's and the container's spans together.
- [x] **`tasks/get` is refused without an `Mcp-Name` header (found in the Brief 5 live run, 2026-11-30).** A raw
  2026-07-28 `tasks/get` got `-32020 "Missing required Mcp-Name header."`. The vendored spec's header table
  (`spec/mcp/2026-07-28/docs/specification/2026-07-28/basic/transports/streamable-http.mdx:291`) requires `Mcp-Name`
  only for `tools/call`, `resources/read` and `prompts/get` requests, and the vendored tasks extension
  (`docs/extensions/tasks/overview.mdx`) says nothing about headers. So the requirement comes from the SDK
  (`ModelContextProtocol.AspNetCore` / `.Extensions.Tasks` 2.3.0), not from us. To do: confirm in the SDK source, then
  either a narrow fix at our seam or an upstream report, and an assembled-host test in `McpModernEraTests`. Related: the
  TS client SDK throws `UNSUPPORTED_RESULT_TYPE` on a `resultType: "task"` reply, so the live script drives tasks with
  raw POSTs (`design-transfer/local-only/live-brief5.mjs`).
  **Fixed (2026-11-30):** confirmed in the decompiled SDK. `McpTasksBuilderExtensions` registers all three tasks
  methods with `RoutingNameParameter = "taskId"`, and `StreamableHttpHandler.ValidateMcpHeaders` then demands the
  header. The bridge replaces those handlers in a `PostConfigure` with copies that have no routing parameter.
  Test: `McpModernEraTests.Task_methods_do_not_require_an_Mcp_Name_header…`, seen red first.
- [ ] **MRTR `requestState` is client-carried and unprotected, so a client can forge launch consent or a provider pick**
  (found by the phase 6a review, 2026-12-01; predates 6a). `McpElicitationGate` round-trips the elicitation state as
  plain JSON in `requestState`. A client can therefore answer "launch: yes" or name a provider without a human ever
  seeing the question, and with keys on, a read key's read-only call can still launch apps that way. Fix direction:
  integrity-protect `requestState` with an HMAC keyed per bridge process, binding it to the request and to the caller's
  key id, and refuse a state that fails the check. Check first what the 2026-07-28 MRTR pattern page says about
  `requestState` (`spec/mcp/2026-07-28/docs/specification/2026-07-28/basic/patterns/mrtr.mdx`) and quote it.
- [ ] **The kernel's header keeps showing the last bridge id while no bridge is connected** (same live run). Demo UI
  only.
- [ ] **`nativeResource.test.ts` "degrades a failed handover without throwing, and re-engages when demand returns" is
  timing-sensitive** (seen once, 2026-11-30, in a full parallel `npm test`, then 8/8 green on reruns). It waits on fixed
  wall-clock delays (`wait(30)` and similar). Reproduce it under load the way CLAUDE.md's "pin to one core" recipe
  does for .NET, then replace the sleeps with a condition the test can await.

## Stage 4+ candidates (not committed — recorded for deliberation)

- [~] **MCP Apps (`ui://` embedded UI)** — no longer a candidate for deliberation: its trigger
  (Stage 6, the 2.x SDK, a 2026-07-28-capable client) has passed and the architecture decision is
  settled. It has moved up to **Brief 2** in
  [Ready to hand to a Fable agent](#ready-to-hand-to-a-fable-agent-written-2026-09-09). Nothing
  further is decided here; that brief is the single source.
- [ ] **The wider OpenFin feature mapping** — attested identity, interop-broker override,
  lifecycle liveness, manifest intents as a launch directory, snapshots for compound launch. The
  reasoning is in ARCHITECTURE.md Design feedback #1. Acceptance sketch: `InteropRouterCore` grows
  an `fdc3` raise binding behind the existing seam; app-direct and kernel-bus modes keep working
  unchanged; targetAppId targeting survives (no resolver UI on headless calls); bridge-side
  input/output validation demonstrably still gates every call. *(This sketch used to sit under the
  MCP Apps bullet above, where it did not belong — it is about FDC3 raise routing in the router,
  not about embedded UI, and reading the two as one item made MCP Apps look as though it required
  a router change that it does not.)*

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
