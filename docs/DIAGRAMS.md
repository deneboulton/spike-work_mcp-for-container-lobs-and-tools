# Architecture diagrams

FLOWS.md answers *"what happens when X is called"* one feature at a time. These answer the
questions a sequence diagram cannot: which component owns which vocabulary, and where one
vocabulary becomes another.

Three diagrams, each checked against the code rather than drawn from memory — the same discipline
as the spec-fidelity rule, since a diagram asserting a call path that does not exist is the same
class of error. Every box names the source that owns it.

1. [The whole system](#diagram-1--the-whole-system-every-process-every-library-every-boundary) —
   processes, libraries, the concern each owns, and which boundary each arrow crosses.
2. [How FDC3 concerns are mapped inside the container](#diagram-2--how-fdc3-concerns-are-mapped-inside-the-container)
   — three vocabularies and the four places one becomes another.
3. [A request through the library internals](#diagram-3--a-request-through-the-library-internals)
   — an MCP `tools/call` and an FDC3 `raiseIntent`, below component level, with the return legs
   and every place validation or error mapping happens.

## Diagram 1 — the whole system: every process, every library, every boundary

The production shape is the **kernel topology** (`--Bridge:Topology=kernel`): the kernel window is
the registration authority and the only entry point for the satellite, the Interop Router owns
delivery, and the .NET host is a satellite behind validated ingress. The app-direct topology
(FLOWS.md, "The two topologies") is the same libraries with the kernel and router windows removed
and `DirectInvocationDispatcher` in place of `KernelIngressDispatcher`; apps cannot tell which one
they are in.

```mermaid
flowchart TB
    subgraph outside["Outside the container's fabric — never a participant in it"]
        mcp["MCP client<br/>(an agent's host)"]
        agent["External FDC3 Desktop Agent<br/>e.g. @demo/fdc3-agent"]
    end

    subgraph host[".NET host — one process, Platform.Server (composition root: Kestrel, Serilog, health, transport choice)"]
        direction TB
        subgraph fronts["Front ends — each an IProtocolSurface (Platform.Hosting); they never see each other"]
            mcpsrv["Mcp.Server<br/>/mcp · SDK-to-wire map · sessions · tasks<br/>elicitation gate · sampling broker · log forwarding"]
            fdc3srv["Fdc3.Server<br/>/fdc3 socket handler · /fdc3/validate<br/>idle sweep · IAgentChannelFactory"]
        end
        subgraph projections["Projections of one registry"]
            mcpcore["Mcp.Core<br/>ToolCatalog · ResourceTemplateCatalog<br/>task store · session log routing"]
            fdc3core["Fdc3.Core<br/>frame codec · AgentSessionRegistry + quotas<br/>schema catalogs · IntentCatalog · IntentRequestRouter<br/>PeerIntentBroker · ResultChannelRegistry · RemoteIntentGateway"]
        end
        core["Platform.Core — protocol-neutral<br/>CapabilityRegistry · LaunchDirectory · ProviderResolver<br/>IInvocationDispatcher · ControlPlane · Resource and Sampling coordinators<br/>BusConnection over IBusTransport · wire records"]
        seat["The bridge's bus seat<br/>LocalHubTransport → the /bus WebSocket hub (dev)<br/>OpenFinTransport → the kernel's bus hub, Channel platform-bus (container)"]
        mcpsrv --> mcpcore --> core
        fdc3srv --> fdc3core --> core
        core --> seat
    end

    subgraph container["OpenFin container — the interop fabric (a dev browser stands in for it)"]
        direction TB
        kernel["Kernel provider window (apps/platform-services)<br/>@platform/kernel: BusHub + PlatformBusPolicy · ControlPlane · KernelRegistry<br/>IngressGate · AppDirectory · LifecycleWatcher · KernelInteropBroker"]
        router["Interop Router window (apps/platform-services)<br/>@platform/kernel: InteropRouterCore · AppLauncher<br/>NativeResourceBridge"]
        subgraph apps["App windows — fx-trader, fx-sales, gallery"]
            client["@platform/platform: connectPlatform, register*<br/>@platform/interop: PlatformBus, transports, FDC3-like router<br/>@demo/fx-contracts: shared zod schemas"]
        end
    end

    registry[("app-registry.json<br/>(hosted)")]

    mcp -- "streamable HTTP on /mcp (loopback)" --> mcpsrv
    agent -- "WebSocket on /fdc3 (loopback), bridging frames" --> fdc3srv

    seat <-. "platform bus envelopes: through the kernel's bus hub in the container, WebSocket to /bus in dev" .-> kernel
    apps -- "platform/control: register, heartbeat, unregister" --> kernel
    kernel -- "platform/kernel/bridge: forwarded registrations, kernel.registry" --> seat
    seat -- "platform/kernel/ingress: kernel.ingress" --> kernel
    kernel -- "platform/router/route" --> router
    router -- "platform/kernel/query: kernel.query.handlers" --> kernel
    router -- "bus plane: platform/intents/…" --> apps
    router ==>|"native plane: fdc3.raiseIntent"| kernel
    kernel ==>|"KernelInteropBroker: handleFiredIntent → setIntentTarget"| apps
    apps ==>|"native plane: intent result, on the raise's IAB result topic"| router
    apps <-. "platform/channels/… bus plane: direct" .-> seat
    apps ==>|"native plane: PrivateChannel broadcast (provider runs in the kernel window's broker)"| kernel
    kernel ==>|"PrivateChannel → NativeResourceBridge"| router
    router -. "republished on platform/channels/…" .-> seat
    kernel <-- "platform/fdc3/remote: fdc3.remote.*" --> seat
    kernel -. fetch .-> registry
    router -. fetch .-> registry

    classDef outside fill:#d2992222,stroke:#d29922;
    classDef neutral fill:#8b949e22,stroke:#8b949e;
    classDef fdc3 fill:#1f6feb22,stroke:#1f6feb;
    class mcp,agent outside;
    class core,seat,mcpcore,mcpsrv neutral;
    class fdc3core,fdc3srv,kernel,router,apps fdc3;
```

### What each box owns

| Box | Source | Owns | Refuses to own |
|---|---|---|---|
| `Platform.Server` | `dotnet/src/Platform.Server` | composition only: Kestrel, Serilog, the transport choice, the `/bus` dev hub, `/healthz` and `/readyz`, mounting the surfaces | how either surface is built |
| `Platform.Hosting` | `dotnet/src/Platform.Hosting` | the `IProtocolSurface` seam and the drain signal | everything else — one interface, one ASP.NET dependency |
| `Mcp.Server` / `Fdc3.Server` | `dotnet/src/{Mcp,Fdc3}.Server` | the HTTP or socket edge, session lifecycle, SDK mapping | each other, by the assembly graph |
| `Mcp.Core` / `Fdc3.Core` | `dotnet/src/{Mcp,Fdc3}.Core` | a **projection** of the one registry into that protocol's vocabulary, and that protocol's own validation and error mapping | the other's vocabulary — `Fdc3.Core` cannot reference `Mcp.Core` |
| `Platform.Core` | `dotnet/src/Platform.Core` | what a bridge would need if neither protocol existed: registry with liveness, resolution (targeting, ambiguity, input schema), dispatch, the bus, the wire records | any protocol vocabulary; it cannot see the assemblies that hold them |
| Kernel window | `packages/kernel` + `apps/platform-services` | registration authority, satellite ingress (validated by `IngressGate`), liveness queries, the container's Desktop Agent (`KernelInteropBroker`, whose runtime base class also runs every PrivateChannel's provider), the `fdc3.remote.*` leg | delivery of bus invocations — it forwards them to the router; on the native plane its broker targets what a raise names (or, for a resource stream, the registry's owner) via `setIntentTarget`, never a resolver |
| Interop Router window | `packages/kernel` + `apps/platform-services` | delivery: bus `intent.raise` or native `fdc3.raiseIntent`, launch-on-intent, the native resource handover | registration — it asks the kernel who is live |
| App windows | `apps/*` over `packages/platform` and `packages/interop` | their own capabilities, declared once and served on both planes | topology — the same code runs in both |

### The boundaries, and why they are drawn as four kinds of line

- **Solid arrows cross a process boundary over a loopback socket.** `/mcp` (HTTP), `/fdc3`
  (WebSocket), and in dev `/bus` (WebSocket, mapped only with the dev transport
  `Bridge:Transport=wshub`). Loopback is **not** an authorisation boundary — any
  local process can reach these — which is why every one of them has a bulkhead of its own:
  per-agent quotas and frame ceilings on `/fdc3`, `Origin` admission on `/mcp` and `/fdc3` (a
  browser origin must be listed; native clients send none), the
  ingress gate on the kernel side.
- **Dotted arrows are the platform bus.** Inside the container it is the OpenFin
  Inter-Application Bus (one transport per window, the bridge on its own seat); in the dev browser
  it is the same envelopes over the `/bus` hub. What rides it is only ever *our* envelope protocol
  (`Envelope { v, id, kind, topic, correlationId?, source, ts, payload }`), never MCP and never
  FDC3 — the rule "the satellite never speaks FDC3" is a statement about exactly these lines.
- **Thick arrows are the container's own interop fabric** — native FDC3 under OpenFin, brokered
  by the interop broker in the kernel window. A raise goes through `handleFiredIntent`; a
  PrivateChannel's provider runs in that broker, so every broadcast on it crosses the kernel
  window; an intent's result is the exception, published by the handling app straight to the
  raiser on the raise's own IAB result topic. No thick arrow reaches the .NET host.
- **Plain adjacency is in-process.** The .NET assemblies are one process with the arrow of
  reference pointing one way; the TypeScript packages are libraries linked into each window. A
  crash on one side of a solid line is a *liveness event* for the other (a dropped socket is the
  strongest signal the bridge gets); on a dotted line it is a *registry event* (the kernel's
  `LifecycleWatcher` turns a closed window into an unregister); in-process it is just a throw.

**The one inward door.** Everything from the .NET side into the container lands on
`platform/kernel/ingress`, is judged by the kernel's `IngressGate`, and is forwarded on
`platform/router/route`. There is no arrow from the host to an app window, with one deliberate
exception: the data plane, which never passes the kernel's control plane (registry, ingress), so
that control plane is never a hop on every datum. On the bus plane a resource stream is
app ↔ bridge directly on `platform/channels/…`. Under OpenFin's native plane it is a
PrivateChannel, which is the Desktop Agent's (FDC3's Desktop Agent is the "message router
(broker)" for its apps): the runtime runs the channel's provider in the kernel window's interop
broker, so each datum goes app → kernel window → router, and the router
republishes it on `platform/channels/…` for the bridge. Snapshot reads and listener counts stay
direct on the bus in both.

## Diagram 2 — how FDC3 concerns are mapped inside the container

Three vocabularies meet in this system and only two of them are FDC3.

- **Native FDC3** — `fdc3.raiseIntent`, `fdc3.findIntent`, `IntentResolution`, `getResult()`,
  PrivateChannel. Spoken *inside* the container, by apps, over the OpenFin interop fabric.
- **Bridged FDC3** — `raiseIntentRequest`, `findIntentResponse`, `meta.sources`, the
  `ResolveError`/`ResultError` literals. Spoken *outside* the container, by external Desktop
  Agents, over `/fdc3`.
- **Our envelope protocol** — `capabilities.register`, `kernel.ingress`, `Invocation`,
  `router.route`. Everything in between, and the only thing that crosses the container's edge
  inward.

The diagram shows who holds which, and the four places one becomes another.

```mermaid
flowchart TB
    subgraph container["OpenFin container"]
        direction TB
        subgraph app["App window (a desk)"]
            spec["registerIntentTool spec<br/>intent + contextType + handler"]
            busL["bus intent listener"]
            natL["fdc3.addIntentListener<br/>(native)"]
            spec -->|"dual-wired: ONE spec,<br/>two delivery planes"| busL
            spec --> natL
        end

        subgraph kernel["Kernel provider window — the only translator on this edge"]
            broker["KernelInteropBroker (interopOverride)<br/>handleFiredIntent · handleInfoForIntent<br/>PrivateChannel providers (runtime base class)"]
            proxy["proxy intent listener<br/>(settles a remote getResult)"]
        end

        router["Interop Router<br/>native raise binding · NativeResourceBridge<br/>PrivateChannel handover"]
    end

    subgraph dotnet[".NET host (the satellite)"]
        direction TB
        fdc3core["Fdc3.Core — bridged FDC3 vocabulary<br/>IntentCatalog · IntentRequestRouter · PeerIntentBroker"]
        core["Platform.Core — NEUTRAL<br/>registry · resolver · dispatcher · envelopes"]
        mcpcore["Mcp.Core — MCP vocabulary"]
        fdc3core --> core
        mcpcore --> core
    end

    agent["External Desktop Agent<br/>(never in the container's fabric)"]

    natL <-->|"native FDC3"| broker
    broker -->|"setIntentTarget"| natL
    broker <-->|"T2 · fdc3.remote.* on the bus"| core
    proxy -.->|"returns the relayed remote result"| broker
    router <-->|"native raise · PrivateChannel client"| broker
    natL -->|"intent result, on the raise's IAB result topic"| router
    busL <-->|"T1 · our envelopes (Invocation)"| router
    router <-->|"kernel.ingress — our envelopes only"| core
    agent <-->|"T3 · bridged FDC3 over /fdc3"| fdc3core
    fdc3core -->|"T4 · FDC3 → Invocation"| core

    classDef fdc3 fill:#1f6feb22,stroke:#1f6feb;
    classDef neutral fill:#8b949e22,stroke:#8b949e;
    class app,kernel,router,agent,fdc3core fdc3;
    class core,mcpcore neutral;
```

### The four translation boundaries

**T1 — one tool spec, two planes (`PlatformClient.registerIntentTool`).** An app declares an
intent, a context type and a handler *once*. The client wires that same validated body onto a bus
listener **and**, when the native fabric is attached, a real `fdc3.addIntentListener`. The two
planes share the body byte-for-byte, which is what makes "an app cannot tell which plane delivered
its call" true by construction rather than by testing. The native leg wraps its return
(`wrapNativeResult`) because an FDC3 intent result must be context-shaped while handlers return
arbitrary JSON; the router unwraps it.

**T2 — the kernel broker is the container's Desktop Agent.** `handleFiredIntent` receives native
FDC3 and either targets a local window (`setIntentTarget`) or, when the target names another
`desktopAgent`, turns it into `fdc3.remote.raiseIntent` on the bus. `handleInfoForIntent` merges
the kernel's own registry with the bridge's peer fan-out into one `AppIntent`. This is the only
component that holds native FDC3 vocabulary *and* our envelopes — and the proxy listener exists
because the runtime settles a raiser's `getResult()` only from a **local** listener, so a remote
answer needs a local place to be returned from.

**T3 — the bridged dialect stops at `Fdc3.Core`.** Bridging frames are decoded, validated and
answered entirely inside that assembly. `Platform.Core` cannot name a bridging type, and the
compiler is what enforces it: the project reference points one way, so the neutral core cannot
acquire FDC3 vocabulary because it cannot see the assembly that holds it.

**T4 — FDC3 becomes an `Invocation`, and only then goes inward.** `IntentCatalog` maps an intent
and a context onto the *same* `IProviderResolver` + `IInvocationDispatcher` the MCP surface uses,
stripping the context's `type` so the argument body is byte-identical to an MCP `tools/call`. What
crosses into the container is always our envelope, never FDC3.

### Why the arrows point where they do

**"The satellite never speaks FDC3" is a rule about one edge, not about vocabulary in general.**
ARCHITECTURE.md states it directionally: what it forbids is the .NET side joining the container's
interop fabric as a participant, *"so that the kernel/router stays the only translator on the
container-facing edge."* Read on the diagram: no arrow from the .NET host reaches an app window or
the native fabric. Everything inward lands on `kernel.ingress` in our envelopes. An FDC3 dialect
spoken **outward** (T3, to agents that were never in the fabric) is a different boundary
altogether — which is why `Fdc3.Core` may hold that vocabulary while nothing below it may.

**The container's Desktop Agent has no socket.** External agents reach the bridge over `/fdc3`;
the kernel's broker is the bridge's process-local twin and reaches it over the bus (T2). That
asymmetry is why the container-initiated leg needed its own message pair rather than reusing the
bridging wire, and why its two-phase raise collapses into one response — see
[FDC3-COVERAGE.md](FDC3-COVERAGE.md).

**Resources take the same shape as intents.** The app's native resource plane hands a
PrivateChannel back as an intent result, `NativeResourceBridge` in the router takes it from
`getResult()` and joins it through the broker, and the router bridges it onto the resource plane —
the same T1 pattern (native FDC3 in the container, our envelopes outward) applied to streams
instead of calls.

## Diagram 3 — a request through the library internals

FLOWS.md stops at component granularity (bridge → kernel → router → app). These two sequences go
inside the libraries: which class takes each decision, where validation happens, and where an
error is mapped into the caller's vocabulary. Both directions converge on the same three neutral
steps in `Platform.Core` — resolve, dispatch, correlate — which is the whole point of the
two-assembly split: the protocol projections differ, the machinery underneath does not.

### 3a — an MCP `tools/call`, outside → in and back

```mermaid
sequenceDiagram
    autonumber
    participant C as MCP client
    participant S as Mcp.Server<br/>McpSurfaceExtensions
    participant T as Mcp.Core<br/>ToolCatalog
    participant R as Platform.Core<br/>ProviderResolver
    participant D as Platform.Core<br/>KernelIngressDispatcher
    participant B as Platform.Core<br/>BusConnection
    participant K as Kernel window<br/>ControlPlane + IngressGate
    participant W as Router window<br/>InteropRouterCore
    participant A as App window<br/>PlatformClient + handler

    C->>S: tools/call {name, arguments, _meta.progressToken?}
    S->>T: CallAsync(name, args, progress, gate)
    T->>R: Resolve(name, args, targetAppId?)
    Note over R: capability group → candidates<br/>NotFound · TargetNotFound · Ambiguous · Resolved<br/>Resolved ⇒ SchemaCheck.Validate(inputSchema)
    alt Ambiguous and no targetAppId
        T->>S: gate.PickCandidateAsync (elicitation, if the client supports it)
        S-->>C: elicitation/create
        C-->>S: pick
        T->>R: Resolve(name, args, pickedId)
    end
    T->>D: DispatchAsync(ResolvedInvocation, progress)
    D->>B: RequestAsync(platform/kernel/ingress, kernel.ingress {invocation}, timeout)
    B->>K: Envelope kind=request (via the bus hub, or /bus in dev)
    Note over K: bind payload (malformed ⇒ ProtocolError)<br/>IngressGate.validate (⇒ Unauthorized)
    K->>W: request platform/router/route: router.route {invocation}
    Note over W: request-backed ⇒ bus.request(binding.topic)<br/>intent-backed ⇒ kernel.query.handlers on platform/kernel/query#59;<br/>none live ⇒ AppLauncher.launch, poll until live
    W->>A: native fdc3.raiseIntent(intent, context, {appId})<br/>or request platform/intents/name: intent.raise
    Note over A: zod-validate input (the one body both planes share)<br/>run the handler
    A-->>W: result · progress frames · deferred envelope · toolResult{resourceLinks}
    W-->>K: response on platform/replies/router
    K-->>B: response on platform/replies/mcp-bridge<br/>(progress forwarded on the same correlation)
    B-->>D: JsonElement
    D-->>T: raw result
    Note over T: SchemaCheck.Validate(outputSchema)<br/>deferred envelope ⇒ task + DeferredInvocationRegistry<br/>resourceLinks ⇒ resource_link content
    T-->>S: ToolCallOutcome
    S-->>C: CallToolResult (or a task, or isError with the mapped reason)
```

**Where the errors are mapped.** `ProviderResolver` decides the outcome class and `ToolCatalog`
turns it into MCP terms: `NotFound`/`TargetNotFound`/`Ambiguous` become an `isError` result with the
reason, invalid arguments become the first schema violations spliced into the error text (which is
why `SchemaCheck` caps them at five — the reader is an LLM). A bus timeout or an `error` envelope
from any hop surfaces as the invocation's failure with the hop's own code (`ProtocolError`,
`Unauthorized`, the app's thrown `PlatformError`). Nothing below `Mcp.Core` knows what an MCP error
looks like.

### 3b — an FDC3 `raiseIntent` at a container app, outside → in and back

```mermaid
sequenceDiagram
    autonumber
    participant G as External agent
    participant H as Fdc3.Server<br/>Fdc3SocketHandler
    participant Reg as Fdc3.Core<br/>AgentSessionRegistry
    participant Rt as Fdc3.Core<br/>IntentRequestRouter
    participant Cat as Fdc3.Core<br/>IntentCatalog
    participant R as Platform.Core<br/>ProviderResolver
    participant D as Platform.Core<br/>IInvocationDispatcher
    participant In as kernel → router → app<br/>(as in 3a, steps 8–15)
    participant Ch as Fdc3.Core<br/>AgentSession pump + channel

    G->>H: raiseIntentRequest (WebSocket text frame)
    Note over H: accumulate to MaxFrameBytes + 1
    H->>Reg: DeliverAsync(session, bytes)
    Note over Reg: BridgingFrameCodec.Decode<br/>(not JSON / no type / too large ⇒ close 1002 or 1009)<br/>schema verdict: warn ⇒ InboundSchemaReporter, off the loop<br/>refuse ⇒ SchemaRefusals, on the loop
    Note over Reg: state switch: Connecting ⇒ handshake only#59;<br/>Active ⇒ response → its waiter, request → router
    Reg->>Rt: HandleAsync(session, frame)
    Note over Rt: Quota.TryAdmit (⇒ ResolverUnavailable)<br/>Fdc3Json.TryBind (⇒ MalformedMessage)<br/>target = meta.destination.desktopAgent ?? payload.app.desktopAgent
    alt target is another connected agent
        Rt->>Rt: ContextSchemaCatalog.Validate, then PeerIntentBroker.ForwardRaiseAsync<br/>(meta.source augmented, meta.destination rebuilt)
    else target is the container
        Rt->>Cat: RaiseAsync(intent, context, app)
        Note over Cat: gate 1 — ContextSchemaCatalog.Validate(context) (⇒ MalformedContext)<br/>strip context.type ⇒ the arguments an MCP call would carry
        Cat->>R: Resolve(group, arguments, app.appId)
        Note over R: gate 2 — the target's own registered inputSchema<br/>NotFound ⇒ NoAppsFound · TargetNotFound ⇒ TargetAppUnavailable
        Note over Cat: running instance ⇒ EarlyResolution now, result later<br/>launchable ⇒ dispatch first, resolution read back
        Cat->>D: DispatchAsync(ResolvedInvocation)
        D->>In: kernel.ingress … intent.raise
        In-->>D: result
        D-->>Cat: JsonElement
        Cat-->>Rt: RaiseOutcome.Accepted {EarlyResolution, result task}<br/>or RaiseOutcome.Failed {fdc3Error, detail}
    end
    Rt->>Ch: TrySend(raiseIntentResponse {intentResolution})  — phase 1
    Rt->>Ch: TrySend(raiseIntentResultResponse {intentResult}) — phase 2<br/>channel arm ⇒ ResultChannelRegistry.BindHolder first
    Note over Ch: bounded outbound queue (refusal ⇒ Degraded)<br/>one pump per session ⇒ WebSocketAgentChannel.SendAsync
    Ch-->>G: the two frames, in order
```

**Where the errors are mapped.** Every refusal the bridge writes is a `bridgeErrorResponse` on the
exchange's own response type with a literal from the closed FDC3 error union: the quota's
`ResolverUnavailable`, the binder's `MalformedMessage`, the catalog's `NoAppsFound` /
`TargetAppUnavailable` / `MalformedContext`, and — for a forwarded raise — the peer's own literal
carried through by `PeerIntentBroker` (`ResponseToBridgeTimedOut`, `AgentDisconnected`, or what it
answered). The human detail goes to the log; there is no conformant field for it. The one
asymmetry with 3a: the neutral outcome `TargetNotFound` becomes `TargetAppUnavailable` here and an
`isError` string there — same resolver, two vocabularies, mapped in the projection that owns each.

**Where 3a and 3b are the same code.** Steps 3a-3/4 and 3b-8/9 are the one `ProviderResolver`;
3a-6 and 3b-12 the one `IInvocationDispatcher`; everything from the kernel inward is identical
bytes, because `IntentCatalog` strips the context's `type` so the arguments an app receives from
an FDC3 raise are byte-identical to those from an MCP call. A test in either projection that
exercises resolution is exercising the other's.
