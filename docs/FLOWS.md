# Flows

Sequence and flow diagrams for the moving parts. [ARCHITECTURE.md](../ARCHITECTURE.md)
explains *why* things are shaped this way; this document shows *what actually moves*, one feature
at a time and at component granularity. [DIAGRAMS.md](DIAGRAMS.md) is the other altitude: the whole
system on one page, and a single request followed *inside* the libraries.
Diagrams are Mermaid — GitHub and VS Code render them inline.

Everything below rides one wire shape: every bus message is an **Envelope**
(`v, id, kind, topic, correlationId?, source{appId,instanceId}, ts, payload`) where
`kind` is `publish` (fire-and-forget), `request`, or the correlated `response`/`error`
delivered to the *requester's private reply inbox* (`platform/replies/<instanceId>`),
never to the shared topic.

## The two topologies

**app-direct** (tag `v0.1-app-direct`) — every app talks to the bridge itself. Dev hub only: the
container bus is the kernel window's hub, so under OpenFin the bridge accepts only the kernel
topology:

```mermaid
flowchart LR
    subgraph desktop [Desktop]
        subgraph container [dev browser]
            T[fx-trader]
            S[fx-sales]
        end
        B["MCP bridge (.NET)"]
    end
    A["MCP client (agent)"] -- "streamable HTTP /mcp" --> B
    T <-- "platform/control + intents + channels" --> B
    S <-- "platform/control + intents + channels" --> B
```

**kernel** (branch `kernel-topology`) — the kernel owns registration, the Interop
Router owns delivery, the bridge becomes a satellite behind validated ingress:

```mermaid
flowchart LR
    subgraph desktop [Desktop]
        subgraph container [OpenFin container / dev browser]
            T[fx-trader]
            S[fx-sales]
            K[Kernel window]
            R[Interop Router window]
        end
        B["MCP bridge (.NET)"]
        REG[("app-registry.json<br/>(hosted)")]
    end
    A["MCP client (agent)"] -- "streamable HTTP /mcp" --> B
    T & S -- "register/heartbeat<br/>platform/control" --> K
    K -- "forwarded registrations + kernel.registry<br/>platform/kernel/bridge" --> B
    B -- "invocations<br/>platform/kernel/ingress" --> K
    K -- "validated invocations<br/>platform/router/route" --> R
    R -- "kernel.query.handlers<br/>platform/kernel/query" --> K
    R -- "intent.raise<br/>platform/intents/*" --> T & S
    R -. "launch when not running" .-> S
    K & R -. fetch .-> REG
    T & S <-- "channel data, bus plane (direct)<br/>platform/channels/*" --> B
```

Key invariant in both: **apps only ever speak the platform API** — same topics, same
messages. They cannot tell which topology they are in.

Under OpenFin every arrow of the kernel topology passes through the **bus hub** in the kernel window: the
container bus is the Channel `platform-bus`, not topic fan-out, and the hub delivers each envelope
per recipient (next section). In the dev browser the same arrows ride the bridge's `/bus`
WebSocket hub, which delivers by topic to anyone.

## The container bus hub (under OpenFin)

What to notice: **the hub decides who receives, not only who sends.** On the InterApplicationBus
anything that subscribed to a topic received it, so a desk could read another participant's reply
inbox or another app's resource stream. Here every participant is a client of one channel the
platform provider window hosts. The provider learns each client's identity from the runtime (a
view cannot claim another view's uuid or name), classifies it once at connect, and then asks a
policy three questions: may it subscribe (refused only categorically, loudly), may it send
(loudly), may it receive this one (asked per recipient at delivery time, silently). The bridge is
an outside process the runtime cannot vouch for, so it presents the bus key the router window
shows.

```mermaid
sequenceDiagram
    autonumber
    participant D as Desk (view, fx-trader)
    participant X as Another desk (fx-sales)
    participant H as Bus hub (kernel window)
    participant K as Kernel (in-process seat)
    participant B as Bridge (.NET, outside)

    D->>H: connect platform-bus {} — runtime supplies {uuid: fx-trader, name, endpointId}
    Note over H: a view → app id fx-trader
    B->>H: connect platform-bus {key} — runtime marks it "external connection"
    Note over H: outside + valid key → bridge role<br/>(a wrong key: connect refused, UNAUTHORIZED)
    D->>H: sub platform/replies/trader-1
    Note over H: first subscriber claims trader-1 and BINDS it to fx-trader's window<br/>(after a disconnect only that window may claim it again)
    X->>H: sub platform/replies/trader-1
    H--xX: UNAUTHORIZED — inbox bound to another participant
    X->>H: env channel.snapshot request on platform/channels/blotter
    H--xX: UNAUTHORIZED — only roles and the declaring app send there
    D->>H: env capabilities.register on platform/control (source fx-trader/trader-1)
    Note over H: sender binding — trader-1 is D's inbox, fx-trader is D's app
    H->>K: env + sender {uuid, name} (becomes env.attested)
    K-->>H: response on platform/replies/trader-1
    H->>D: env — the claimant only
    B->>H: env channel.listeners on platform/channels/blotter
    Note over H: delivered to roles and to the ONE app that owns "blotter"<br/>(a second app declaring it was refused at registration)
    H->>D: env (fx-trader declares blotter)
    H--)X: withheld (X subscribed, not entitled) — silent to X,<br/>counted, a "withheld" line on the kernel feed
```

The table the policy applies is in `packages/kernel/src/busPolicy.ts` and in CAPABILITIES ("the
container bus"). A provider reload destroys the hub: every client's disconnection fires and each
bus reconnects to the new hub by itself, but the new hub has a new key, so the bridge must be
restarted with it.

Before any of this, the kernel claims the name: `Channel.create('platform-bus')` is the first step of
its boot, ahead of `fin.Platform.init`. Clients cannot tell who holds the name (an outside process
that created it first, naming the kernel window, looks exactly like the kernel), so the check
happens here: if the name is already taken the kernel fails closed, starts no hub and no seat of its
own, and shows the bus as compromised with an `unauthorized` entry.

## API keys: creating one, and a verified call

What to notice: **the provider decides, the bridge only asks, and the key never leaves the client
it was pasted into.** The user mints a key in the router window; the provider keeps only its
SHA-256. An AI client sends the key on every request; the bridge hashes it and asks the provider,
over the bus, whether that hash is a live key. The bus hub lets only the router manage keys and only
the bridge verify them. `[MCP 2026-07-28]` This is a labelled deviation from the authorization
page's OAuth SHOULD; the status codes are the page's.

```mermaid
sequenceDiagram
    autonumber
    participant U as User (router window)
    participant R as Interop Router
    participant H as Bus hub (kernel window)
    participant K as Kernel + ApiKeyService
    participant C as AI client
    participant B as Bridge /mcp

    U->>R: Create key "Claude Desktop", scope read-write
    R->>H: kernel.query.apiKeyCreate on platform/kernel/query
    Note over H: router role only (any other role: UNAUTHORIZED)
    H->>K: delivered
    Note over K: key = mcpk_ + 32 random bytes<br/>stores {keyId, label, scope, createdAt, sha256} in localStorage
    K-->>R: {keyId, key} — the only time the key exists outside the client
    R-->>U: shown once, with Copy — "you won't see this again"
    U->>C: paste into the client's config
    C->>B: POST /mcp tools/list, Authorization: Bearer mcpk_…
    Note over B: Origin check first (403 if a listed origin is not matched)
    B->>H: kernel.query.apiKeyVerify {sha256} on platform/kernel/query
    Note over H: bridge role only
    H->>K: delivered
    K-->>B: {valid: true, keyId, label, scope}
    Note over B: cached 30 s by hash<br/>User = NameIdentifier keyId + mcp.key.scope
    B-->>C: 200 — tools/list (a read key sees only readOnlyHint tools)
    C->>B: POST /mcp tools/call (same key)
    Note over B: cache hit — no bus round trip
    B-->>C: 200 — result, span tagged mcp.client.key_id
    U->>R: Revoke
    R->>H: kernel.query.apiKeyRevoke {keyId}
    H->>K: delivered
    K-->>R: {revoked: true}
    K->>B: kernel.apiKeyRevoked {keyId} on platform/kernel/bridge
    Note over B: drops every cached verdict for keyId at once<br/>closes the key's sessions and listen streams
    C->>B: POST /mcp tools/call (same key)
    B->>H: kernel.query.apiKeyVerify {sha256}
    K-->>B: {valid: false}
    B-->>C: 401 WWW-Authenticate: Bearer error="invalid_token"
```

The other answers a client can get: no `Authorization` header is `401` with a plain `Bearer`
challenge; a `read` key's call of a tool not annotated read-only is `403` with `Bearer
error="insufficient_scope", scope="read-write"`; and a provider that cannot be asked (bus down,
no answer in 3 s) is `503` with `Retry-After: 5`, never a 401, so a client is not told a good key
is bad. A 2025-11-25 session is bound by the SDK to the key that opened it, and a task to the key
that created it: another key's `tasks/get` is "Unknown task", exactly as for an id never issued.
A `read` key may call a name only if every desk providing it annotates it read-only and no
launchable desk could answer it. Keys exist only on the container: the dev hub has no bus policy,
and the bridge refuses `Bridge:McpAuth=ApiKey` there.

## Capability registration (kernel topology)

What to notice: the app's ack comes from the *kernel* (its registration authority);
syncing the bridge is the kernel's own job, healed by replay. Sessions are layered —
a kernel restart re-registers apps, a bridge restart replays forwards, and neither
event disturbs the other layer.

```mermaid
sequenceDiagram
    autonumber
    participant App as fx-trader
    participant K as Kernel
    participant B as Bridge (.NET)
    participant MCP as MCP client

    K-->>App: bridge.hello (kernel sessionId, heartbeat interval) [publish, platform/control]
    App->>K: capabilities.register (tools + resources, JSON Schemas) [request]
    Note over K: identity check: registration must match envelope source
    K-->>App: RegistrationAck (per-item accept/reject)
    K->>B: capabilities.register (same payload, delegated) [request, platform/kernel/bridge]
    Note over B: trust check: envelope source must be the kernel<br/>then per-item schema sanitisation
    B-->>K: RegistrationAck
    B-->>MCP: notifications/tools/list_changed (only if the surface really changed)

    loop every heartbeat interval
        App-->>K: heartbeat [publish]
        K-->>B: heartbeat (relayed, known instances only)
    end

    Note over K,B: bridge restarts (new process)
    B-->>K: bridge.hello (new bridge sessionId) [publish, platform/kernel/bridge]
    K->>B: capabilities.register × all live apps (idempotent replay)
    K-->>B: kernel.registry (launchable apps from the hosted registry) [publish]
    Note over App: apps never notice a bridge restart
```

In app-direct mode the same diagram applies with the kernel column deleted: the
bridge answers `platform/control` itself and the identity check is the bridge's.

## Tool call (kernel topology)

What to notice: validation happens **before** anything moves (bridge, against the
registered inputSchema) and **after** the answer returns (against the registered
outputSchema); the ingress gate is one choke point for every invocation; and the
result is one correlated request/response chain unwinding — the FDC3
IntentResolution pattern, hop by hop. On the **return leg** the handler wraps its
result to attach a `resource_link` (to `fx://blotter`): the wrapper rides the same
correlated response verbatim through router → kernel → bridge, and only the bridge
unwraps it — validating the *structured* part against the outputSchema, then emitting
the link as a `resource_link` content block so the agent can subscribe for the fill
without ever being told the URI.

```mermaid
sequenceDiagram
    autonumber
    participant MCP as MCP client
    participant B as Bridge (.NET)
    participant K as Kernel
    participant R as Interop Router
    participant App as fx-trader

    MCP->>B: tools/call create-fx-order {pair, side, notional, targetAppId?}
    Note over B: resolve provider (multi-provider → targetAppId)<br/>validate args against registered inputSchema<br/>deadline = tool timeoutMs
    B->>K: kernel.ingress {invocation} [request, platform/kernel/ingress]
    Note over K: IngressGate.validate(envelope) — stubbed API-key check
    K->>R: router.route {invocation} [request, timeout −250ms]
    R->>K: kernel.query.handlers {intent} [request]
    K-->>R: {handlers: live instances}
    R->>App: intent.raise {context stamped with contextType, target} [request, timeout −500ms]
    Note over App: zod re-validation, ticket populates,<br/>handler wraps result + a resource_link to fx://blotter
    App-->>R: response {type: platform.toolResult,<br/>structured{orderId, status: PENDING_APPROVAL},<br/>resourceLinks[fx://blotter]} [reply inbox]
    R-->>K: response (chain unwinds verbatim — wrapper untouched)
    K-->>B: response
    Note over B: unwrap wrapper → validate structured against outputSchema<br/>map resourceLinks → resource_link content blocks
    B-->>MCP: CallToolResult {content: [text, resource_link fx://blotter], structuredContent}
```

In app-direct mode, steps 3–7 collapse to a single `intent.raise` from the bridge —
that delta is the `IInvocationDispatcher` seam (`Direct` vs `KernelIngress`), and the
inner deadlines nest (caller > kernel > router > app) so the most specific timeout
error wins the race back.

### Trace context along the same call

What to notice: the trace is one tree from the agent to the desk's door, and every hop
gets its parent from the message in front of it rather than from anything out of band.
The MCP client's `traceparent` in `_meta` parents the bridge's tool-call span; the
dispatch span beneath it is stamped on the bus envelope as `traceparent` — the same W3C
header string, spelled the same way — by the bus connection, not by the dispatcher (it
stamps whatever span is ambient on every request and publish it mints, the way an outgoing
HTTP request is stamped; replies, errors and progress carry nothing, because what is
ambient on a receive path is the peer's socket activity, not a unit of work). On the
container side `PlatformBus` opens a `bus.serve` span for every request it serves and a
`bus.request` span for every one it sends, each parented to the one before it — so with an
SDK registered on a page (`VITE_CONSOLE_TRACES` / `VITE_OTLP_TRACES_URL`) the value on the
wire changes at every hop to that hop's own span, and with none registered the hop does
what the W3C rules ask of an uninstrumented one and relays it **unchanged**. A malformed
value anywhere is treated as absent and never fails the call.

```mermaid
sequenceDiagram
    autonumber
    participant MCP as MCP client
    participant B as Bridge (.NET)
    participant K as Kernel
    participant R as Interop Router
    participant App as fx-trader

    MCP->>B: tools/call {…, _meta.traceparent: 00-T-C-01}
    Note over B: span mcpbridge.mcp.tool_call (parent C)<br/>└ span mcpbridge.dispatch = D (parent tool_call)
    B->>K: kernel.ingress … envelope.traceparent: 00-T-D-01
    Note over K: span bus.serve = K1 (parent D)<br/>└ span bus.request = K2 (parent K1)
    K->>R: router.route … envelope.traceparent: 00-T-K2-01
    Note over R: span bus.serve = R1 (parent K2)<br/>├ bus.request kernel.query (parent R1)<br/>└ span bus.request = R2 (parent R1)
    R->>App: intent.raise … envelope.traceparent: 00-T-R2-01
    Note over App: span bus.serve (parent R2), in trace T<br/>(with no SDK on a page: its spans are no-ops<br/>and it forwards what it received unchanged)
    App-->>R: response (reply inbox#59; no traceparent — W3C has no response-side propagation)
    R-->>K: response
    K-->>B: response
    B-->>MCP: CallToolResult
```

The container-origin FDC3 direction runs the same rule backwards: a `fdc3.remote.*`
request the kernel sends on the bus with a `traceparent` parents the bridge's
`mcpbridge.fdc3.raise` / `.fanout` spans, and the bridging frame that then leaves for a
peer agent carries **nothing** — those frames are spec-fixed (ARCHITECTURE, "Why the
trace stops at the FDC3 boundary").

## Native intent delivery (kernel topology, under OpenFin — Stage 4A)

What to notice: the bus carries **control and registration**; the **data** of the call
rides the container's own fabric. Everything up to the router is identical to the tool
call above — the same ingress, the same liveness query — but the router's last hop is a
real `fdc3.raiseIntent` instead of a bus `intent.raise`. It is brokered by the kernel's
`interopOverride` (`handleFiredIntent` → `setIntentTarget`, targeting by `appId`; no
resolver dialog), and it lands on a **real FDC3 intent listener** the platform API wired
from the same `handler` on the tool spec — so the app is byte-identical to bus mode. The
app's native listener never throws: every outcome comes back as the context-shaped
`platform.nativeResult` envelope, the value arm `{ type, value }` or the fault arm
`{ type, fault: SerializedError }`, and the router's unwrap re-throws a fault as
`PlatformError.fromSerialized(fault)`, so `HANDLER_ERROR` and `VALIDATION_FAILED` reach the MCP
caller with their own code and message, exactly as on the bus. A thrown handler would instead
reach `getResult()` as the bare literal `IntentHandlerRejected`, and the runtime's broker would
mark that listener not ready for every later raise. The arm is named `fault` because the
runtime's `getResult()` rejects any result carrying a truthy `error` member before it looks at
`type`. Dev/browser and app-direct never take this path (`interop.native` is undefined) —
they are unchanged.

```mermaid
sequenceDiagram
    autonumber
    participant MCP as MCP client
    participant B as Bridge (.NET)
    participant K as Kernel (interop broker)
    participant R as Interop Router
    participant App as fx-sales (real fdc3 listener)

    MCP->>B: tools/call create-fx-order {…, targetAppId: fx-sales}
    Note over B: validate args against inputSchema (bus/control plane)
    B->>K: kernel.ingress {invocation} [bus]
    K->>R: router.route {invocation} [bus]
    R->>K: kernel.query.handlers {intent} [bus]
    K-->>R: {handlers: [fx-sales/instance]}
    Note over R: interop.native present →<br/>deliver over the container fabric, target by appId
    R->>K: fdc3.raiseIntent(CreateFxOrder, {…, type: contextType, platform.deadline: epoch ms}, {appId: fx-sales})
    Note over K: handleFiredIntent → setIntentTarget({uuid: appId, name: appId})<br/>the runtime targets by window NAME, no resolver UI
    K->>App: fired intent delivered to the app's addIntentListener
    Note over App: strip platform.deadline, then<br/>SAME validate-then-run handler as the bus path<br/>never throws: catches every fault
    K-->>R: IntentResolution {source: fx-sales} (handleFiredIntent's return)
    alt handler answered
        App-->>R: {type: platform.nativeResult, value}, IAB publish on the raise's result topic (not via the broker)
        Note over R: getResult() resolves, unwrap → the handler's value
    else validation or handler failed
        App-->>R: {type: platform.nativeResult, fault: {code, message}} (never an error member)
        Note over R: unwrap throws PlatformError.fromSerialized(fault)<br/>HANDLER_ERROR / VALIDATION_FAILED keep code and message
    end
    Note over R: raced against the deadline → TIMEOUT if neither arrives
    R-->>K: response [bus]
    K-->>B: response [bus]
    Note over B: validate structured against outputSchema
    B-->>MCP: CallToolResult
```

Targeting is by `appId` only (our manifests set uuid === appId, and the runtime's
`setIntentTarget` looks the target up by window name); an invocation's `instanceId` has no
native mapping, so a specific-instance target falls back to the app-level fabric. The kernel window is a platform *provider* (headless) whose
`interopOverride` is the one broker every raise passes through — the same choke point the
bus ingress gate is, now container-native.

A raise the runtime cannot deliver yet is **parked, not refused**: with no ready listener
under that name, `setIntentTarget` holds the intent and delivers the last parked one when a
listener registers. So the router's deadline is stamped on the context as
`platform.deadline`, and a delivery that arrives after it is refused by the app's listener
without running the handler. The caller had already been answered `TIMEOUT`, so running it
would act for nobody:

```mermaid
sequenceDiagram
    autonumber
    participant B as Bridge (.NET)
    participant R as Interop Router
    participant K as Kernel (interop broker)
    participant App as fx-sales (listener not ready)

    R->>K: fdc3.raiseIntent(CreateFxOrder, {…, platform.deadline: T}, {appId: fx-sales})
    Note over K: setIntentTarget finds no ready listener<br/>→ the intent is PARKED, nothing rejects
    Note over R: deadline T passes
    R-->>B: TIMEOUT (via kernel) [bus]
    App->>K: addIntentListener (the listener registers late)
    Note over K: intentHandlerRegistered delivers the parked intent
    K->>App: fired intent, context still carries platform.deadline: T
    Note over App: now > T → handler NOT run
    App-->>K: {type: platform.nativeResult, fault: {code: TIMEOUT}} (to a getResult nobody awaits)
```

## Native resource streaming (kernel topology, under OpenFin — Stage 4B)

What to notice: the app's producer runs the SAME `start`/stop contract as bus mode, but
its demand edge is the container's own **PrivateChannel lifecycle** — `onAddContextListener`
is the 0→1, `onUnsubscribe`/`onDisconnect` the →0. Every datum crosses the kernel window: the
interop broker there (the runtime's `InteropBroker`, which `KernelInteropBroker` extends) runs
each PrivateChannel's provider, and a broadcast is a dispatch to it. The handover's result does
not: the PrivateChannel's id reaches the router the way every intent result does, published by
the app on the raise's own IAB result topic. The kernel's own code never handles a datum. The
**router** is the native consumer: it watches the bridge-authored bus
`channel.listeners` count — the bridge stays the only MCP-side subscriber authority — and
translates it into one PC per channel, republishing the PC's data back onto the bus
channel, so the bridge's cache and `notifications/resources/updated` are untouched and the
MCP side cannot tell the native plane exists. The handover is intent-result-shaped (the
only handover the FDC3 spec gives a PC): a reserved intent
`platform.GetResourceStream:<channelId>` the kernel broker resolves from its live registry.

```mermaid
sequenceDiagram
    autonumber
    participant MCP as MCP client
    participant B as Bridge (.NET)
    participant R as Router (NativeResourceBridge)
    participant K as Kernel window (broker, registry, PrivateChannelProvider)
    participant App as gallery (PC creator)

    MCP->>B: resources/subscribe gallery://ticks
    Note over B: MCP subscriber count 0→1
    B-->>R: channel.listeners {count: 1} [bus]
    R->>K: fdc3.raiseIntent(platform.GetResourceStream:gallery.ticks,<br/>{type: platform.resource.request}) — UNTARGETED
    Note over K: handleFiredIntent: registry.ownerOfResourceChannel<br/>→ setIntentTarget(capability-gallery)
    K->>App: fired intent
    App->>K: fdc3.createPrivateChannel() → createPrivateChannelProvider
    Note over K: Channel.create(id) + PrivateChannelProvider,<br/>run by the broker in this window
    App-->>R: handler result {type: private, id}, IAB publish on the raise's result topic (not via the broker)
    R->>K: getResult() → Channel.connect(id): joins the provider as a client
    R->>K: pc.addContextListener(platform.resource.data)
    K-->>App: onAddContextListener
    Note over App: DEMAND 0→1<br/>SAME start(publish) producer as bus mode
    loop while subscribed
        App->>K: pc.broadcast({type: platform.resource.data, data})
        K->>R: provider forwards to the router's listener
        R-->>B: channel.publish {data} [bus]
        B-->>MCP: notifications/resources/updated
    end
    MCP->>B: resources/unsubscribe
    B-->>R: channel.listeners {count: 0} [bus]
    R->>K: listener.unsubscribe() + pc.disconnect()
    K-->>App: onUnsubscribe / onDisconnect
    Note over App: DEMAND →0<br/>producer stops
```

Degradation is honest in both directions: a failed handover (app not native-attached, no
`createPrivateChannel`, slow owner) leaves the bus plane serving the channel with a
warning; and snapshots (`resources/read`) stay on the bus in every mode — they are
request/response, not a stream. A killed-but-not-destroyed renderer's PC never fires
`onDisconnect` — the spike's headline finding — so the demand it holds is released by the
lifecycle path below, not by the PC itself.

## Container lifecycle as liveness (kernel topology, under OpenFin — Stage 4C)

What to notice: **nothing here waits for a heartbeat to lapse.** The renderer is killed
outright — no `pagehide`, no unregister, no chance to say goodbye — and the runtime names
the dead entity in milliseconds. Three things then have to happen, and the fan-out is the
subtle one: the kernel's registry drops the instance (MCP surface), the **bridge link**
drops the capabilities (so the client sees the tool vanish without waiting out the
bridge's own TTL), and `platform/control` carries the *same* `capabilities.unregister` so
the **router** tears down the dead app's native PrivateChannel — the router learns about
unregistration by snooping the app-facing control plane, exactly where a healthy app
publishes its graceful unregister. Destroying the crashed entity is what actually releases
the container's own primitives (the spike measured ~15ms); evicting from our registry is
what fixes the MCP surface. Identity is **attested**, not claimed: the kernel knows which
entity an instance registered from because the bus hub stamped the connection's runtime
`(uuid, name)` on the registration envelope — a field that exists only in process and never on
the wire.

```mermaid
sequenceDiagram
    autonumber
    participant OS as Task Manager
    participant Sys as fin.System
    participant K as Kernel (watcher + registry)
    participant B as Bridge (.NET)
    participant R as Router (NativeResourceBridge)
    participant MCP as MCP client

    Note over K: at registration: envelope carried the runtime's<br/>attested {uuid, name} → bound to the instance
    OS->>Sys: kill the app's renderer process
    Sys-->>K: window-crashed {uuid, name}  (~100ms)
    Note over K: classify → immediate eviction<br/>registry.evictByContainerIdentity({uuid, name})
    Sys--)K: application-crashed, application-closed,<br/>window-closed (cascade, ~60ms later — no-ops)
    par surface
        K-->>B: capabilities.unregister [platform/kernel/bridge]
        B-->>MCP: notifications/tools/list_changed
    and native demand
        K-->>R: capabilities.unregister [platform/control]
        R->>R: unwatch(channelId) → listener.unsubscribe() + pc.disconnect()
    and the corpse
        K->>Sys: destroy the entity — best effort<br/>(View.destroy / Window.close / Application.quit)
        Note over Sys: PrivateChannel/Channels release
    end
```

**Which event fires depends on the entity kind, so the watcher classifies by name over a
candidate list rather than betting on one.** Live-verified (OpenFin `stable` 44.146,
2026-07-25): our desks are classic apps whose entity type is `window`, and killing one
fires **`window-crashed`** — not the `view-crashed` the 4B spike saw, because that harness
used platform *views*. One death then produces a **cascade**: `window-crashed`, then
`application-crashed`, `application-closed` and `window-closed` within ~60ms. Only the
first finds a registration; the rest are no-ops, which is why the watcher's feed line says
"evict signal" and the authoritative "evicted" line comes from the control plane. Measured
end to end: kill → eviction ~100ms, kill → the tool gone from the MCP client ~290ms,
against a 15s TTL.

A frozen window is treated differently on purpose: `window-not-responding` arms a bounded
grace timer instead of evicting, and `window-responding` cancels it — a stall that recovers
must not make the MCP surface flap. TTL is **demoted, not deleted**: it remains the backstop
for everything lifecycle cannot see (dev-browser/WebSocket mode, an instance with no
attestation, a death the runtime never reports), which is why the watcher narrates *every*
`fin.System` event it observes — mapped or not — onto the kernel window's activity feed.

## Attested registration (kernel topology, under OpenFin — Stage 4C-2)

What to notice: **the two checks are not the same kind of thing.** The first compares the
registration's `appId` to the envelope's `source.appId` — but the sender wrote *both*, so all it
proves is that the message is internally consistent. The second compares the claim to
`attested`, the bus hub's record of the sending connection — the runtime's identity for that
window or view, which the sender cannot author. Only the second can refuse a rogue (and on the
container bus the hub's sender binding has already refused a `source.appId` that is not the
connection's app, so this is the second line). The subtle case is the launch-on-intent desk: the router opens it with
`fin.Window.create({ name: appId })` from the router's OWN application, so it attests as
`{ uuid: 'interop-router', name: 'fx-trader' }` — its appId is in the *name*. A uuid-only rule
would reject exactly the apps the platform launched itself, so a name match is accepted, but
only from an explicit allow-list of platform-shipped hosts (a window's name is chosen by
whoever created the window).

```mermaid
sequenceDiagram
    autonumber
    participant A as App window
    participant H as Bus hub (kernel window)
    participant K as Kernel (control plane)
    participant B as Bridge (.NET)

    A->>H: env capabilities.register { appId, instanceId, tools }
    Note over H: the runtime gave the hub this connection's<br/>(uuid, name) at connect — not forgeable
    H->>K: envelope + sender, stamped as attested {uuid, name}
    Note over K: 1. source check (claim vs claim)<br/>2. attestation (claim vs container)<br/>3. instanceId not held by another app
    alt attested identity corroborates the claim
        K->>K: registry.register(registration, attested)
        K-->>A: ack { accepted: true }
        K->>B: forward registration
    else container contradicts the claim
        K-->>A: PlatformError UNAUTHORIZED
        Note over K: loud `unauthorized` line on the feed#59;<br/>nothing enters the registry, nothing forwarded
    end
```

Accept paths: the claim equals `attestedAppId(attested)` — the uuid for a manifest-launched app
(its own OpenFin application); under a hosting uuid, the app the launch ledger records for the
window's name and entity type, which the router (and only the router role) reported (`kernel.query.launch`, with a launch id) before it created the window —
any window of the router's application could otherwise mint a view with a desk's name. The bus hub
uses the same function and ledger to give a connection its app id; **unattested ⇒ accept**
— the dev WebSocket and in-memory transports can attest nothing, so enforcement is exactly as
strong as the plane a message arrived on, and refusing there would outlaw dev-browser and
app-direct mode rather than harden the container. The same helper gates `task.complete` and
`capabilities.unregister`, the other two app→kernel messages that carry authority; heartbeats
are deliberately ungated, carrying none.

## Launch-on-intent (latent capability)

What to notice: the app registry is a routing *hint*, never a contract — after
launching, the router waits for the app's **live registration** (its authoritative
schemas) before raising anything.

```mermaid
sequenceDiagram
    autonumber
    participant MCP as MCP client
    participant B as Bridge (.NET)
    participant K as Kernel
    participant R as Interop Router
    participant S as fx-sales (not running)

    Note over B: LaunchDirectory (from kernel.registry) put fx-sales in the<br/>targetAppId enum: "not running — will be launched on demand"
    MCP->>B: tools/call create-fx-order {…, targetAppId: fx-sales}
    Note over B: target not live but launchable →<br/>dispatch with null instanceId
    B->>K: kernel.ingress {invocation, target: fx-sales}
    K->>R: router.route {invocation}
    R->>K: kernel.query.handlers → no live fx-sales
    R->>S: launch (fin.Window.create / window.open)
    activate S
    S->>K: capabilities.register (live schemas) [request]
    K-->>S: RegistrationAck
    K->>B: capabilities.register (forwarded)
    loop poll until live or deadline
        R->>K: kernel.query.handlers {intent}
    end
    K-->>R: {handlers: [fx-sales/instance]}
    R->>S: intent.raise {context, target: fx-sales}
    S-->>R: response {status: QUOTED}
    deactivate S
    R-->>K: response
    K-->>B: response
    B-->>MCP: CallToolResult QUOTED — one call, app was launched mid-flight
```

Dev-browser caveat: `window.open` without a user gesture is popup-blocked, so step 6
fails with an actionable error and the router window shows a click-to-launch card;
the repeat call then follows the ordinary live-target flow. Under OpenFin the whole
diagram runs in one call.

### Progress narration during launch-on-intent

What to notice: progress rides a **new, non-terminal envelope kind** (`progress`) back
along the *same* correlation the eventual response takes — router → kernel → bridge —
and the bridge relays it to MCP as `notifications/progress` **only if** the client
attached a `progressToken`. It is purely advisory: bounded and throttled at the router,
dropped (never queued) under back-pressure, and it never extends a deadline. A launch
that takes seconds is the showcase; a fast call simply emits fewer frames (the throttle
collapses closely-spaced stages).

```mermaid
sequenceDiagram
    autonumber
    participant MCP as MCP client
    participant B as Bridge (.NET)
    participant K as Kernel
    participant R as Interop Router
    participant S as fx-sales (launching)

    MCP->>B: tools/call create-fx-order {progressToken: 42, …}
    B->>K: kernel.ingress {invocation}  (request id = req-1)
    K->>R: router.route {invocation}    (request id = route-1)
    R-->>K: progress[route-1] "received intent CreateFxOrder"
    K-->>B: progress[req-1] (relayed verbatim)
    B-->>MCP: notifications/progress {token 42, progress 1, "received…"}
    R-->>K: progress[route-1] "launching fx-sales…"
    K-->>B: progress[req-1]
    B-->>MCP: notifications/progress {token 42, progress 2, "launching fx-sales…"}
    Note over R,S: launch + poll for live registration<br/>("waiting…" emitted sparingly, ~1s, not per poll tick)
    R-->>K: progress[route-1] "raising CreateFxOrder → fx-sales"
    K-->>B: progress[req-1]
    B-->>MCP: notifications/progress {token 42, progress N, "raising…"}
    S-->>R: response {status: QUOTED}
    R-->>K: response[route-1]  (terminal — settles the request)
    K-->>B: response[req-1]
    B-->>MCP: CallToolResult QUOTED
```

The kernel is a pure conduit: it forwards each router frame onto the bridge's ingress
correlation without adding frames of its own. App-direct topology emits **no** progress
by design — there is no launch, router, or extra hop to narrate. The same stage stream
also feeds the MCP logging channel (below), so a client that turned logging up but sent
no `progressToken` still sees the hop story as `notifications/message`.

## Elicitation inside a tool call (ambiguity pick + launch consent)

What to notice: the human decision happens **mid-call**, but the server never waits on the
human — it **abandons the attempt and asks the client to come back**. Under Multi
Round-Trip Requests (SEP-2322) the handler answers `resultType: "input_required"` and "Clients
respond with `inputResponses` on a retry of the original request". Each retry is an
independent request, so every answer already collected rides the opaque `requestState` the
client must echo back — without it, round three would ask for the pick all over again. It
is still **capability-gated**: a client that did not declare `elicitation` never sees a
dialog, and no round trip is spent. And the app-invocation deadline starts only on the
final attempt, after the answers are in hand, so human think-time can never time the app out.

```mermaid
sequenceDiagram
    autonumber
    participant U as Human (client UI)
    participant MCP as MCP client (2026-07-28)
    participant B as Bridge (.NET)
    participant S as fx-sales (not running)

    MCP->>B: tools/call create-fx-order {pair, side, notional} — no targetAppId
    Note over B: several candidates (fx-trader live, fx-sales launchable)<br/>client declared elicitation in _meta → ask, don't fail
    B-->>MCP: input_required {inputRequests:{pick: ElicitRequest — titled<br/>single-select "target"}, requestState:{}}
    MCP->>U: pick dialog: "fx-trader (running)" /<br/>"fx-sales (not running — will be launched)"
    U-->>MCP: picks fx-sales
    MCP->>B: tools/call (RETRY) {same args, inputResponses:{pick: accept<br/>{target: fx-sales}}, requestState echoed}
    Note over B: gate answers the pick from inputResponses#59;<br/>id re-resolved against LIVE candidates, never trusted<br/>→ launchable-but-closed → second question
    B-->>MCP: input_required {inputRequests:{confirm: "'fx-sales' isn't<br/>running. Launch it…?"}, requestState:{pick}}
    MCP->>U: confirm dialog (accept / decline)
    U-->>MCP: accept
    MCP->>B: tools/call (RETRY) {inputResponses:{confirm: accept},<br/>requestState:{pick} echoed back}
    Note over B: both answers in hand (state ∪ this round) →<br/>NOW start the invocation deadline (args were validated on the<br/>pick retry, before any launch question could cost a dialog)
    B->>S: dispatch (launch-on-intent, kernel topology)
    S-->>B: response {status: QUOTED}
    B-->>MCP: CallToolResult QUOTED — one logical call, two human decisions inside it
```

A **2025-11-25 session** reaches the same code and sees the old wire: the SDK's
backward-compatibility resolver turns each input request into a real
`elicitation/create` round trip and re-runs the handler, so that client experiences a
server→client callback and never learns MRTR exists. One gate implementation, both eras.

Decline at either dialog returns a clean structured error (`isError: true`, "the
user declined …") and **nothing dispatches** — no intent raised, no window opened.
A client with no elicitation capability skips both dialogs by construction: the
ambiguous call fails fast listing candidates (retry with `targetAppId`), and a
targeted launchable call launches automatically. The seam carrying this is
`IInteractionGate` + `InteractionRequiredException` (Core) → `McpElicitationGate`
(Server) — see ARCHITECTURE "Elicitation: ambiguity and launch consent".

## Deferred results (durable approval as an MCP task)

What to notice: `create-fx-order` answers `PENDING_APPROVAL` on the ordinary correlated
response *immediately* — but the TRUE outcome depends on a human decision minutes later,
which cannot ride that already-settled correlation (a response-after-response is not a
shape the model allows). So the terminal result travels a **separate** best-effort
`task.complete` control frame, correlated by an app-minted `deferralId` (the orderId).
The two clocks are independent: the raise deadline (seconds) bounds the ticket populating;
the **approval window** (minutes, `TaskApprovalTimeoutMs`) bounds the human deciding, and
starts only after `PENDING_APPROVAL` comes back. Whether any of this is visible turns
entirely on one thing — did this request declare the tasks extension? Only a **2026-07-28
client** can: the opt-in lives in per-request `_meta`, so a 2025-11-25 session always takes
the synchronous path below. And the task lifecycle itself is the SDK's — `WithTasks(store)`
installs a filter that wraps even this fully dynamic handler, so the bridge's own code only
decides the branch, never drives the task.

```mermaid
sequenceDiagram
    autonumber
    participant MCP as MCP client (2026-07-28)
    participant B as Bridge (.NET)
    participant App as fx-trader
    participant U as Human (trader)

    MCP->>B: tools/call create-fx-order {…, _meta.clientCapabilities.extensions:<br/>{"io.modelcontextprotocol/tasks": {}}}
    Note over B: SDK tasks filter → create task, run the handler in the background#59;<br/>tasks/cancel settles the store (never resurrected) and signals the handler's token
    B-->>MCP: CreateTaskResult {resultType: "task", taskId, status: working, ttlMs}
    B->>App: raise CreateFxOrder [request, raise deadline]
    Note over App: ticket populates#59; handler returns a deferredResult<br/>{deferralId: orderId, immediate: PENDING_APPROVAL, links:[fx://blotter]}
    App-->>B: response {platform.deferredResult} (raise correlation settles)
    Note over B: extension declared → register deferral appId:orderId,<br/>await it under the APPROVAL WINDOW (not the raise deadline)
    MCP->>B: tasks/get {taskId} → working  (poll, pollIntervalMs)
    U-->>App: clicks Approve ▸ Fill (minutes later)
    App-->>B: task.complete {appId, deferralId: orderId, result: FILLED} [publish, control]
    Note over B: resolve the waiting deferral → validate terminal vs outputSchema<br/>→ the handler's CallToolResult becomes the task's result (Completed)
    MCP->>B: tasks/get {taskId}
    B-->>MCP: completed, result: CallToolResult {status: FILLED, rate, …} — the TRUE outcome
```

There is no blocking retrieval: SEP-2663 "replaces the blocking `tasks/result` method with
polling via `tasks/get`" and "removes `tasks/list`". The terminal `result` is the whole
`CallToolResult` — "the `result` field contains what the original request would have
returned synchronously" — so it went through the same `outputSchema` validation and the same
structured/text rendering as a synchronous answer.

Two off-nominal paths the diagram implies:

- **Expiry.** If no `task.complete` arrives within the approval window, the awaiting call
  fails; the task settles **failed** ("no decision arrived…"). Same for **Reject** — the
  desk sends `task.complete` with `status: REJECTED`, a perfectly good terminal result.
- **Bridge restart loses pending tasks (documented bound).** Task state and the awaiting
  delegates are in-memory. A bridge restart drops them: the store no longer knows the task,
  so `tasks/get` for it is a not-found, and a `task.complete` that arrives while the bridge is down (or after
  restart) finds no waiting deferral and is dropped. This is the deliberate limit the
  `ITaskStore` seam exists to let a durable implementation remove; the best-effort
  `task.complete` frame would gain ack/resend in production (see ARCHITECTURE).

**Callers that did not declare the extension take none of this path** — including every
2025-11-25 session, which has no per-request `_meta` to declare it in. The bridge returns
the deferredResult's `immediate` value (`PENDING_APPROVAL`) and its `fx://blotter` link
synchronously, and the human's decision surfaces only in the blotter. The deferral is never
registered, and a task handle is never handed out unsolicited even though SEP-2663 permits
it. In kernel topology the
kernel forwards the `task.complete` frame onto the bridge link after the same
anti-spoof identity check as registration (an app may only complete its own
deferrals); the bridge correlates it, the kernel never does.

## Resource templates + completions (kernel topology)

What to notice: **completions are invocations, not control traffic.** A `completion/complete`
and a read of a template expansion both leave the bridge on the *same validated ingress* a
tool call takes — through the kernel, out via the Interop Router, to the running frontend
app — because both are requests the app answers, not registry bookkeeping. The template
itself is registration *metadata* (it rides the ordinary bulk registration and is listed
straight off the live registry); only the read and the completion touch an app. Autocomplete
is therefore served by a **running** desk from its live blotter — the bridge caches no order
state and invents no ids. An offline provider isn't in the registry, so a read/completion for
it fails fast (read → clean error; completion → simply no suggestions), never a hang.

```mermaid
sequenceDiagram
    autonumber
    participant MCP as MCP client
    participant B as Bridge (.NET)
    participant K as Kernel
    participant R as Interop Router
    participant App as fx-trader

    Note over MCP,B: templates are metadata — listed off the registry, no app hop
    MCP->>B: resources/templates/list
    B-->>MCP: [ fx://orders/{orderId} ]

    Note over MCP,App: completion — an INVOCATION, riding the ingress like any request
    MCP->>B: completion/complete {ref: fx://orders/{orderId}, arg: orderId="ORD-1"}
    B->>K: kernel.ingress {request → templates/…/complete/orderId, {value:"ORD-1"}}
    K->>R: router.route (validated)
    R->>App: request complete/orderId
    Note over App: filters live blotter ids by "ORD-1"
    App-->>R: { values: ["ORD-1","ORD-17", …] }
    R-->>K: values
    K-->>B: values
    Note over B: cap at 100 → Completion{values, total, hasMore}
    B-->>MCP: CompleteResult

    Note over MCP,App: read of a concrete expansion — same invocation path
    MCP->>B: resources/read fx://orders/ORD-1
    Note over B: matches the template pattern → extract {orderId: ORD-1}
    B->>K: kernel.ingress {request → templates/…/read, {uri, variables}}
    K->>R: router.route
    R->>App: request read
    App-->>R: { orderId:"ORD-1", status:"FILLED", rate, … } (from the blotter)
    R-->>K: order detail
    K-->>B: order detail
    B-->>MCP: ReadResourceResult {text: order JSON}
```

In **app-direct** topology the kernel/router hops collapse: `DirectInvocationDispatcher`
hits the app's request topic directly, but the read/complete path is otherwise identical —
which is the whole point of routing them through `IInvocationDispatcher`. The completion cap
(100 values, with `total`/`hasMore`) is applied at the bridge in `ResourceTemplateCatalog`,
so a desk that returns its whole 200-row blotter still yields a spec-legal completion.

## MCP Apps view (both eras)

What to notice:
- **The view is fetched like a template read, and a view's button is an ordinary tool
  call.** Neither reaches the desk by any path a plain `tools/call` does not also take.
- **The HTML never lives in the bridge.** Each `resources/read ui://…` is a request the
  running desk answers on its own topic, through the same ingress in kernel topology.
- **The click comes back as a `tools/call` the host relays**, judged by the registered
  `inputSchema` exactly like the model's calls.
- **The one per-client fork is at the top.** A client that declared
  `io.modelcontextprotocol/ui` with the HTML profile sees `_meta.ui`, the `ui://` resource and
  the app-only tool. One that did not sees a plain bridge.
- **The era is not a fork.** A session declares the capability in `initialize`, a 2026-07-28
  client in each request's `_meta`, and the bridge reads both from the same request-scoped
  `ClientCapabilities`.

```mermaid
sequenceDiagram
    autonumber
    participant H as MCP Apps host (Claude Desktop, MCPJam…)
    participant B as Bridge (.NET)
    participant K as Kernel
    participant R as Interop Router
    participant App as fx-trader

    Note over H,B: the host declares extensions["io.modelcontextprotocol/ui"] = { mimeTypes: ["text/html#59;profile=mcp-app"] }
    H->>B: tools/list
    Note over B: RendersViews(request-scoped capabilities) = true
    B-->>H: create-fx-order _meta.ui.resourceUri = ui://mcp-bridge/fx-trader/ticket<br/>approve-order _meta.ui.visibility = ["app"]<br/>(cacheScope: private, since the list depends on the caller)
    Note over H: the host keeps approve-order from its model ("app" only)

    H->>B: resources/read ui://mcp-bridge/fx-trader/ticket
    B->>K: kernel.ingress {request → platform/views/fx-trader/ticket/read, {name:"ticket"}}
    K->>R: router.route (validated)
    R->>App: request views/ticket/read
    App-->>R: { html: "<!DOCTYPE html>…" }
    R-->>K: ViewContent
    K-->>B: ViewContent
    Note over B: reply checked: an html string, or an error, never a blank document
    B-->>H: contents[0] = { mimeType: text/html#59;profile=mcp-app, text, _meta.ui.csp / permissions / prefersBorder }
    Note over H: renders it in a sandboxed iframe under that CSP

    H->>B: tools/call create-fx-order (the model asks)
    B->>K: kernel.ingress (intent raise, as any tool call)
    K->>R: router.route
    R->>App: raise CreateFxOrder
    App-->>H: PENDING_APPROVAL (back through R, K, B), and the host renders it in the ticket view

    Note over H,App: the user clicks Approve INSIDE the view
    H->>B: tools/call approve-order {orderId:"ORD-1"} (relayed from the iframe)
    Note over B: same inputSchema gate as every call#59; a view is never privileged
    B->>K: kernel.ingress {request → platform/tools/fx-trader/approve-order}
    K->>R: router.route
    R->>App: request approve-order
    App-->>H: { approved: true } (back through R, K, B)

    Note over H,B: a client that did NOT declare the extension
    H->>B: tools/list
    B-->>H: create-fx-order only: no _meta.ui, no approve-order, no ui:// in resources/list
    H->>B: tools/call approve-order (guessed by name)
    B-->>H: isError: "callable only from an MCP Apps view…" (the desk is never asked)
```

In **app-direct** topology the kernel and router hops collapse into one request on the desk's
topic, and nothing else changes, because both the read and the call go through
`IInvocationDispatcher`. None of this diagram has been driven against a real rendering host. The
host half (iframe, CSP, relaying the click) is the host's. The bridge half is pinned in
app-direct topology by `McpAppsTests`, in both eras. The kernel legs drawn here are the same
dispatcher path a template read takes, and are not separately tested for views (ARCHITECTURE
"MCP Apps: views on the neutral wire").

## Sampling: the reverse flow (app → client LLM)

What to notice: **the arrow inverts — the app consumes the agent.** Every other request
in this document flows toward an app; here the DESK initiates a request the BRIDGE
answers, by asking a connected MCP client's LLM to complete some messages
(`sampling/createMessage`). It is capability-gated with an honest error: the bridge picks
the **most recently connected** session that declared the `sampling` capability, and if
none did, the desk gets a clean structured `NO_HANDLER` error it renders in-UI ("no
connected agent client supports sampling") — never a hang, never a crash. In kernel
topology the request reaches the bridge as two ordinary correlated requests chained
(app→kernel, kernel→bridge) — the same correlation machinery a tool call uses, run in the
opposite direction — and the answer unwinds back through both. Sampling has its **own
deadline** (`SamplingTimeoutMs`, default 60s): a model completion can take many seconds,
so it never shares the tool raise budget.

```mermaid
sequenceDiagram
    autonumber
    participant U as Human (desk UI)
    participant App as fx-trader
    participant K as Kernel
    participant B as Bridge (.NET)
    participant MCP as MCP client (sampling-capable)

    U->>App: clicks "Summarise blotter ▸"
    App->>K: sampling.createMessage {appId, messages: [blotter rows], systemPrompt, maxTokens}<br/>[request, platform/sampling]
    Note over K: forwards verbatim — the kernel is a pure conduit#59;<br/>the payload already carries the originating appId
    K->>B: sampling.createMessage [request, platform/kernel/bridge]
    Note over B: pick the most recently connected session<br/>whose client declared the sampling capability
    B->>MCP: sampling/createMessage {messages, systemPrompt, maxTokens}
    Note over MCP: the client's LLM generates the completion<br/>(the client may show a human approval first — its policy)
    MCP-->>B: CreateMessageResult {role: assistant, content: text, model, stopReason}
    B-->>K: response {text, model, stopReason} [reply inbox, correlated]
    K-->>App: response (unwinds the app→kernel correlation)
    App->>U: summary renders in the desk panel
```

In **app-direct** topology steps 3–4 collapse: the bridge itself owns
`platform/sampling` and answers the app directly — the app-side code is identical. The
honest-error path replaces steps 5–8 with a structured `NO_HANDLER` error that unwinds
the same correlations; the desk shows the message instead of a summary. Deliberately
**text-only**: SEP-1577's optional tools-in-sampling is a documented gap (see
ARCHITECTURE "Sampling: the inverted arrow").

## Resource lifecycle (demand-driven streaming)

What to notice: on the bus plane drawn here the **data plane never touches the kernel** —
listener counts, channel data and snapshot reads are point-to-point between bridge and app in
both topologies. (Under OpenFin's native plane the data instead rides a PrivateChannel through
the kernel's interop broker to the router; see "Native resource streaming".) Producers do zero
work while nobody is subscribed.

```mermaid
sequenceDiagram
    autonumber
    participant MCP as MCP client
    participant B as Bridge (.NET)
    participant App as fx-trader

    MCP->>B: resources/subscribe fx://blotter
    B-->>App: channel.listeners {count: 1} [publish, platform/channels/fx.blotter]
    Note over App: 0→1 transition → producer starts
    loop while subscribed
        App-->>B: channel.data {rows} [publish]
        B-->>MCP: notifications/resources/updated fx://blotter
        MCP->>B: resources/read fx://blotter
        B->>App: channel.snapshot [request]
        App-->>B: snapshot {data, asOf}
        B-->>MCP: contents (cache is the fallback if the app is slow)
    end
    MCP->>B: resources/unsubscribe fx://blotter
    B-->>App: channel.listeners {count: 0}
    Note over App: →0 transition → producer stops
```

### The same subscription from a 2026-07-28 client: one request, held open

What to notice: there is **no session and no unsolicited message**. The client opens one
`subscriptions/listen` request and keeps it open; the acknowledgement comes first, every
later frame is tagged with the request's own id, and **closing the request is the
unsubscribe**. The desk sees exactly the same listener count it would for a session —
the two mechanisms share one demand count — so a producer starts and stops the same way.

```mermaid
sequenceDiagram
    autonumber
    participant MCP as MCP client (2026-07-28)
    participant B as Bridge (.NET)
    participant App as fx-trader

    MCP->>B: POST subscriptions/listen {id: 1, notifications: {resourceSubscriptions: ["fx://blotter"], toolsListChanged: true}}
    Note over B: grant what has a source: the URI a live app provides, tools/list_changed#59;<br/>never prompts#59; an unknown URI is left out of the ack
    B-->>App: channel.listeners {count: 1} [publish, platform/channels/fx.blotter]
    Note over App: 0→1 transition → producer starts
    B-->>MCP: notifications/subscriptions/acknowledged {_meta.subscriptionId: 1, notifications: {…granted…}} — FIRST frame
    loop while the request is open
        App-->>B: channel.data {rows} [publish]
        B-->>MCP: notifications/resources/updated {uri: fx://blotter, _meta.subscriptionId: 1}
        Note over B: a registry change → tools/list_changed on this stream too (granted)#59;<br/>resources/list_changed NOT sent (not requested)
    end
    alt client closes the stream
        MCP--xB: SSE stream closed — that IS the unsubscribe
    else bridge shuts down
        B-->>MCP: response {id: 1, result: {_meta.subscriptionId: 1}} — graceful closure, then close
    end
    B-->>App: channel.listeners {count: 0}
    Note over App: →0 transition → producer stops
```

### Subscription survival across provider loss

```mermaid
sequenceDiagram
    autonumber
    participant MCP as MCP client
    participant B as Bridge (.NET)
    participant App as fx-trader

    Note over App: app closes / crashes / deregisters
    App--xB: (unregister or TTL eviction)
    Note over B: subscription is bridge↔client state — kept ARMED
    B-->>MCP: notifications/resources/updated (nudge)
    MCP->>B: resources/read fx://blotter
    B-->>MCP: error: "provider offline — subscriptions stay armed and will resume"
    Note over App: app returns and re-registers
    App->>B: capabilities.register (via kernel in kernel topology)
    B-->>App: channel.listeners {count: 1} (replayed on re-registration)
    Note over App: producer resumes
    App-->>B: channel.data
    B-->>MCP: notifications/resources/updated — stream resumed, no resubscribe
```

## Liveness and self-healing

What to notice: `bridge.hello` heals "counterparty restarted" (session id changes);
`bridge.resync` heals the one case hello cannot — evicted-while-actually-alive,
where the session id never changed and the app still believes it is registered. In
kernel topology the resync gets cheaper: the kernel answers from its own store.

This is the **backstop** path. Under OpenFin the container's own lifecycle events evict
first and immediately (see "Container lifecycle as liveness" above); heartbeat/TTL covers
what those cannot see — dev-browser/WebSocket mode, instances with no container attestation,
and the frozen-tab case below.

```mermaid
sequenceDiagram
    autonumber
    participant App as fx-trader (frozen tab)
    participant K as Kernel
    participant B as Bridge (.NET)

    Note over App: browser freezes the background tab — heartbeats stop
    Note over K: TTL sweep: no heartbeat in appTtlMs
    K-->>B: capabilities.unregister (immediate, no bridge-TTL wait)
    Note over App: tab thaws — app still believes it is registered
    App-->>K: heartbeat [publish]
    Note over K: unknown instance!
    K-->>App: bridge.resync {instanceId} [publish, directed]
    App->>K: capabilities.register (full set, idempotent)
    K->>B: capabilities.register (forwarded)

    Note over K,B: the same pattern one tier up:
    B-->>K: bridge.resync {instanceId} [on unknown relayed heartbeat]
    K->>B: capabilities.register — served from the kernel's store,<br/>the app is never woken
```

Related but distinct: `pagehide` sends a best-effort `capabilities.unregister`
(~1s surface update, no TTL wait) and *suspends* the page's heartbeats/syncs so a
back/forward-cached zombie can never re-register itself; `pageshow(persisted)`
resumes deliberately.

## FDC3 raiseIntent from outside (Stage 5 batch 2 — outside → in)

What to notice: the external agent never learns our tool vocabulary and never sees an
envelope — it speaks FDC3. The bridge is a **second front door** onto the *same* resolve →
validate → dispatch pipeline the MCP tool call above uses (`IntentCatalog` over the shared
`IProviderResolver` + `IInvocationDispatcher`), so the call reaches the identical handler with
identical bytes: `IntentCatalog` strips the FDC3 `type` before validating against the registered
`inputSchema`, and the dispatcher re-stamps it — the app cannot tell which plane delivered. The
raise is **two-phase**: `raiseIntentResponse` names the instance that took it (`IntentResolution`,
early for a running provider), then `raiseIntentResultResponse` carries the answer
(`IntentResult`). And because `raiseIntentRequest` MUST carry `app`, the bridge never resolves
ambiguity. Shown app-direct; in kernel topology the single `intent.raise` expands to
ingress → router → app exactly as the MCP tool call does.

```mermaid
sequenceDiagram
    autonumber
    participant E as External FDC3 agent
    participant W as /fdc3 (IntentRequestRouter)
    participant C as IntentCatalog
    participant D as IInvocationDispatcher
    participant App as fx-trader

    E->>W: raiseIntentRequest {intent, context{type,…}, app{appId, desktopAgent}}
    Note over W: bind + CLONE context out of the frame<br/>(the raise runs on a background task)
    W->>C: RaiseAsync(intent, context, app)
    Note over C: gate 1: context vs the STANDARD schema its `type` names<br/>(unknown type → base context.schema.json)<br/>map intent → capability group#59; check `app` can answer<br/>gate 2: strip FDC3 `type` → validate body vs registered inputSchema
    C->>D: dispatch resolved invocation (type re-stamped from binding)
    W-->>E: raiseIntentResponse {intentResolution: source{appId, instanceId, desktopAgent}}
    Note over E: phase 1 — who took it (early, live provider)
    D->>App: intent.raise {context}  (app-direct: one bus round-trip)
    Note over App: SAME handler an MCP tools/call reaches
    App-->>D: result {…domain object…}
    D-->>C: JsonElement result
    C-->>W: RaiseResult(resolution, IntentResult.context = result)
    W-->>E: raiseIntentResultResponse {intentResult: {context}}
    Note over E: phase 2 — the answer (getResult resolves)
```

On an error the response wears an FDC3 error literal (`Fdc3ErrorMap`): a resolution failure
answers `raiseIntentResponse` with a `ResolveError` (`NoAppsFound`, `TargetAppUnavailable`,
`MalformedContext`); a handler failure after resolution answers `raiseIntentResultResponse` with
a `ResultError` (`IntentHandlerRejected`). `findIntent` / `findIntentsByContext` are plain
registry reads answered inline — no dispatch.

Both context gates answer with the same `MalformedContext`, since FDC3 has no second member for
an unusable context; the logged detail distinguishes them (gate 1 names the standard schema,
gate 2 the app). Gate 1 also runs on the two paths this diagram does not show — a raise forwarded
to a peer agent, and a container-origin raise leaving for one — where a target's `inputSchema` does
not exist to consult.

## An intent result that IS a channel (Stage 5 batch 5 — the Channel arm)

What to notice: the raise answers with **`{ channel: { id, type: "private" } }` and nothing else** —
the schema's arms are exclusive — and that id is the entire handle, because `Channel` is
`additionalProperties: false`. Everything else lives in the bridge's `ResultChannelRegistry`, which
is not a convenience but the spec's requirement (*"the `AppIdentifier` with `desktopAgent` field
MUST be tracked against the private channel's id"*).

Then watch where the two vocabularies meet. Northbound of the bridge it is the spec's own
`PrivateChannel.*` frames; southbound it is the platform bus's ordinary `channel.listeners` /
`channel.data` — **the app never learns FDC3 exists**, it just hosts a demand-driven producer, the
same one a channel-backed resource hosts. The producer starts on the context LISTENER, not on the
handover: an agent that takes the channel and never subscribes costs the desk nothing.

```mermaid
sequenceDiagram
    autonumber
    participant E as External FDC3 agent
    participant W as /fdc3 (IntentRequestRouter)
    participant R as ResultChannelRegistry
    participant C as IntentCatalog
    participant App as fx-trader (hostResource)

    E->>W: raiseIntentRequest {intent: StreamFxQuotes, context, app}
    W->>C: RaiseAsync(…)
    C->>App: intent.raise  (the handler still runs: sets watchPair, returns an ack)
    App-->>C: {pair, streaming: true}   ← what an MCP tools/call would get
    Note over C: the ARM comes from the BINDING, not the handler:<br/>resultChannelId is set, so mint instead of wrapping the ack
    C->>R: MintForContainerApp(app, instance, "fx.quotes", "demo.fx.quote")
    R-->>C: Channel {id: pc-…, type: private}
    W->>R: BindHolder(pc-…, session, holder AppIdentifier)
    W-->>E: raiseIntentResultResponse {intentResult: {channel}}
    Note over E,App: nothing streams yet — no listener, no demand

    E->>W: PrivateChannel.onAddContextListener {channelId, contextType}
    W->>R: Route(…)
    R->>App: channel.listeners {count: 1}
    Note over App: 0→1 — producer starts
    loop while listening
        App->>R: channel.data {pair, bid, ask, mid}
        Note over R: stamp the `X` of channel<X> when the datum has no `type`
        R-->>E: PrivateChannel.broadcast {channelId, context{type: demo.fx.quote, …}}
    end

    E->>W: PrivateChannel.onDisconnect {channelId}
    W->>R: Route(…)
    R->>App: channel.listeners {count: 0}
    Note over App: →0 — producer stops
    Note over R: holder discarded (the spec's retention rule ends here)#59;<br/>last holder out ⇒ the channel is discarded too
```

Every ending is an **event**, not a timeout — and the two that are not shown are the ones that
matter for leaks: the holder's socket closing (`AgentSessionRegistry.RemoveAsync` →
`DropSession`, in the same teardown that fails its pending requests) and the providing app being
evicted (reconciled off `ICapabilityRegistry.Changed`, which sends every holder a
`PrivateChannel.onDisconnect`). Full table: docs/FDC3-COVERAGE.md, *"What closes a result channel"*.

When the CREATOR is another agent rather than a container app, the same registry relays the frames
to that agent's socket instead of translating them, stamping `meta.source` itself — an agent cannot
forge another's identity on channel traffic any more than on a request.

## The other way round: a remote agent's channel, consumed by a desk

What to notice: **a channel cannot be relayed the way a value can.** `Channel` is `{ id, type }` with
`additionalProperties: false`, so what reaches the container is an id — and an id is not something a
desk can `addContextListener` on. The remote channel has no existence inside this container at all. So
the kernel mints a PrivateChannel of its **own** and stands between the two ends; the desk holds a real
FDC3 channel and never learns that the producer is two processes away. It is the same move the proxy
*intent listener* makes for the Context arm — front the remote party with a local one — applied to a
stream instead of a value.

Then notice the **key**. Every message on the container leg carries the creating agent beside the
channel id, and that is not provenance: a channel id is minted by its creator, so FDC3's uniqueness
requirement holds only *within* an agent, while agent names are assigned by the bridge and unique
across the desktop. The pair is the only key that cannot collide, and the bridge refuses a container
event naming an agent that did not create the channel.

And notice which dialect is which. Northbound of the bridge the frames are the spec's own
`PrivateChannel.*`; southbound they are ours, because the container's Desktop Agent has no socket —
and ours can do one thing the spec's cannot, which is **answer**. A holder event for a channel the
bridge has forgotten comes back `{ accepted: false }`, and the kernel retires the proxy rather than
leave a desk listening to a stream with no producer.

```mermaid
sequenceDiagram
    autonumber
    participant D as fx-trader desk
    participant K as Kernel interop broker
    participant G as RemoteIntentGateway
    participant R as ResultChannelRegistry
    participant Z as agent `zenith` (creator)

    D->>K: fdc3.raiseIntent("QuoteStream", ctx, {appId, desktopAgent: zenith})
    K->>G: fdc3.remote.raiseIntent            (platform/fdc3/remote)
    G->>Z: raiseIntentRequest
    Z-->>G: raiseIntentResponse + raiseIntentResultResponse {channel: {id: pc-r1, type: private}}
    G->>R: RecordAgentCreated(pc-r1, zenith) · BindContainerHolder(pc-r1, fx-trader)
    Note over G,R: recorded BEFORE the answer settles — a desk that listens<br/>immediately must not race the bookkeeping
    G-->>K: {resolution, result:{channel}}, source:{desktopAgent: zenith}
    K->>K: createPrivateChannel() → proxy PC, wired onAddContextListener/onUnsubscribe/onDisconnect
    K-->>D: getResult() settles with the PROXY channel
    Note over D,K: nothing streams yet — demand begins at the LISTENER

    D->>K: proxy.addContextListener("demo.fx.quote", …)
    K->>G: fdc3.remote.channelEvent {event: addContextListener, pc-r1, zenith, contextType}
    G->>R: RouteFromContainer(…)
    R->>Z: PrivateChannel.onAddContextListener  (meta.source: openfin-container/fx-trader)
    G-->>K: {accepted: true}
    Note over Z: the remote producer starts
    loop while listening
        Z->>R: PrivateChannel.broadcast {pc-r1, context}
        R-->>K: fdc3.remote.channel.broadcast  (platform/fdc3/remote/channel)
        K->>D: proxy.broadcast(context) → the desk's own handler fires
    end

    D->>K: proxy.disconnect()  (or the desk window closes → onDisconnect)
    K->>G: fdc3.remote.channelEvent {event: disconnect, pc-r1, zenith}
    G->>R: RouteFromContainer(…)
    R->>Z: PrivateChannel.onDisconnect
    Note over R: holder released#59; last holder out ⇒ the channel is discarded
```

Every ending on this leg is an event too, and the two not drawn are the ones that would leak. The
**creating agent's socket closing** publishes `fdc3.remote.channel.closed` inward, and the kernel
disconnects the proxy so the desk's own disconnect handler fires — a message, not data merely
stopping. And the **bridge shutting down** does the same from `ResultChannelRegistry.Dispose`, while
the ungraceful version of it (a bridge that died without disposing) is caught by the kernel on the bus
link *returning*, which is the only moment it can learn there was an outage at all. Full table:
docs/FDC3-COVERAGE.md, *"What closes a result channel"*.

## FDC3 discovery fan-out + forwarded raise (Stage 5 batch 3 — the multi-agent hub)

What to notice: **FDC3 bridging has no `addIntentListener` message** — an agent never declares its
apps, so discovery is `findIntent` fan-out, collated by the bridge. The bridge asks the container's
own catalog AND every other connected agent in parallel, each on a deadline strictly inside the
caller's; a peer that does not answer becomes an `errorSource`, never a stall, so the asker can tell
"no apps" from "we could not ask everyone". A raise is pre-targeted (`raiseIntentRequest` requires
`app`), so once the caller picks a remote app the bridge forwards it down that agent's socket and
relays the two-phase answer straight back — no registry entry for the remote app, ever.

```mermaid
sequenceDiagram
    autonumber
    participant A as Asking agent (acme)
    participant W as /fdc3 (IntentRequestRouter)
    participant REG as Container catalog
    participant B as Agent zenith
    participant Z as Agent zephyr (slow)

    A->>W: findIntentRequest {intent}
    par local
        W->>REG: FindIntent (container apps)
        REG-->>W: (0 or more)
    and fan-out (per-agent deadline, in parallel)
        W->>B: findIntentRequest [bridgeRequest, meta.source = acme]
        W->>Z: findIntentRequest [bridgeRequest]
        B-->>W: findIntentResponse {appIntent}
        Note over Z: no answer within PeerRequestTimeoutMs
    end
    W-->>A: findIntentResponse {apps: container + zenith,<br/>meta.sources:[zenith], errorSources:[zephyr]}

    Note over A,W: …or the same question, scoped to one agent
    A->>W: findIntentRequest {intent} meta.destination{desktopAgent: zenith}
    W->>B: findIntentRequest [zenith ONLY — no local query, no other peer]
    B-->>W: findIntentResponse {appIntent}
    W-->>A: findIntentResponse {apps: zenith only, meta.sources:[zenith]}

    A->>W: raiseIntentRequest {intent, context, app{appId, desktopAgent: zenith}}<br/>meta.destination{desktopAgent: zenith}
    W->>B: raiseIntentRequest [forwarded down zenith's socket]
    B-->>W: raiseIntentResponse {intentResolution}
    W-->>A: raiseIntentResponse (relayed, meta.sources:[zenith])
    B-->>W: raiseIntentResultResponse {intentResult}
    W-->>A: raiseIntentResultResponse (relayed)
```

The second `findIntent` is the spec's **other** forwarding branch, and the fan-out above is only the
`else` arm of it (`agent-bridging/spec.md:887`): `meta.destination` scopes a request to one agent, and
because a discovery payload has no `app` member it is the only way such a request can be targeted at
all. Routing reads `meta.destination.desktopAgent` first and falls back to `payload.app.desktopAgent`
— which for a conformant raise is the same name, since the sender is told to copy one into the other.

A raise at an unconnected agent answers `DesktopAgentNotFound` — as does a *targeted discovery*
request naming one, rather than quietly widening back to a fan-out. A target that drops mid-flight
fails the origin fast with `AgentDisconnected` (bulk eviction's outward face) rather than waiting out
the forward budget. If fan-out latency ever matters, the fix is a bridge-side cache keyed on
`connectedAgentsUpdate` — behind this same wire, not a new message (docs/PRODUCTION-READINESS.md).

## Container app raises at a remote agent (Stage 5 batch 3c — inside → out)

What to notice: **the desk calls plain FDC3 — `findIntent`, `raiseIntent`, `getResult()` — and
never learns any of this exists.** The kernel is the container's interop broker, so `fdc3.findIntent`
lands in *its* `handleInfoForIntent`, which merges two answers — its own registry (in-process, no
wire) and a bridge fan-out across every connected Desktop Agent — into one `AppIntent`. The bridge
is asked **only about peers**: the kernel already holds the container's half, and asking twice would
list every desk twice. A raise naming another `desktopAgent` never touches a container window; the
kernel hands it to the bridge on `platform/fdc3/remote` and the bridge forwards it down that agent's
socket, reusing the same `IPeerIntentBroker` the agent-origin direction uses — one fan-out
implementation, two origins.

The last frame is where the projection is completed rather than merely plumbed. OpenFin settles a
raiser's `getResult()` from what a **local intent listener** returns, and a remote app has no window
here to be that listener — so the kernel becomes one. It holds an interop client to its own broker
and fronts the remote app with a proxy intent listener; the answered raise is targeted at *that*,
and the listener hands the relayed remote result straight back. Concurrent raises are told apart by
a correlation token the broker stamps on the copy of the context it targets (FDC3 contexts are
explicitly open shapes, and the copy reaches nothing but the kernel's own listener).

The deliberate deviation is in the last frame: the platform bus settles a request **once**, and its
only non-terminal frame (`invocation.progress`) is advisory and dropped under back-pressure, so the
`IntentResolution` must not ride one. Both raise phases therefore arrive together in one response.

```mermaid
sequenceDiagram
    autonumber
    participant D as Desk (fx-trader)
    participant K as Kernel broker (handleInfoForIntent / handleFiredIntent)
    participant P as Kernel proxy intent listener
    participant REG as Kernel registry
    participant BR as Bridge FDC3 surface (RemoteIntentGateway)
    participant Z as Agent zenith

    D->>K: fdc3.findIntent('ViewChart', context, resultType?)
    par container half (in-process)
        K->>REG: liveHandlersOf(intent, contextType, resultType)
        REG-->>K: [fx-sales@openfin-container]
    and peer half (bus → bridge → fan-out)
        K->>BR: fdc3.remote.findIntent [platform/fdc3/remote]
        BR->>Z: findIntentRequest [bridgeRequest, meta.source = openfin-container]
        Z-->>BR: findIntentResponse {appIntent}
        BR-->>K: {appIntent, sources:[zenith], errorSources:[…]}
    end
    K-->>D: AppIntent {apps: container + zenith}

    D->>K: fdc3.raiseIntent('ViewChart', ctx, {appId: blotter, desktopAgent: zenith})
    Note over K: target names another agent → out, not at a container window
    K->>BR: fdc3.remote.raiseIntent {app, source: fx-trader}
    Note over BR: refuse if self-targeted /<br/>this app is already handling a raise FROM zenith
    BR->>Z: raiseIntentRequest [forwarded]
    Z-->>BR: raiseIntentResponse {intentResolution}
    Z-->>BR: raiseIntentResultResponse {intentResult}
    BR-->>K: {resolution, result, source: zenith}  ← both phases, one settle
    K->>K: setIntentTarget(ctx + raise token, kernel identity)
    K-->>D: IntentResolution {source: blotter@zenith, instanceId}
    K->>P: [runtime delivers] ViewChart, ctx + raise token
    P-->>K: the relayed remote result [returned by the handler]
    K-->>D: getResult() settles with the remote result
```

Failure is honest at every hop: a bridge that is down or slow costs the desk the *remote half* of
discovery, never the answer (the container's own apps still come back, and the miss is narrated on
the kernel's activity feed); a raise at an unconnected agent answers `DesktopAgentNotFound`; a
remote handler's rejection arrives as its own FDC3 error literal, which the broker re-throws so
`fdc3.raiseIntent` rejects exactly as it would locally.

**Loop protection lives in bridge state, never on FDC3 frames** — a bridging
frame's shape is spec-fixed, so a hop counter added to one would break every conforming agent. So:
a self-target refusal, and — for the cycle that crosses the socket — bridge-internal in-flight state
that refuses app *X* raising at agent *A* while *A*'s raise into *X* is still being handled. There
is no route on the bus message either: only the container's provider sends these requests, so a
route could only ever hold the container itself, which the self-target refusal already covers. A
cycle through two cooperating peer agents is bounded only by the per-agent quotas.
The topic is answered in every topology, with bridging on or off, and a request whose envelope
source is not `Bridge:KernelAppId` is refused `UNAUTHORIZED`.

## Per-agent quota refusal (Stage 5 batch 4c — shedding, not evicting)

What to notice: **a quota refusal is an answer, not a disconnection.** The greedy agent keeps its
socket, its name and its place in everyone's fan-out; it is told *this request* cannot be served
right now, on the response type its request asked for, and is free to retry. That is the whole
distinction between the two families of control at this seam — the frame layer's ceilings
(undecodable, oversized, pre-handshake) close the socket because their breach means "never again",
while the router's ceilings refuse a request because theirs mean "later". Note also the second
half of the diagram: the healthy agent is admitted in the same instant, because the ceiling is
per **session**, not per bridge.

The literal on the wire is `ResolveError.ResolverUnavailable` — *"not currently able to handle the
request"*, and FDC3 has no member that means "rate limited". The human sentence that would say
which ceiling fired never crosses the socket; it goes to the log and to
`mcpbridge.fdc3.requests.rejected` (docs/FDC3-COVERAGE.md records the deviation).

```mermaid
sequenceDiagram
    autonumber
    participant G as Greedy agent
    participant H as Healthy agent
    participant D as AgentSessionRegistry.DeliverAsync
    participant R as IntentRequestRouter
    participant Q as AgentQuota (per session)

    Note over D: frame-layer ceilings first — size, decodability,<br/>handshake state. Their remedy is closing the socket.
    G->>D: findIntentRequest (nth in flight)
    D->>R: HandleAsync (an intent-surface REQUEST)
    R->>Q: TryAdmit
    Q-->>R: QuotaRejection.InFlight
    R-->>G: findIntentResponse {error: ResolverUnavailable}<br/>meta.errorSources:[openfin-container]
    Note over R: WARNING log names the agent and the ceiling#59;<br/>requests.rejected{reason=in_flight_limit}++

    H->>D: findIntentRequest
    D->>R: HandleAsync
    R->>Q: TryAdmit (H's OWN quota)
    Q-->>R: lease
    R->>R: fan-out / local catalog…
    R-->>H: findIntentResponse {appIntent}
    R->>Q: lease.Dispose() — in a finally, on every path

    Note over G,Q: A response an agent sends BACK (its answer to our fan-out)<br/>never passes through TryAdmit: throttling a cooperative peer<br/>would turn it into an errorSource for cooperating.
```

## Topic reference

| Topic | Kind | Carries |
|---|---|---|
| `platform/control` | request + publish | app-facing control plane: `bridge.hello`, `capabilities.register` → ack, `heartbeat`, `capabilities.unregister` (from an app on graceful close, **and from the kernel on eviction** so the router releases native demand), `bridge.resync`, `task.complete` (deferred terminal result) |
| `platform/sampling` | request | `sampling.createMessage` — the one **app-initiated, bridge-answered** request (the inverted arrow). Answered by the bridge in app-direct (dev hub only); owned by the kernel and forwarded to the bridge link in kernel topology |
| `platform/kernel/bridge` | request + publish | kernel↔bridge link: forwarded control messages (incl. `task.complete`), forwarded `sampling.createMessage` requests, bridge's `hello`/`resync`, `kernel.registry`, `kernel.apiKeyRevoked {keyId}` (the bridge drops that key's cached verdicts) |
| `platform/fdc3/remote` | request | container → bridge remote intents: `fdc3.remote.findIntent` / `fdc3.remote.findIntentsByContext` (peer fan-out, answered with the `sources`/`errorSources`/`errorDetails` trio; a `findIntentsByContext` that finds nothing and had no failing peer is `NoAppsFound`, the same rule as `findIntent`) and `fdc3.remote.raiseIntent` (forwarded to the owning agent; **both** raise phases come back on the one response) |
| `platform/kernel/ingress` | request | `kernel.ingress {invocation}` from satellites (the bridge) |
| `platform/router/route` | request | `router.route {invocation}`, kernel → router after the gate |
| `platform/kernel/query` | request | `kernel.query.handlers {intent}` → live instances; `kernel.query.busKey` → the bus key (platform roles only on the container bus, which is why the router can show it and a desk cannot read it); the router's launch reports; `kernel.query.apiKeyCreate`/`apiKeyList`/`apiKeyRevoke` (router role only) and `kernel.query.apiKeyVerify {sha256}` → `{valid, keyId?, label?, scope?}` (bridge role only) |
| `platform/intents/<name>` | request | `intent.raise {context, target?}` → IntentResolution-style response (optionally a `platform.toolResult` wrapper carrying `resourceLinks`) |
| `platform/channels/<id>` | publish + request | `channel.data`, `channel.listeners`, `channel.snapshot` (request); on the container bus sent only by platform roles and the ONE app that owns `<id>` (a second app's declaration is refused at registration) |
| `platform/broadcast/<type>` | publish | FDC3-style context broadcast (e.g. `demo.fx.instrument`) |
| `platform/replies/<instanceId>` | response/error/**progress** | every correlated reply, addressed to the requester's private inbox. The `progress` kind is **non-terminal** interim narration (`invocation.progress {progress, total?, message}`) — zero or more may precede the single terminal response/error and never settle the request. On the container bus the first subscriber claims the inbox and is its only recipient |
| `platform/tools/<appId>/<tool>`, `platform/templates/<appId>/…`, `platform/views/<appId>/…` | request | request-bound tools, template reads and completions, view reads; on the container bus served only by `<appId>` and sent only by platform roles |

Who may subscribe to, send on and receive each family on the **container** bus is the policy
table in `packages/kernel/src/busPolicy.ts`; anything outside these families is refused there.
The dev `/bus` hub applies none of it.
