# MCP-for-Container: Architecture

A demonstration platform that exposes capabilities of frontend apps (hosted in an
OpenFin container) as **MCP tools and resources**, served by a **.NET 10 MCP server**
(latest MCP spec, streamable HTTP) running on the same desktop.

> Sequence and flow diagrams for everything described here live in
> [docs/FLOWS.md](docs/FLOWS.md) — this document is the *why*, that one is the
> *what moves when*.

> **⚠️ MCP spec status:** the bridge is **dual-era** — "an implementation that supports
> both modern and legacy versions" (`spec/mcp/2026-07-28` `basic/versioning.mdx`) — built
> on `ModelContextProtocol.AspNetCore` **2.3.0** with
> `ModelContextProtocol.Extensions.Tasks` 2.3.0. `HttpServerSessionMode.StatefulForInitializeClients`
> serves **2025-11-25** clients as sessions and **2026-07-28** clients statelessly per
> request on the same `/mcp`, and the server pins no `ProtocolVersion`, so the client
> chooses. Both revisions are vendored (`spec/mcp/2025-11-25/`, `spec/mcp/2026-07-28/`).
> Everything here is served identically to both eras except five things, each with its own
> era note below: `structuredContent` (objects only for a session, any JSON value for a
> modern request, SEP-2106); **tasks**, a modern-era per-request extension (SEP-2663) a
> session cannot opt into; **subscriptions and change notifications**, which reach a
> session unsolicited and reach a modern client only through a `subscriptions/listen`
> stream it holds open (SEP-2575; one demand count shared by both — see "Subscriptions
> across two revisions"); and two session-only survivors — **sampling** and the **logging
> channel**, both Deprecated by SEP-2577. A `traceparent` in `_meta` parents the bridge's
> tool-call span on either era (SEP-414), and the dispatch span leaves on our own bus
> envelope's `traceparent` (see "Why the trace stops at the FDC3 boundary"); the modern era's per-request log lens is
> deliberately not built (see "Progress narration and the MCP logging channel"). Per-era feature table in the
> README's "MCP spec status"; per-feature coverage and file pointers in
> [docs/SPEC-COVERAGE.md](docs/SPEC-COVERAGE.md).
>
> **Single-revision policy:** the repo carries no wire shape of its own twice
> ([docs/SPEC-COVERAGE.md](docs/SPEC-COVERAGE.md) is the anchor) and presents one
> coherent current design — optional wire fields (annotations, icons, resource links,
> the progress kind) are ordinary API design, absence meaning none, not versioning
> affordances. Dual-era serving is not an exception to that rule: the SDK owns
> protocol-version negotiation, and one handler set answers both eras — the era-dependent
> decisions are two lines in `McpSurfaceMap` (`IsModern`, `DeclaresTasksExtension`), the
> session-keyed prelude in `RunSessionHandler`, and the listen handler in
> `McpListenStreams.cs`. Where a surface genuinely reaches only one era — desk-initiated
> sampling has no MRTR form and `logging/setLevel` is gone; `subscriptions/listen` exists
> only for a modern client — the coexistence rule applies: those surfaces carry explicit
> `[MCP 2025-11-25]` or `[MCP 2026-07-28]` labels in code and docs for as long as both eras
> are served, so that a reader can tell a deliberate era bound from an oversight. When a
> revision is eventually dropped:
> **tag the last complete state, then delete the old-revision shapes in one commit.**

The demo domain is FX trading — an order ticket populated via intents, and a trade
blotter streamed as a subscribable MCP resource — but the point of the exercise is the
**wiring**: registration workflows, interop abstractions, and production-grade
resilience (retries, backoff, timeouts, correlation, reconnection, validation).

## Design feedback (open — awaiting a decision)

Standing section for design observations that deserve deliberate thought before
anyone acts on them. Reviews and audits append here; items leave this list only by
being decided (adopted → an ARCHITECTURE decision note / TASKS.md item, or rejected →
recorded with the why). Nothing here is a bug.

1. **Native container interop as the delivery plane (Stage 4 candidate — see
   TASKS.md).** Proposal under consideration: app teams keep using the container's
   own interop (`raiseIntent`, context channels) for invocation and data, and the
   platform API shrinks to *schema registration* — the registered contract is what
   the kernel shares with the .NET satellite for the MCP surface. Assessment so far:
   adoption cost for app teams drops to near zero; the container becomes the liveness
   authority (window lifecycle beats heartbeats — the bfcache-zombie class disappears);
   and the swap lands in the seams built for it (the router's raise binding,
   `IInvocationDispatcher`). Four things native interop does NOT provide and must stay
   ours: (a) schema validation at the bridge, before dispatch and on outputs — the
   container is a courier, not a contract enforcer; (b) a result/error convention —
   `IntentResolution.getResult()` is thinner than our structured error taxonomy;
   (c) demand-driven resources — plain context channels are last-context-wins
   broadcast; FDC3 **PrivateChannels** (`onAddContextListener`/`onUnsubscribe`) are
   the promising fit for our 0→1/→0 producer lifecycle and are the one real unknown
   to spike; (d) the satellite stays outside the interop fabric — the kernel/router
   bridges native interop to the API-key ingress; the .NET side never speaks FDC3.
   Two standing rules carry over verbatim: live registration stays authoritative
   (never the static registry), and MCP-originated raises resolve programmatically
   (explicit `targetAppId`; a resolver dialog popping for a headless call would be a
   regression from fail-fast-with-candidates).

   **Status — the intent, resource AND liveness legs are BUILT (Stages 4A, 4B, 4C).** Native
   FDC3 delivery for intent tools (4A), demand-driven resource streaming over
   PrivateChannels (4B), and container lifecycle as the eviction trigger with
   transport-attested identity (4C) all now exist (see the decision notes "Native intent
   delivery (Stage 4A)", "Native resource streaming (Stage 4B)" and "Lifecycle liveness
   (Stage 4C)" below): under the container the router delivers an intent over a real
   `fdc3.raiseIntent`, a resource's producer lifecycle is driven by a real PrivateChannel per
   consumer, and a killed or closed entity is evicted from the runtime's own lifecycle events
   — all brokered by the kernel, dev/browser and app-direct staying byte-identical. Attested
   registration (4C-2) closed the identity half: in kernel topology the kernel refuses a
   registration whose claimed appId the container contradicts. Feedback #1 stays OPEN only for
   the wider "reduce the API to schema registration" question.
   The three things native interop still does not provide (schema validation, a structured
   result/error convention, the satellite staying outside the fabric) are unchanged and still
   ours.

   *Making more of OpenFin for the MCP linking* (added on request, 2026-07-12) —
   what the container itself offers each layer of the linking, beyond delivery:

   - **Attested identity.** The IAB and Channels APIs stamp every message with the
     sender's runtime identity (`uuid`/`name`). Our envelope `source` anti-spoof
     check and the kernel's delegated-trust inversion are honour-system claims over
     the dev WebSocket; under OpenFin they become container-enforced facts —
     capability registration gains provenance the platform did not have to build.
   - **The kernel as interop-broker override.** OpenFin platforms may override the
     interop broker (`interopOverride`). Instead of the kernel sitting *beside* the
     fabric listening on topics, it can *be* the broker — every `raiseIntent` and
     context flow passes through it natively, which is exactly the ingress/policy
     choke point, without inventing bus topics for it.
   - **Lifecycle as liveness — BUILT (Stage 4C).** Named `fin.System` events
     (`window-crashed` for our classic-app desks, plus `view-crashed`, `window-closed`,
     `view-destroyed`, `window-not-responding`, …) are now
     the primary eviction trigger under OpenFin: immediate, event-driven, and immune to the
     frozen-tab/bfcache-zombie class the heartbeat machinery exists to defend against. See
     the decision note "Lifecycle liveness (Stage 4C)" below for the shape, including why
     heartbeat/TTL survives as a backstop rather than being deleted.
   - **Channels API vs FDC3 PrivateChannels for demand-driven resources.** The
     spike should compare both: OpenFin Channels give the provider
     `onConnection`/`onDisconnection` with per-client identity (a richer
     0→1/→0 signal than PrivateChannel's `onAddContextListener`/`onUnsubscribe`),
     at the price of being OpenFin-proprietary where PrivateChannels are portable
     FDC3. Either way the bridge stays the only subscriber-count authority the MCP
     side sees. **Spike run 2026-07-16**
     ([docs/spikes/resource-lifecycle-channels.md](docs/spikes/resource-lifecycle-channels.md);
     harness + evidence in `spikes/channel-lifecycle/`): ungraceful-death
     detection turned out not to differentiate them — *both* primitives key off
     entity lifecycle and stay blind to a killed renderer (a dead consumer
     remains a counted connection for the whole ~60s observation window), while the runtime's `view-crashed`
     fires within ~12ms and destroying the entity releases both instantly. So the
     kernel owns crash-translation machinery whichever primitive carries the
     stream — and must also own intent brokering, since a bare platform's
     `handleFiredIntent` is unimplemented (the kernel-as-broker bullet above is a
     prerequisite for the FDC3 path, not polish). Remaining differentiators:
     PrivateChannels measure true listener-granular demand; Channels attest
     per-edge identity. Spike recommendation if the candidate proceeds:
     PrivateChannels first, with kernel-side attestation at handover.
   - **Manifest intents as the launch directory.** FDC3 app-directory records /
     manifest `intents` declarations can feed the LaunchDirectory instead of our
     hand-hosted `app-registry.json` — one source of truth the container already
     owns. The standing rule is unchanged: directory entries are routing hints;
     live registration is the schema authority.
   - **Discovery mapping.** `findIntent`/`findIntentsByContext` are the native
     `kernel.query.handlers`; `raiseIntent` with a target `AppIdentifier` carries
     our `targetAppId` semantics — programmatic resolution, no resolver UI.
   - **Snapshots for compound launch.** Launch-on-intent today opens one view; a
     platform snapshot could materialise a *workspace* (ticket + blotter laid out
     together) as the response to one MCP call — the launch card becomes a desk,
     not a window.

2. **A non-zod escape hatch for registration** (Dene, 2026-07-14; narrowed after
   the packaging fix below). The platform API is a zod-in/JSON-Schema-out builder,
   which assumes app teams use zod. The wire itself is plain JSON Schema, so a
   `rawSchema(jsonSchema)` input on the register* methods would let a team that
   already has JSON Schema (or uses a different validator) register without zod —
   widening adoption **without** a separate builder package (splitting
   schema-building from registration would recreate the "hand us compliant JSON"
   seam the API exists to remove). Open question: whether to bother before a real
   non-zod consumer appears. The stronger future trigger is a **.NET LoB satellite**
   wanting to register — that needs a C#-side builder (records/attributes → JSON
   Schema) and is a real Stage 4+ item.

### Decided (moved out of the queue)

- **Native intent delivery (Stage 4A)** (decided 2026-07-17). Under OpenFin in kernel
  topology, an intent invocation is delivered over the container's OWN fabric — a real
  `fdc3.raiseIntent` — not our bus. The shape: the kernel window is a platform provider
  and installs an `interopOverride` broker (`createKernelInteropOverride`), so every
  `raiseIntent` fires at `handleFiredIntent`, which targets the addressed app
  programmatically (`setIntentTarget`) and never shows a resolver. The Interop Router,
  when it has attached to that broker (`interop.native`), swaps its raise binding from
  `bus.request(intent.raise)` to `native.fdc3.raiseIntent(...).getResult()`; the platform
  API, when `interop.native` is present, wires a SECOND listener from the same tool spec
  via `native.fdc3.addIntentListener` with the identical validate-then-run body. So an
  app's `handler` is reachable over both planes with no app code change — the point of the
  hardened handler-on-spec API is exactly that it lets the plane be swapped underneath.

  Why the broker override is a PREREQUISITE, not polish: a bare OpenFin platform's
  `handleFiredIntent` is unimplemented, so without the override every raiseIntent rejects
  (spike, docs/spikes/resource-lifecycle-channels.md). Why the attach is OPPORTUNISTIC:
  the native fabric's absence is a normal mode (the dev browser, app-direct included — it runs only
  on the dev hub — and a kernel window that could not install the broker), so `attachNativeFdc3` returns `undefined` rather than
  throwing, and every consumer degrades to the bus plane — a failed or missing native wire
  can never break registration or boot. Identity mapping: our manifests set uuid === appId
  and a classic-app connection's primary identity `name` equals its uuid, so
  `{ uuid: appId, name: appId }` addresses the app; this is an honour-system claim today
  that Stage 4C will turn into a container-attested fact. Known limitation: an invocation's
  `target.instanceId` has no native mapping in this batch — native delivery targets by
  `appId` only (the bus plane still honours instanceId). One native-plane-only shape
  exists: FDC3 2.0 intent results must be context-shaped (a `type` field) or the fabric
  drops them (`getResult()` → NoResultReturned), so the app-side native listener wraps
  every handler result in a `platform.nativeResult` envelope and the router unwraps at
  the raise seam — apps and the bridge never see it, and the bus plane carries none of
  it. The envelope has a second arm, `{ type, fault: SerializedError }`, and the native
  listener never throws: a thrown handler reaches the raiser's `getResult()` only as the
  bare literal `IntentHandlerRejected` and makes the runtime's broker mark that listener
  not ready, so every fault (validation included) is returned and the router re-throws it
  with its own code and message. The member is `fault` because the runtime's `getResult()`
  rejects any result with a truthy `error` member before it reads `type`. The runtime also
  cannot cancel a raise (`setIntentTarget` targets by window name, never rejects, and parks
  an intent until a listener registers), so the router stamps its deadline on the context
  as `platform.deadline` and the listener refuses a late delivery with `TIMEOUT` without
  running the handler. Live-run observation: OpenFin's
  FDC3 2.0 implementation delivers no `metadata.source.appId` to the intent listener, so
  a native call's `meta.raisedBy` is the honest fallback `'native'` rather than the
  raiser's identity. 4C's attestation work did NOT deliver per-edge raiser attribution and was
  never going to: it attests the sender of a BUS envelope, whereas this gap is inside the FDC3
  fabric's own intent delivery. Attributing a native raise remains open. Two more deliberate edges:
  only `handler`-carrying specs are dual-wired — a DECOUPLED listener
  (`addIntentListener`) is bus-only, so an app choosing that form is unreachable on the
  native plane (every in-repo app uses the `handler` form; the canonical API is the
  native-capable one). And a native raise does NOT fall back to the bus per-invocation —
  a partial-attach container (router native, app not) fails the call honestly rather
  than papering over a broken fabric. Validation, the structured
  error taxonomy, and the result convention stay ours: the router normalises
  `getResult()`/faults through `PlatformError` at the raise seam, and input validation still
  runs in the app before the handler on either plane.

- **Native resource streaming (Stage 4B)** (decided 2026-07-17). Demand-driven resources
  get a native delivery plane alongside 4A's intents, on the portable primitive the spike
  recommended: FDC3 **PrivateChannels** (docs/spikes/resource-lifecycle-channels.md). The
  shape: a resource stream is a RESERVED, per-channel intent
  `platform.GetResourceStream:<channelId>` carrying context `platform.resource.request`.
  FDC3 intent names are free-form strings, so suffixing the channelId makes each stream
  intent unique — the kernel broker resolves its owner from the live registry
  (`KernelRegistry.ownerOfResourceChannel`) with NO new wire shape and no resolver dialog.
  On the app side, when the native fabric is attached `registerResource` additionally wires
  that intent; each raise mints a `PrivateChannel` handed back as the intent RESULT (the only
  handover shape the spec gives a PC), and the PC's own lifecycle
  (`onAddContextListener`/`onUnsubscribe`/`onDisconnect`) becomes the demand signal — the
  identical `start`/stop 0→1/→0 contract apps already write, driven by the container instead
  of the bus count. Under the native plane a producer's data rides the PrivateChannels ONLY —
  the router's republish is the single bus copy per datum (the app publishing to the bus as
  well would double every `resources/updated` the MCP side sees), and reads stay honest
  because the bridge serves them snapshot-first, cache only as fallback.

  Three design edges worth stating. (1) **The ROUTER, not the kernel, is the native
  consumer** — the kernel's own code never handles a datum: a `NativeResourceBridge` in the
  router window translates the bridge's MCP demand into PC lifecycle and republishes the PC's
  data back onto the bus channel, so the bridge's cache + `notifications/resources/updated`
  machinery is entirely untouched — the MCP side cannot tell the native plane exists. The
  kernel WINDOW is still a hop on every datum, because FDC3's Desktop Agent is the "message
  router (broker)" for its apps (`spec/fdc3/v2.2.3/website/docs/api/spec.md`) and this
  container's Desktop Agent is the interop broker in the kernel window. In the runtime used
  (44.146.101.5, read from its bundled `app.asar`), `fdc3.createPrivateChannel()` asks the
  broker to `createPrivateChannelProvider`; the runtime's `InteropBroker` base class, which
  `KernelInteropBroker` extends without touching this, calls `Channel.create(id)` and runs a
  `PrivateChannelProvider` in the kernel window; the app and the router connect to it as
  clients, and a `broadcast` is a dispatch to that provider, which checks the context and
  forwards it to every listener. The handover's result is the one leg that skips the broker:
  the PrivateChannel's `{type: "private", id}` reaches the router as every intent result does,
  published by the handling app on the raise's own IAB result topic that `getResult()`
  subscribes to. So the stream's traffic is FDC3 channel traffic through the kernel window's
  broker; what the router placement keeps off the kernel is its registry, ingress and
  control-plane code, not its window's event loop. (2) **Demand
  arbitration is EXCLUSIVE** — under the native plane the router is itself a bus subscriber
  (it joins the bus channel to republish), so the app host reacts to the native PC events
  ONLY; the bridge-authored bus listener count is logged and ignored, because reacting to
  both would double-count one logical consumer. The seam is an injectable `DemandSource` on
  `hostResource` (the app's `snapshot`/`start`/publish contract is unchanged). The count
  itself stays trustworthy because the bridge authors it from MCP-side `resources/subscribe`
  only — a passive bus join never inflates it. (3) **Snapshots stay on the bus** in both
  modes (`resources/read` is request/response, not a stream), and there is **no PC pooling**:
  a PC is minted on the 0→1 edge and disconnected on →0, re-raised next time demand appears.
  Degradation is honest end to end: a failed handover leaves the bus plane serving the
  channel (mixed containers never break), and a fabric without `createPrivateChannel` keeps
  the app bus-only. Discovery is restart-healing: the router learns channelIds by snooping
  registrations on `platform/control`, so a router that (re)starts after an app registered
  would know nothing about it — a heartbeat from an unseen instance therefore earns a
  `bridge.resync` (the same pattern the .NET bridge uses for unknown heartbeats), the app
  re-registers idempotently, and discovery catches up. One asymmetric edge is accepted: an app whose native attach succeeded
  while the ROUTER's failed has handed its demand signal to a consumer that never engages —
  its producer stalls rather than double-runs (the safe failure direction; both attaches
  target the same broker, so the split is rare and 4C's liveness work is where partial-fabric
  detection belongs). What is explicitly DEFERRED to 4C: crash translation — the spike proved a
  killed-but-not-destroyed renderer's PC never fires `onDisconnect` (both primitives are blind
  to ungraceful death; only the runtime's `view-crashed` sees it), so joining PC lifecycle to
  runtime crash events is 4C's job, not this batch's.

- **Lifecycle liveness (Stage 4C)** (decided 2026-07-25). Under OpenFin in kernel topology the
  **container**, not the app, is the liveness authority: a `ContainerLifecycleWatcher` in the
  kernel window subscribes to `fin.System` lifecycle events and evicts the registrations bound
  to a dead entity immediately. Why runtime lifecycle beats heartbeats is not a preference but
  a measurement: the 4B spike's task-manager kill left BOTH candidate demand primitives (FDC3
  PrivateChannels, OpenFin Channels) counting the dead consumer for the entire ~60s observation
  window, while `view-crashed` named the entity in ~12ms and destroying that entity released
  both within ~15ms. Heartbeats can only infer death from silence, which is honour-system (the
  app decides what to report) and costs a whole TTL window; the runtime simply knows. So crash
  events evict *and* trigger a best-effort destroy of the corpse — evicting fixes the MCP
  surface, destroying is what frees the container's own primitives.

  **Identity is captured at the transport, never claimed by the app.** The container bus hub is
  handed each client's identity by the runtime when it connects (a Channel provider receives the
  core's record of the connecting entity, which the client cannot write), and it sends that
  record as the `sender` of every envelope it delivers. `OpenFinTransport` attaches it to the
  parsed envelope as `attested`, and the kernel records it against the instance at registration,
  so a later `window-crashed {uuid, name}` can name which registrations died. The security property
  is where the field ISN'T: `attested` is deliberately **not** part of `EnvelopeSchema`, so a
  sender that writes one into its own JSON has it stripped by zod at the boundary — only a
  transport can set it, post-parse, from what the hub said. It is equally deliberately
  off-wire: every transport strips it in `send`, because relaying it would launder a
  container-enforced fact back into a forgeable claim. Transports that can attest nothing (dev
  WebSocket, in-memory) attach nothing, and every consumer treats absence as normal. The
  captured identity has two consumers: eviction here, and the attested-registration check in
  the note below.

  **TTL is demoted, not deleted.** Lifecycle events cannot cover dev-browser/WebSocket mode, an
  instance with no attestation, or a death the runtime never reports, so the heartbeat sweep
  stays as the backstop for exactly those. Related: `window-not-responding` gets a **bounded
  grace timer** rather than an instant eviction, cancelled by `window-responding`. A frozen
  renderer often recovers, and evicting on the first stall would make the MCP surface flap —
  advertising and retracting a desk's tools on every GC pause is worse than being ~15s late,
  which is exactly the trade the TTL already encodes. The grace default equals `appTtlMs`, so
  the one case lifecycle cannot decide immediately is never *slower* than the backstop.
  Cancellation is deliberately **uuid-tolerant**: a stall arms a timer against a named window,
  but the events that should cancel it may carry no name (application-scoped ones drop it by
  design, and nothing guarantees `window-not-responding` and `window-responding` agree on
  payload shape). A missed cancel is the worst failure available here — the timer outlives the
  entity and fires against a RELAUNCHED instance with the same container identity, evicting a
  healthy app. So armed timers are held as uuid → (window name → timer) and a nameless cancel
  clears the whole application's bucket. Nested rather than a composite string key on purpose:
  a flat key needs a separator no uuid or window name could contain, and that is the
  container's rule to make, not ours.

  **Destroying the corpse is unconditional, and that is the deliberate edge.** The best-effort
  destroy runs on every crash event the runtime reports, not only ones that matched a
  registration — so the kernel may force-close an entity that never joined the platform. That
  is the right blast radius *because* the kernel is the platform provider: it owns the
  container's entities, the target is already a crashed corpse, and gating on "did we have a
  registration?" would skip exactly the case where an app died before it finished registering
  yet still holds channel connections. The narrower alternative was considered and rejected on
  that ground.

  **The eviction fan-out this closes.** Eviction used to publish `capabilities.unregister` only
  on the kernel↔bridge link, but the router's `NativeResourceBridge` learns about unregistration
  by snooping `platform/control` — so a kernel-side eviction never tore down the dead app's
  native PrivateChannel, exactly the crash-translation hole 4B deferred. Both TTL and lifecycle
  evictions now route through one method that publishes to **both**, and it introduces no wire
  shape: it is the same frame an app publishes on graceful unregister, which the router already
  handles. It cannot echo (transports drop a participant's own publishes) and could not recurse
  even if it did (the instance is already out of the registry). Two containment choices worth
  stating: the watcher subscribes to a **candidate list** of events with each subscription
  wrapped individually — an event a given runtime does not emit costs that one event, never the
  set — and it narrates **every** event it observes, mapped or not, onto the kernel's activity
  feed, because which events a given entity mix emits is a question only a live run answers.
  It answered it: our desks are classic apps whose entity type is `window`, and a killed
  renderer fires **`window-crashed`**, not the `view-crashed` the 4B spike measured on a
  views-based harness — betting on the spike's event name alone would have shipped a watcher
  that never fired. One death also arrives as a **cascade** (`window-crashed`, then
  `application-crashed`, `application-closed`, `window-closed` within ~60ms); eviction is
  idempotent, so only the first takes anything, which is why the watcher's feed line reads
  "evict signal" and only the control plane claims an eviction happened. Measured on the live
  run: kill → eviction ~100ms, kill → the tool gone from a connected MCP client ~290ms, against
  a 15s TTL — and with a native `gallery://ticks` stream running, the ticks stopped on the same
  edge and a fresh subscription re-engaged natively afterwards, proving the router's watch was
  torn down rather than left dangling. The watcher is constructed at the composition root
  (kernel boot, behind `isOpenFin()`) and handed to the control plane as a `LifecycleSource`
  seam, so `@platform/kernel` keeps zero OpenFin dependency and eviction stays a plain method
  call in tests. app-direct and dev-browser are byte-identical to before.

- **Attested registration (Stage 4C-2)** (decided 2026-07-26). 4C-1 captured container identity;
  this enforces it. Registration is the message worth binding to a real identity — it mints the
  MCP surface an agent then trusts — so the kernel now checks the claimed `appId` against the
  `(uuid, name)` the runtime stamped on the envelope. The pre-existing check compared
  `registration.appId` to `env.source.appId`, but the sender writes *both*, so all it ever
  bought was internal consistency of a message; `env.attested` is the first identity in this
  system the sender did not author.

  **Why the check lives at the kernel, and what it covers.** The kernel is the only tier that
  still sees the true envelope source in kernel topology — the bridge sees the kernel, by design
  (delegated trust). Under OpenFin the topology is always kernel (the bridge refuses to start
  otherwise, because the container bus is the kernel window's hub), so every container
  registration meets this check. App-direct exists only on the dev hub, where the .NET bridge is
  the registration authority, nothing is attested (`attested` is in-process and never on the
  wire), and the honour-system `env.source` check is all there is. Three app→kernel messages carry authority and all three now
  run the same helper, so they cannot drift into three rules: **registration** (mints MCP
  surface), **`task.complete`** (its payload becomes the authoritative task result), and
  **`capabilities.unregister`** — which destroys an app's MCP surface and, through the control
  leg of eviction, tears down its live native streams. That last one matters because
  registrations ride the shared `platform/control` topic, so any app in the container can see a
  peer's `instanceId`; before this, knowing it was enough to unregister the peer. Heartbeats are
  pointedly *not* gated: they carry no authority, only refreshing `lastSeenAt` for an instance
  that already passed at registration, so gating them would put a policy decision on the hottest
  path in exchange for nothing.

  **One claim attestation cannot catch, closed in the registry.** A rogue can tell the truth
  about itself — its own appId, its own container identity — and lie only about which
  *instance* it is. Since the registry keys by `instanceId` and treats re-registration as an
  idempotent upsert, that would have handed it a peer's registry slot along with the
  attestation stored there, after which the peer's real crash event could evict nothing.
  `KernelRegistry.register` now refuses an upsert whose existing entry belongs to a different
  app, and the kernel turns that into an `UNAUTHORIZED` refusal. Identity checks upstream could
  never have caught it, because every field the rogue asserts about itself is true.

  **Launch-on-intent forces a name rule, and that is the interesting part.** A naive
  `attested.uuid === appId` would have been wrong: `OpenFinWindowLauncher` opens a desk with
  `fin.Window.create({ name: appId })` from the *Interop Router's* application, so a
  launch-on-intent desk is a child window of the router and attests as
  `{ uuid: 'interop-router', name: 'fx-trader' }` — its appId is in the name, not the uuid. A
  uuid-only rule would have rejected precisely the apps the platform launched itself. But a name
  alone is not enough either: any window of an application can create more windows and views under
  its uuid with names of its choosing (the renderer's `fin.View.create` uses the caller's own uuid
  and any name), and a desk the router launched IS a window of the router's application. So the
  router reports each window it is about to launch (`kernel.query.launch { name, appId, launchId }`, before
  the window exists, so the window never connects unvouched), the kernel records it in a launch
  ledger, and under a hosting uuid a name is the app the ledger records for it and nothing
  otherwise (`attestedAppId`, over an explicit allow-list of hosting uuids,
  `DEFAULT_HOSTING_UUIDS`, currently just the router). The entry goes when the container reports
  the window ENDED (crashed, closed, destroyed — never a grace-period or TTL eviction, after which a
  live desk would otherwise lose its app id for good), or when the router reports that launch
  aborted (the abort names its launch id and removes only the entry that launch created). Further
  rules close the ways a name could still be borrowed: the report is accepted only from the router
  ROLE; it is refused when a live connection already holds the name (report-before-create would
  vouch for it); the first report wins; the entry vouches only for the entity type the launcher
  creates (a `window` — windows, views and frames share one name namespace per uuid,
  `browser-process.js` `entityExists`, so the check matters for a later entity reusing a name);
  and an entry no vouched-for connection of its entity type has claimed within 120 s is dropped (only a
  window or view the runtime vouches for — not an outside process, not an iframe — completes a pending
  launch or counts as holding a name at report time), the backstop for an abort that
  never arrived. One function and one ledger serve this check and the bus hub's app ids. The kernel is deliberately absent from it — as a platform provider it creates no
  windows in this design, so it hosts nothing to vouch for. The set is an option rather than a
  constant because it is a property of a deployment's platform components, and an empty array
  is a meaningful, stricter value.

  **Unattested stays permissive, and the property is honestly scoped.** The dev WebSocket hub
  and the in-memory transport cannot attest anything; refusing there would not harden the
  container, it would outlaw dev-browser and app-direct mode. So enforcement is exactly as
  strong as the plane a message arrived on — under OpenFin every app-facing frame is attested,
  and everywhere else this is a no-op. That is the same opportunistic-attach stance 4A took for
  native delivery, applied to policy.

  **A refusal is now a distinct error code.** `UNAUTHORIZED` joins the taxonomy (mirrored in the
  C# `ErrorCodes`), and the satellite ingress gate — which carried a comment saying production
  would add one rather than overload `VALIDATION_FAILED` — was switched to it in the same
  change. The distinction is real for a client branching on `code`: a malformed message is the
  sender's mistake and can be fixed by sending a better one, whereas a policy refusal cannot be
  reshaped past. Refusals are loud by design (an `unauthorized` line on the kernel's activity
  feed naming both the claim and the attested identity) because that is a security event a
  reviewer will look for.

- **The registration API owns the minimal author's ergonomics** (decided
  2026-07-16; was "Platform-API ergonomics for the minimal author"). All three
  warts fixed in one change: (a) `IntentToolSpec` gained an optional `handler` —
  when present, `registerIntentTool` wires the intent listener itself off
  `spec.intent` (behind the same input validation a request tool gets, unwired by
  `unregisterTool`), so the intent name is declared exactly once;
  `addIntentListener` stays public for genuinely decoupled listeners. (b) `input`
  is optional, defaulting to the empty object schema — the handler argument stays
  typed as an empty object, never `any`. (c) `ResourceTemplateSpec` is generic
  over `uriTemplate`: template-literal inference types `read`'s variables and
  `complete`'s keys from the `{var}` names, so a misspelt variable is a compile
  error. All in-repo apps use the new forms; the old forms remain valid API,
  not a compatibility layer.
- **Icon `src` is scheme-allowlisted at registration; SVG sanitization stays the
  client's job** (decided 2026-07-16; was "inline SVG icon sanitization…").
  Registration rejects any icon `src` that isn't `https:` or `data:image/*` —
  closing the unambiguous holes (`javascript:`, `data:text/html`, `http:`,
  `file:`) at the boundary the platform owns, where schema validation already
  lives. Deliberately NOT sanitization: a `data:image/svg+xml` payload can still
  carry active content, and rendering it inert (sandbox, CSP) remains the
  consuming MCP client's responsibility — the production posture should still
  verify the real client does so.
- **zod is a peer dependency, `^4`, and the representable subset is documented**
  (decided 2026-07-14; was parts (a)/(b) of "the zod contract with LoB app teams").
  `zod` moved from a hard `dependency` to a `peerDependency: ^4` (with a dev
  dependency for the workspace's own build) on `@platform/platform` and
  `@demo/fx-contracts` — the two packages that call `z.toJSONSchema()` on an
  app-authored schema, where a duplicate/mismatched zod instance would fail at
  runtime. `@platform/interop`/`@platform/kernel` keep zod as a normal dependency:
  their zod validates the platform's *own* wire envelopes, never an app's schema, so
  a separate instance is harmless. APP-TEAMS.md gained a "bring your own zod (v4)"
  setup section stating the peer requirement and the representable subset
  (`.transform()`/refinements validate in-handler but never reach the wire schema).
- **Output schemas are required guidance for intent tools** (decided 2026-07-12;
  was: "asymmetric output-schema enforcement between the desks"). fx-sales now
  registers an output contract like fx-trader, and APP-TEAMS.md prescribes it:
  declare an output schema; the bridge enforces results against it, so MCP clients
  can trust `structuredContent` regardless of which app answers.
- **Order status is one published vocabulary, not three local conventions**
  (decided 2026-07-12). `@demo/fx-contracts` publishes `OrderStatus`
  (`PENDING_APPROVAL | QUOTED | FILLED | REJECTED`) and the single
  `create-fx-order` output contract both desks register. The mechanical forcing
  function: the bridge advertises ONE `outputSchema` for a merged tool (the primary
  provider's) while validating each call against the answering provider's — so
  same-named tools across desks must share an output contract, or the advertised
  schema lies about runtime results. App *input* schemas deliberately stay
  app-local; only the shared surface is shared.

```
┌─────────────────────────────  Desktop  ─────────────────────────────┐
│                                                                     │
│  ┌───────── OpenFin container ─────────┐   ┌──────  .NET 10  ─────┐ │
│  │ ┌──────────────┐  ┌──────────────┐  │   │  Platform.Server    │ │
│  │ │  fx-trader   │  │  fx-sales    │  │   │  ┌────────────────┐  │ │
│  │ │  (React)     │  │  (stretch)   │  │   │  │ MCP endpoint   │◄─┼─┼── MCP client
│  │ ├──────────────┤  ├──────────────┤  │   │  │ (streamable    │  │ │   (Claude, etc.)
│  │ │ @platform/*  │  │ @platform/*  │  │   │  │  HTTP)         │  │ │
│  │ └──────┬───────┘  └──────┬───────┘  │   │  └───────┬────────┘  │ │
│  │        │    platform bus │          │   │  Mcp.Core: catalogs  │ │
│  │        ▼                 ▼          │   │  Platform.Core: bus  │ │
│  │  bus hub (Channel platform-bus) ◄───┼───┼─► OpenFin.Net.Adapter│ │
│  └─────────────────────────────────────┘   │  (or WS hub in dev)  │ │
│                                            └──────────────────────┘ │
└─────────────────────────────────────────────────────────────────────┘
```

## Projects

This document explains *why* each of these is shaped as it is. For the inventory — what a component
owns, refuses, deliberately does not own, and is known to lack — see
[docs/CAPABILITIES.md](docs/CAPABILITIES.md), which is written to be searched rather than read. For
the whole system on one page, and a request followed through the library internals, see
[docs/DIAGRAMS.md](docs/DIAGRAMS.md).

| Path | What it is |
|---|---|
| `packages/interop` | TypeScript interop library: the **platform bus** (envelope protocol over pluggable transports) and an **FDC3-like router** (intents, channels, broadcast) built on top of it. |
| `packages/platform` | The **platform API**: MCP capability registration (`registerIntentTool` / `registerRequestTool` / `registerResource` / `registerResourceTemplate`), tool hosts, resource hosts, heartbeating. Apps call this at startup. |
| `apps/fx-trader` | React 19 + Vite frontend: FX order ticket, blotter, quote panel. Registers its capabilities with the bridge on startup. |
| `dotnet/src/Platform.Core` | Protocol-neutral platform machinery: capability registry (with liveness/TTL), invocation broker (correlation, timeouts, retries), provider resolution, resource/sampling coordination, bus transports, wire contracts. |
| `dotnet/src/Mcp.Core` | The MCP projection on top of it: tool catalog, resource-template catalog, task store, elicitation seam, session log routing. References `Platform.Core`; never the reverse. |
| `dotnet/src/Fdc3.Core` | The FDC3 Desktop Agent Bridging projection: spec-shaped types and the error vocabulary, frame codec, connection registry and per-agent quotas, the intent catalog and router, peer fan-out, loop guard, and the container-origin remote-intent path. References `Platform.Core` only — never `Mcp.Core`. |
| `dotnet/src/Platform.Hosting` | The `IProtocolSurface` seam the host composes protocol front ends through. One interface, an ASP.NET dependency, and nothing else — so `Mcp.Server` and `Fdc3.Server` implement it without seeing each other. |
| `dotnet/src/Mcp.Server` | The MCP **front end** as a server library: the dynamic MCP server, `/mcp` endpoint, per-session lifecycle, and `McpSurfaceMap` (the SDK ↔ wire mapping). `AddMcpSurface()`/`IProtocolSurface`. |
| `dotnet/src/Fdc3.Server` | The FDC3 **front end** as a server library: the `/fdc3` WebSocket endpoint, socket handler and idle-sweep worker. `AddFdc3Surface()`/`IProtocolSurface`. |
| `dotnet/src/Platform.Server` | ASP.NET Core **composition root only**: Kestrel + Serilog, the platform bus (transport selection, dev `/bus` hub, the bridge's seat), the neutral core services both surfaces project, and the health endpoints. Mounts the surfaces; knows how neither is built. |
| `dotnet/tests/Platform.Core.Tests` | xUnit tests for registry, broker, protocol — cannot see `Mcp.Core`, which is what proves the neutral half stands alone. |
| `dotnet/tests/Mcp.Core.Tests` | xUnit tests for the MCP projection (catalogs, tasks, elicitation, log routing). |
| `dotnet/tests/Fdc3.Core.Tests` | xUnit tests for the FDC3 projection (frame codec, connection state machine). Single project reference, same proof as `Platform.Core.Tests`. |
| `manifests/` | OpenFin platform/app manifests. |

Libraries are build-time only (npm workspaces + TS project references) — no packaging/publishing.

### The core is two assemblies, and the arrow points one way

`Platform.Core` is the platform machinery a bridge would still need **if MCP did not exist**;
`Mcp.Core` is the MCP projection layered on top. `Mcp.Core` references `Platform.Core`. There
is no reference the other way, and there must never be — that project reference *is* the
boundary. A rule kept by convention drifts; a rule kept by the compiler cannot.

**The test for which half a type belongs in is not "does it touch the MCP SDK"** — nothing in
either core does; SDK mapping lives only in the MCP front end (`McpSurfaceMap` in `Mcp.Server`).
The test is: **would a second, non-MCP front end still need this?**

- Neutral, therefore `Platform.Core`: the bus and wire contracts, the capability registry and
  launch directory, invocation dispatch, provider resolution (targeting, ambiguity, schema
  validation), deferred-invocation correlation, and — less obviously — `ResourceCoordinator`
  and `SamplingCoordinator`. Both look MCP-flavoured by name, but what they actually own is
  channel demand/listener-count lifecycle and the app→bridge leg over the bus; the MCP-shaped
  halves (`notifications/resources/updated`, `sampling/createMessage`) live in the Server.
  `ControlPlane` depending on `IResourceCoordinator` is the proof: neutral machinery needed it.
- MCP projection, therefore `Mcp.Core`: `ToolCatalog` and `ResourceTemplateCatalog` (which
  project the registry into `tools/*` and `resources/templates/*` surfaces), the task store,
  the elicitation gate, and the session log router.

When a neutral type appears to need an MCP-shaped one there are exactly two honest moves:
conclude the type was neutral all along and move it down, or put a **seam interface** in
`Platform.Core` with the MCP implementation above it. `ISamplingBroker` and `IInteractionGate`
are that pattern already — a neutral statement of the *need*, implemented where the vocabulary
lives. Adding a `Platform.Core → Mcp.Core` reference is never the third option.

`Platform.Core.Tests` carries a single project reference, deliberately: a suite that *cannot*
compile against `Mcp.Core` is a standing proof that the neutral half stands alone.
`Mcp.Core.Tests` may see both.

### The FDC3 surface is a second front end, not a second system (`Fdc3.Core`)

`Fdc3.Core` hosts a WebSocket endpoint (`/fdc3`) that external Desktop Agents connect to and
speak **FDC3 Desktop Agent Bridging** over. It references `Platform.Core` and *only*
`Platform.Core` — never `Mcp.Core` — which is the whole reason the two-assembly split
happened before any FDC3 code existed. `Mcp.Core` and `Fdc3.Core` are siblings that meet
exactly once, in the `Platform.Server` composition root. `Fdc3.Core.Tests` carries a single
project reference for the same reason `Platform.Core.Tests` does.

**"The satellite never speaks FDC3" holds, unamended.** That rule is *directional*: what it
forbids is the .NET side joining the container's interop fabric as a participant, so that the
kernel/router stays the only translator on the container-facing edge. Nothing here touches
that edge — inward it is still `kernel.ingress` → router → app, still our envelopes. An FDC3
dialect spoken *outward*, to clients that were never in the fabric, is a different boundary,
and it is enforced by the assembly graph rather than by discipline: the neutral core cannot
acquire FDC3 vocabulary, because it cannot see the assembly that holds it.

**The bridge assigns identity; a client only ever proposes it.** An agent's `handshake`
carries a `requestedName` and the bridge answers with an *assigned* name in
`connectedAgentsUpdate`. This is conformance, not local policy — the spec makes the bridge
"ultimately responsible for assigning each Desktop Agent a name", and stamping
`meta.source.desktopAgent` on everything it forwards is precisely what stops one agent
impersonating another. It is also the outward restatement of Stage 4C-2's container rule:
identity comes from the plane, never from the claim. Two agents cannot hold one name — the
second claimant is derived (`acme` → `acme-2`) or refused, never merged onto the first — and a
remote app can never collide with, target or unregister a container app, because a remote app is
never registered at all. Bridging has no `addIntentListener`, so an agent never declares its apps
to us; that exclusion is structural rather than a filter. (`AgentNames.QualifyRemoteAppId` reserves
the `ext:<agent>/<appId>` namespace for a path that would need one — nothing calls it today.)

**Trust posture: an external agent is an unattested plane.** Container apps get
container-attested identity (the container bus hub stamps each connection's runtime `(uuid, name)` on every envelope it delivers); none of
that survives a WebSocket. The spec requires the socket to be bound to loopback, but loopback
is not an authorisation boundary — every process on the desktop can reach it, which is exactly
why the spec offers optional JWT. `IAgentAuthenticator` is the seam; the default is dev-open
and **fails closed** if authentication is switched on without a verifier, because the
dangerous configuration is the one that looks secure and is not.

**Connection is a state machine, and its terminal states differ.** `Connecting →
Authenticating → Active ⇄ Degraded → Draining → Closed`, with `Rejected` reachable only from
the pre-`Active` states. `Degraded` exists to separate "slow" from "gone" — the same grace-timer
judgement 4C-1 made for `window-not-responding`, and for the same reason: flapping a whole
agent's population in and out of discovery is worse than being a few seconds late. `Rejected`
is not `Closed`: an agent that never joined was never announced, so its departure must not be
either. Per-session sends are serialized through one pump draining a **bounded** channel, so a
peer that stops reading costs a fixed number of queued frames and never the heap.

**A Desktop Agent need not be a desktop process, and loopback stops containing it.** The
standard reasons about agents as local processes and leans on loopback binding to keep the
socket off the network. A browser-hosted Desktop Agent — a portal page fronting the apps it
frames, which is a shape we intend to serve — satisfies every word of that and defeats its
intent: `ws://localhost` is a potentially-trustworthy origin, so an `https` page reaches us with
no mixed-content block (measured, not assumed), and a WebSocket handshake is not subject to
CORS. Without a local rule, any page the user visits could complete the connection protocol and
raise intents across their desk.

Hence `Fdc3:AllowedOrigins`, applied before the upgrade so a refusal is a readable `403` rather
than an opaque socket close. Three design points carry the decision. **Absence of the `Origin`
header admits unconditionally**, because browsers always send it and native agents never do —
that asymmetry is what lets an operator scope browser access without a single local desk
noticing. **A present `Origin` is admitted only if listed, and an empty list admits no browser
origin**: because absence already protects native agents, the safe default costs them nothing,
whereas a list that admitted every page until someone configured it would protect nothing on the
day it matters. And precisely because absence admits, **this is scoping, not authentication**: any
native process can omit the header. It is deliberately layered *under* the connection protocol
rather than expressed in it, since bridging defines no notion of an origin and a non-standard
handshake field would break conformance for every agent that validates our frames. The
authorisation boundary remains JWT auth. No wildcard syntax is offered: an allowlist that one
careless `*` can widen to everything is not worth the ergonomics.

**The rule is shared, and `/mcp` takes it too.** `OriginPolicy` lives in `Platform.Core.Admission`
because both front doors need it and neither may reference the other. The MCP transport requires
it outright (2026-07-28 `basic/transports/streamable-http.mdx`: "Servers **MUST** validate the
`Origin` header on all incoming connections to prevent DNS rebinding attacks", and "If the `Origin`
header is present and invalid, servers **MUST** respond with HTTP 403 Forbidden"), and the SDK does
not do it, so `McpProtocolSurface` wraps every endpoint `MapMcp` produces (POST, and the GET and
DELETE of an initialize-handshake session) with the same check against `Bridge:McpAllowedOrigins`
(empty by default, `403` with body `origin not allowed`). Same threat, same rule, same
safe-by-default list: the browser the rule exists for is the one that cannot be trusted to be
absent.

Bridging is `@experimental` — exempt from FDC3's versioning and deprecation policies, with
breaking changes permitted between versions. Every spec-shaped type and the frame codec
therefore live inside `Fdc3.Core` and nothing outside it may depend on a bridging message
shape, so a wire migration stays a leaf change. Coverage, deviations and the pinned version
are in [docs/FDC3-COVERAGE.md](docs/FDC3-COVERAGE.md).

### The intent surface is a projection, and it proves "apps can't tell the plane" (Stage 5 batch 2)

`IntentCatalog` answers `findIntent`/`findIntentsByContext`/`raiseIntent` for connected agents,
and it owns no routing rules of its own: it is a thin FDC3 dialect over the same
`IProviderResolver` + `IInvocationDispatcher` the MCP surface uses. `findIntent` is a registry
query over `binding.intent`; `raiseIntent` is the same resolve → validate → dispatch pipeline
with a different front door. If it had grown a second registry, a second dispatcher, or its own
ambiguity policy, the projection idea would have failed — so it deliberately did not.

The load-bearing insight is that **an external FDC3 raise reaches the identical container handler
with identical bytes as an MCP `tools/call`** — which is why the desks needed *no* change to
answer FDC3 agents. The mechanism is a single symmetry with the dispatcher: an MCP call's
arguments never carry the FDC3 `type` (the binding owns it; the dispatcher stamps it downstream),
so the catalog strips `type` from the inbound context before validating against the registered
`inputSchema`, and the dispatcher re-stamps it. Validation and the delivered bytes are then
byte-identical across both planes. On the way back, the app's result is delivered as the
`IntentResult.context` as-is — the result leg needs no app change either.

Three consequences worth recording. **The raise is two-phase** because `IntentResolution.source.
instanceId` MUST be set: a running provider's instance is known at raise time so phase 1
(`raiseIntentResponse`) answers early, while a launch target's resolution rides its completed
result (the instance does not exist until the launched app registers). **The bridge never
resolves ambiguity** — `raiseIntentRequest` MUST carry `app`, so the resolver is always called
pre-targeted. And **error mapping is phase-split** (`Fdc3ErrorMap`): resolution failures wear a
`ResolveError`, result failures a `ResultError`. The one genuinely open case is a post-connection
policy refusal — bridging has no member for it, so `UNAUTHORIZED` maps to
`ResolveError.IntentDeliveryFailed` as the least-wrong choice. That one is **still open**: batch 3
came and went without forcing the question, because a refusal is only reachable once remote agents
face attested registration, which they do not yet. It is tracked in TASKS.md "Open, still" rather
than pinned to a batch that has already shipped.

**The error vocabulary is a type, not a convention** (`ResponseErrorDetail`). Both fields the spec
draws from `api/common.schema.json#/$defs/ErrorMessages` — `payload.error` and every item of
`meta.errorDetails` — are that type, which has no public constructor: the only way to obtain a
value is a membership check against the union the spec's own generator emits. The reason it is a
type rather than a documented rule is empirical. `meta.errorDetails` was `IReadOnlyList<string>`,
its schema description reads "Array of error message strings", and every site that filled it was a
site that had just worked out *why* something failed — so it accumulated prose ("no response
before the peer deadline") and a bridging agent that validates its frames would have rejected every
error response the bridge sent. A `string` parameter takes whatever is nearest to hand, and at a
failure site the nearest thing is always the explanation.

That explanation is not discarded, because it is the half a human reads: it goes to the log at
every emission site, and on the container's own remote-intent link — a message shape we own rather
than one the spec fixes — to an `errorDetail` field beside the literal. Prose in a field designed
for prose, vocabulary in a field the schema closed. The independent proof that the
wire is genuinely FDC3-shaped is `packages/fdc3-agent`, a TypeScript reference agent whose
golden-JSON fixtures are shared with the C# `IntentWireGoldenTests` and whose live e2e raises into
a real bridge with no code shared with it.

**The other direction (inside → out) is `findIntent` fan-out, because the spec leaves no choice.**
FDC3 Desktop Agent Bridging has **no `addIntentListener` message** — an agent never declares its
apps to the bridge (`addIntentListenerRequest` is *api*-only, an app talking to its own local
agent; there is no bridging variant). The only discovery mechanism the spec defines is
**`findIntent` fan-out**, collated by the bridge. So the bridge became a real multi-agent hub: it
can now *initiate* requests to agents (`AgentSession.AwaitResponses`/`TryRouteResponse`, correlated
by requestUuid — the mirror of batch 2's agent-initiated direction), and `IntentRequestRouter` asks
the container's own catalog **and** every other connected agent in parallel, each within a per-agent
deadline strictly inside the caller's, collating with the spec's own `meta.sources`/`errorSources`
partial-result disclosure — a slow peer becomes an `errorSource`, never a stall. A raise pre-targeted
at a remote agent is forwarded down its socket and its two-phase answer relayed back. Registering
remote apps into `CapabilityRegistry` was the tempting shortcut and is deliberately **not** taken:
it would be a non-standard extension, and it would leak remote apps onto the MCP surface (so the
"FDC3 bridge doesn't extend MCP" rule holds structurally, not by a filter). The performance cost of
fan-out is real and known — the spec's per-agent timeouts exist for it — but the answer if it bites
is a **bridge-side cache invalidated on `connectedAgentsUpdate`, behind the same wire, not a
protocol extension**. That seam is deliberately swappable; the reasoning is loud in
`IntentRequestRouter`'s header and in [docs/PRODUCTION-READINESS.md](docs/PRODUCTION-READINESS.md).

### The routing key is `meta.destination`, and the fan-out is only the `else` arm

The fan-out above is one of **two** branches the spec gives the bridge, and for a long while it was
the only one implemented. `agent-bridging/spec.md:887` decides between them on a single field: *"if
the message includes a `meta.destination` field, forward it to the specified destination agent,
annotate the request as requiring only a response from the specified agent"*, **else** *"forward it
to all other Desktop Agents"*. We routed a raise from `payload.app.desktopAgent` and never read
`destination` at all.

That went unnoticed because the two agree for a conformant raise — `:531` makes the sending agent
copy its `app` argument into `meta.destination`, so either field lands on the same agent — and
because our own reference agent omitted the field entirely, which made it unable to detect a bridge
that ignored it. (Fixing the reference agent to send it is the same move as making its payload
schemas `.strict()`: an implementation that only ever sends the redundant copy is not evidence about
the field that matters.) **Discovery** is where the branches genuinely part company:
`findIntent`/`findIntentsByContext` have no `payload.app` at all, so `meta.destination` is the only
way to express "ask just this agent", and fanning such a request out returns candidates from agents
the caller deliberately excluded — while spending the caller's budget on them.

Three calls worth recording. **Read `destination` first, fall back to `payload.app`** rather than
requiring the spec's field: the fallback costs nothing and a client that sends only the payload
target still routes correctly. **The container is an addressable agent**, so a destination naming
`ContainerAgentName` means its registry and no peer — the exact mirror of naming a peer, which means
that peer and not the registry. And an unconnected destination is **refused**
(`ResolveError.DesktopAgentNotFound`, the same literal a pre-targeted raise already answers) rather
than widened back to a fan-out, because silently answering a broader question than the one asked is
the failure mode this whole item exists to remove.

The one place the letter of the spec looks odd and is followed anyway: the single-destination branch
carries **no source exclusion** — that clause lives only in the `else` arm — so an agent naming
itself as its own destination is asked and answers about its own apps. It is useless but harmless,
and refusing it would need an error member the closed 24-member vocabulary does not have. Inventing
one is exactly what breaks agents that validate.

### Silence is only an answer where the spec defines no response

Two of this bridge's conformance gaps turned out to be the same mistake wearing different clothes:
treating "we do not do that" as a reason to say nothing. The distinction that resolves both is not
*implemented vs not* but **what the exchange promises its caller**.

Bridging defines twelve exchanges. For `broadcast` and the two `PrivateChannel` event messages there
is no response frame in the schema at all — nobody is waiting, and dropping them is conformant.
`open`, `findInstances` and `getAppMetadata` are Request/Response: the caller *is* waiting, and
silence costs it a full client-side timeout to learn something the bridge knew on arrival. Worse
than slow, it is **undiagnosable** — silence from a bridge that does not implement an exchange is
byte-identical to silence from one that is merely overloaded. So the three now answer
`ResolverUnavailable`, and the Request-only ones still do not.

Not implementing them stays the right call, and it is a scope decision rather than a gap: a
`findIntent` candidate **is** an `AppMetadata` and carries `instanceId` when the provider is
running, so `findInstances` and `getAppMetadata` are second routes to what an intent caller already
holds, and `open` launches without an intent, which is outside the remit that justifies this bridge.
Only the silence was ever the defect.

The literal is `ResolverUnavailable` for the same reason the quota refusal uses it — *"not currently
able to handle the request"* is the only member of the closed union that describes the situation —
and the choice is only available because that member sits in **both** `OpenError` and `ResolveError`,
which is what lets one literal serve all three exchanges' error payloads. What a client cannot do is
tell any of the three causes apart, and that is recorded rather than papered over.

**The duplicate `requestUuid` control is the same lesson from the other end.** It sat open for two
batches on the premise that refusing a duplicate needed an error member FDC3 does not have. The
premise was wrong, and reading the spec is what showed it: the retention rule
(`spec.md:788` — *"MUST retain a record of `requestUuid` fields for request message, until the
request is fully resolved"*) says how long to remember, the uniqueness rule (`:743`) puts the
obligation on the sender as a SHOULD, and the only invalidity rule (`:745`) is about **omission**,
never repetition. Together they describe a bridge that suppresses a duplicate *while the first is in
flight* and says nothing — because the first request is still running under that very id and will
answer on it. One id, one answer. No literal needed, and no memory beyond what the spec already
mandates: an id set bounded by the in-flight quota, rather than a cache of responses whose size
nobody could name.

A repeat arriving after resolution is therefore dispatched as a fresh request. That is not a
residual gap but the spec's model, and it is pinned by a test so a future "helpful" widening into a
replay cache cannot happen quietly — that widening is also the point at which a hosted, multi-instance
bridge would need shared correlation state, which
[docs/PRODUCTION-READINESS.md](docs/PRODUCTION-READINESS.md) now spells out.

### A result type is a declaration, and absence is one too

FDC3 lets a caller narrow discovery by what an intent hands BACK:
`findIntent(intent, context, resultType)`, filtered against `AppMetadata.resultType` — *"The type
of output returned for any intent specified during resolution"* (`api.schema.json`). Nothing about
a handler's *implementation* can supply that. A tool's `output` zod schema is the nearest
candidate and it is the wrong one: it describes the SHAPE of an answer, while a result type is a
NAME from a shared context vocabulary — two apps returning different shapes may honestly claim the
same name, and one app may keep its name across a shape change. Deriving one from the other would
mean inventing a name (from the tool name, say), and an invented name is a claim no app team ever
made. So `resultType` is **declared**, as an optional field on the intent binding beside the
`intent` and input `contextType` it completes: it is the FDC3 half of the contract, and a
request-bound tool has neither an `AppMetadata` to carry it nor a `findIntent` to be filtered by.

The filter is exact string equality. The spec's own conformance suite settles it — an app
registered `cTestingIntent(testContextX) => testContextZ` is the only answer to
`findIntent("cTestingIntent", testContextX, "testContextZ")` (`api/conformance/Intents-Tests.md`)
— so there is no prefix, case-insensitive or subtype relation to be clever about.

**The load-bearing decision is what an app that declared nothing means.** It means *unknown*, and
unknown is not a match: such an app is excluded from every result-typed query, though it stays
fully discoverable when no result type is asked for. The same conformance table says so (its app
**G**, registered with no result, is excluded from result-typed searches of the intent it shares),
and it is the honest reading regardless — reading silence as "matches" would hand a caller who
asked for a chart back an app that may never produce one, which is the failure direction the MUST
exists to prevent. The visible cost is deliberate: a launchable **latent** has no binding at all,
so result-typed discovery sees only what is running, and an app team that skips the field is
invisible to callers who use it. That cost is the incentive to declare it, and it is cheaper than
a lie.

**Channels are the one exception to exactness, and it widens in one direction.** FDC3 spells a
channel result `"channel"` or `"channel<contextType>"` (`api/spec.md`), and the spec's only
non-exact filter rule covers them: *"If intent resolution to an app returning a channel is
requested without a specified context type, the desktop agent MUST include both apps that are
registered as returning a channel and those registered as returning a channel with a specific type
in the response"* (`api/ref/DesktopAgent.md`). So a bare `"channel"` request matches
`channel<anything>`; a `"channel<X>"` request does not fall back onto a bare `"channel"`
declaration, because an app that promised only "a channel" has not promised one carrying `X` —
widening that way would reintroduce exactly the wrong-answer failure the MUST exists to prevent.
The conformance suite pins both halves against one app set:
`findIntent("sharedTestingIntent2", testContextY, "channel")` returns **E** (`=> channel`) and
**F** (`=> channel<testContextZ>`), while the same query with `"channel<testContextZ>"` returns
**F** alone (`2.0-FindIntentAppDByResultChannel1`/`2`). Nothing crosses between the channel and
value vocabularies in either direction.

See *"An intent result can be a channel"* below for what makes such a declaration checkable rather
than a promise: the binding names the app-hosted channel too, and the platform — not the handler —
returns it.

The same rule runs on both origins. `IntentCatalog` applies it per APP rather than per capability
group (a group merges same-named tools from several apps, and the field is a per-app claim, so
answering with the group primary's value would attribute one desk's contract to another), and the
kernel's `KernelRegistry` applies the identical rule to the container's own half of a container
app's `findIntent`. A container app and an external agent asking the same question about the same
desks must get the same answer, or "you cannot tell which plane you are on" stops being true for
discovery.

### A context is judged by the standard's own schemas, and leniently

A raise carries a context, and until now the only real gate on it was the *target's* registered
`inputSchema`. That is sound for a container app and vacuous for the two cases that matter most: a
raise forwarded to a peer agent, and one the container sends outward. Bridging has **no
`addIntentListener`** — an agent never declares its apps to a bridge — so a remote app's schema is
not something we could consult even in principle. What is left is the vocabulary both sides already
share, and the spec asks for exactly that: *"Where this contract is enforceable by schema (for
example, return object types), the FDC3 API implementation SHOULD enforce compliance and return an
error if the interface is not met"* (`api/spec.md`).

**The check is the vendored files, not a transcription of them.** `ContextSchemaCatalog` loads the
standard context schemas out of `spec/fdc3/v2.2.3/packages/fdc3-context/schemas/context/` and
evaluates against them through `SchemaCheck` — the same evaluator and the same five-violation
failure vocabulary the MCP surface uses for tool arguments, so a rejection reads the same whichever
contract broke. They are **embedded resources**, taken straight from the spec tree by the csproj
rather than copied into the project: the vendored tree stays the single source, and "deployed
without its schemas" stops being representable — the resources are inside `Fdc3.Core.dll` or the
build never saw them, with no working directory or publish profile in between. A build glob that
matched nothing would still yield a valid assembly, so the catalog refuses to construct without
them and `AddFdc3Surface` builds one eagerly at registration. **Silently validating nothing is the
one outcome worse than refusing to start**, because every raise would then be waved through by a
bridge whose docs still claim the check. `api.schema.json` is embedded alongside for a mechanical
reason: `action.schema.json` references `../api/api.schema.json#/definitions/AppIdentifier`, and
JsonSchema.Net resolves references while *building* a schema, so its absence is not a narrower
check but a catalog that will not construct. That eager resolution also dictates the loading shape —
documents are built on demand through the registry's `Fetch` hook, which resolves out of the
embedded set and **refuses to fetch anything else**. Every `$id` in the set is a live URL on
fdc3.finos.org, and the failure being designed away is a missing document quietly becoming a network
call that validates a raise against whatever the website serves today.

**Leniency is the load-bearing half, and it is the spec's, not a concession.** The base context is
`"additionalProperties": true`, and the standard is explicit that derived types "define the minimum
set of fields a context data object of a particular type can be expected to have, but this can
always be extended with custom fields as appropriate" (`context/spec.md`). So the gate is a floor:
an `fdc3.instrument` carrying a desk's own annotations passes, and a validator that rejected it
would break traffic the standard blesses. In the same spirit an **unknown `type` is not an error** —
the vocabulary is open by design ("For non-standard types… the convention is to prefix them with an
organization-specific namespace, e.g. `blackrock.fund`") and this container's own desks trade in
`demo.fx.order` and `gallery.banner`. An unrecognised type degrades to the base schema, which is
why turning this on was a no-op for every desk in the repo.

**Both origins are gated, and so both gates need to be distinguishable.** A container app's raise
meets the same rule an external agent's does — consistency is the argument, and the outbound
direction sharpens it: catching a malformed `fdc3.instrument` at the desk that built it beats a
peer's refusal relayed back two hops later. Where a container app *is* the target, the two gates
now stack, and their order is deliberate: the standard-context check is a fact about the **context**
(is this a well-formed `fdc3.instrument`?), needs no target, and gives the same verdict for every
candidate, so it runs first; the registered `inputSchema` is a fact about the **app** (does this desk
accept it?). FDC3 gives both the same error literal — `ResolveError.MalformedContext` is its only
member for an unusable context — so the distinction lives where it can: gate 1's detail names the
standard schema, gate 2's names the app, and the log carries both.

One boundary is deliberate. **Results are not gated.** An intent result is the app's own structured
domain output, delivered as `IntentResult.context` as-is precisely so no desk has to reshape its
output into a formally-typed FDC3 context; validating results against the standard schemas would
revoke that, and the contract that *does* govern a result — the registered `outputSchema` — is
already enforced on the MCP leg.

### The container as an asker, and the seam that made it possible (Stage 5 batch 3c)

Batch 3 made the bridge a hub that can *initiate* requests to agents; 3c makes the **container**
one of the things that can ask. The design turns on four decisions.

**A dedicated bus topic, owned by the FDC3 surface.** The container's Desktop Agent is the kernel's
interop broker, and it has no socket to the bridge — it is the bridge's process-local twin, so it
asks over the platform bus. Not on `platform/kernel/bridge`, though: that link belongs to the
neutral `ControlPlane`, and `Platform.Core` must never learn FDC3 vocabulary. `platform/fdc3/remote`
is served by `RemoteIntentCoordinator` — the FDC3 sibling of `SamplingCoordinator`, attach-at-start,
`IgnoreRequest` for anything that is not ours — and both the topic constant and the records live in
`Fdc3.Core/Protocol`, so the FDC3 dialect stays inside the assembly that owns it. The topic is
answered in every topology and with the bridging surface on or off: the kernel's interop broker
asks whenever it is installed and
waits on its own deadlines, so silence would cost every container discovery that wait, while an
answer with no agents connected is cheap and correct (empty discovery, `DesktopAgentNotFound` for a
raise). Who may ask is the rule: a request whose envelope source app id is not
`Bridge:KernelAppId` is refused `UNAUTHORIZED`. That is a claim, where the
transport does not attest it: the same trust anchor and the same limit as delegated registration.

**Per item means present-but-invalid, not missing.** The registry refuses per item whatever an item
carries, a JSON `null` in a required member included, but a registration that OMITS a required
member fails to bind as a whole before the registry sees it (the C# records mark those members
`required`). The TypeScript client and the zod schema never omit one, so the edge is only reachable
by a hand-written peer.

**One fan-out, two origins.** `IntentRequestRouter` keyed every entry point on an `AgentSession` as
the asker, which is precisely why the container could not be one. The peer machinery moved behind
`IPeerIntentBroker`: a fan-out takes a `PeerAsk` (whose name to stamp on `meta.source`, which
session — if any — to skip) and a forwarded raise takes an `IRaiseRelay` (where the two phases go).
The socket-origin relay writes both spec frames back down the origin's socket, byte-identical to
before; the container-origin relay accumulates them. A second copy of the fan-out would have been
the easy path and would have guaranteed the two directions drifted.

**The two-phase raise collapses to one bus response, and that is a knowing deviation.** The bus
settles a request once, and `invocation.progress` — its only non-terminal frame — is documented as
advisory and *dropped* under back-pressure. `IntentResolution.source.instanceId` MUST be set, so it
is load-bearing; riding an advisory frame would make phase 1 silently loss-prone. Both phases
therefore arrive together, and the FDC3 wire is untouched — the peer still sends both messages.
Recorded in [docs/FDC3-COVERAGE.md](docs/FDC3-COVERAGE.md).

**Loop protection lives in bridge state — never on FDC3 frames.** Bridging
frame shapes are spec-fixed; a hop counter stamped onto one would break every agent that validates
them, including our own reference agent. Nor is there a hop record on our own bus message: only the
container's provider sends `fdc3.remote.*` requests, so a route could only ever hold the container
itself, and the self-target refusal already covers that. So: a self-target refusal (the mirror of the agent-path
guard), and `IRaiseLoopGuard` for the cycle that matters — agent *A* raises
at container app *X*, and *X*'s handler raises back at *A*. That one crosses a socket that cannot
carry a hop record, so the state is bridge-internal: the inbound leg is registered for as long as the
container is handling it, and the outbound leg is refused while it overlaps. The key is the *pair*
(app, agent), not the agent alone, or every unrelated raise at a busy agent would be refused too.

Two consequences worth stating. The kernel merges rather than delegates: `handleInfoForIntent`
answers from its own registry **and** the bridge's fan-out, and the bridge is deliberately asked
about *peers only*, because the kernel already holds the container's half — asking twice would list
every desk twice. And degradation is one-directional: a bridge that is down or slow costs the desk
the remote half of discovery and never the answer, because narrowing discovery is not worth failing
a call over. The live container run (2026-07-27) settled what the type declarations could not: the
`AppIntent` and `IntentResolution` shapes we answer with are the ones OpenFin's FDC3 layer expects —
a real desk's `findIntent` lists the remote app stamped `desktopAgent`, and its `raiseIntent`
resolves against the remote instance and reaches the remote handler.

**The result leg needs a local listener, so the kernel becomes one.** OpenFin settles a raiser's
`getResult()` from its own intent-result plumbing, which is keyed on a *local intent listener* — and
a remote app has no window in this container to be one. The alternative on offer was to hang the
result off the broker's return value and tell desks to read `resolution.result`, which was rejected
outright: a private accessor is exactly what makes a container app a non-portable FDC3 client, and
portability is the whole claim being made here. So the broker fronts the remote app itself. It holds
an interop client to its own broker, registers a proxy intent listener per intent name, and targets
the (already answered) raise at the kernel's own identity; the listener returns the relayed remote
result, and the runtime settles the desk's `getResult()` from it. Ordering is deliberate — the
remote work completes *before* the target is set, so the `IntentResolution` can carry the remote
instance's own `source` (`instanceId` MUST be set) and the proxy handler never runs async work of
its own. Correlation is a token stamped on the *copy* of the context that is targeted, because
nothing the runtime carries between `handleFiredIntent` and the listener identifies one raise:
concurrent raises of an intent share its name, and arrival order is not promised. FDC3 contexts are
open shapes by specification and the stamped copy reaches nothing but the kernel's own listener, so
neither the desk's object nor any app sees the field. Off-container the whole leg degrades to
nothing — the raise still resolves — which is what keeps the kernel headless-testable.

Three ownership edges are deliberate rather than overlooked. The proxy client and its listeners are
**never released**: they live exactly as long as the platform provider window that owns the broker,
so a disposal seam would be ceremony around a lifetime the process already guarantees — and the
listener set is bounded by the container's intent vocabulary, not by traffic (one pathological shape
exists, the per-channel `platform.GetResourceStream:<id>` intent, but those raises are targetless
and resolve locally, so they never reach this path). A parked result is **swept after 30s**, and a
delivery arriving later rejects rather than returning a void result: losing an answer loudly beats
handing a desk an empty one, and an unbounded map in a process that runs for weeks is not a trade
worth making. And an attach that yields no handle **must not be remembered** — `attachNativeFdc3`
reports a merely-busy runtime as `undefined` rather than as a throw, so memoising it would strand
every later raise on one unlucky moment during boot; both memos are dropped so the next raise
retries.

### An intent result can be a channel (Stage 5 batch 5)

FDC3's `IntentResult` has three arms — `{ context }`, `{ channel }`, `{}` — and the third one is
qualitatively different: the answer to a raise is not a value but a **live stream** the caller
subscribes to. This is the arm behind `channel<fdc3.Quote>` in the spec's own `QuoteStream` example,
and it is the arm the repo already had the machinery for, because a channel-backed resource is the
same primitive seen through MCP instead of FDC3.

**A channel crosses a bridge as an id and nothing else.** `api.schema.json#/definitions/Channel` is
`{ id, type }` with `additionalProperties: false`. There is nowhere on the frame to carry who owns
the channel, what topic backs it, or how to reach it, so the bridge must hold that mapping itself —
which is precisely what the spec requires in prose: *"For applications receiving a private channel
as an `IntentResult`, the `AppIdentifier` with `desktopAgent` field MUST be tracked against the
private channel's id. This data MUST be retained until the receiving application sends a
`disconnect` message"* (`agent-bridging/spec.md`). `ResultChannelRegistry` is that state, and its
existence is a requirement rather than a convenience.

**The traffic rides the spec's shapes, not ours.** The container link (`platform/fdc3/remote`) uses
messages we invented, because bridging defines no `addIntentListener` and the container's
process-local agent has no socket — there was nothing to conform to. Channel messaging is the
opposite case: `PrivateChannel.broadcast` / `.onAddContextListener` / `.onUnsubscribe` /
`.onDisconnect` are fully specified, "Request only", with a stated routing rule (*"addressed to the
Desktop Agent that created the channel… repeated back to the bridge, once for each listener with
the destination set as a full `AppIdentifier`"*). Inventing a dialect for a socket the standard
already covers would make every conforming agent unable to speak it. So: **our shape where the spec
is silent, the spec's shape where it is not.**

**Demand is the resource plane's, unchanged.** Where the creator is a container app, the bridge does
not relay events to it at all — it translates them. `onAddContextListener` is +1 on the app's bus
`channel.listeners`, `onUnsubscribe`/`onDisconnect` is −1, and each `channel.data` the app publishes
is repeated out as one `PrivateChannel.broadcast` per listening holder. The app therefore hosts a
result channel with `hostResource`, the same 0→1-starts/→0-stops producer contract a resource uses,
and never learns that FDC3 exists. Counting *listening holders* rather than handovers is the same
rule the container's own native plane follows, and it is what makes "a consumer that takes the
channel and never listens" cost nothing.

**The declaration is checkable, which is the whole reason it is registrable.** The old design
refused `channel<X>` outright on the grounds that accepting it would advertise a desk that could
never honour it — a correct instinct with the wrong remedy, because the failure it feared is a
handler that forgets to return a channel, and a handler is not the right place to put a guarantee.
So the binding carries `resultChannelId` beside the result type, the registry refuses either half
alone, and `IntentCatalog` reads the arm off the **binding**: the platform mints and returns the
channel whatever the handler did. A registered `channel<X>` cannot be dishonoured by app code
because app code is not on that path. What remains uncheckable — that the app actually publishes —
is named in docs/FDC3-COVERAGE.md rather than papered over. The same registration also refuses a
tool whose `resultChannelId` equals a resource's channel id: both publish an absolute
`channel.listeners` count on that channel, so they would overwrite each other's demand.

**One tool, two protocols, neither degraded.** The handler still runs and still answers, and its
value is what an MCP `tools/call` of the same tool receives, because MCP has no channel primitive
and pretending otherwise would mean inventing one. The desk's `stream-fx-quotes` gives an agent an
acknowledgement and a Desktop Agent a stream. That is the projection idea holding at its hardest
point: not two systems, and not one system with a lowest common denominator.

**Teardown is events, never silence.** A result channel outlives its request, so it is the only
thing on this surface that can leak. Holder disconnect, holder unsubscribe, the holder's socket
closing, the creating agent's socket closing, and the creating app being evicted each end it
deterministically — the last driven off the registry's *level* rather than a lifecycle event, so a
missed notification cannot strand a channel on a dead instance. The level read is the creating
INSTANCE's own registration, not which instance is visible for its app: one instance per app is
visible on the surface, and a second window opening is not the first one going away. The edge this leaves, on
purpose: a restarted app's dying predecessor keeps its channels until the TTL sweep removes it, and meanwhile they
carry the new instance's data, because fan-out keys on the bus channel. The table is in
docs/FDC3-COVERAGE.md, *"What closes a result channel"*.

**A channel is identified by its creator and its id, and the sender supplies the half the frame
cannot.** `Channel` is `{ id, type }` with no owner field, so the obvious table key is the id — and
it is wrong, because FDC3 scopes id uniqueness to the *minting agent*. Two agents choosing
`quotes-1` are both conforming, and an id-keyed table let the second silently destroy the first:
no misbehaviour by anyone, and the first creator's holders left addressing a channel the bridge
believed belonged to somebody else. Agent names are the bridge's own and unique desktop-wide, so
the pair is unique exactly where the id is not.

The interesting part is where the missing half comes from, since a socket frame carries only the
id: **the sender's own identity**, and the two entitled parties supply it in different ways. A
creator names its channel exactly, because its assigned name *is* the first half of the key. A
holder cannot — it knows an id another agent minted — but it can only have been handed channels it
holds, so the search is over its own holdings and an id it does not hold is simply not found. Which
means "which channel is this?" and "may you touch it?" are answered by the same lookup, and that is
deliberate: a standing check that is a separate step is one some path can skip, as the bug below
shows.

What this cannot fix is a holder handed the same id by two creators: it has one id and no field to
say whose, so it could not express the distinction even if the bridge tracked it perfectly. That
ambiguity is the standard's, and it is refused rather than guessed — picking one would drive a
stranger's producer half the time. The container leg does not have the problem at all, because
`fdc3.remote.channelEvent` is our own shape and carries `desktopAgent`: the field bridging lacks.

**Standing is checked once, for every frame, before any of them has an effect.** The per-raise
`pc-<32 hex>` id exists so that knowing an id is not being given the channel, and exactly two
parties may send on one: its creator, streaming outward, and a holder it was handed to. That check
originally lived inside the demand bookkeeping, which was the natural place for it and the wrong
one — it refused a stranger's effect on the *stream* and then relayed the same frame to the creating
agent on the next line, correctly stamped by the bridge with the stranger's own identity. The half
that was refused was invisible and the half that was not was the one a creator's handlers could see.
The lesson generalises past this bug: **an authorisation check belongs at the boundary the frame
crosses, not inside whichever effect happened to be written first**, because the effects will
multiply and only the first will be guarded. It now sits at the top of `Route`, covering all four
frame types including `broadcast`, which brings the socket plane into line with the container leg —
that one has always refused an event naming an agent that did not create the channel, because our
own link has somewhere to put a refusal. This one has nowhere: every PrivateChannel exchange is
"Request only", so the refusal is a log line and a dropped frame, silent to the sender by necessity
rather than by choice.

**A channel cannot be relayed the way a value can, so the kernel fronts it.** The fourth direction —
a remote agent creates the channel and a container desk holds it — is the one where "relay the arm"
is not enough. The arm crosses as an id and nothing else, and an id is not something a desk can
`addContextListener` on; the remote channel has no existence in this container at all. So the broker
mints a PrivateChannel of its OWN and stands between the two ends: the proxy is what the proxy intent
listener returns, so `getResult()` settles with a real channel; the proxy's
`onAddContextListener`/`onUnsubscribe`/`onDisconnect` are reported outward and the bridge re-expands
each into the spec's exchange for the creating agent; and the creator's broadcasts come back inward
and are re-broadcast on the proxy. It is the same move the proxy intent listener makes for the Context
arm — front the remote party with a local one — applied to a stream instead of a value, and it is why
that listener's design was worth generalising rather than special-casing.

Three things about it are deliberate. **The correlation key is the pair (creating agent, channel id),
never the id alone**: an id is minted by its creator, so FDC3's uniqueness requirement is only
*within* an agent, while agent names are assigned by the bridge and unique across the desktop — so
the pair is the only key that cannot collide, and the bridge refuses a container event naming an
agent that did not create the channel. **The container's three holder events ride one message of our
own with an `event` member, and the bridge answers it**: on a socket these are "Request only"
exchanges with nowhere to report an unroutable frame, and a holder that cannot be told "I no longer
track that channel" is a holder that streams into a void — so on the leg whose shape is ours, the
holder gets an ack, and a refusal retires the proxy. **Every ending stays an event.** The desk letting
go, its window closing (the spec defines `onDisconnect` as firing when *"the remote app terminates,
for example when its window is closed"*), the creating agent's socket dropping, and the bridge
disposing all end the channel through a message; the one case with no message available — a bridge
that died without disposing — is caught by the kernel on the bus link *returning*, which is the only
moment it can learn there was an outage at all.

What only a live container run can settle is OpenFin's half: that a channel minted in the kernel
window arrives in the desk's window as a usable one, and that its lifecycle getters fire from the
desk's actions. The resource plane already relies on the same mechanism in the opposite direction
(an app mints, the router consumes — proven live), which is why this is built rather than deferred;
and it fails safe either way, costing an unsubscribed stream rather than wrong data.

A raise that has to **launch** its app learns the app's binding only after the launch lands, so the
catalog reads the launched provider back after the dispatch, by intent, waiting at most 2 s.
Deliberate edge: if a second window of the same app registers while that launch is in flight, the
readback may name that window rather than the one that answered, because the router's reply does
not carry the answering instance. Both are live instances of the right app, so the channel's
creator is still alive.

### What one agent is guaranteed against another (Stage 5 batch 4b)

Bridging is a star with untrusted-ish spokes: loopback is not an authorisation boundary, so any
process on the desktop can open `/fdc3`, and the bridge's core promise to a well-behaved agent is
that a badly-behaved one costs it nothing. That promise is asserted rather than assumed, by
`dotnet/tests/Platform.Server.Tests`, which drives the assembled host over its real endpoints with
several agents connected at once. Four mechanisms carry it, and they are worth naming because each
fails differently.

**One socket, one pipeline.** Each accepted socket gets its own receive loop, and every piece of
slow work an agent asks for runs on a background task with the frame's contents cloned out first.
Nothing an agent does occupies a shared queue, so a peer that floods the bridge with well-formed
requests is competing for CPU and for nothing else.

**A bounded outbound queue per session, whose refusal IS the liveness verdict.** The queue's depth
(`Fdc3:OutboundQueueDepth`) is the memory guarantee: a peer that is not taking delivery costs at
most that many frames, and the next enqueue is refused rather than blocking a fan-out or growing
the heap. The refusal now demotes the session wherever it happens — `AgentSession.TrySend` draws
the verdict, not each of its four callers. That placement is the guarantee's teeth: a verdict owned
by each caller is one only the first caller draws, which would leave an agent that keeps *talking*
while never *reading* `Active` indefinitely, present in every fan-out and caught only by the
silence TTL it is busy refreshing.

Recovery is correspondingly two-directional — an inbound frame proves the peer is talking, so
`Degraded` clears only when the queue is also no longer at its bound. Be precise about what that
second condition proves: it says the queue is not full, not that the far end is reading. Bridging
affords no heartbeat, and a real socket's pump drains into the kernel send buffer whether or not the
peer ever calls receive, so a peer whose bytes the OS accepts but whose process never reads them
flaps between `Degraded` and `Active` until sustained load pins the queue full. No signal available
at this layer closes that gap.

**The grace period is the single closer.** A refusal demotes; only the sweep's
`Fdc3:DegradedGraceMs` closes. Nothing tears an agent down out of band on a second refusal, because
once every send path draws the verdict the two refusals are no longer far apart in time: a fan-out
storm that briefly overruns a *healthy* agent's queue, plus a `connectedAgentsUpdate` landing in the
same window, would combine to close a live agent having given it none of its grace. Evicting a
healthy agent's whole population is a worse failure than being thirty seconds late to close a dead
one. The sweep also *recovers* an overflow-degraded session whose queue has drained, which is what
protects the agent that is merely idle — with no inbound frame to trigger the other recovery path it
would otherwise be closed for having been briefly outrun. A session degraded by silence is past its
TTL by definition and so can never match that recovery, which is what lets one condition serve both
cases without tracking why the session degraded.

**Per-peer deadlines strictly inside the caller's.** `Fdc3:PeerRequestTimeoutMs` (1500ms, the
spec's recommended maximum for a Desktop Agent's response) sits inside the 3000ms the spec
recommends a client wait, so a peer's silence is spent by the bridge and never inherited by the
asker. A silent peer becomes an `errorSource` in a partial result; a peer that dies mid-raise is
failed *immediately* with `BridgingError.AgentDisconnected`, because a dropped socket is a stronger
signal than any timer and waiting out `Fdc3:ForwardRaiseTimeoutMs` would be a minute of nothing.

**Degraded and gone are different facts, and departures are public.** Separating them is what stops
a momentary overrun from flapping a whole app population out of every other agent's discovery;
making departures a broadcast is what stops liveness being a private fact between one socket and
the bridge. Both directions of that are load-bearing at shutdown too: the host drains every agent
concurrently and closes with `NormalClosure` and a reason, so an agent is *told* the bridge is going
rather than inferring it from a dead socket.

**Per-agent quotas on capacity, not just on memory** (Stage 5 batch 4c). The bounds above are
structural — bytes, queue depth, deadlines — and they leave one resource shared: dispatch. Two
ceilings close it, `Fdc3:MaxInFlightRequestsPerAgent` and `Fdc3:MaxRequestsPerSecondPerAgent`, and
three decisions shape them.

*Where they sit.* Both are drawn at the entry to a socket-origin intent request
(`IntentRequestRouter.HandleAsync`), not at frame delivery. The tempting alternative — a rate
ceiling in `AgentSessionRegistry.DeliverAsync`, on the grounds that blunt abuse control should not
care whether abuse is intent-shaped — protects nothing extra and breaks something real: the only
other frames an Active agent sends are *responses to requests the bridge itself made*, and
throttling a peer's answer to our own fan-out converts a cooperative agent into an `errorSource`
for cooperating. The other half of the argument is the remedy. A quota refusal has to be
*answered*, with a `bridgeErrorResponse` whose `type` matches the request's and whose
`meta.requestUuid` quotes it; at the frame layer the only remedy available is closing the socket,
which says "never again" where a quota means "later". So the frame layer keeps the controls whose
remedy *is* a close (undecodable, oversized, pre-handshake) and the router keeps the ones meant to
be retried.

*What holds the state.* The quota lives on `AgentSession`, per socket. A quota keyed on the
assigned agent *name* would survive a reconnect — so a hostile agent could reset its allowance by
dialling in again, while a healthy one reconnecting after a blip would inherit whatever its dead
session was still holding. Admission hands back an `IDisposable` lease released in a `finally` on
every path, and session disposal bumps a generation so a background task's late release cannot
decrement past zero. That asymmetry is deliberate: a **leaked slot is worse than the denial of
service it prevents**, because it shrinks a healthy agent's capacity permanently and silently.

*The honest deviation.* FDC3 has no error member meaning "rate limited". A refusal goes out as
`ResolveError.ResolverUnavailable` — *"not currently able to handle the request"*, the only member
whose normative definition describes what happened — which is also the literal the internal-error
path uses, so an agent cannot tell the two apart. The alternative was inventing a literal or adding
a field to a spec-fixed frame, which is precisely what batch 3's loop protection refused to do.
Recorded in `docs/FDC3-COVERAGE.md`; the distinguishing detail lives in the log and in
`mcpbridge.fdc3.requests.rejected`.

One limit remains worth stating in the same breath: the isolation suite's transport is
`TestServer`, whose in-memory socket applies no backpressure, so the *stalled-far-end* form of a
slow consumer is proven against a blocking channel in `Fdc3.Core.Tests` rather than at the host.

### Each protocol surface is its own server library (`IProtocolSurface`)

The `Core` split above is about *vocabulary* — which assembly may name an MCP or FDC3 type.
The **server** split is about *wiring*: the host now speaks two protocols to the outside world,
and each front end owns how it is built. `Mcp.Server` and `Fdc3.Server` each carry their own DI
registration (`AddMcpSurface()` / `AddFdc3Surface()`), their own endpoint mapping, and their own
runtime lifecycle; the host composes them through one seam, `IProtocolSurface`, and names neither
protocol when it mounts them:

```csharp
foreach (var surface in app.Services.GetServices<IProtocolSurface>())
    surface.MapEndpoints(app);
```

This is the same "kept by the compiler, not by convention" instinct as the core split. Before it,
`Platform.Server/Program.cs` held the entire MCP server-builder chain, the FDC3 endpoint, and
both surfaces' service registrations inline — and Stage 5 batch 2 was about to add substantial
FDC3 server-side code on top. Extracting first means that code lands in `Fdc3.Server` behind the
contract rather than in the host to be moved a batch later. What is left in the host is the
genuinely host-level set: **Kestrel + Serilog, the platform bus** (transport selection, the dev
`/bus` hub, the bridge's own bus seat), **the neutral core services both surfaces project**, and
the health endpoints. `IProtocolSurface` lives in its own tiny `Platform.Hosting` assembly — not
in `Platform.Core`, which stays free of any web dependency, and not in either surface, so the two
surfaces implement it **without a reference to each other**, exactly as `Mcp.Core` and `Fdc3.Core`
are siblings.

Two placement calls the extraction forced, both following "the surface that owns the state owns
its lifecycle": the MCP `listChanged`/logging forwarders and the task-store sweep moved out of the
host's neutral `BridgeWorker` into an `Mcp.Server`-owned hosted service (tasks are an MCP concept —
`ITaskStore` is `Mcp.Core`), while the bus/hello/registry-sweep loops stayed neutral in the host.
And `/readyz` no longer names a surface's registries: each surface *contributes* its slice
(`mcpSessions`, `fdc3Agents`, and its own `limits` object) through `IProtocolSurface`, so the host
owns only the neutral keys. The seam's ordering obligation — the MCP forwarders must attach before
the bus starts delivering — is met by registering the surfaces ahead of `BridgeWorker` **and** doing the attach inside
`McpSurfaceWorker.StartAsync`. Registration order alone is not enough: since .NET 10,
`BackgroundService.StartAsync` hands the whole of `ExecuteAsync` to `Task.Run` and returns at
once (.NET 9 ran the synchronous prelude inline), so the host's in-order `StartAsync` calls bind
only work done inside `StartAsync` itself. An attach written at the top of `ExecuteAsync` is merely
queued ahead of the bridge worker's own queued body and races it, and an event raised before a
subscriber attaches is never seen. `StartOrderTests` pins it.

#### Readiness is a verdict, not a listing (Stage 5 batch 4c)

`ContributeReadiness` returns a `SurfaceReadiness` as well as writing its keys. The two outputs
answer different questions and only one of them is the host's business: the dictionary is **detail
the host forwards without understanding**, which is what keeps a third protocol to one
`AddXSurface()` call, while the verdict is the surface's own judgement. The alternative — a host
inferring readiness from a body it cannot interpret — would be guessing, and the guess would have
to be re-taught every time a surface added a key.

Not-ready is a strong claim and the contract says so. Readiness gates traffic, so the rule both
implementations state at their decision point is that **degraded-but-serving is ready**: a degraded
FDC3 agent is one the bridge is still fanning out to, its grace period running, recovering on its
next frame, and flapping the whole process out of rotation for it is worse than the condition. What
does earn a 503 is a surface that is mounted and structurally cannot do its job — today,
`Fdc3:AuthRequired=true` against the fail-closed default authenticator, which accepts sockets,
advertises `authRequired` and then refuses every handshake. That state is worth the verdict
precisely because every other signal about it looks healthy.

The host adds the two verdicts only it can see — draining (via `IHostDrainSignal`, a seam rather
than a direct `IHostApplicationLifetime` read so the rule is expressible by a non-ASP.NET host and
*testable* in this one) and a disconnected bus, whose reason names the OpenFin fabric when that is
what was configured. Every 503 carries a `status` a script can branch on and a `reason` a human can
act on, and the body is identical either way, because an operator debugging a 503 needs the
effective limits more than one reading a 200 does. Table of verdicts:
[docs/PRODUCTION-READINESS.md](docs/PRODUCTION-READINESS.md).

## The platform bus

Everything rides one wire protocol: a JSON **envelope** published to logical **topics**.

```jsonc
{
  "v": 1,
  "id": "uuid",                    // unique message id
  "kind": "publish|request|response|error",
  "topic": "platform/control",
  "correlationId": "uuid",         // request/response pairing
  "source": { "appId": "fx-trader", "instanceId": "uuid" },
  "ts": 1760000000000,
  "payload": { }
}
```

Two transports implement the same contract:

- **OpenFin transport** — every participant is a client of the **bus hub** the platform provider
  (kernel) window hosts as the OpenFin Channel `platform-bus`; the hub delivers each envelope per
  recipient (next section). The .NET side joins through `OpenFin.Net.Adapter`'s Channel API,
  presenting the bus key. This is the container-mode path.
- **WebSocket transport (dev mode)** — the bridge hosts a WS hub (`/bus`); clients send
  `bus.subscribe`/`bus.unsubscribe` and the hub routes envelopes by topic. This lets the
  entire system run and be tested in a plain browser with no OpenFin runtime installed. `/bus` is
  mapped only when `Bridge:Transport=wshub`: the hub accepts any local WebSocket client and checks
  no `Origin`, so under `openfin` (404) it would be attack surface with no user.

Transport selection is automatic: if `window.fin` is present, OpenFin; otherwise WS.

### The container bus delivers per recipient: a hub in the provider window

**The defect it closes.** A topic bus says who *sent* a message and nothing about who *receives*
it. On the InterApplicationBus anything in the security realm that subscribed to a topic got it,
so a desk could read another participant's reply inbox (`platform/replies/<instanceId>`: tool
arguments, results, progress) or another app's resource stream (`platform/channels/<id>`, whose
ids are public in every registration). Attestation proved provenance; nothing limited delivery.

**The shape.** Every container participant connects to one OpenFin Channel, `platform-bus`,
created by the platform provider window; the provider's hub (`packages/kernel/src/busHub.ts`)
receives every `sub`, `unsub` and `env` and dispatches each envelope to the endpoints entitled to
it. The hub is delivery only: it knows connections, subscriptions, reply-inbox claims and a
policy, and never reads a payload. The policy (`busPolicy.ts`) answers three questions, at three
different times: *may subscribe* (once, refused only when the answer can never change, loudly),
*may send* (per envelope, loudly), *may receive* (per recipient at delivery time, silently, so an
app may subscribe before its registration lands and stops receiving the moment it unregisters).
The router is a participant like any app; the bridge is one client among others.

**Why the provider window, and not the bridge.** Registration, the router and launch must keep
working with the bridge down, and the bridge is a separate process that may be. The provider lives
for the session and is already the identity authority (it holds the registry the policy asks).

**Identity: the runtime for views, a platform-issued key for outside processes.** A Channel
provider is handed the client's identity by the core (`connectToChannel` builds it from the
core's own record of the sender plus a minted `endpointId`), so a view cannot claim another
view's uuid or name. An outside process can: the .NET adapter connects under a uuid the process
chose, and the core marks the connection `entityType: "external connection"` (or, when the
process sent a `requestingIdentity`, takes that as given and sets `runtimeUuid`). So an
outside-marked connection never gets an app id or the router role, whatever it says; with the bus
key — 32 random bytes the provider mints at start, shown in the router window and given to the
bridge as `Bridge:BusKey` — it gets the bridge role, and a key that does not match is refused at
connect. A view never gets the bridge role, key or not. This is the container's API-key idea: the
platform issues and verifies, and the operator checks the key out of the platform's own UI. The
router role needs uuid **and** name, because a desk the router launches is a child window of the
router's application and shares its uuid; an identity with no name never matches it.

**Only windows and views speak for an app.** The core puts an `entityType` on every renderer
message (`window`, `view` or `iframe`) and `connectToChannel` hands it to the provider. An iframe
shares its host window's uuid under a frame name, so believing it would let any page that embeds a
frame put a second identity on its own app — or, under the router's uuid, on another app. An iframe,
or any other or missing entity type, is admitted like an outsider without a key: open topics and
its own inbox only.

**Reply inboxes are bound to an identity, not just claimed.** Instance ids are not secret — every
envelope carries one — so if a released inbox were first-come, a desk could take the bridge's or
the router's during a brief drop and read their replies (and send as them). The first claim of an
inbox therefore binds it to the claimant's identity key: the role for a role connection (a
reconnecting bridge is a new endpoint and often a new runtime uuid, but the same role), and
`uuid + name` for a window or view. The claim ends with the connection; the binding does not, and
only the same identity may claim the id again. A binding is dropped when nobody has held it for ten
minutes, or when the kernel reports the instance unregistered or evicted.

**A channel id has ONE owner.** The kernel refuses, per item, a resource or result channel whose id
a live instance of a different app already declares, and the hub's policy asks `channelOwner(id)`
for send and delivery — otherwise an app could join any channel by naming its id in its own
registration, since ids are public. Residual gap: the FIRST live registrant of a channel id owns it, so an app that registers an id while its rightful owner is not live (before it starts, or while it reloads or is evicted) holds it until it goes away, and the owner's own registration of that resource is refused meanwhile — nothing declares channel ownership ahead of time (the app directory does not list channels).

**Channels are written only by their owner and the platform.** The owner publishes data and answers
snapshot requests to the requester's inbox; the bridge and router publish listener counts and ask
for snapshots. Any other desk sending on `platform/channels/<id>` could forge data the bridge
believes, or read the stream by asking the owner for snapshots it would answer to the asker. So the
policy allows a send there only from a role or from the app that owns `<id>`,
judged per envelope like delivery.

**Sender binding ends `source` spoofing.** An `env` must carry a `source.instanceId` whose inbox
the connection holds right now (which only its bound identity can), and from an app a
`source.appId` equal to its attested app. The kernel's attested-registration check remains, as
the second line, and both use one function (`attestedAppId`) so the app a registration may claim
and the app the bus delivers to cannot disagree.

**Alternatives rejected.** Encrypting payloads per recipient on the IAB (key distribution is the
same problem as identity, and topic metadata still leaks); per-app topics with obscure names
(security by an id that every registration publishes); deciding delivery at subscribe time
(it races registration and goes stale on unregistration); putting the hub in the bridge (makes
the container's own registration depend on an optional process).

**What it costs, stated.** A provider reload destroys the hub. Every client's disconnection fires
and its bus reconnects to the new hub (clients connect with `wait: true`), which is the reload
gotcha the interop broker already has, now applying to the bus; the new hub has a new key, so
the bridge must be restarted with it — acceptable because a provider reload is already an
unsupported state. The policy applies only under OpenFin: the dev `/bus` hub delivers by topic and
is untouched, by decision.

**The residual gap: squatting the name.** Clients connect to whoever holds `platform-bus`, and they
cannot check who that is reliably. The provider identity a client is handed is the core's channel
record, `{ ...getEntityIdentity(creator), channelName, channelId }` (`browser-process.js`,
`createChannel`), and `getEntityIdentity` keeps the outside markers only when it finds the creator
among the external connections by the uuid presented; an outside process that sends a
`requestingIdentity` naming an existing window comes back as `{ uuid, name, isExternal: false }`,
its `runtimeUuid` and `entityType` dropped. So an outside process that creates the channel first,
naming the provider window, is indistinguishable from the provider to every client. The mitigation
is on the provider's side: it claims the name as the first step of its boot (before
`fin.Platform.init`; `Channel.create` needs nothing platform init provides), and if the name is
already taken it FAILS CLOSED: no hub, no seat of its own, no control plane, an `unauthorized`
entry and a console error naming the squat, the kernel window showing the bus compromised. No
retry, and no fallback to another fabric, which would reopen the fan-out the hub exists to close.
This is the same exposure class as squatting the broker's `interop-broker-<uuid>` channel. The
hub's own check of its clients is unaffected: `connectToChannel` hands the provider
`{ ...e, endpointId, connectionUrl }` with the sender's raw identity, so a client's outside markers
always arrive; only the provider record passes through `getEntityIdentity`. Because the hub lives in the kernel window, the
container has no app-direct arrangement: `Bridge:Transport=openfin` requires
`Bridge:Topology=kernel` and the bridge refuses to start otherwise. App-direct remains a dev-hub
topology.

### API keys on /mcp: user-issued keys, not OAuth, for a loopback port

**The gap it closes.** The container bus decides who receives what, but `/mcp` is a loopback HTTP
port, and every process on the machine can reach one. Without a credential, anything local could
read through the front door whatever the desks expose to an AI client. So with
`Bridge:McpAuth=ApiKey` (required under `Transport=openfin`, and refused anywhere else) every `/mcp` request must carry `Authorization: Bearer <key>`, a key the user minted
in the Interop Router window.

**Keys over OAuth, and why that is a labelled deviation.** `[MCP 2026-07-28]` The authorization
page says "Authorization is **OPTIONAL** for MCP implementations. When supported: Implementations
using an HTTP-based transport **SHOULD** conform to this specification"
(`spec/mcp/2026-07-28/docs/specification/2026-07-28/basic/authorization/index.mdx`), which is
OAuth 2.1: an authorization server, protected-resource metadata, audience-bound tokens. A desktop
has none of those, and standing one up on loopback for one user and one client would be machinery
with nobody to trust it for. A pasted key is the honest fit, so the bridge deviates from the SHOULD
and says so (docs/SPEC-COVERAGE.md "authorization"). What it keeps is everything the page asks that
still has meaning: the header form ("authorization **MUST** be included in every HTTP request"),
401 for a missing key (`WWW-Authenticate: Bearer`) and for a wrong one (`Bearer
error="invalid_token"`: "Invalid or expired tokens **MUST** receive a HTTP 401 response"), and 403
with `Bearer error="insufficient_scope", scope="read-write"` for a scope refusal. Every challenge
omits `resource_metadata`, because there is no metadata document to point at. The ideal for
external users stays a firm-hosted endpoint with OAuth through the firm's identity provider; it is
the target, not this.

**The provider is the authority; the bridge only asks.** The provider (`ApiKeyService`,
`packages/kernel/src/apiKeys.ts`) mints `mcpk_` + 32 random bytes, stores only the SHA-256 in its
window's `localStorage` (a key a user pasted into a client must outlive a restart), and answers
`kernel.query.apiKeyVerify { sha256 }`. The bus hub admits that question from the bridge role only,
and create/list/revoke from the router role only, so a desk can neither mint keys nor run an oracle
over them. The bridge hashes what it was handed, asks, and caches the verdict by hash (30 s valid,
5 s invalid; tuning). A revoke publishes `kernel.apiKeyRevoked` on the bridge link and the bridge
drops that key's entries at once, so the cache bound is only the backstop for a lost push; a
reconnect drops everything, because pushes may have been missed while away. One edge is easy to
miss: a "valid" answer still in flight when a revocation lands must not be cached, or the revoked
key would live for the full 30 s. An epoch that every drop advances keeps it out.

**Why a provider that cannot be asked is 503, not 401.** A 401 tells the client its credential is
bad, and its user goes and regenerates a key that was fine, which changes nothing, because the
real problem is that the container is not answering. So bus down, no answer, `NO_HANDLER` or a
malformed answer is `503` with `Retry-After: 5`, and an unavailable verdict is never cached. The
two cases need opposite actions from a person, so they get different status codes.

**Annotations as scope, failing closed.** A `read` key sees, and may call, only a tool name that
**every** live provider annotates `readOnlyHint: true` and that no launchable desk could also
answer. The merged listing carries the PRIMARY provider's annotations, but a call can be routed by
`targetAppId` or the elicited pick to any provider, or launch a latent whose annotations nobody can
know before it runs; a rule that read the listing would let a read key reach a desk that says its
tool writes. So the catalog computes `ReadOnlyEverywhere` per name, and the list filter and both
call-time checks read only that. Anything else, including a name nobody provides (so the 403 says nothing about which names
exist), is refused at HTTP level before the SDK reads the request, from the JSON-RPC body, since a
2025-11-25 session sends no `Mcp-Name`. The tools/call handler applies the same rule again to the
parameters the SDK parsed, which closes a parser differential (a body with two `method` members,
one per reader). The cost is stated wherever a person picks a scope: `readOnlyHint` is the app's
own declaration, so a `read` key is only as strict as the apps' annotations. Writes still wait for
approval on the app's own screen either way. Rejected: a scope list per tool kept by the provider
(a second source of truth beside the registration, and one nobody would maintain).

**Ordering, and why not `RequireAuthorization`.** The Origin rule comes first: "If the `Origin`
header is present and invalid, servers **MUST** respond with HTTP 403 Forbidden". The authorization
middleware runs before any endpoint code and would answer a disallowed browser origin with 401, so
the `/mcp` wrapper runs the Origin check, then the `McpApiKey` scheme itself, then the scope gate.
With one scheme registered, ASP.NET makes it the default and the host's authentication middleware
runs it too; it is inert without a Bearer header and under `McpAuth=None`, and on `/mcp` the
per-request result is reused.

**Sessions and tasks follow the key, at no cost.** The scheme puts the key id in
`NameIdentifier`, and the SDK binds a 2025-11-25 session to the authenticated user who created it
(another key gets its 403). A task records the creating key's id as its owner, and `tasks/get`,
`tasks/update` and `tasks/cancel` from any other key are answered exactly as for an unknown task.
For tasks/cancel that takes more than a store check: the extension's handler trips the task's
token by id whatever the store answers, so the bridge swaps a foreign id for one that names no
task before that handler runs. The key id goes on the tool-call span (`mcp.client.key_id`) and in
logs with the label; it is not a metric tag, because keys are user-created and unbounded over time.

**Revocation ends what is open, not only the next request.** Dropping a cached verdict refuses the
key's next request, but a 2025-11-25 session's GET stream and a 2026-07-28 listen stream are
standing channels that would go on receiving the desks' data. So the verifier announces each
`kernel.apiKeyRevoked` (`IApiKeyRevocations`), and the surface, subscribed from startup rather than
from the first keyed request, closes everything opened under the key: each session leaves the
registry at once (so the notifier, the log forwarder and the sampling broker cannot address it
again), its run is cancelled (releasing its resource subscriptions) and its open GET is aborted;
each listen stream is answered with the tagged empty result, the same graceful closure as a host
shutdown. The key is remembered as revoked, so a session or stream authenticated just before the
revocation and registered just after is closed on arrival. A tool call already in flight under the
key is left to finish.

**Narration stays with its key.** A session's log channel narrates one caller's activity (tool
dispatch and completion, launch stages, resource subscriptions) only to sessions of the same key;
broadcasting it would let a read key's session watch another key's write tools. Registry lifecycle
is nobody's activity and stays broadcast.

**A container setting, not a dev convenience.** Keys are only as trustworthy as the fabric the
verify question crosses. The dev hub routes by topic with no bus policy, so any local process could
ask the provider to mint it a key or answer the bridge's verify request "valid" itself, and
app-direct has no provider to ask at all. So `Bridge:McpAuth=ApiKey` requires
`Bridge:Transport=openfin` (which already requires the kernel topology), and the provider builds its
key service only where it hosts the container bus hub.

**Residual, stated.** Nothing yet binds a key to the client process that presents it, so a key
copied out of a client's config works from any local process until revoked (TASKS.md, Brief 6b).

### Topic space

| Topic | Purpose |
|---|---|
| `platform/control` | Registration, heartbeats, bridge hello. |
| `platform/intents/<IntentName>` | Intent raise (request) and resolution (response). |
| `platform/channels/<channelId>` | Channel data, snapshots, listener lifecycle. |
| `platform/broadcast/<contextType>` | Fire-and-forget context broadcast (stretch). |

## Capability registration

At startup an app declares its capabilities one at a time against its `appId`. Each call adds to
the capability set and schedules a debounced sync, so the app never assembles a manifest itself:

```ts
const platform = await connectPlatform({ appId: 'fx-trader' });

platform.registerIntentTool({
  name: 'create-fx-order',
  description: 'Populate the FX order ticket for user approval',
  input: CreateFxOrderInput,        // zod — serialized to JSON Schema
  output: CreateFxOrderResult,
  intent: 'CreateFxOrder',          // the binding is derived from intent + contextType
  contextType: 'demo.fx.order',
  resultType: 'demo.fx.orderAck',   // …and the FDC3 type the raise answers WITH
  handler: (input, meta) => { /* … */ },
});

platform.registerResource({
  uri: 'fx://blotter',
  name: 'FX trade blotter',
  mimeType: 'application/json',
  channelId: 'fx.blotter',
});
```

The app writes `input`/`output` and an intent; it never writes a `binding` — the client derives an
intent binding from `intent` + `contextType`, and synthesises the topic for a request tool. That is
why the wire shape and the app API are not the same shape.

- Registration is **idempotent** per `(appId, instanceId)` and re-sent automatically on
  reconnect (the bridge announces a session id in `bridge.hello`; a new session id
  triggers re-registration).
- Apps heartbeat on `platform/control`; the bridge evicts registrations whose heartbeats
  lapse (TTL sweep) and emits MCP `listChanged` notifications when the tool/resource
  surface changes.
- There is exactly one registration message (`capabilities.register`, carrying the full
  capability set): the client debounces the individual `register*` calls into it, so what
  looks like bulk registration is a batching window, not a second mode. The bridge validates
  every definition (schema shape, name rules, binding integrity) and acks with per-item results.

## Tool invocation (intent binding)

1. MCP client calls `create-fx-order` on the bridge.
2. Bridge validates arguments against the registered JSON Schema.
3. Bridge publishes a `request` envelope on `platform/intents/CreateFxOrder` with the
   arguments mapped to a context payload (`{ type: 'demo.fx.order', ... }`).
4. The app's intent router delivers it to the registered listener; the UI populates the
   order ticket; the listener returns an acknowledgement (`{ orderId, status }`).
5. The response envelope (matched by `correlationId`) becomes the MCP tool result.

Timeouts are enforced at the bridge (per-tool, configurable); handler errors travel back
as structured `error` envelopes with codes, and map to MCP tool errors — never hangs.

Responses are first-class and correlated: the raise is a `request`-kind envelope, and
the handler's return value comes back as a `response` envelope addressed to the
bridge's private reply inbox with `correlationId` = the request's `id` — the FDC3
*IntentResolution* pattern, not a second fire-and-forget intent. When the tool
registered an `outputSchema`, the bridge validates the response against it before the
MCP client sees it: outputs are a contract too, enforced at the same trust boundary
as inputs.

When **multiple apps** register the same intent (stretch), the tool gains an optional
`targetAppId` argument; ambiguous calls fail fast with the candidate list so the agent
can choose — a poor man's intent resolver.

### The routing rules are a seam of their own (`IProviderResolver`)

Deciding *who answers* is a different job from *speaking MCP*. `ProviderResolver` owns
the first: grouping live providers and launchable latents per capability name, honouring
a named target, borrowing the primary's contract for a launch target, and judging the
arguments against the registered `inputSchema`. `ToolCatalog` owns the second: the
`targetAppId` argument convention, the merged tool description, elicitation, deferred
results, `ToolCallOutcome`.

The seam's defining choice is that the resolver **returns** what it found rather than
settling it. Ambiguity is a verdict (`ProviderResolution.Ambiguous`, carrying the live
and latent candidates separately), not a dialog: how to break a tie is a property of the
front end, and MCP's answer — ask the human through `IInteractionGate`, degrade to
fail-fast — is not the only possible one. `ToolCatalog` reacts to the verdict and, when
the user picks, simply re-resolves with that appId. A surface that always arrives
pre-targeted reuses the identical rules without ever seeing an elicitation.

`SchemaCheck` is the single JSON Schema evaluator behind both halves of the contract:
arguments on the way in (resolver), structured results on the way out (catalog).

One deliberate edge falls out of re-resolving after a pick: the second `Resolve` reads the
live registry again, so if the chosen app exits during human think-time the call now fails
with "no app can handle this" instead of dispatching into a bus timeout. That is the better
error — the registry is the authority on who is alive, and think-time is exactly when it
changes — but it does mean the round trip is a fresh decision rather than a replay of the
first one.

## Resources (channel binding)

Resources are backed by interop channels with **listener-count lifecycle**:

1. MCP client subscribes to `fx://blotter` — a 2025-11-25 session with
   `resources/subscribe`, a 2026-07-28 client by naming the URI in a `subscriptions/listen`
   request it holds open — → bridge emits `channel.listeners` (`{ channelId, count }`) on
   the channel topic.
2. The app's `ResourceHost` was given a producer function at registration; it starts the
   producer when count goes 0→1 and stops it when count returns to 0.
3. Producer output is published as `channel.data`; the bridge caches the latest payload
   and emits MCP `notifications/resources/updated` — down the session, or down the stream.
4. `resources/read` without a subscription round-trips a `channel.snapshot` request to
   the app (with timeout + cached fallback). A URI no live app serves (`NO_HANDLER` — nobody
   provides it, or its provider is offline) is the spec's "does not exist" case, and its code is
   era-dependent, decided in `McpSurfaceMap.ReadFailure`: [MCP 2026-07-28] "If the requested
   resource does not exist, servers **MUST** return a JSON-RPC error with code `-32602` (Invalid
   Params). Servers **SHOULD** return `-32603` for internal errors." (`server/resources.mdx`),
   whereas [MCP 2025-11-25] lists "Resource not found: `-32002`". Every other read failure is
   `-32603`; the message is `CODE: message` either way.

### Subscriptions across two revisions: the session push and the listen stream

The two MCP revisions this bridge serves disagree about the most basic thing a subscription
needs — a place for the server to put a message the client did not just ask for — and the
design here is shaped by keeping one desk-facing contract under both answers.

**What each revision offers.** A 2025-11-25 client holds a session, and a session is a
channel the server may write to at will: `resources/subscribe` records interest and
`notifications/resources/updated`, `notifications/tools/list_changed` and
`notifications/resources/list_changed` are pushed down it unsolicited. The 2026-07-28
revision removed that channel with the session itself — "Remove protocol-level sessions
and the `Mcp-Session-Id` header from the Streamable HTTP transport" (SEP-2567) — and
replaced every unsolicited notification with a request the *client* holds open:
"`subscriptions/listen` opens a long-lived notification stream from the server to the
client. Unlike one-off requests, the stream stays open and delivers notifications until
the client cancels it. It replaces the former `resources/subscribe` RPC and the HTTP GET
endpoint" (`basic/patterns/subscriptions.mdx`). The client says which kinds it wants
(`toolsListChanged`, `promptsListChanged`, `resourcesListChanged`, a list of
`resourceSubscriptions`), and "The server **MUST NOT** send notification types the client
has not explicitly requested."

**The desk must not be able to tell.** The thing a subscription *means* to a desk is the
listener count: 0→1 starts a producer, →0 stops it, and everything the resource feature
promises (no work for an empty audience, streams that survive a provider restart) hangs
off that count being right. So the subscriber set in `ResourceCoordinator` is one set,
keyed by an opaque subscriber key — a session id for the legacy era, a stream key for the
modern one — and the coordinator never learns which it holds. A session and two streams on
`fx://blotter` are three listeners; the desk sees 1, 2, 3 and back down as each leaves,
whichever revision each spoke. The conformance suite pins exactly that sequence.

**Who owns the stream, and why it is the bridge.** The SDK ships a built-in listen handler
and a full-replacement hook (`WithSubscriptionsListenHandler`: "the handler is solely
responsible for the entire lifetime of the stream"). The built-in one was measured, not
assumed: in 2.3.0 its resource subscriptions are an unimplemented TODO, its list-change
fan-out is keyed to the per-request server instance that only a custom handler can reach,
and it drops the `listChanged` capability flags from what a modern client is told — so a
client would never learn the stream exists. The bridge therefore owns the stream end to
end (`McpListenStreams.cs`): it **grants** only what it has a source for (never prompts;
a URI nobody provides is omitted from the acknowledgement rather than failing the whole
request — "The `notifications` field in the acknowledgment reflects the subset the server
agreed to honor"); it **acknowledges first** — "The server **MUST** send
`notifications/subscriptions/acknowledged` as the first message carrying the subscription's
ID in `_meta` under `io.modelcontextprotocol/subscriptionId`" — behind a gate every later
send awaits, so an update racing the handler between subscribing and acknowledging queues
rather than jumping the ack; it **tags** every frame with that id, which is "the JSON-RPC ID
of the `subscriptions/listen` request" and is therefore per client, which is why the
coordinator's key is a fresh id per stream and never the request id two clients may both
call `1`; it **releases demand** when the stream ends, however it ends — the client's close
("close the SSE stream (HTTP)") arrives as cancellation, and a stream that vanished is the
normal end of an agent's stream, never an unsubscribe; and on the bridge's own shutdown it
**answers the listen request** with an empty result carrying the tag, because "When the
server ends a subscription on its own initiative (for example, during shutdown), it
**SHOULD** respond to the original `subscriptions/listen` request with an empty result
before closing the stream" — a client that gets the response knows it closed cleanly.

**One event, two audiences.** `BridgeNotifier` still has one source of events (the registry
and the coordinator) and now two audiences: every session gets every list change, because
that is what a session's `listChanged` capability means; a stream gets a list change only
if it was granted that kind, and a resource update only for a URI it holds. The
coordinator answers "who is subscribed to this URI" with keys; the notifier decides the
delivery model by which registry the key is in, and a key in neither is a subscriber that
left between the answer and the send — dropped on purpose, logged, never an error.
`/readyz` reports the two audiences as `mcpSessions` and `mcpListenStreams`; a modern client
that only ever calls tools is in neither, by design.

**What the suite had to become to prove it.** The SDK's 2.3.0 client has no API for the
stream — its `SubscribeToResourceAsync` still issues `resources/subscribe`, which the server
refuses for a 2026-07-28 client — so the conformance suite speaks the stream on the wire
itself: one POST with the headers the transport page requires, held open, its
server-sent events parsed as they arrive. That is more evidence, not less: every assertion
is about bytes a real client would see.

## Graceful deregistration

Capabilities leave the surface as deliberately as they join it:

- **Ad hoc**: `unregisterTool(name)` / `unregisterResource(uri)` remove one capability
  and re-sync. Registration being a full-set idempotent upsert makes partial
  deregistration free at the bridge — it diffs by replacement and emits `listChanged`
  only when the surface genuinely changed.
- **At close**: apps send a best-effort `capabilities.unregister` on `pagehide` (the
  surface updates in ~1s instead of waiting out the TTL) and then **suspend** —
  heartbeats and syncs stop, so a page parked in the back/forward cache cannot
  zombie-register itself; `pageshow(persisted)` resumes and re-registers deliberately.
  Crashes are covered by the container's lifecycle events where they exist (kernel topology
  under OpenFin), and by the heartbeat TTL everywhere else.
- **Live subscriptions survive**: an MCP subscription belongs to the client↔bridge
  relationship, not to the providing app. When a provider vanishes mid-subscription,
  reads fail fast ("offline; subscriptions stay armed"), subscribers get a
  resources/updated nudge, and when the app returns the bridge replays the current
  listener count so the producer restarts — the client's stream resumes without
  resubscribing.
- **`bridge.resync`**: if the bridge receives a heartbeat from an instance it doesn't
  know, the app was evicted while actually alive (frozen tab, GC pause, partition).
  `bridge.hello` can't fix that — its session id hasn't changed — so the bridge sends
  a directed resync request and the addressed instance re-registers.

## Production-grade posture (both sides)

- **Retries/backoff**: exponential with full jitter and caps; connection retry is
  infinite with state events, request retry only for transient transport failures
  (never for handler errors — no double-fired intents).
- **Timeouts everywhere**: every request has a deadline and an `AbortSignal`/
  `CancellationToken`; pending requests are failed on disconnect, not leaked.
- **Correlation**: every request/response pair carries a `correlationId`; the broker
  rejects unknown/duplicate correlations.
- **Validation at every boundary**: zod on the TS side, JSON Schema evaluation +
  System.Text.Json contracts on the .NET side. Invalid input never reaches a handler.
- **Liveness**: the container's own lifecycle events evict immediately where they exist
  (kernel topology under OpenFin); heartbeats with TTL eviction are the backstop everywhere
  else. Either way the MCP surface reflects only live apps.
- **Bounded queues**: outbound publishes buffer (bounded, oldest-dropped) while
  reconnecting; requests fail fast when disconnected.
- **Structured errors**: one error taxonomy (`TIMEOUT`, `NO_HANDLER`, `VALIDATION_FAILED`,
  `DISCONNECTED`, `HANDLER_ERROR`, …) mapped consistently to MCP error responses. A code a peer
  sends that this side does not know reads as `INTERNAL` with its message kept, on both sides
  (`fromSerialized` in `errors.ts` and the .NET reader), so a newer peer degrades rather than breaks.
- **Absent is null**: a reply with no `payload` (a TypeScript handler that returned nothing) and a
  `task.complete` with no `result` both read as JSON `null` at the bridge
  (`PlatformJson.NullIfAbsent`), so "returned nothing" is a value, not a decode failure.
- **The bridge checks per item what the shared zod schema checks**: a `timeoutMs` that is not a
  positive integer ≤ 120 000, an empty `title`, an icon with an empty `src`, a non-object
  `outputSchema`, an empty `resultChannelId`, a template completion with neither `variable` nor
  `topic`, and a JSON `null` in a required member are each refused for that item, never thrown for
  the registration. It stays deliberately stricter in three places: an absolute resource URI, a
  template with a `{variable}`, and a non-whitespace description.
- **Task results settle once**: `InMemoryTaskStore.StoreResult` never overwrites a settled task
  (Completed, Failed or Cancelled), so the first settlement wins, whichever of a result and a
  cancel arrives second.
- **Observability**: structured logging with correlation ids on both sides; bridge
  exposes `/healthz` and `/readyz`; metrics and spans on one `Meter`/`ActivitySource` (below).

### The instruments live in the core; the OpenTelemetry SDK lives only at the composition root

`Platform.Core/Diagnostics/BridgeDiagnostics.cs` owns the bridge's single `Meter`, its single
`ActivitySource`, the tag-key constants both front ends slice by, and the protocol-neutral
instruments (routing verdicts, dispatch duration, in-flight dispatches). It takes **no
OpenTelemetry package dependency** — `Meter` and `ActivitySource` are BCL types, and a meter
nobody listens to does no work. `Platform.Server` is the only project that references the OTel
SDK, and it subscribes **by name**:

```csharp
.WithMetrics(m => m.AddMeter(BridgeDiagnostics.MeterName))
.WithTracing(t => t.AddSource(BridgeDiagnostics.ActivitySourceName))
```

This is the same boundary that keeps the MCP SDK inside `Mcp.Server`, and it buys the same three
things. **Swappability**: replacing OTel touches one project and no instrumented class.
**Neutrality**: the numbers are facts the core states about itself, not a shape some vendor's
pipeline imposed — which matters because the placement test says yes (a non-MCP front end still
needs dispatch latency). **Testability**: `BridgeDiagnostics` is an injected object, not a static,
so a test builds its own and a `MetricCollector` bound to that instance sees nothing from any
other test — the reason the diagnostics suites are parallel-safe.

Each surface then creates its own instruments **on the core's meter** (`Fdc3Diagnostics`,
`McpDiagnostics`), so one subscription captures both front ends and an FDC3 raise and an MCP tool
call can be sliced by the same tag keys. Every instrumented class takes its diagnostics as an
*optional* constructor parameter: instrumentation must never be the reason a call site has to
change, and the FDC3 core still stands up — and still tests — with no telemetry at all.

**Where a cardinality budget belongs, and why it is not beside the instrument.** Seven of the
bridge's streams carry a tag whose value set grows with something outside the bridge's
vocabulary: three are tagged by a tool or capability name, and four FDC3 streams by an agent
name whose charset is bounded but whose value set is not. Unbounded tag values are a real
operational hazard — past the SDK's per-stream limit, *genuine* series fold into
`otel.metric.overflow` and the instrument stops answering its question — so the budget is
stated rather than defaulted (`Telemetry:MetricCardinalityLimit`, applied as a
`MetricStreamConfiguration` view per named stream).

It lives at the composition root, and the placement test is the same one that put the exporters
there: *how much telemetry is this deployment willing to hold* is a fact about its collector, not
about the bridge's behaviour — two deployments of the same binary can honestly answer it
differently. What the core contributes is only the **names**, promoted to constants beside each
instrument for exactly the reason the meter name already was: the SDK subscribes by name, and the
host never sees the type.

**Bounding the value is the core's half, and the two halves sit on opposite sides of that
boundary.** A budget bounds the damage; it does not stop unbounded series being minted. What does
is recording a name that resolved to nothing as `DiagnosticBuckets.Unknown` — `(unknown)`, which
the registry's tool-name pattern can never produce — while the verbatim name stays on the
`mcpbridge.mcp.tool_call` span and in `ToolCatalog`'s warning, where an unbounded string costs
nothing and "which tool name do clients keep getting wrong?" is still answerable. That is a
change to what the bridge *records*, so it lives in the core rather than behind a collector knob,
and it is the same split `mcpbridge.fdc3.requests.rejected` makes with its offender. Every other
verdict keeps the real name: ambiguous, target-not-found and validation-failed all matched a
registration, so their values are bounded by what apps registered. With the tool and capability
values bounded, the budget's remaining job on those three streams is the case no bucket can
touch — a deployment with more registrations than its collector affords.

The two streams decide "unknown" differently, because they can see different things.
`RecordResolution` already receives the resolver's verdict, so it buckets on `not_found`. The
tool-call pair records `ok`/`error`/`cancelled`, which cannot tell an unknown tool from a
registered one that failed, so `ToolCatalog` carries the verdict out of its single not-found exit
as an internal flag on `ToolCallOutcome`. Asking the registry for membership after the call was
the cheaper-looking option and was rejected: it races an app closing mid-call and buckets a
genuine tool. Calling `Resolve` again would count the resolution twice. With the flag, both
streams bucket exactly the calls the resolver called not-found, including the rare re-resolve
after an ambiguity pick whose every live provider closed in between.

Two edges of that design are deliberate. The flag defaults to *known*, so a future exit added
ahead of the not-found return would record its name verbatim; the safe-by-default inversion would
have to be set at every other exit, which is the eight-site change the flag exists to avoid. And
the warning is one line per unknown call, unthrottled and uncapped in length — the same posture as
the FDC3 rejection log, with log volume as the price of keeping the name.

One coupling was chosen rather than overlooked. The list of budgeted streams is enumerated at the
composition root, so a third protocol surface with a caller-tagged instrument would need an edit
there — a small dent in the "adding a surface is one more `AddXSurface()` call" invariant. The
alternative, letting each `IProtocolSurface` contribute its own list, would push a *collector*
concern into a *protocol* seam, which is the worse trade: which streams a deployment is willing to
pay for is not a fact a protocol surface knows. The residual risk is honest and worth stating —
the shared constants make name drift impossible, but nothing catches a new caller-tagged
instrument that is simply omitted from the list.

### Why the trace stops at the FDC3 boundary

On the way **in**, the trace is the caller's: an MCP client that puts a W3C `traceparent` in
its call's `_meta` — "the keys `traceparent`, `tracestate`, and `baggage` are reserved for
OpenTelemetry trace context propagation" (`spec/mcp/2026-07-28` `basic/index.mdx`, SEP-414) —
gets `mcpbridge.mcp.tool_call` as a child of its own span (`McpSurfaceMap.TraceContextOf`
locates it; `ToolCatalog.CallAsync` starts the span under it), so an agent's trace continues
through the bridge instead of restarting at its door. The keys are read whenever they are
sent, on either revision; a malformed value is treated as absent, because trace context is
an operator's convenience riding on a caller's request and must never cost the caller its
call.

On **our own bus**, the context keeps going. `Envelope` carries an optional `traceparent` —
spelled exactly like the header, lower-case, in both languages, with golden-JSON parity tests
both ways — and `BusConnection` stamps the ambient span on every request and publish it mints,
the way an outgoing `HttpClient` request is stamped: the sender never passes a context, it runs
its send inside its span. Replies, errors and progress are deliberately left unstamped: W3C
defines no response-side propagation, and what is ambient on the bridge's *receive* path is not
its to hand on — on the ASP.NET-hosted ws hub it is the peer's own socket request activity, a
connection-lifetime span in an unrelated trace, unsampled, so stamping it would hand a container
hop a parent nobody exports and a "do not trace" flag nobody decided. (The field itself is legal
on every kind, which is what lets a relay carry it on anything.) So the `mcpbridge.dispatch` span leaves the bridge
as the parent of whatever the container records beneath it, on either topology (pinned at the
unit level by `DiagnosticsTests.The_envelope_that_leaves_the_bridge_is_parented_to_the_dispatch_span`
and end to end by `TelemetryTests.A_callers_trace_reaches_the_desk_on_the_bus_envelope_as_a_child_of_the_dispatch_span`).
The same field is honoured on the way back in: a container-origin FDC3 request that arrives on
the bus carrying one parents the bridge's raise and fan-out spans (`RemoteIntentCoordinator`
hands `TraceContext.Of(envelope)` to the gateway, the shape `IToolCatalog.CallAsync` already
has). `TraceContext` is BCL only — `Activity.Id` in W3C format *is* the header value, and
`ActivityContext.TryParse` is the parser every propagator ends in — so `Platform.Core` stays
free of any OpenTelemetry package, and the MCP surface routes its `_meta` keys through the same
parser so the process has one leniency rule rather than two. What does **not** travel is
`tracestate`: vendor-routing state whose value means nothing without the vendor that wrote it,
read by nothing here, so carrying it on every envelope would be cargo.

The TypeScript side mirrors the .NET posture exactly, and the mirror is the design. The
libraries (`@platform/interop`, `@platform/kernel`) take only `@opentelemetry/api` — the
analogue of the BCL's `ActivitySource`: a publication API that is a no-op until something
subscribes — and never a package that records or exports. `PlatformBus` opens one `SERVER`
span per request it serves (`bus.serve`, parented to the context the envelope carried) and one
`CLIENT` span per request it sends (`bus.request`, whose context becomes the envelope's
`traceparent`); a publish carries the context and opens no span, because a span per heartbeat
would bury the trace. The kernel and router annotate the span they serve under with the
invocation (`platform.intent`, `platform.target.app_id`). Whether any of it is *recorded* is
decided once, at a composition root: `@platform/telemetry-web` wires the OpenTelemetry-JS SDK
when a page boots with `VITE_CONSOLE_TRACES=true` or `VITE_OTLP_TRACES_URL` set, and registers
nothing otherwise — the bridge's "sane with nothing installed" rule, by name and by switch.

Two properties fall out of that, and both are pinned rather than assumed. **A page with nothing
registered relays the context unchanged**: the API's no-op tracer hands a valid parent through
to the child span verbatim, so the hop does what the W3C rules ask of an uninstrumented one and
the bridge's dispatch span reaches the desk untouched (`kernel.test.ts`, the relay test). **A
page with an SDK registered replaces it with its own span**: the same code, now recording,
parents kernel → router → desk beneath the bridge's dispatch span in one trace and puts each
hop's own span id on the wire (`bus.tracing.test.ts`, `tracing.test.ts` in the kernel package,
both against a real in-memory SDK). The W3C string is rendered and parsed by hand
(`tracing.ts`) rather than through the API's global propagator, which is itself a no-op until
an SDK sets one and would strip the context at every hop on an unconfigured page.

Context is threaded **explicitly**, not read ambiently, and that is the one place the two
sides differ in mechanism while agreeing in shape. .NET's `Activity.Current` flows across
`await` for free; a browser's does not without a zone-patching context manager, which a bus
library must not impose on every page that imports it. So a served handler receives its context
as an argument and passes it on (`{ context: ctx }`) — the same explicit `ActivityContext` at a
seam that `IToolCatalog.CallAsync` and `IRemoteIntentGateway` use. A reply carries nothing,
for the reason the .NET side's replies carry nothing. One leg cannot be reached at all: an
intent delivered natively (`InteropRouterCore.raiseNative`) goes through the container's own
FDC3 API, which has no place for the field.

Where the trace **does** stop is the FDC3 socket, and the reason is **conformance**: Desktop
Agent Bridging frames are spec-fixed, and a non-standard field on a conformant frame breaks every
agent that validates it — the same argument that keeps any loop-protection state off the socket
and in the bridge's own memory (`IRaiseLoopGuard`). Trace context cannot cross that
boundary without a standards-track change, so the raise that continued the desk's trace through
the bridge ends at the peer's door, and the peer's own work is a separate trace
(`RemoteIntentTests.A_container_origin_raise_joins_the_envelopes_trace_and_puts_nothing_on_the_socket`
pins both halves of that sentence). The metrics cover the part the trace cannot: "which hop
spent the budget" across agents is `mcpbridge.fdc3.peer.answer.duration`, tagged by agent name
and recorded even for a peer that answered nothing — a per-hop attribution that needs no
propagated context because the bridge holds every hop's clock.

Export follows the same "sane with nothing installed" rule as the rest of the dev posture: the
pipeline is built by default but **no exporter is on**, because an OTLP exporter aimed at a
collector that does not exist spends every interval failing for nothing, and a console exporter
would drown the log the bridge narrates itself in. `Telemetry:ConsoleMetrics=true` is the
zero-infrastructure way to read the numbers; `Telemetry:Otlp=true` is the deployment one.

**The sampler is stated, not defaulted, and the reason is not a preference.** ASP.NET opens its
own `HttpRequestIn` activity around every request. This process does not instrument ASP.NET, so
nothing samples that activity — yet it is still the ambient parent of every span the bridge starts
while serving a call. The SDK's default `ParentBased(AlwaysOn)` drops any child of an unsampled
parent, so the default discarded **every** `mcpbridge` span before it reached an exporter: the
metrics switch printed happily while the traces switch printed nothing, because a metric has no
parent to inherit a verdict from. The distinction the default cannot make is the one that matters:
an unsampled **local** parent here is an artefact of hosting and must not veto our spans, while an
unsampled **remote** parent is a decision somebody took upstream and is obeyed. `Program.cs` says
exactly that, in five arguments.

The lesson generalises past this bug, and is why `dotnet/tests/Platform.Server.Tests/TelemetryTests.cs`
exists at all: **a unit test that supplies its own `ActivityListener` proves a span is created, not
that anyone will ever receive it.** Creation and export are different questions, and only the
assembled host with the real pipeline can answer the second.

## Production adaptation: the kernel topology

The production container this demo may graduate into has an always-on hidden OpenFin
window ("kernel") acting as orchestrator, plus two more pieces that shape the
adaptation: a **hosted app registry** (JSON describing every hostable app, including
which named intents each can handle) and a second long-lived hidden window, the
**Interop Router**, which receives interop messages on topics first and routes them to
supporting views — including opening a view that isn't open yet. The kernel also
accepts ingress from satellite .NET apps (intent-like requests), validating an API key
before raising anything properly on topics.

The demo's *direct* model — every app talks to the bridge itself — becomes the
kernel-less dev mode; in production the pieces slot in without disturbing the bridge
core:

- **Registration**: apps register capabilities with the kernel; the kernel forwards a
  consolidated registry to the bridge over one bus link. Liveness is authoritative — under
  OpenFin the kernel *knows* when a view crashes or a window closes, because the runtime tells
  it (see "Lifecycle liveness (Stage 4C)") — and the heartbeat/TTL +
  `bridge.hello`/`bridge.resync` machinery demotes to a backstop on the single bridge↔kernel
  connection instead of N app connections.
- **Ingress**: from the kernel's point of view the MCP bridge is just another satellite
  .NET app, so it attaches through the *existing* API-key-validated ingress rather than
  a bespoke privileged channel. The key check covers the inbound (raise) direction;
  registration flow is the reverse direction (kernel pushes surface changes to the
  bridge). The bridge keeps its own validation layers regardless — defence in depth,
  not a substitute.
- **Delivery**: intent routing belongs to the Interop Router, not the kernel — a raise
  entering via validated ingress joins the same pipeline every interop message takes.
  This is also where a `fdc3` binding type would live (translating to native
  `fdc3.raiseIntent` for third-party FDC3 apps that never adopted the platform lib).
  One integration decision to preserve: the bridge's multi-provider `targetAppId`
  resolution lets the *agent* choose the resolver, so the Router must honour an
  explicit target hint instead of applying its own resolver UI to bridge-originated
  raises.
- **App registry — launch metadata, not registration**: it is tempting to make the
  registry the static source of tool/resource registrations, but live ad-hoc
  registration should stay authoritative for the MCP surface. Two reasons. First,
  *schema fidelity*: input/output schemas live in the deployed app code; a registry
  copy inevitably drifts (version skew), and this design's whole validation story
  hinges on the bridge holding the schema the running app actually declared. Second,
  *reachability honesty*: a static surface claims callable things that may not be
  reachable — exactly the class of lie the heartbeat/TTL machinery exists to prevent.
  Where the registry *does* earn a place is as launch metadata: it knows which intents
  a not-yet-open app could handle, and the Interop Router knows how to open it. That
  combination enables a **latent capability tier** — see below.
- **Policy**: the kernel is the container-side enforcement point for which capabilities
  may be exposed to an AI agent at all (entitlements/allowlist), complementing the
  bridge's schema validation at the desktop trust boundary.
- **Failure model**: with one aggregation point, "provider gone" can become a
  whole-surface event — which is exactly what the resource coordinator's provider-loss
  semantics were built for: MCP subscriptions stay armed across the blip and streams
  resume when the kernel re-registers the surface.

**Candidate follow-on demo — launch-on-intent (latent capabilities):** an MCP call
targets an intent the registry says a closed app can handle → Interop Router opens the
view → the app boots and performs live registration (bringing its authoritative
schemas) → the pending call proceeds against the now-live surface. The registry's
metadata acts as a routing hint, never a contract: full-fidelity tools only exist once
the app itself has registered. Exposure could be coarse (a single `launch-app` tool,
or annotating merged tools with "can be launched to handle") so the MCP surface never
promises schemas it hasn't seen.

Everything on the .NET side (registry, tool catalog with input/output schema
enforcement, resource lifecycle, MCP session handling) is indifferent to *who* answers
a bus request, so the adaptation is additive: new binding type + kernel forwarding,
no re-architecture.

### How the topology is wired

The bridge switches topology with `--Bridge:Topology=kernel` — same binary, same
registry, same coordinator.

**Topic space additions** (`protocol/kernel.ts` ↔ `KernelMessages.cs`):

| Topic | Traffic |
|---|---|
| `platform/kernel/bridge` | the ONE kernel↔bridge link: forwarded `capabilities.register` / heartbeats / unregisters (kernel→bridge, requests/publishes), `bridge.hello` + `bridge.resync` (bridge→kernel), `kernel.registry` launch-metadata pushes |
| `platform/kernel/ingress` | satellite invocations (`kernel.ingress` carrying an `Invocation` union: intent or request binding, payload, target, timeoutMs) |
| `platform/router/route` | kernel → Interop Router delivery (post-gate) |
| `platform/kernel/query` | router asks the kernel "which live instances handle intent X" — the router keeps no shadow registry (split-brain avoidance); it queries the authority |

**Trust inversion at the bridge**: app-direct's anti-spoof rule (registration
identity must equal envelope source) becomes a delegation rule in kernel mode (the
envelope source must be the *kernel*; the registration identity is whoever it
aggregates for). One `if` in the ControlPlane — that inversion IS the topology
change, control-plane-wise.

**Delivery seam**: `IInvocationDispatcher`. `ProviderResolver` picks the provider,
validates arguments and computes the deadline; ToolCatalog hands the resulting
`ResolvedInvocation` to the
dispatcher: `DirectInvocationDispatcher` is the old raise path extracted verbatim;
`KernelIngressDispatcher` wraps it in one `kernel.ingress` request. Deadlines nest
inward (caller > kernel −250ms > router −500ms) so the most specific timeout error
wins the race back to the MCP client.

**Session layering**: apps re-register when the KERNEL restarts (new `bridge.hello`
sessionId on `platform/control` — the message keeps its name so nothing leaks into
apps); the kernel re-forwards when the BRIDGE restarts (new hello on the kernel
link), and apps never notice. Forward healing is deliberately bookkeeping-free: the
kernel replays every registration on every bridge hello (idempotent; the bridge's
structural comparison suppresses no-op listChanged), so a forward lost to a blip
heals within one hello interval. `bridge.resync` is answered from the kernel's own
store — no app round-trip.

**Launchable (latent) capabilities**: the kernel pushes the hosted app registry's
intent declarations (`kernel.registry`) into the bridge's `LaunchDirectory` — a
separate store from the capability registry on purpose: registrations hold
*contracts* (schemas a running app declared), the directory holds *hints* (an appId
and intent names). Launchables only ever appear as extra `targetAppId` candidates on
tools a live provider already defines; a call targeting one dispatches with a null
instance, and the router opens the app, waits for its LIVE registration at the
kernel, then raises. Dev-browser caveat: `window.open` without a user gesture is
popup-blocked, so the router surfaces a click-to-launch card and the MCP error says
exactly that; under OpenFin (`fin.Window.create`) the single-call automatic path
just works.

**What didn't move**: the data plane's contract. Channel data, snapshot reads and
listener-count announcements never pass the kernel's control plane (registry,
ingress), so every resource-resilience behaviour (subscription survival, listener
replay, demand-driven producers) works unchanged one tier up. On the bus plane they
are point-to-point between app and bridge, and the kernel is no hop at all. Under
OpenFin's native plane the stream itself is a PrivateChannel whose provider the runtime
runs in the kernel window's interop broker (see "Native resource streaming (Stage 4B)"
under "Decided"), so there the kernel window carries every datum and is a hop on the
stream's throughput; snapshot reads and listener counts stay point-to-point on the bus.

## Tool annotations, icons, resource links

Three features that enrich the MCP tool/resource surface. All build on the C# SDK's
own surfaces directly: `Tool.Annotations`/`ToolAnnotations`,
`Tool.Icons`/`Resource.Icons`/`Icon`, and the `ResourceLinkBlock` content block, none of
which either revision reshaped — so all three reach both eras identically, with no gap to
work around. Our wire records map onto them in exactly one place
(`McpSurfaceMap` in the Server composition root), so the core libraries keep their zero
dependency on the MCP SDK.

- **Tool annotations** ride the *existing* registration wire as an optional field on
  `ToolDefinition` (TS zod + C# record). Dispatch never branches on them, so nothing in
  the dispatch path changed — and because the kernel forwards the zod-parsed registration
  verbatim, they reach the bridge in kernel topology with no kernel change. One hint does
  carry weight at the door: a **read** API key sees and calls only tools annotated
  `readOnlyHint: true` ("API keys on /mcp" above). `create-fx-order` is annotated *not* read-only /
  *not* destructive / *not* idempotent; `get-fx-quote` is read-only + idempotent.

- **Icons for launchable apps ride the registry push (decision).** Tool/resource icons
  travel on registration like annotations. But a launchable desk isn't running, so its
  tool never registers — yet we still want its branding on the merged tool. The clean
  seam already existed: the kernel pushes the hosted app registry's launch metadata to
  the bridge's `LaunchDirectory` (`kernel.registry`). We extended that push with an
  optional `icons` array, so `ToolCatalog` merges a merged tool's icons from **both**
  live providers *and* launchable candidates. Branding follows the *capability*, not
  the live window — Desk 4's monogram appears on the shared `create-fx-order` before
  fx-sales ever opens. This deliberately keeps the invariant the `LaunchDirectory`
  exists to protect: it still carries only *hints* (appId, intents, and now icons),
  never schemas — full-fidelity tools appear exclusively through live registration.

- **Resource links in tool results (decision: an optional result wrapper).** A
  handler may return a `platform.toolResult` wrapper — `{ type, structured?,
  resourceLinks? }` — instead of a bare value, so a call can attach `resource_link`
  content blocks. The alternatives were rejected: putting links *inside* the structured
  result collides with `additionalProperties:false` outputSchemas and pollutes
  `structuredContent`; a new envelope-level field would touch every transport. The
  namespaced `type` discriminator (matching the repo's discriminator convention) lets
  the bridge detect and unwrap the wrapper, validate the *structured* part against the
  registered outputSchema, and map `resourceLinks` to SDK `ResourceLinkBlock`s. A bare
  result stays equally valid: the two shapes coexist because a handler with nothing to
  link returns a plain value (ergonomics) and links simply cannot ride inside an
  outputSchema-validated result — not for any versioning reason. The wrapper is a pure
  wire convention interpreted only at the bridge; the kernel forwards the correlated
  response verbatim, so no kernel-topology change is needed. One edge is deliberate: a
  links-only wrapper (no `structured`) validates as `{}`, so it fails
  any non-trivial declared outputSchema — declaring an outputSchema is a promise to
  produce structured content, links or not. Demoed on
  `create-fx-order`: the trader desk links `fx://blotter`, the sales desk
  `fx://sales/rfqs`, so an agent can subscribe for the fill without knowing the URI.

Era note: none of the three differs between revisions — annotations and icons are stable
registration metadata, resource links are ordinary content blocks, and both eras get the
same mapping through the single `McpSurfaceMap` point. One adjacent rule *is*
era-dependent, and it lives at that same point rather than in the handlers:
`McpSurfaceMap.ToStructuredContent` emits `structuredContent` only for a JSON **object**
when answering a 2025-11-25 session, because that revision types the field as an object
and strict clients reject anything else, and passes any JSON value through for a
2026-07-28 request, because SEP-2106 loosens `structuredContent` "to allow any JSON
value". A scalar or array answer to a session therefore travels as text only — the text
block always carries it, so nothing is lost; only the claim to be structured differs. The
era is read from `McpServer.NegotiatedProtocolVersion` (`McpSurfaceMap.IsModern`), which
is one comparison because every revision is named by its release date, and an
un-negotiated request reads as legacy — the conservative direction, since the legacy rule
is the narrower one.

## Progress narration and the MCP logging channel

Two observability surfaces. Both are *advisory*: they narrate, they never carry state,
and their absence changes nothing.

- **Progress rides a new, non-terminal envelope kind (decision: `progress`, not a new
  topic).** A tool call over the kernel path is a chain of correlated requests
  (bridge→kernel→router→app); the natural place for interim narration is *back along the
  same correlation* the eventual response takes. So we added a fifth `MessageKind`,
  `progress`, delivered to the requester's reply inbox exactly like a response but
  **without settling the pending request** — zero or more may precede the one terminal
  reply. The alternative (a side topic) was rejected: it would need its own subscription,
  its own correlation scheme, and would not unwind through the kernel's existing
  request-relay for free. The bus routes a `progress` frame to the pending request's
  optional `onProgress` sink and leaves the pending map untouched; a frame for an unknown
  or already-settled request is dropped. Progress is advisory throughout: a call that
  emits none simply has none relayed, and a caller that passed no sink ignores whatever
  arrives — the frame is never load-bearing.

- **Advisory means bounded, throttled, and dropped — never queued.** The router owns a
  `ProgressReporter` that makes the counter monotonic (MCP requires it), throttles
  back-to-back frames (`progressThrottleMs`, default 100ms), and caps the total per call.
  The bridge throttles again per session (`McpProgressRelay`) so a chatty upstream can't
  flood a client. Under bus back-pressure a frame is *dropped*, not buffered: a stale
  narration delivered after a hop recovers is worse than a missing one. Progress never
  extends a deadline on either side — the −250ms kernel / −500ms router margins are
  unchanged.

- **App-direct emits no progress by design.** `DirectInvocationDispatcher` raises the
  intent itself in one bus round-trip — there is no launch, router, or extra hop to
  narrate, so the dispatcher simply ignores its progress sink. Only
  `KernelIngressDispatcher` reports. That asymmetry is intentional: progress is a story
  about *hops*, and app-direct has none.

- **Core-vs-Server split holds.** The neutral `InvocationProgress` shape lives in Core
  and travels the seam (`IInvocationDispatcher`/`IToolCatalog` carry an optional
  `IProgress<InvocationProgress>`); the mapping onto the SDK's `notifications/progress`
  lives only in the Server layer (`McpProgressRelay`), so the core libraries keep their zero
  MCP-SDK dependency — the same rule as `McpSurfaceMap`.

- **The logging channel forwards lifecycle, not packets (decision: scope excludes hot
  paths).** The bridge declares the `logging` capability and records a per-session level
  from `logging/setLevel`. What it forwards is the *lifecycle* story — app
  registered/unregistered/evicted, resync, tool call dispatched/completed/failed (name,
  target, duration, outcome — never payloads), resource subscribe/unsubscribe, launch
  stages, session-start facts. The per-envelope hot paths stay silent **by design**: a
  log line per bus message would swamp both the wire and the client and would duplicate
  what Serilog already records. It runs *alongside* Serilog (a second consumer, not a
  replacement).

- **Filtering is SDK-free and in Core; forwarding is in Server.** The interesting,
  testable behaviour — per-session minimum level, default-until-set, drop-on-dead-session
  fan-out — is `SessionLogRouter` in `Mcp.Core.Observability`, using a neutral
  `BridgeLogLevel` mirror of the eight MCP severities. `McpLogForwarder` (Server) is the
  thin adapter: it maps `BridgeLogRecord`→`notifications/message`, translates
  `BridgeLogLevel`↔ SDK `LoggingLevel`, and — following the `BridgeNotifier` pattern —
  subscribes to Core seams with named delegates (a new granular `ICapabilityRegistry.Lifecycle`
  event and `IControlPlane.ResyncRequested`, added minimally to avoid SDK bleed) plus a
  few explicit calls at Server-layer lifecycle points. Sends are fire-and-forget; a dead
  session drops rather than accumulating a queue.

Era note: the two diverge. **Progress reaches both eras** — the 2026-07-28 revision keeps
request-scoped notifications on the request's own response stream ("Request-scoped
notifications such as `notifications/progress` and `notifications/message` continue to flow
on the response stream of the request they relate to, not the `subscriptions/listen`
stream"). **The logging channel is `[MCP 2025-11-25]` and Deprecated** (SEP-2577): the
newer revision removes `logging/setLevel` outright — "Log level is now set per-request via
`io.modelcontextprotocol/logLevel` in `_meta`; servers MUST NOT emit
`notifications/message` for requests that did not include this field" — so the per-session
level `McpLogForwarder` keeps has nothing to key on for a stateless request, and a modern
client gets no log channel. The suppression for the deprecation is file-scoped in
`McpLogForwarder.cs` rather than solution-wide, so it names the code it excuses.

**The per-request lens is deliberately not built.** The revision that introduced
`io.modelcontextprotocol/logLevel` deprecated the feature it belongs to in the same breath:
"New implementations **SHOULD NOT** adopt it; existing implementations **SHOULD** migrate
to logging to `stderr` for stdio transports, or to OpenTelemetry for structured
observability" (`server/utilities/logging.mdx`). Building a new request-scoped log channel
for the modern era would be a new implementation of a deprecated feature, with a
twelve-month clock already running on it. The migration path it names is the one this
bridge already walks: the same lifecycle the log channel narrates is published as metrics
and spans on `OpenFin.McpBridge` (see "The instruments live in the core"), and a modern
client that wants the bridge's view of its call joins the trace instead — its
`traceparent` in `_meta` becomes the parent of the bridge's tool-call span (below). The
session channel stays for the clients that still negotiate a session, and ends with them.

## Elicitation: ambiguity and launch consent

Two moments in a tool call have a non-interactive answer and a better one. Without a
human, an ambiguous multi-provider call fails fast with the candidate list and a call
targeting a launchable-but-closed app just launches it. With MCP elicitation (SEP-1330
shapes) both become a question to the user, resolved as part of the same logical
`tools/call`. Four decisions shape the implementation:

- **A capability-gated degradation ladder, not a new requirement.** Whether the
  bridge may ask is decided per call by the client's declared `elicitation`
  capability. A client that declared it gets the interactive tier: a titled
  single-select of candidates ("fx-trader (running)", "fx-sales (not running —
  will be launched)") on ambiguity, and an accept/decline consent before any
  launch. A client that didn't — headless scripts, minimal agents — gets the
  non-interactive tier: fail-fast-with-candidates (retry with
  `targetAppId`), and automatic launch. Nothing new is demanded of any client;
  the surface degrades along capability, which is also why a resolver dialog can
  never pop for a headless call (the standing rule from the Stage 4 design
  feedback). A decline at either dialog is a clean structured error and nothing
  dispatches.

- **One MRTR-shaped implementation serves both eras.** Elicitation is carried as a
  Multi Round-Trip Request (SEP-2322): the handler does not await the human, it answers
  `resultType: "input_required"` with an `ElicitRequest` in `inputRequests`, and the
  client re-issues the same call with `inputResponses`. There is exactly one gate class
  because the SDK's backward-compatibility resolver serves a 2025-11-25 session from it —
  turning the same input request into a real `elicitation/create` round trip and re-running
  the handler — so a session sees the historical wire and a 2026-07-28 client sees the
  retry, from the same code. `McpServer.IsMrtrSupported` is what says the retry will
  happen; the elicitation capability is what says a human can be asked, and both must
  hold before the gate spends a round trip. That capability is the one genuinely
  era-specific read in the class: a session negotiated it at `initialize`
  (`McpServer.ClientCapabilities`), while "Every request now carries its protocol version
  and client capabilities in `_meta`" (SEP-2575), so a modern request declares it per call
  and leaves `ClientCapabilities` null.

- **The `IInteractionGate` seam (Core) with the SDK mapping in Server.** ToolCatalog
  expresses the need neutrally — `PickCandidateAsync(prompt, candidates)` /
  `ConfirmAsync(prompt)` returning picked/declined/**unsupported** — and never sees
  the MCP SDK; `McpElicitationGate` (Server, constructed per call around that call's
  `RequestContext`, the `McpProgressRelay` pattern) does the capability check and builds
  the SEP-1330 titled single-select enum (`oneOf: [{const, title}]`). "Unsupported" is a
  *result*, not an exception, so the no-capability path costs one property check and no
  wire traffic (`NullInteractionGate` is the standing no-op). MRTR adds a third outcome
  the seam has to carry — "not without another round trip" — and it is a neutral
  exception, `Platform.Core.Bridge.InteractionRequiredException(InteractionRequest)`,
  rather than a third result: there genuinely is no answer to return and every frame
  between the gate and the front end must unwind. Core defines it because it travels up
  through `ToolCatalog`, which must stay SDK-free; the `tools/call` handler — the one
  frame allowed to name SDK types — catches it and converts it with
  `InputRequest.ForElicitation(...)`. That containment is what kept the catalog's decision
  logic (when to ask, what the candidates are, what decline means) untouched across the
  MRTR migration.

- **`requestState` carries the answers already gathered.** A retry carries only the round
  it is answering — the client does not re-send earlier `inputResponses` — so a call that
  needs the ambiguity pick *and then* launch consent would ask for the pick again on round
  three and loop until the client's round limit. Each round therefore emits every answer so
  far as the opaque state the spec provides for exactly this ("Servers are free to encode
  the state in any format"), and the gate answers from the union of that state and this
  round's responses. It is plain JSON, deliberately unsigned. The spec requires integrity
  protection when state "influences authorization, resource access, or business logic" but
  allows that "Integrity protection **MAY** be omitted only when tampering can cause
  nothing worse than request failure" — which is this case, and for a structural reason
  rather than a judgement about effort: the client is the party that presents the dialog
  and supplies the answer in `inputResponses` anyway, so forging state buys it nothing it
  could not do honestly. The picked id in particular is never trusted from the state; it is
  re-resolved and validated against the live candidates exactly as `targetAppId` is, so a
  stale or invented target fails resolution rather than routing.

- **Human think-time never eats the app's deadline.** The invocation timeout is a
  budget for the *app* to answer, enforced from the moment the dispatcher issues
  the bus request. Every gate call is awaited before the catalog computes the
  deadline and dispatches, so the clock starts only after the human has answered —
  a user mulling the pick dialog for a minute cannot time out a 10-second tool.
  The MCP client's own outer request deadline (if any) still bounds the whole
  call; that is the client's policy to own, not the bridge's to guess.

One deliberate edge: an elicitation fault from a *misbehaving* capability-declaring
client (malformed response the SDK rejects, session death mid-dialog) propagates as a
hard JSON-RPC call failure rather than a soft `isError` tool result — the client broke
the elicitation contract it declared, and dressing that up as a tool outcome would
misattribute the fault to the app.

**A refusal is never reported as the person's decision, and that is a measurement rather
than a scruple.** The protocol's answers are `accept`, `decline` and `cancel`; there is no
"I could not ask". A client that declares the capability but does not implement the prompt
therefore has no honest reply available and sends a refusal anyway — the Claude Code desktop
app does exactly this, in milliseconds, with nothing shown to anyone, while its CLI renders
the same request. The bridge sees a refusal and cannot tell the two apart, so it says only
that the choice was declined, and adds the sentence explaining why it will not say more.
The alternative, "the user declined", asserts a decision on the strength of a client's
silence, and it was reported back to a human as fact before this was understood.

Because the question may have been unanswerable rather than answered, every refusal also
carries a route that needs no human at all: the pick names its candidates and the
`targetAppId` retry, the launch refusal offers opening the app or aiming at a running one.
That is what turns a client's limitation into a retry rather than a dead end.

The prompt's **shape** was investigated at the same time and deliberately left alone. The
bridge sends SEP-1330's titled single-select (`oneOf` of `{const, title}`), which the
vendored schema marks as the form to prefer — the labelled alternative is explicitly
deprecated "and will be removed in a future version", and the only simpler form is a bare
list of ids. Degrading to that would cost the label that says which desk is closed, and it
would fix nothing: the client that refuses does not implement elicitation at all, so no
schema would render.

Era note: what differs between the two revisions is only who performs the round trip. A
2026-07-28 client sees the MRTR shape directly — the spec requires that it "**MUST**
construct the requested inputs before retrying the original request" and "**MUST** echo
back the exact value of that field when retrying" for `requestState`. A 2025-11-25 session
sees `elicitation/create` and never learns MRTR exists, because the SDK's
backward-compatibility resolver performs the retry on its behalf. Neither
`IInteractionGate` nor `ToolCatalog` can tell the difference, which is the whole point of
the seam. The remaining unproven combination is a task-augmented call that also needs the
human: the extension surfaces `inputRequests` on `tasks/get` and takes answers via
`tasks/update`, the adapter implements that contract, and no test drives the two together
(recorded as a gap in docs/CAPABILITIES.md).

## Why approval is task-shaped

`create-fx-order` on the trader desk answers `PENDING_APPROVAL`, which is true and not the
outcome: without tasks an agent has to *watch the blotter* to learn whether the trade
filled. The MCP **tasks** extension (`io.modelcontextprotocol/tasks`, SEP-2663) lets the
bridge hand back the real `FILLED`/`REJECTED` instead — the call becomes a durable task,
polled with `tasks/get` until "the status reaches `completed`, [when] the `result` field
contains what the original request would have returned synchronously". Five decisions
shape it.

- **The terminal result cannot reuse the invocation correlation (response-after-response
  is impossible).** The intent raise settles the instant the ticket populates —
  `PENDING_APPROVAL` is a genuine, immediate answer — so its correlated response is spent.
  The human's decision arrives minutes later with nothing to reply *to*. So the terminal
  result travels a **separate** best-effort control frame, `task.complete`, correlated by
  an app-minted `deferralId` (the orderId) on the app-scoped key `appId:deferralId`. Two
  new wire shapes carry this: a `platform.deferredResult` wrapper an intent handler returns
  (`{deferralId, immediate?, resourceLinks?}`) and the `task.complete` control message.
  Both are mirrored TS+C# with golden-JSON parity, discriminators serialized (the house
  rule). In kernel topology the kernel forwards `task.complete` onto the bridge link
  exactly like `capabilities.unregister`; correlation stays the bridge's job, never
  the kernel's. Because the resolved payload becomes the *authoritative* task result an
  MCP client trusts, `task.complete` is **source-verified with the same anti-spoof rule
  as registration** — an app may only complete its own deferrals. The check lives at the
  tier that still sees the true envelope source: the bridge in app-direct, the kernel in
  kernel topology (the body carries `appId` precisely because the kernel-forwarded
  envelope's source cannot).

- **Whether it's a task turns on one per-request opt-in, and not opting in is the plain
  synchronous call.** A `deferredResult` reply is interpreted by whether the client
  declared the tasks extension on *this* request — `_meta`'s
  `io.modelcontextprotocol/clientCapabilities.extensions["io.modelcontextprotocol/tasks"]`,
  read by `McpSurfaceMap.DeclaresTasksExtension`. Not declared → the bridge returns the
  wrapper's `immediate` value (`PENDING_APPROVAL`) and its links **synchronously**, drops
  the deferral, and the human's decision surfaces only in the blotter — the single most
  important compatibility invariant, regression-locked in both eras (with
  `taskAugmented: false` at the catalog, and end to end from a modern client that did not
  declare and from a 2025-11-25 session that cannot). Declared → the call is held open on
  the deferral until `task.complete` (or the window lapses). SEP-2663 "allows servers to
  return task handles unsolicited without per-request opt-in"; this bridge deliberately
  does not, because the opt-in is the only signal that the caller can poll rather than
  needing an answer now. It also keeps deferral a **leaf** decision in `ToolCatalog`: one
  branch, no new vocabulary (the demo reuses `CreateFxOrderResult`), and
  `IInvocationDispatcher`/kernel forwarding untouched.

- **No compatibility bridge for 2025-11-25, on purpose.** The opt-in lives in per-request
  `_meta`, which a session does not have — so a 2025-11-25 client's `create-fx-order`
  always takes the un-augmented path and gets `PENDING_APPROVAL` now. Inventing a
  session-wide opt-in to keep the old experimental shape alive would mean maintaining a
  second task wire this repo's single-revision policy exists to forbid, for the era the
  spec has already moved off. The desk behaves identically either way; only the client's
  view of the outcome differs.

- **Two clocks, deliberately separate.** The raise deadline (`timeoutMs`, seconds) bounds
  the *app* populating the ticket and returning `PENDING_APPROVAL`. The **approval window**
  (`TaskApprovalTimeoutMs`, minutes) bounds a *human* deciding, and starts only after the
  deferredResult comes back. Conflating them would either time out the raise while a person
  thinks, or give a hung app a human-length grace. The approval wait is linked to the task's
  cancellation token, so `tasks/cancel` interrupts it and settles the task `cancelled`
  (distinct from the `failed` a lapsed window produces).

- **The lifecycle is the SDK's, driven through one `WithTasks(store)` call.** The extension
  installs an alternate-result call-tool filter (the SDK's own description) that composes *outside* the ordinary
  call-tool pipeline rather than keying on a matched `McpServerTool`, so a fully dynamic
  surface — tools provided at runtime by frontend apps and served through one
  `WithCallToolHandler` — is augmented like any statically registered primitive: the filter
  creates the task, returns the handle, runs the rest of the pipeline in the background
  under a token `tasks/cancel` trips, and settles the store with the handler's own
  `CallToolResult`. That one call also serves `tasks/get`, `tasks/update` and
  `tasks/cancel`. Nothing about the lifecycle is hand-rolled here, and the only thing the
  handler still works out for itself is the opt-in above, because the filter has decided the
  same thing by then but cannot say so.

- **The seam is mandatory, and the restart bound is deliberate.** Durable state lives behind
  `ITaskStore` (Core, SDK-free); `McpTaskStoreAdapter` (Server composition root) is the only
  place SDK task types appear — the `McpSurfaceMap`/`McpElicitationGate` discipline. It
  fronts our store through the extension's narrower `IMcpTaskStore`
  (`CreateTaskAsync`/`GetTaskAsync`/`SetCompletedAsync`/`SetFailedAsync`/`SetCancelledAsync`
  plus the input-request pair and `InputResponseReceived`), maps `TaskRecord` onto
  `McpTaskInfo`, advertises our retention window as the task's `ttlMs` and
  `Bridge:TaskPollIntervalMs` (default one second — a human-paced approval wants a
  cadence stated by the server, not guessed by the client) as its `pollIntervalMs`, and holds the
  extension's pending `inputRequests` — the one piece of task state Core has no member for,
  because an outstanding question is an extension concept rather than a durable-result one.
  One consequence is visible in the store's own signature: SEP-2663 addresses a task by id
  alone, so `ITaskStore.Create` receives an empty session id rather than a fiction, and
  retiring that parameter waits on the rest of the session-keyed code. The in-memory
  implementation loses everything on a bridge restart — pending tasks and
  awaiting delegates are gone, `tasks/get` for a lost task is a not-found, and a
  `task.complete` arriving while the bridge is down finds no waiter and is dropped. That loss
  is the explicit bound the seam exists to let a durable store remove. The best-effort
  `task.complete` frame would, in production, gain an ack/resend handshake (a frame lost on a
  flaky bus currently just lets the approval window expire) — noted, not built.

## Resource templates and completions

`fx://orders/{orderId}` is a resource **template**: a parameterised URI whose concrete
expansions are read live from the desk, with the `orderId` variable autocompleted from the
blotter. Three decisions shape it, and all three build directly on SDK surfaces
(`WithListResourceTemplatesHandler`/`ResourceTemplate`,
`WithCompleteHandler`/`CompleteResult`/`Completion`, `ResourceTemplateReference`) that
serve both eras — no gap to work around; the mapping lives only in
`Mcp.Server/McpSurfaceExtensions.cs`, so Core keeps its zero MCP-SDK dependency.

- **Templates are registration metadata; reads and completions are invocations (decision).**
  A template is listed straight off the live registry — it advertises *what could be read*,
  and costs no app round-trip, exactly like a tool's schema. But the moment something reaches
  an app — reading an expansion, completing a variable — it is a **request the app answers**,
  so it travels the ordinary `IInvocationDispatcher` seam (a `request` binding) rather than
  any bespoke path. That is why completions "ride the ingress like any invocation": in kernel
  topology a `completion/complete` goes bridge → kernel → router → app just like a tool call,
  and in app-direct the dispatcher hits the app's request topic directly. One seam, both
  topologies, and the recorded design decision from TASKS.md ("completions are requests, not
  control traffic") falls out of it. The wire carries the request topics on the template
  definition, the same way a request tool's binding carries its topic.

- **The blotter is the source of truth (decision).** The bridge caches no order state and
  mints no ids: a read returns what the desk's blotter (plus the pending ticket) holds, and a
  completion returns the desk's *current* ids filtered by the client's prefix. Every id a
  completion offers is therefore one a read can resolve — autocompletion never advertises an
  unreadable order. This is the honest consequence of "served by a running frontend app": a
  desk that isn't running provides no template (it isn't in the registry), so a read of its
  expansion fails fast with a clean structured error and a completion simply returns no
  suggestions — the same offline semantics as a channel resource read, by construction rather
  than special-casing. The MCP 100-value cap (`Completion.Total`/`HasMore`) is applied at the
  bridge (`ResourceTemplateCatalog`), so even a full 200-row blotter yields a spec-legal
  completion.

- **Templates ride the existing registration wire (decision).** `ResourceTemplateDefinition`
  is a new optional array on `CapabilityRegistration` — ordinary API design on a bulk,
  idempotent registration, not versioning (absence means none). Because the kernel forwards
  the whole registration verbatim, templates reach the bridge in kernel topology with **no
  kernel change** — the same property annotations and icons rely on. A template is deliberately
  *not* modelled as a channel-bound `ResourceDefinition`: it has no subscribe/listener
  lifecycle (there is nothing to stream), so conflating the two would force a demand-driven
  producer onto a request/response read.

One deliberate edge: the read handler checks template matches *before* exact channel
resources. Safe today because a level-1 template (`([^/]+)` per segment) structurally
cannot match any exact URI in the repo — but an app that ever registered an exact
resource inside a template's namespace (say `fx://orders/summary` alongside
`fx://orders/{orderId}`) would find the template shadowing it. If that day comes, the
general-case rule is exact-match-first, template-as-fallback.

Era note: templates and completions are identical for both eras — `IInvocationDispatcher`
is the only seam they need. Two cross-cutting result-envelope decisions are worth stating
here, because they apply to every cacheable result this surface returns and are set in one
place. **Caching hints (SEP-2549):** `tools/list`, `resources/list`,
`resources/templates/list` and `resources/read` all carry `ttlMs: 0`
(`McpSurfaceMap.LiveSurfaceTtl`) — stated rather than omitted, because "Servers **MUST**
provide a `ttlMs` value that is `>= 0`", and zero because this surface is a live projection
of which desk windows happen to be open: "If `ttlMs` is `0`, the response **SHOULD** be
considered immediately stale." It sits happily beside our `listChanged` notifications,
which the spec explicitly allows ("A server **MAY** advertise `listChanged: true` **and**
provide `ttlMs`"). `cacheScope` is `public` for the lists and **`private`** for
`resources/read`, because a read is answered live by one desk on one person's machine —
their blotter, their orders. The one list exception is MCP Apps, below: a list that differs
by what the caller declared it can render goes out `private`. **Ordering:** "Servers **SHOULD** return tools from
`tools/list` in a deterministic order to enable client-side caching and improve LLM prompt
cache hit rates", and that order is produced once, by `ProviderResolver.Groups` sorting
with `StringComparer.Ordinal`, rather than re-sorted at the handler — two sorts with two
comparers is how an order stops being deterministic, and a culture-aware collation would
let a process started under a different locale reorder a client's cached tool list.

## MCP Apps: views on the neutral wire

MCP Apps (SEP-1865, vendored at `spec/mcp-apps/v2.0.3/`, Stable revision `2026-01-26`) lets a
server hand a host an interactive HTML view to render in place of a tool's plain result. The
protocol is small enough to state in full:
- A UI is an ordinary MCP resource. "URI MUST start with `ui://` scheme", and the content is
  one HTML5 document whose "`mimeType` MUST be `text/html;profile=mcp-app`".
- A tool points at it through `_meta.ui.resourceUri`, and "Host MUST use `resources/read` to
  fetch the referenced resource URI".
- The host renders it in a sandboxed iframe under the CSP the resource declares.
- The iframe talks to the host over MCP's own JSON-RPC. When it wants the server to act, the
  host relays an ordinary `tools/call`.
- Support is negotiated as `io.modelcontextprotocol/ui` in the client's `extensions`
  capability, with a `mimeTypes` list that must include the profile.

What follows are the choices the spec left to us, and why each went the way it did.

- **A view is neutral, and its address is MCP's (decision).** The placement test (*would a
  non-MCP front end still need this?*) splits the feature cleanly.
  - **Neutral:** that a capability has a renderable presentation, served from a topic, under a
    stated content policy. Any UI-rendering front end wants that. So `ViewDefinition` (name,
    `ReadTopic`, CSP origins, permissions, `PrefersBorder`) sits on the registration wire in
    `Platform.Core`, and a tool links to one by `View` name.
  - **MCP's:** the *addressing*, i.e. the `ui://` scheme, the `_meta.ui` key and the
    `text/html;profile=mcp-app` profile. `Mcp.Core`'s `ViewCatalog` mints the URI, and
    `McpSurfaceMap` writes the meta. `IconDefinition` was the precedent: an MCP-motivated field
    rides the neutral wire, and its MCP spelling is applied in the projection.

  Three things were left off the wire on purpose:
  - **No mime type.** The Stable revision admits exactly one, so a field with one legal value
    is a field an app can only get wrong.
  - **No `domain`.** Its "format and validation rules… are determined by each host", and one
    bridge serves many hosts at once, so no single value can be right.
  - **Permissions are a list of names, not the spec's object of empty objects.** The projection
    converts them, so a host still sees the spec's shape.

- **A read is an invocation, exactly like a template read (decision).** The app answers a
  `ViewReadRequest { name }` on its `ReadTopic` with `ViewContent { html }`, through
  `IInvocationDispatcher`, so a view works in both topologies with no kernel or router change,
  and the bridge never holds app content. The request names the view by its neutral name and
  never by its `ui://` URI: an app keyed on the URI would be coupled to one front end. The
  reply is checked rather than passed through, because a host renders whatever `text` it gets
  inside an iframe. A desk answering the wrong shape must surface as an error, not as a blank
  "document".

- **`ui://mcp-bridge/{appId}/{viewName}` (decision).** The spec constrains only the scheme. Its
  examples (`ui://weather-server/dashboard-template`) put the server's name in the authority and
  the view in the path, and this follows that shape, with the desk as a path segment.
  - The path says which desk a read goes to, and two desks may both call a view "ticket" without
    colliding.
  - **The app id is kept out of the authority.** That is the obvious alternative, and it fails.
    An authority is case-insensitive and must parse as a host, so `System.Uri` lowercases
    `ui://FX-Trader/…` and throws on any escaped id. A host or proxy on such a parser would read
    a different URI from the one listed, or none.
  - In the path, an escaped id survives any conforming parser, and `ViewCatalogTests` round-trips
    one through `System.Uri` to pin that.
  - The view name needs no escaping, because the registry holds it to the tool-name pattern.
  - A malformed `ui://` URI, or one with another authority, is refused rather than guessed at,
    since a read routed to the wrong app would hand one desk's HTML to another's request.

- **`visibility` is the tool's, independent of its view (decision).** The spec's canonical
  app-only tool (`refresh_dashboard`, `visibility: ["app"]`) is a button *inside* a view, so it
  needs no view of its own. Who enforces it is split. The host is the only party that can tell
  the model from the iframe: "Host MUST NOT include tools in the agent's tool list when their
  visibility does not include `"model"`", and the same section requires the host to reject app
  calls to tools without `"app"`. The bridge owns the case no host covers, which is a client
  that never declared it can render views.

- **The gate is per client and the same in both eras (decision).** The bridge applies the
  spec's own server check, "`uiCap?.mimeTypes?.includes(RESOURCE_MIME_TYPE)`", to the
  *request-scoped* client capabilities.
  - A 2026-07-28 client declares the object per request in `_meta`.
  - A session declares it in `initialize`, which is exactly the Stable spec's own example.
    That holds even though 2025-11-25's schema has no `extensions` member: 2026-07-28's
    changelog is where "Add `extensions` field to `ClientCapabilities` and
    `ServerCapabilities`" lands. The extension specified the shape before the core schema
    caught up, and SDK 2.3.0 carries it in both eras.

  So MCP Apps is **not** one of the four things that differ by era (CLAUDE.md lists them), and
  it carries no `[MCP …]` label. A client that does not render views gets a plain bridge: no
  `_meta.ui`, no `ui://` listing, and **no app-only tool**. That last rule is the spec's
  degradation applied honestly. "If host does not support MCP Apps, tool behaves as standard
  tool (text-only fallback)", but an app-only tool has no text-only form. It is also
  **refused** if such a client calls it by name: that client has no views, so the call is the
  model's, and the model is the one caller "app" rules out. Every call, including one relayed
  from a view, passes the same input-schema gate. A view is never privileged, and
  `McpAppsTests` pins that.

- **Caller-dependent lists are `private` (decision).** "`public`" fits "lists of tools…
  when they are identical for all users". A UI host's `tools/list` can carry links and app-only
  tools that a plain client's must not, and a shared cache serving one to the other would hand
  an iframe-only action to a model. So `tools/list` goes out `private` while any live tool has a
  view link or a declared visibility (`McpSurfaceMap.Presents`), and `resources/list` goes out
  `private` while any view is live. Otherwise every caller gets the same lists and they are
  `public`. A UI client's scope is computed from its own list. Only a plain client's needs a
  second projection, so a race with a registration can only mark the harmless plain list, never
  a UI list.

- **No `ModelContextProtocol.Extensions.Apps` (decision, with evidence).** The SDK's Apps
  package serializes a resource's CSP base-URI list as `baseUris` and its permissions as
  `allow: string[]`, in both 2.2.0 and 2.3.0. The Stable spec and its TypeScript source of
  truth (`src/spec.types.ts`, `McpUiResourceCsp` / `McpUiResourcePermissions`) say
  `baseUriDomains` and `{ camera?: {}, … }`. A host built on the reference TS SDK would silently
  drop both, so `McpSurfaceMap` writes `_meta.ui` from the vendored definitions, and the package
  is not referenced. Revisit when a version matches the spec. The check is a `grep` of the
  package's DLL for `baseUriDomains`.

Deliberate edges:
- **"App" visibility is per server, and the bridge is one server.** The spec scopes it as
  ""app": Tool is callable by the app from the same server connection only". Every desk shares
  this bridge, so fx-sales's view may call fx-trader's app-only tool, a host will allow it, and
  nothing on the call says which iframe sent it. Neither the registration nor the bridge can
  narrow it. A desk that must accept only its own view's calls checks in its handler, which is
  what APP-TEAMS tells app teams.
- **A merged tool presents through its primary's view**, as it already advertises the primary's
  schema and annotations. Same-named tools across desks should present through views that show
  the same contract.
- **Visibility is judged twice for a client that cannot render views.** Before resolution, a
  tool that no live provider lets the model call is refused outright, so an ambiguity is never
  put to a user or a model about a tool they were not shown. After resolution, the RESOLVED
  provider's declaration is judged again. That catches a mixed group, where two desks declare
  one tool name with different visibility: the listing shows the primary's, and a call is
  judged by the desk that would answer it.
- **Reads are not capability-gated.** Only the listing is, because a `ui://` URI is learned from
  a listing or a tool link, and the document is harmless to a client that cannot render it.
- **The FDC3 surface ignores views and visibility entirely.** An app-only tool is still
  raisable as an intent by a Desktop Agent. Visibility is a statement about MCP hosts and their
  models, and an FDC3 agent is neither.

**Implemented, not demonstrated.** Claude Code, the client every live measurement here was
taken with, is not in the vendored client matrix
(`spec/mcp/2026-07-28/docs/extensions/client-matrix.mdx`). The orchestrator's live check needs a
rendering host such as Claude Desktop, claude.ai or MCPJam (TASKS.md, Brief 2).

## Sampling: the inverted arrow `[MCP 2025-11-25]`

Everything else in this design points the same way: an agent drives the desk. MCP
**sampling** (`sampling/createMessage`) points the other way — the desk's
"Summarise blotter ▸" button asks the *connected client's LLM* to complete a prompt built
from the live blotter, and renders the answer in the desk UI. The app consumes the agent.
Four decisions shape it:

- **A new wire message class: the app-initiated, bridge-answered request.** Until now
  apps only ever *answered* requests (intent raises, snapshot reads) or fired one-way
  publishes (`task.complete`); every request originated bridge- or kernel-side. Sampling
  adds `sampling.createMessage` on a new `platform/sampling` topic (TS zod
  `protocol/sampling.ts` ↔ C# `SamplingMessages.cs`, golden-JSON both ways), answered on
  the requester's reply inbox like any correlated request. In **kernel topology** the
  kernel owns the topic and forwards the payload verbatim onto the existing
  kernel↔bridge link as a second correlated request — `handleSampling` awaits the
  bridge's answer and returns it, so the reply unwinds app ← kernel ← bridge through the
  two ordinary correlations with **no new correlation machinery**. It is the mirror image
  of `kernel.ingress` (there the satellite requests into the container; here the
  container requests out to the satellite), and the same anti-shape rules hold: the
  payload carries an explicit `appId` (like `task.complete`) because the kernel-forwarded
  envelope's source is the kernel, not the desk.

- **Capability-gated with an honest error; the most recent capable session wins.**
  Sampling only works when a connected MCP client holds a session and declared the
  `sampling` capability at `initialize` (MCP Inspector does; Claude clients historically
  don't). Because only `initialize` clients become sessions, a 2026-07-28 client is never
  a candidate and the bound enforces itself rather than needing a check. The bridge checks
  `ClientCapabilities.Sampling` across live sessions and picks the **most recently
  connected** capable one — a deterministic rule (the session a human most likely just
  opened) kept as the pure, unit-tested `SamplingSessionSelector` in Core. No capable
  session → a structured `NO_HANDLER` error ("no connected agent client supports
  sampling — connect an MCP client that declares the sampling capability…") that the
  desk renders in its panel — an expected outcome, not a fault.

- **The `ISamplingBroker` seam (Core) with the SDK mapping in Server.** The Core
  `SamplingCoordinator` owns the bus wiring (topic choice by topology, wire validation,
  outcome→error mapping) and expresses "ask the connected client's LLM" through
  `ISamplingBroker`; `McpSamplingBroker` (Server) is the only place SDK sampling types
  appear — session selection over `McpSessionRegistry`, then
  `McpServer.SampleAsync(CreateMessageRequestParams)`. The seam is mandatory for the
  same reason as `McpElicitationGate`: the SDK call lives in exactly one class, and that
  class is where the `[MCP 2025-11-25]` label and its file-scoped MCP9005 suppression sit.
  What the seam cannot do is conjure a channel — see the era note at the end of this section.

- **Text-only, and its own clock.** SEP-1577 optionally allows tools in a sampling
  request, and the SDK surface even models `CreateMessageRequestParams.Tools`/
  `ToolChoice` (plus `SamplingCapability.Tools` for clients to advertise support) — but
  the blotter summary is a pure text→text completion, client support for
  sampling-with-tools is nascent, and carrying an unused tools wire would be speculative
  surface. So the wire is deliberately plain messages + `systemPrompt` + `maxTokens`;
  the gap is stated here honestly, and a tools-carrying request would grow behind the
  same broker seam. Timing: a completion can take many seconds, so sampling gets its own
  `SamplingTimeoutMs` (default 60s) enforced at the bridge — never the tool raise
  deadline — with the app's request timeout and the kernel's forward timeout as
  deliberately looser outer bounds so the bridge's more specific error wins the race.

One deliberate posture note: sampling message content is not size-bounded at the bridge,
matching every other app→bridge payload (registration strings, tool arguments) — apps are
first-party trusted inside the container. A multi-tenant deployment would add payload
bounds at the ingress gate, the seam that already exists for exactly that class of policy.

Era note: **this is the one feature with no 2026-07-28 shape at all**, and the label on the
section is load-bearing rather than decorative. Two facts from the vendored revision.
First, Sampling is Deprecated (SEP-2577; migration path "Integrate directly with LLM
provider APIs"; earliest removal "First revision released on or after 2027-07-28").
Second, under MRTR a sampling request can only be raised by a server *while answering a
client's own request*, and "Servers **MUST NOT** send `InputRequiredResult` responses on
any other client requests." The inverted arrow is exactly the case with no such request in
flight: the desk presses a button and the bridge must go find a client to ask. So the flow
lives only on 2025-11-25 sessions, where `SampleAsync` still works, and the existing
`NO_HANDLER` answer is the honest result for a desktop where every attached client is
modern. Nothing here is waiting on a phase 2 — when the last session goes, so does this
file, and the spec's own migration path takes over (the desk calls a provider API through
the bridge as a plain tool).

## Lessons encoded in the wire design

A few resilience rules live in the code because they are load-bearing invariants of the
protocol, not optional polish. They are stated here as rules (the narratives that first
surfaced them live in git history):

- **Socket-scoped event guards** — a reconnecting transport scopes its close /
  `Disconnected` handlers to the session that owns them, so a dying socket's late event
  cannot tear down the fresh one.
- **Structural `listChanged` comparison** — the registry emits `listChanged` only when
  the tool/resource surface genuinely changed, so idempotent re-registration is silent.
- **Serialized `type` discriminators** — every C#-originated control/channel record
  serializes its discriminator (expression-bodied), or the peer silently drops the
  message; the ControlPlane golden-JSON tests guard the whole class.
- **`pagehide` suspension** — a page parked in the back/forward cache suspends its
  heartbeats and syncs, so a bfcache zombie can never re-register a surface nobody can
  see; `pageshow(persisted)` resumes deliberately.
- **Attestation lives outside the schema** — `attested` is a field on the in-process
  `Envelope` type and on no wire schema, so zod strips any a sender writes and only a
  transport can set one from what the runtime told it; every transport strips it again on
  `send`. A validated field would be a claim; an unvalidatable one is a fact.
- **What we emit is held to the external schema, not to our own records** — golden-JSON
  tests pin bytes against our expectations and so cannot see a member the schema forbids.
  The FDC3 test double evaluates every frame the bridge sends against the vendored
  bridge-direction schema for its `type`; a forwarded request's `meta.source` is the
  originating app *augmented* with the bridge's `desktopAgent` stamp, never replaced by it,
  and a forwarded raise carries the `meta.destination` its schema requires. The same
  catalog (`BridgingSchemaCatalog`, over the one embedded set `Fdc3SpecSchemas.Embedded`)
  judges every inbound frame — reporting off the receive loop under the default
  `Fdc3:InboundSchemaCheck=warn`, refusing on it under `refuse` — and answers
  `POST /fdc3/validate` for integrators; `SpecSchemaSet` is the one `$ref` registry for vendored schema sets, private
  and network-refusing, and `Fdc3SchemaDialect` is where the three draft-07 constructs a
  2020-12 evaluator cannot honour are rewritten, once, with their reasons.

## The broker is an instance, not an address

`fin.Platform.init` does not install "a broker" in the abstract. It delegates to
`fin.Interop.init`, whose first act is `Channel.create('interop-broker-' + uuid)`
(`openfin-adapter/src/api/interop/Factory.js`) — so the container's interop broker **is** an
IAB channel provider, and every `fin.Interop.connectSync(uuid)` an app makes is a channel
client of that one provider.

The consequence is the whole design here: an app's handle is bound to the provider
**instance**, not to the uuid it was addressed by. When the kernel's provider window reloads,
the old provider dies and a new one takes the same name — and every existing client keeps
accepting calls while delivering nothing. No handler runs, nothing throws, nothing logs, and a
`getResult()` simply never settles. It is the least diagnosable failure in the system, and it
has already been mistaken for a product bug once.

Naming the channel is what makes it tractable, because it turns both halves into facts the
runtime already publishes rather than inferences:

- **Presence** answers *is a broker already installed?* The kernel probes it before calling
  `init` and refuses loudly — log, activity feed and an unmissable banner — rather than
  appearing to succeed. The probe is deliberately **tri-state**: "I could not look" is not
  "nothing is there", because turning an unreadable runtime into `absent` would reintroduce the
  silent failure at the exact spot meant to end it.
- **Creation** is the runtime announcing that every client bound to the previous provider is
  now bound to a corpse. Apps watch for it and re-attach: new handle, intent listeners and
  resource planes rewired, the emitter's `rebound` event carrying the replacement.

Two properties of the repair are worth stating because they bound what it promises. It is
**edge-triggered**, so the rebind ladder is bounded rather than infinite — a provider that
returns later announces itself again and restarts it. And it is **not instantaneous**: a raise
issued inside the reconnection window still fails, and fails the old silent way. Measured under
a real container, delivery resumes about four seconds after the reload. That window is why
CLAUDE.md still says to prefer a freshly launched container for anything you intend to report.

## Dev & demo flow

1. `dotnet run --project dotnet/src/Platform.Server` — MCP endpoint on
   `http://localhost:7346/mcp`, WS bus on `ws://localhost:7346/bus`.
2. `npm run dev` — fx-trader on Vite (browser dev mode) or launch via OpenFin manifest.
3. Point an MCP client (Claude Code/Desktop, MCP Inspector) at the streamable HTTP
   endpoint; tools/resources appear as apps register; call `create-fx-order` and watch
   the ticket populate; subscribe to `fx://blotter` and watch trades stream.
