# Plan: FDC3 agent bridge — external apps at the FDC3 level

**Status:** committed and partly built (drafted 2026-07-26). The spec is vendored, the routing
seam and the `Platform.Core`/`Mcp.Core` split are in, and the **Bridge Connection Protocol is
implemented** — an agent can connect, be named, be tracked and be torn down. Nothing can be
raised yet. TASKS.md "Stage 5" is authoritative for batch status; this document is the design
and the reasoning behind it.

> ### ⚠️ Spec status — read before building anything below
>
> **FDC3 Desktop Agent Bridging is `@experimental`.** Verified against the FDC3 docs
> 2026-07-26: bridging was added in FDC3 2.1 and is still experimental in 2.2 and 2.3. It is
> **exempted from the Standard's normal versioning and deprecation policies**, it is
> **optional for compliance**, and **breaking changes may be made between versions without a
> major release**.
>
> This is the same situation the repo already handles for MCP's 2026-07-28 revision, so the
> same house rule applies: **build on it now, but keep it behind our own seams so a wire
> migration is a leaf change** — and say so in the docs for each item. Concretely, `Fdc3.Core`
> owns every spec-shaped type and the frame codec; nothing outside that library may take a
> dependency on a bridging message shape.
>
> **Do not write any of this from memory.** All spec claims in this document were checked
> against the spec, which is now **vendored verbatim** at
> [`spec/fdc3/v2.2.3/`](../../spec/fdc3/v2.2.3/) (274 files, SHA-verified — see
> [`spec/README.md`](../../spec/README.md)). Anything added later must be checked the same
> way; CLAUDE.md carries the rule.

## The ask

Apps that live **outside** the OpenFin container, and that already think in FDC3 terms,
want to interact with the apps **inside** it. Today the only way in is MCP: an agent calls
a *tool*. That is the wrong shape for a desk application that already speaks
`raiseIntent`/`findIntent` — it should not have to learn our tool vocabulary, and it
certainly should not have to be an LLM client.

So: a WebSocket server, hosted by the .NET bridge, that external clients connect to and
speak FDC3 over. **Intent-based workflows only**, plus whatever directly supports them
(discovery, results, errors, liveness). Channels, broadcast and context distribution are
explicitly out of scope for this plan.

### The unit of connection is an AGENT, not an app

One WebSocket connection is **one Desktop Agent, fronting many apps**, and **many agents may
be connected at once**. That is the single most consequential fact in this plan, and it is
what makes FDC3 Agent Bridging (Option A below) the right anchor rather than merely a
defensible one — it is the shape that spec exists for.

**And it is bidirectional.** Container apps must be able to raise intents at apps behind a
connected agent, exactly as external apps raise into the container. There is no privileged
direction: the container is one desktop agent among peers, and "outside can call in" /
"inside can call out" are the same pipeline traversed in opposite directions. That symmetry
is designed in from the start below, not bolted on — retrofitting it would mean rethinking
discovery, identity and delivery all at once.

Everything downstream follows from it:

- **Addressing is three-level** — `desktopAgent` → `appId` → `instanceId` — where our
  internal registry knows only the last two.
- **Discovery is a fan-out** across the container and every connected agent, which means
  collation, per-agent deadlines and partial results, not a simple lookup.
- **Lifecycle is per-agent and bulk** — one socket closing evicts a whole *population* of
  apps at once, and must fail every in-flight request against them deterministically.
- **Isolation is a requirement, not a nicety** — one slow or hostile agent must not degrade
  discovery, delivery or liveness for any other agent or for the container.

This is production infrastructure with untrusted-ish multi-tenant peers, so the plan below
treats limits, backpressure, deadlines, failure semantics and tests as deliverables rather
than as hardening to be added later.

## The core insight: MCP is a *front end*, not the architecture

The bridge already separates "what can be called" from "how a call is delivered":

- `ICapabilityRegistry` — who is live and what they registered
- `ILaunchDirectory` — who *could* handle an intent but isn't running
- `ToolCatalog` — resolution, schema validation, ambiguity/targeting policy
- `IInvocationDispatcher` — delivery, and the ONE thing that differs by topology
  (`DirectInvocationDispatcher` vs `KernelIngressDispatcher`)

Every registered intent tool already carries exactly the FDC3 vocabulary in its binding:
`{ type: 'intent', intent, contextType }`. `ToolCatalog` projects that into MCP's
"tools by name" surface. **An FDC3 surface is a second projection of the same data**, not a
second system — `findIntent` is a registry query over `binding.intent`, and `raiseIntent`
is the same resolve → validate → dispatch pipeline with a different front door.

That is the whole design. If this plan needs a new dispatcher, a second bus seat, or a
second registry, something has gone wrong.

### Assembly layout: the FDC3 dialect is its own library

The projection above is not just a code-organisation preference — it is what keeps the
standing "the .NET side never speaks FDC3" rule structurally true rather than merely
intended. The FDC3 vocabulary lives in one assembly that the neutral core does not
reference, so no amount of later drift can leak it into the container-facing path.

That separation already exists in the .NET tree: `Platform.Core` holds the genuinely neutral
platform machinery (bus, protocol, registry, launch directory, dispatcher, provider
resolution), and `Mcp.Core` holds the MCP-shaped projections (`ToolCatalog`, resource-template
catalog, task store, interaction gate). The FDC3 library wants the first and none of the
second — and a library named `Fdc3.*` taking a dependency on one named `McpBridge.*` is
exactly the smell that split removed.

```mermaid
graph TB
    HOST["Platform.Server (host)<br/>one process · one bus seat · composition root"]

    subgraph neutral["Platform.Core — protocol-neutral, no FDC3, no MCP"]
        N1["Bus · Protocol · Envelope"]
        N2["CapabilityRegistry · LaunchDirectory"]
        N3["IInvocationDispatcher<br/>(Direct / KernelIngress)"]
        N4["ProviderResolver<br/>targeting · ambiguity · schema validation"]
        N5["ResourceCoordinator · SamplingCoordinator<br/>(channel demand · app→bridge legs)"]
    end

    MCPLIB["Mcp.Core<br/>ToolCatalog · ResourceTemplateCatalog ·<br/>TaskStore · InteractionGate"]
    FDC3LIB["Fdc3.Core (NEW)<br/>IntentCatalog · DACP frames ·<br/>error mapping · session registry"]

    HOST --> MCPLIB
    HOST --> FDC3LIB
    MCPLIB --> neutral
    FDC3LIB --> neutral
    FDC3LIB -. "never references" .-> MCPLIB
```

`ProviderResolver` is the one genuine extraction: targeting, ambiguity policy and schema
validation lived inside `ToolCatalog`, and both projections need them. `IProviderResolver`
now owns them (ARCHITECTURE "The routing rules are a seam of their own") and lives in the
neutral half. That is what makes the FDC3 surface a thin dialect adapter rather than a
reimplementation: batch 1 adds a front door onto machinery that already exists.

```mermaid
graph TB
    subgraph outside["Outside the container"]
        AGENT["MCP client<br/>(Claude, agent)"]
        EXT["External FDC3 app<br/>(other team, other process/host)"]
    end

    subgraph bridge["Platform.Server — one host, one bus seat"]
        MCP["MCP surface<br/>(streamable HTTP /mcp)"]
        FDC3["FDC3 surface (NEW)<br/>(WebSocket /fdc3)"]
        CAT["ToolCatalog — Mcp.Core<br/>(MCP projection)"]
        ICAT["IntentCatalog (NEW) — Fdc3.Core<br/>(FDC3 projection)"]
        subgraph core["Platform.Core — shared, protocol-neutral"]
            RES["resolve + validate + target<br/>(shared policy)"]
            REG[("CapabilityRegistry<br/>+ LaunchDirectory")]
            DISP["IInvocationDispatcher"]
        end
    end

    subgraph container["OpenFin container"]
        K["Kernel<br/>(registration authority,<br/>ingress gate, interop broker)"]
        R["Interop Router<br/>(delivery, launch-on-intent)"]
        APPS["fx-trader · fx-sales · gallery"]
    end

    AGENT -->|tools/call| MCP --> CAT --> RES
    EXT -->|raiseIntent| FDC3 --> ICAT --> RES
    RES --> REG
    RES --> DISP
    DISP -->|kernel.ingress| K --> R -->|native fdc3 raise| APPS
    APPS -.->|capabilities.register| K -.-> DISP
```

## Protocol decision

Three candidates for what goes over the socket:

| Option | What it is | Verdict |
| --- | --- | --- |
| **A. FDC3 Desktop Agent Bridging profile** | The FDC3-standard shape for joining *separate desktop agents* so intents cross between them. Message envelopes carry `meta.requestUuid`, `meta.source`, `payload`, and the intent request/response pairs we need are already specified. | **Recommended.** It is the standard written for precisely this problem, and adopting its message shapes costs us little even though we implement only a subset. |
| **B. FDC3 Web Connection Protocol + DACP** | How a *web app* connects to a desktop agent (`postMessage`-oriented). | Wrong axis — designed for an app reaching its own local agent, not for crossing a process/host boundary. |
| **C. Bespoke JSON-RPC** | Invent our own. | Cheapest to build, worst to adopt. The repo already chose the portable standard over the proprietary one for resources (PrivateChannels over OpenFin Channels); the same instinct applies. |

**Recommendation: implement a documented *profile* of Option A — the intent subset.** Be
explicit in the docs about what we implement and what we don't, exactly as
`docs/SPEC-COVERAGE.md` does for MCP. A `docs/FDC3-COVERAGE.md` is part of the deliverable.

### The message set (verified against the spec, 2026-07-26)

Every message is `{ type, payload, meta }`. `meta` carries `requestUuid` (source-generated),
`responseUuid` (responder-generated), `timestamp` (ISO 8601), `source`
(`AppIdentifier | DesktopAgentIdentifier`) and optional `destination`.

**Connection — note the bridge speaks first:**

| # | Direction | `type` | Notable payload |
| --- | --- | --- | --- |
| 1 | bridge → agent | `hello` | `desktopAgentBridgeVersion`, `supportedFDC3Versions`, `authRequired`, optional `authToken` |
| 2 | agent → bridge | `handshake` | `authToken`, `implementationMetadata`, **`requestedName`**, `channelsState` |
| 3 | bridge → agent | `authenticationFailed` | `message` (on failure) |
| 4 | bridge → **all** agents | `connectedAgentsUpdate` | `addAgent` / `removeAgent`, `allAgents`, `channelsState` |

**Intents:** `findIntentRequest`/`findIntentResponse`,
`findIntentsByContextRequest`/`findIntentsByContextResponse`,
`raiseIntentRequest` → `raiseIntentResponse` (payload `intentResolution`) →
`raiseIntentResultResponse` (payload `intentResult`).

**Modelling note from the vendored schemas** (`spec/fdc3/v2.2.3/packages/fdc3-schema/schemas/bridging/`):
each message exists in **six variants** — `…AgentRequest`, `…BridgeRequest`,
`…AgentResponse`, `…BridgeResponse`, `…AgentErrorResponse`, `…BridgeErrorResponse` — because
direction (agent→bridge vs bridge→agent) and success/error are modelled separately, while the
`type` string stays the same (`raiseIntentRequest` is the `const` in
`api/raiseIntentRequest.schema.json`). Our C# types should mirror that split rather than
collapsing it, and should be generated or validated from these schemas rather than
transcribed. The targeting rule is likewise verifiable from the schema, not just the prose:
`raiseIntentAgentRequest` declares `"required": ["intent", "context", "app"]`.

Three corrections this verification forced, all of which change the design:

1. **The bridge sends `hello` first**, and the agent replies `handshake` with a
   *`requestedName`* the bridge may override. Our connection state machine had the client
   opening — it doesn't.
2. **`raiseIntentRequest` MUST always carry an `app: AppIdentifier`.** Bridged raises are
   always pre-targeted; resolution happens in the *originating* agent before anything crosses
   the bridge. The bridge never resolves ambiguity — which settles an open question below
   rather than leaving it to us.
3. **`connectedAgentsUpdate` is broadcast to every connected agent** on join and leave. Agent
   arrival/departure is not a private fact between one socket and the bridge; it is a
   fan-out obligation the lifecycle must honour.

The two-phase raise I described is correct and is FDC3's own shape: `raiseIntentResponse`
carries the `IntentResolution` (who took it), then `raiseIntentResultResponse` carries the
`IntentResult`. `IntentResult` is `Context | Channel | void` — we support `Context` and
`void` in scope, and must answer a `Channel` result honestly as unsupported.

### Two roles in one process

The spec's Bridge is a standalone hub that Desktop Agents connect *to*. Our process would
play **both** roles: the Bridge (hosting the socket, assigning names, collating, broadcasting
`connectedAgentsUpdate`) and one connected Desktop Agent (the OpenFin container, whose apps
come from `CapabilityRegistry`). That is a deliberate co-hosting choice and must be stated
plainly in the docs, because a reader who knows the spec will expect them separate.

### Transport: same desktop, loopback — fully conformant

"Outside the container" means **other processes on the same desktop**, not other machines, so
the spec's transport model fits our requirement exactly with no deviation:

- The websocket **MUST** be bound to the loopback adapter `127.0.0.1`, "ensuring that the
  websocket is not exposed to wider networks". No TLS story, no network exposure, no firewall
  surface.
- Bridges **SHOULD** bind within the recommended port range **4475–4575**; a *range* rather
  than a fixed port exists so port clashes with other services resolve automatically.
- Agents **discover the bridge by scanning**: connect to the first port in the range, and on
  failure move to the next. Exhausting the range means waiting a **minimum of 5 seconds**
  before retrying.

Loopback is not, however, an authorisation boundary: *any* local process can reach the
socket. That is precisely why the spec provides optional JWT authentication (`sub` = UUID of
the signing key pair, `iat` = ISO 8601 timestamp), and why the agent verifying the *bridge's*
token in `hello` is "optional but recommended". Our threat model is a hostile or buggy local
process, not a remote attacker — which still argues for auth being on by default rather than
a dev-mode afterthought.

### The real fork: do we HOST the bridge, or JOIN one?

Bridging is a **star topology with a single bridge per desktop**. That makes "we host the
websocket server" an assumption worth stating rather than assuming, because a desktop may
already have a bridge running — another vendor's, or a second instance of ours.

Two postures, and this decision comes before batch 1:

- **Host** — we bind a port in the range and other agents connect to us. Simplest, and it is
  what this plan has assumed throughout. Risk: if another bridge is already running, the
  desktop now has two stars and agents connect to whichever they find first, which is a
  coin-toss determined by port order.
- **Join if present, host otherwise** — on startup, scan the range; if a bridge answers,
  connect to it as an ordinary Desktop Agent representing the container, and only bind our
  own if none exists. This is the better-citizen posture and matches the spec's topology,
  at the cost of the container agent needing both roles implemented.

Either way the container-facing side is unchanged; what differs is whether `Fdc3.Core`
implements the bridge role, the agent role, or both. Recommendation: **build the agent role
first** — it is required in both postures, it is the smaller surface, and it makes "join if
present" a configuration choice rather than a rewrite.

## Sequence: discovery and a raise from outside

What to notice: the external client never learns our tool vocabulary, never sees an
envelope, and never knows whether the target app was already running.

```mermaid
sequenceDiagram
    autonumber
    participant E as External FDC3 app
    participant W as /fdc3 WebSocket (NEW)
    participant I as IntentCatalog (NEW)
    participant D as IInvocationDispatcher
    participant K as Kernel
    participant R as Interop Router
    participant A as fx-trader

    E->>W: connectRequest { appId, token }
    W-->>E: connectResponse { agentId, profile, heartbeatMs }

    E->>W: findIntent { intent: "CreateFxOrder", context: "fdc3.fx.order" }
    W->>I: query registry by binding.intent + contextType
    I-->>W: AppIntent { intent, apps: [fx-trader (running), fx-sales (launchable)] }
    W-->>E: findIntentResponse

    E->>W: raiseIntent { intent, context, app: { appId: "fx-trader" } }
    W->>I: resolve target + validate context against registered inputSchema
    Note over I: validation is OURS and stays ours —<br/>FDC3 contexts are loosely typed, our registry is not
    I->>D: ResolvedInvocation { binding, arguments, target, timeout }
    D->>K: kernel.ingress
    K->>R: router.route
    R->>A: native fdc3.raiseIntent (in-container)
    W-->>E: raiseIntentResponse { source: fx-trader/instance }
    A-->>R: handler result
    R-->>K: response
    K-->>D: response
    D-->>W: JsonElement result
    W-->>E: raiseIntentResultResponse { context }
```

## Sequence: the target isn't running

Launch-on-intent already exists and comes along for free — which is a good argument for
this front end sitting on the existing seams rather than beside them.

```mermaid
sequenceDiagram
    autonumber
    participant E as External FDC3 app
    participant W as /fdc3 WebSocket
    participant D as IInvocationDispatcher
    participant K as Kernel
    participant R as Interop Router
    participant A as fx-sales (not running)

    E->>W: raiseIntent { intent, context, app: { appId: "fx-sales" } }
    Note over W: fx-sales is LATENT — a LaunchDirectory<br/>candidate, no live instance
    W->>D: ResolvedInvocation { TargetInstanceId = null }
    D->>K: kernel.ingress
    K->>R: router.route
    R->>A: launch (OpenFinWindowLauncher)
    A-->>K: capabilities.register (attested: interop-router/fx-sales)
    R->>A: raise once the live registration lands
    W--)E: intentProgress "launching fx-sales" (optional)
    A-->>R: result
    R-->>D: response
    D-->>W: result
    W-->>E: raiseIntentResultResponse
```

## Addressing: three levels onto a two-level registry

FDC3 bridging extends `AppIdentifier` with a `desktopAgent` field, and that third level has
no counterpart in `CapabilityRegistry` (which keys `appId` + `instanceId`). Rather than
widen the registry — which would push remote concerns into the neutral core — the FDC3
library owns the mapping and presents **qualified identities** outward:

| Direction | Outward (FDC3 clients see) | Inward (registry/dispatcher see) |
| --- | --- | --- |
| Container app | `{ desktopAgent: "openfin-container", appId: "fx-trader", instanceId }` | `fx-trader` / `instanceId` (unchanged) |
| Remote app (phase 2) | `{ desktopAgent: "acme", appId: "blotter", instanceId }` | `ext:acme/blotter` under the **bridge's** instanceId |

Two rules make this safe, and both are the outward restatement of what Stage 4C-2 settled
for the container:

1. **The agent name is assigned by the bridge at connect, never self-asserted.** A client
   proposes; the bridge validates against its configured roster and decides. Two agents
   cannot hold the same name — a second claimant is refused, not silently merged (see the
   reconnect case below, which is the one place that gets subtle).
2. **Remote identities are namespaced and can never collide with container appIds.** A
   remote agent cannot register, target, impersonate or unregister `fx-trader`. The
   namespace prefix is structural, applied at the boundary, not something a client supplies.

## Connection lifecycle

An agent connection is a state machine, and treating it as one is what makes drain,
reconnect and mid-flight failure tractable instead of ad hoc. Each state has explicit
entry/exit obligations for the agent's app population and its in-flight requests.

```mermaid
stateDiagram-v2
    [*] --> Connecting: socket accepted →<br/>bridge sends `hello`
    Connecting --> Authenticating: agent sends `handshake`<br/>{ authToken, requestedName, implementationMetadata }
    Connecting --> Rejected: timeout / malformed
    Authenticating --> Rejected: `authenticationFailed`<br/>(bad token · unknown agent · duplicate name)
    Authenticating --> Active: bridge ASSIGNS name →<br/>`connectedAgentsUpdate` { addAgent } to ALL agents

    Active --> Active: findIntent · raiseIntent · heartbeat
    Active --> Degraded: missed heartbeats / send queue high-water
    Degraded --> Active: recovered
    Degraded --> Draining: grace elapsed

    Active --> Draining: graceful close (either side) · host shutdown
    Draining --> Closed: in-flight settled or budget elapsed
    Active --> Closed: socket error · half-open detected · limit breach
    Degraded --> Closed: socket error

    Rejected --> [*]
    Closed --> [*]: `connectedAgentsUpdate` { removeAgent } to ALL agents,<br/>evict app population, fail in-flight, release deferrals
```

**The obligations that matter:**

- **Entering `Closed` is bulk eviction.** Every app that agent fronted leaves discovery
  atomically, and every in-flight request *targeting* those apps fails immediately with a
  mapped FDC3 error. Nothing may be left to a timeout — this is the same lesson Stage 4C-1
  encoded in-container: a real liveness signal beats waiting out a deadline, and a closed
  socket is a genuinely strong signal.
- **`Draining` exists so shutdown is not a failure event.** Stop accepting new requests,
  let in-flight ones settle within a bounded budget, then close. Host shutdown drains every
  agent concurrently.
- **`Degraded` separates "slow" from "gone".** Missed heartbeats or a backed-up send queue
  should not instantly kill a working agent — but they must be bounded, which is the same
  grace-timer judgement 4C-1 made for `window-not-responding`, and the same reasoning
  applies: flapping a whole agent's app population in and out of discovery is worse than
  being a few seconds late.
- **Reconnect is not resumption.** A returning agent gets a fresh session and re-declares
  its apps; the bridge does not attempt to reattach in-flight work across sockets. If the
  same agent name reconnects while the old session is still `Active`, the *old* session is
  the stale one only if it fails liveness — otherwise the newcomer is refused. Getting this
  backwards is how a hostile client evicts a healthy peer.

## Discovery model: declared populations, not scatter-gather

Because the requirement is **bidirectional**, the obvious scatter-gather design is the wrong
default. A container app raising an intent must find remote handlers through the *registry*
— that is the repo's standing "live registration stays authoritative" rule, and the kernel
and router already resolve providers that way. If inward discovery needed a live fan-out to
every connected agent, the container's hot path would inherit every remote agent's latency.

**So the primary model is declared populations.** At connect, and by delta thereafter, an
agent declares the apps it fronts and the intents they handle (with schemas — see below).
The bridge registers them, namespaced, into the same `CapabilityRegistry` every container
app uses. Both directions then become plain registry lookups:

- **Inside → out**: a container app raises; kernel/router resolve the provider from the
  registry and find a remote app whose provider seat is the bridge; the bridge routes to the
  owning socket.
- **Outside → in**: an agent raises; the FDC3 library resolves from the same registry and
  dispatches through `IInvocationDispatcher` exactly as MCP does.

One registry, one resolution policy, one liveness model, both directions. It also means a
disconnecting agent's apps leave discovery through the *existing* eviction path.

Live fan-out is kept as a **supplementary** mechanism, not the hot path — for agents that
decline to pre-declare, and for FDC3 semantics that genuinely require asking. Where it is
used, the failure mode to design against is one slow agent stalling discovery for everyone.

```mermaid
sequenceDiagram
    autonumber
    participant E as Asking agent
    participant W as /fdc3 (bridge)
    participant REG as Registry (container apps)
    participant A1 as Agent acme
    participant A2 as Agent zenith (slow)

    E->>W: findIntent { intent, context }
    par local
        W->>REG: query binding.intent + contextType
        REG-->>W: fx-trader (running), fx-sales (launchable)
    and remote fan-out
        W->>A1: findIntent (per-agent deadline)
        W->>A2: findIntent (per-agent deadline)
        A1-->>W: 2 apps
        Note over A2: no answer within budget
    end
    W-->>E: findIntentResponse { apps: container + acme,<br/>partial: ["zenith: timeout"] }
```

**Design commitments:** a per-agent deadline strictly shorter than the caller's; results
collated as they arrive rather than awaited as a batch; a **partial-result disclosure** in
the response so a caller can tell "no apps" from "we could not ask everyone"; and a slow
agent's failure recorded against *that agent's* health, feeding the `Degraded` transition
above. Discovery is never blocked on the slowest peer.

## Limits, backpressure and isolation

Per-agent bulkheads, enforced at the boundary and surfaced in `connectResponse` so a
well-behaved client can self-regulate:

| Control | Purpose | Failure mode when breached |
| --- | --- | --- |
| Max frame bytes | Memory safety (the dev hub already sets 1 MiB — reuse the precedent) | Error frame; repeated → close |
| Max in-flight requests per agent | One agent cannot monopolise dispatch | Reject with a retryable FDC3 error |
| Outbound queue depth per socket | Slow consumers cannot grow the heap | `Degraded` → close if sustained |
| Requests/sec per agent | Blunt abuse control | Reject with retryable error |
| Per-agent request deadline | Bounded work per peer | Mapped timeout error |
| Duplicate `requestUuid` | Idempotency; replay defence | Reject; do not double-dispatch |
| Hop count / route history | **Loop protection** — bidirectional routing makes cycles reachable (container → agent A → container → …) | Reject with a mapped delivery error |

**Deadline layering extends the existing discipline outward, and the spec supplies the
anchors.** The repo already keeps a strict hierarchy (caller > kernel > router > app) so the
most specific error wins the race back. External agents prepend one more hop: **agent >
bridge > kernel > router > app**, with the bridge's budget strictly inside the agent's.

Verified spec guidance to build against rather than invent: a **recommended maximum 1500ms**
for a Desktop Agent to respond to the bridge, a **recommended maximum 3000ms** for an agent
awaiting a bridge response, and a **minimum 5 second wait** before a connection retry. Our
in-container chain must therefore fit inside the 1500ms budget when the container is the
responding agent — which is a real constraint on launch-on-intent, where launching a cold
app can exceed it. That case needs an explicit answer (likely: respond within budget and
carry the slow part on the two-phase result message) rather than being discovered in
production.

Sends are serialized per socket under a lock — `WebSocketHubHandler` already establishes
that pattern, and interleaved frames on a multiplexed connection would be a correctness bug,
not a performance one.

## Error mapping is a first-class deliverable

FDC3 clients branch on FDC3 error strings, not ours. The translation table is part of the
work, not an afterthought:

Enum members below are **verified against the FDC3 error reference (2026-07-26)**. My first
draft used `UserCancelled` (real name: `UserCancelledResolution`), reached for
`IntentDeliveryFailed` as a catch-all where more precise members exist, and ignored the
`AgentError` and `BridgingError` enums entirely.

| Our taxonomy | FDC3 error | Why this member |
| --- | --- | --- |
| `NO_HANDLER` | `ResolveError.NoAppsFound` | nothing registered for the intent |
| `NO_HANDLER`, target named but gone | `ResolveError.TargetAppUnavailable` / `TargetInstanceUnavailable` | distinguishes "no such app" from "that instance is gone" |
| `VALIDATION_FAILED` | `ResolveError.MalformedContext` | the precise member — our schema rejection *is* a malformed context |
| `TIMEOUT` (in-container hop) | `ResolveError.IntentDeliveryFailed` | delivery began and did not complete |
| `TIMEOUT` (waiting on a peer agent) | `BridgingError.ResponseToBridgeTimedOut` | the spec's own member for exactly this |
| `UNAUTHORIZED` | **open — see below** | bridging has no "refused by policy" member |
| `HANDLER_ERROR` | `ResultError.IntentHandlerRejected` | the handler ran and threw |
| no result returned | `ResultError.NoResultReturned` | distinct from a rejection |
| agent vanished mid-flight | `BridgingError.AgentDisconnected` | the bulk-eviction path's outward face |
| unparseable frame | `BridgingError.MalformedMessage` | protocol-level, not intent-level |
| unknown target agent | `ResolveError.DesktopAgentNotFound` | present on `ResolveError` and `OpenError` |

**`AgentError` is the wrong enum for a bridged refusal, and this table used to say otherwise.**
It does exist in v2.2.3 (`spec/fdc3/v2.2.3/website/docs/api/ref/Errors.md:10`) — an earlier
report claiming it had been removed was wrong, because it is absent from the JSON *schemas*
while present in the reference docs. But read what it is scoped to: "the errors that can be
encountered when calling the `getAgent` function to establish connectivity to a Desktop Agent.
Primarily used with web applications." That is a web app connecting to *its own* Desktop
Agent, not one agent's request crossing a bridge to another. Using `AccessDenied` on a bridged
response would be a category error.

So **how a policy refusal is expressed on the bridge is open for batch 2**. Connection-time
refusals already have a home (the `authenticationFailed` message). What has none is a request
refused *after* connection — which is exactly the case attested identity creates. Resolve it
against the vendored schemas before writing the mapping, and record the choice here.

Full enums for reference: `ResolveError` (`NoAppsFound`, `ResolverUnavailable`,
`UserCancelledResolution`, `ResolverTimeout`, `TargetAppUnavailable`,
`TargetInstanceUnavailable`, `IntentDeliveryFailed`, `MalformedContext`,
`DesktopAgentNotFound`, `ApiTimeout`); `ResultError` (`NoResultReturned`,
`IntentHandlerRejected`, `ApiTimeout`); `AgentError` (`AgentNotFound`, `AccessDenied`,
`ErrorOnConnect`, `InvalidFailover`, `ApiTimeout`); `BridgingError`
(`ResponseToBridgeTimedOut`, `AgentDisconnected`, `NotConnectedToBridge`,
`MalformedMessage`).

## Staying idiomatic to FDC3

A reader who knows FDC3 should recognise everything and learn nothing new. Concretely:

- **Use the spec's type names verbatim** in `Fdc3.Core` — `AppIdentifier`, `AppIntent`,
  `IntentMetadata`, `AppMetadata`, `IntentResolution`, `IntentResult`, `Context`,
  `ResolveError`, `ResultError`. No parallel vocabulary, no "our version of AppIntent".
- **Two-phase raise is FDC3's own shape**, not our invention: `raiseIntent` yields an
  `IntentResolution` naming the handler, and the payload arrives via `getResult()`. Our
  request/response correlation already supports answering twice on one `requestUuid`.
- **Bridging message envelopes** carry `meta.requestUuid`, `meta.timestamp`, `meta.source`
  and `payload`, with responses collated using the spec's `meta.sources` / `meta.errorSources`
  — which is exactly the partial-result disclosure the fan-out section above needs. Use those
  fields rather than inventing a `partial` field.
- **The bridge stamping `meta.source.desktopAgent` is spec-mandated**, not a policy we
  invented: the bridging spec makes the bridge responsible for assigning and stamping agent
  names precisely so a connected agent cannot impersonate another. Our "assigned at connect,
  never self-asserted" rule is simply conformance.
- **`AppIdentifier.desktopAgent`** is the standard third addressing level (FDC3 2.1+), so the
  qualified identities above are ordinary FDC3, not a local extension.
- **Intent results are `Context` only in phase 1.** FDC3 also allows a `Channel`
  (`PrivateChannel`) result; that is deliberately out of scope alongside channels generally,
  and `docs/FDC3-COVERAGE.md` must say so rather than leaving a client to discover it.
- **Honour `findIntentsByContext` and `raiseIntentForContext`** — context-first discovery is
  how a lot of real FDC3 code is written, and both are cheap given the same projection.

## Staying idiomatic to .NET

The repo's existing prod-like .NET discipline (CLAUDE.md) applies unchanged: dispose
everything ownable, named delegates on events we don't own, interfaces at behavioural seams
with concretes only at the composition root, options with `ValidateOnStart`. On top of that,
this component's shape calls for:

- **`System.Threading.Channels` (bounded)** for each connection's outbound queue — the
  idiomatic backpressure primitive, and `BoundedChannelFullMode` makes the slow-consumer
  policy an explicit, reviewable decision rather than an emergent one.
- **`BackgroundService` / `IHostedService`** for the agent session manager, with
  `IHostApplicationLifetime` driving `Draining` on shutdown so the state machine above is
  wired to the host's real lifecycle rather than a bespoke one.
- **`CancellationTokenSource.CreateLinkedTokenSource` + `CancelAfter`** to express the
  deadline hierarchy — the pattern `ToolCatalog` already uses for the task approval window,
  so the outward hop composes with the existing chain instead of competing with it.
- **`TimeProvider` injection** everywhere time is read. `CapabilityRegistry` already takes
  one, and it is what makes heartbeat, grace, drain and deadline behaviour testable
  deterministically via `FakeTimeProvider` instead of `Task.Delay` in tests.
- **`System.Text.Json` source-generated contexts** for the frame codec (allocation and
  trimming), alongside the existing `PlatformJson.Options` conventions.
- **`System.Diagnostics.Metrics` + `ActivitySource`** — per-agent counters (connections,
  in-flight, rejects by reason) and histograms (raise latency, collation latency), and a
  trace spanning agent → bridge → kernel → router → app. With a multi-hop deadline chain,
  "which hop spent the budget" is the first question anyone asks in production.
- **`IAsyncDisposable` sessions**, `ConcurrentDictionary` for the session registry, and
  immutable snapshots for discovery reads so a fan-out never holds a lock across an await.
- **Health/readiness**: extend `/readyz` with connected-agent count and per-agent state, so
  the existing operational surface covers the new subsystem too.

## Testing strategy

Production quality means the failure paths are the tested ones. Layered, all xunit (repo
standard), all deterministic:

**Unit** — frame codec round-trips and malformed input; the connection state machine
(every transition, including illegal ones); collation with mixed fast/slow/failing agents;
identity qualification and namespace collision attempts; the FDC3 error mapping table;
deadline arithmetic.

**In-process integration** — `WebApplicationFactory`/`TestServer` with its real
`WebSocketClient`, driving several fake agents against a real host. The scenarios that
matter are the nasty ones: agent disconnects mid-raise (caller must fail fast, not hang);
agent never answers discovery (partial results, caller unblocked); duplicate agent name;
duplicate `requestUuid`; oversized frame; slow consumer hitting the queue bound; half-open
socket detected by heartbeat; host shutdown drains in-flight work; **one hostile agent while
a second healthy agent is unaffected** — the isolation claim, asserted rather than assumed.

**Time-dependent behaviour** uses `FakeTimeProvider`, never wall-clock sleeps, so heartbeat,
grace, drain and timeout tests are fast and non-flaky.

**A TypeScript reference agent** doubles as the conformance check and a demo asset: the repo
already runs vitest, and an independent implementation is what proves the wire is genuinely
FDC3-shaped rather than accidentally C#-shaped. It also gives the house wire-discipline rule
(shapes mirrored TS + C# with golden-JSON tests) something real to bite on for this protocol.

**Live e2e stays the orchestrator's job** per CLAUDE.md: real external agents against real
container apps, in both topologies.

## Trust: an external agent is an unattested plane

Stage 4C made in-container identity a **container-attested fact**: the OpenFin IAB stamps
`(uuid, name)` on every message, the kernel refuses a registration whose claimed `appId` the
container contradicts, and lifecycle events evict by that identity. **None of that reaches
across a WebSocket.** An external client has no container identity, and the honest posture
is to say so loudly rather than paper over it:

- External agents authenticate at `connectRequest` (shared secret / mTLS / token — decision
  below), and the bridge assigns the identity. A client **never** picks its own `appId`.
- External identities are **namespaced** (e.g. `ext:acme-blotter`) so an external client can
  never collide with, impersonate, or unregister a container app. This is the outward
  counterpart of 4C-2's rule, and the same helper's spirit applies: identity comes from the
  plane, not from the claim.
- The socket itself is the liveness authority. A closed TCP connection is a *stronger*
  signal than a heartbeat — it is the outside-the-container analogue of 4C-1's
  "container lifecycle beats heartbeats". Half-open sockets still need a heartbeat/TTL
  backstop, exactly as lifecycle liveness kept one.

## Standing rules this touches

- **"The satellite never speaks FDC3" — holds, unamended.** The rule is *directional*, and
  reading its full wording makes that plain: "the satellite stays outside the interop fabric
  — the kernel/router bridges native interop to the API-key ingress; the .NET side never
  speaks FDC3" (ARCHITECTURE Design feedback #1(d)). What it forbids is the **satellite
  joining the container's interop fabric** as a participant, so that the kernel/router stays
  the only translator on the container-facing edge. This plan does not touch that edge at
  all: inward it is still `kernel.ingress` → router → app, still our envelopes, still the
  kernel doing the FDC3 translation.
  An FDC3 dialect spoken *outward*, to clients that were never in the fabric, is a different
  boundary. The structural guarantee is that it lives in **its own library** (below), so the
  neutral core and the container-facing path never acquire FDC3 vocabulary — the rule is
  enforced by the assembly graph, not by discipline. Docs should state the rule's
  directionality explicitly, since the short form ("never speaks FDC3") reads as absolute to
  an MCP-only audience.
- **Validation, error taxonomy and result conventions stay ours.** An inbound FDC3 context
  is validated against the registered `inputSchema` before anything is raised, identically
  to an MCP `tools/call`. FDC3's loose typing does not get to weaken the guarantee the
  platform makes to app teams.
- **Live registration stays authoritative.** `findIntent` answers from the registry, with
  LaunchDirectory entries marked as latent — never the static directory alone.

## The other direction: container app → external app

In scope from the start, and with the declared-population model it needs no new routing
topology — only a provider seat. Remote apps register under the **bridge's own instanceId**,
so the router delivers to the bridge's existing bus seat and the bridge fans out to the
owning socket:

```mermaid
sequenceDiagram
    autonumber
    participant A as fx-trader (in container)
    participant K as Kernel
    participant R as Interop Router
    participant D as Bridge (bus seat)
    participant W as /fdc3 WebSocket
    participant E as External FDC3 app

    E->>W: addIntentListener { intent, contextSchema, resultSchema }
    W->>D: register capabilities AS ext:acme-blotter,<br/>under the BRIDGE's instanceId
    D->>K: capabilities.register (satellite path)
    Note over K: ext app is now a normal provider<br/>in the registry — nothing else changes
    A->>K: raiseIntent ViewAnalysis
    K->>R: router.route → provider is ext:acme-blotter
    R->>D: deliver to the bridge's bus seat
    D->>W: route to the owning socket
    W->>E: intentRequest
    E-->>W: intentResult
    W-->>D: result → back along both correlations
    D-->>R: result
    R-->>K: result
    K-->>A: result
```

The one genuinely new thing is that delivery must reach a socket rather than a bus peer —
solved by the provider-seat trick above. No new delivery topology, no change to the kernel
or router, and the container-facing edge still sees only our envelopes.

**Validation needs no departure from vanilla FDC3** — an earlier draft of this plan proposed
requiring remote handlers to supply bespoke JSON Schemas, and that was unnecessary. FDC3 apps
declare `intent` + *context type* pairs (`interop.intents.listensFor`,
[api/spec.md:130](../../spec/fdc3/v2.2.3/website/docs/api/spec.md)), and the standard already
publishes schemas for the standard context types — 29 of them, vendored at
`spec/fdc3/v2.2.3/packages/fdc3-context/schemas/context/`. So a remote agent declares the
FDC3 way and we validate against the standard's own schemas; an unrecognised context type
degrades to the base `context.schema.json`, which still requires `type`. An agent that wants
stricter checking may supply a schema, but nobody has to.

This is also what the spec asks for rather than a liberty we take: a compliant Desktop Agent
SHOULD *"enforce compliance with the expected behavior of intents (where Intents specify a
contract that is enforceable by schema, for example, return object types) and return an error
if the interface is not met"* (ibid, line 135). Errors travel the other way through the same
mapping table, inverted: an FDC3 `ResultError` from a remote handler becomes our structured
taxonomy before a container app ever sees it.

**Decided (Dene, 2026-07-26): the FDC3 bridge does not extend the MCP surface.** Because
`ToolCatalog` projects the same registry, a remote app's intent handlers would otherwise
become MCP-callable for free — an agent invoking an external desk with no further work. That
is out of scope for this demo, so registry entries carry provenance and `ToolCatalog` excludes
remote-backed providers. The gate belongs in the **projection**, not the registry: one source
of truth about who can handle what, and each front end decides what it is willing to show.

## Proposed shape of the work

**Batch −1 — vendor the spec and land the rule.** `spec/fdc3/<version>/` plus the CLAUDE.md
spec-fidelity rule (see "Vendoring the spec"). Cheap, and everything after it depends on
having a citable source rather than recollection.

**Batch 0 — the seam, before any FDC3 exists.** `Platform.Core` (neutral machinery) and
`Mcp.Core` (the MCP projection), with `ProviderResolver` — targeting, ambiguity, schema
validation — extracted out of `ToolCatalog` into the neutral half. A pure refactor with zero
behaviour change, the xunit suites split to match, and `Platform.Core.Tests` unable to see
`Mcp.Core` as the standing proof that the neutral half stands alone. Doing this before any
FDC3 code means batch 1 has somewhere honest to stand rather than retrofitting a seam around
a shipped surface.

**Batch 1 — the read side.** `Fdc3.Core` with `IntentCatalog` (FDC3 projection over the
registry: `findIntent`, `findIntentsByContext`), the `/fdc3` WebSocket endpoint and frame
codec, `connectRequest`/`connectResponse` with authentication and namespaced identity,
heartbeat/TTL, socket-close teardown. No raising yet. Wire shapes mirrored TS+C# per house
rules; a scripted external client is the test harness.

**Batch 2 — outside → in.** `raiseIntent` from a connected agent: resolution, context
validation against the registered schema, dispatch through `IInvocationDispatcher`,
two-phase resolution/result answers, the FDC3 error mapping table, launch-on-intent and its
progress narration. Verified live in BOTH topologies against real container apps.

**Batch 3 — inside → out.** The provider seat: remote apps as registry providers, reverse
delivery from the router to the owning socket, the inverted error mapping, loop protection.
At the end of this batch the two directions are one pipeline, which is the point of having
designed them together.

**Batch 4 — production hardening as its own pass.** Metrics and tracing across the hop
chain, the isolation/chaos suite (hostile agent alongside healthy agent, slow consumer,
half-open sockets, drain under load), `/readyz` surface, and the limits made operationally
tunable. Deliberately a named batch rather than "as we go": the per-batch work already
carries its own error handling and tests, but *cross-agent* robustness can only be proven
once several agents and both directions exist.

Docs ship inside each batch per house rules. `docs/FDC3-COVERAGE.md` (the FDC3 analogue of
SPEC-COVERAGE) starts in batch 1 and grows with each one; the ARCHITECTURE note recording
the rule's directionality and the external-identity posture lands with batch 1, since that
is where the boundary is first drawn.

**Phasing is fine; the design is not phased.** Identity/addressing, the connection lifecycle
and the bidirectional symmetry are settled up front above because they cannot be retrofitted
— a namespacing scheme or a provider-seat model chosen after a surface has shipped is a
breaking change to every connected agent. Delivery order is flexible; those three are not.

## Vendoring the spec, and the rule that goes with it

Drafting this document produced a concrete lesson: writing FDC3 from memory got the envelope
shape, the two-phase raise, the collation fields and the bridge's anti-spoofing role right —
and got the **handshake message names, an error enum member, the targeting requirement, the
transport constraint, the specified timeouts and the experimental status** wrong or missing.
Every one of those would have become code.

So, as a prerequisite to batch 1:

- **Vendor the spec into the repo** — `spec/fdc3/<version>/` holding the bridging spec pages,
  the message-schema JSON, and the error/type references, each with the source URL and the
  date retrieved. The published JSON schemas are the highest-value artifact: they can be
  diffed, and ideally used to *generate* or *validate* the C# frame types rather than being
  transcribed by hand.
- **Add a house rule to CLAUDE.md**, alongside the existing wire-discipline and
  MCP-spec-status rules:

  > **Spec fidelity: compare verbatim, never from memory.** Any claim about FDC3 (or MCP)
  > wire shapes, message names, enum members, field names or timeouts must be checked against
  > the vendored spec in `spec/`, quoting it, before it is written into code, tests or docs.
  > If it is not in `spec/`, vendor it first. "I recall the field is called X" is not a
  > source. This applies to agents and to the orchestrator equally, and reviewers should
  > treat an unsourced protocol claim as a finding.

- **Make conformance testable, not asserted.** Golden-JSON fixtures taken from the vendored
  schemas, exercised from both the C# codec and the TypeScript reference agent, so drift
  between our types and the spec fails a test rather than surviving into a live run.
- **Pin the version.** Bridging is experimental and may break between FDC3 versions, so the
  vendored copy records exactly which version we implement, and `docs/FDC3-COVERAGE.md`
  states it — the same discipline the repo already applies to "one MCP revision at a time".

## Decisions taken (Dene, 2026-07-26)

Recorded here so the questions below are only the ones still live; TASKS.md Stage 5 carries
the same list next to the batches.

- **The FDC3 bridge does not extend the MCP surface** — remote-backed providers are excluded
  in the projection (above).
- **Schema declaration is FDC3-native** — `intent` + context type, validated against the
  vendored standard context schemas; no bespoke schemas demanded of remote agents (above).
- **One shared server** — `/fdc3` co-hosted on the existing listener; the 4475–4575 scan-range
  deviation is accepted and recorded in `docs/FDC3-COVERAGE.md`.
- **We host the bridge**, rather than joining an existing one.
- **Auth stays dev-open for now**; the JWT seam exists and requiring it is a config switch.
  Production expectations are written down instead of half-built — see
  `docs/PRODUCTION-READINESS.md` (TASKS.md).
- **Each protocol surface becomes its own server library** (`Mcp.Server`, `Fdc3.Server`) with
  the host reduced to composition behind one contract — sequenced *before* the intent work so
  batch 2 is written against the contract rather than moved into it afterwards.

## Open questions for Dene

1. **Ambiguity for a container-originated raise with remote candidates.** Bridged raises are
   settled by the spec — `raiseIntentRequest` MUST carry an `app`, so the bridge never resolves
   and ambiguity is the originating agent's problem. The sub-question is inward: when a
   *container* app raises ambiguously and candidates sit behind several agents, do remote
   candidates join the container's own resolver, or is targeting required there too?
2. **How a post-connection policy refusal is expressed.** `authenticationFailed` covers connect
   time; bridging has no "refused by policy" member, and `AgentError` is scoped to `getAgent`
   connectivity (a web app reaching its own agent), so it is a category error on a bridged
   response. To be decided against the vendored schemas during batch 2 and recorded here.
3. **Declared populations vs live fan-out.** ✅ **RESOLVED (Dene, 2026-07-27): live fan-out.**
   The premise was wrong. Declared populations assumed a way for an agent to declare its apps to
   the bridge, and the inside→out sequence diagram above shows an `addIntentListener` message doing
   exactly that — but **FDC3 bridging v2.2.3 defines no such message**. `addIntentListenerRequest`
   exists only in the *api* schemas (an app talking to its OWN local agent), with no bridging
   variant; the bridging spec's sole discovery mechanism is `findIntent` fan-out, collated by the
   bridge via `meta.sources`/`errorSources`. Registering remote apps into `CapabilityRegistry`
   would therefore have been a non-standard extension, against this plan's own "stay idiomatic to
   FDC3" rule. So batch 3 uses **fan-out**: the container's discovery consults the bridge, which
   asks connected agents (per-agent deadlines inside the caller's, partial results, slow-agent
   health) and collates; a pre-targeted raise is forwarded to the owning socket as a
   `raiseIntentBridgeRequest`. The `addIntentListener` arrow in the inside→out diagram above is
   superseded and should be read as illustrative-but-not-built. A happy consequence: remote apps
   never enter `CapabilityRegistry`, so they never reach the MCP surface — the "FDC3 bridge doesn't
   extend MCP" decision holds structurally, with no exclusion filter needed.
4. **Trust asymmetry, made visible.** Container apps carry container-attested identity (Stage
   4C); remote agents carry only what the connection proves. Should remote-backed capabilities
   be marked as such wherever they surface (`findIntent` results, logs, `/readyz`) so a caller
   can tell the two apart? The MCP surface is already settled — remote apps do not appear there
   at all.
