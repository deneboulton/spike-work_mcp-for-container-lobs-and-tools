# Architecture diagrams

FLOWS.md answers *"what happens when X is called"* one feature at a time. These answer the
questions a sequence diagram cannot: which component owns which vocabulary, and where one
vocabulary becomes another.

> Diagrams 1 (the whole system, all pieces) and 3 (request/response through library internals)
> are still to come — see TASKS.md "Architecture diagrams".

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
            broker["KernelInteropBroker (interopOverride)<br/>handleFiredIntent · handleInfoForIntent"]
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
    router <-->|"native FDC3 + PrivateChannel"| natL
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

**Resources take the same shape as intents.** `NativeResourceBridge` hands a PrivateChannel back
as an intent result over the native fabric, and the router bridges it onto the resource plane —
the same T1 pattern (native FDC3 in the container, our envelopes outward) applied to streams
instead of calls.
