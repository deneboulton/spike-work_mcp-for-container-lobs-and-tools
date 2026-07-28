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
  reach it. Comment: `dotnet/src/Fdc3.Core/Connection/IAgentAuthenticator.cs`.
- **Production:** implement `IAgentAuthenticator` against the spec's JWT scheme (`sub` = signing
  key UUID, `iat` = timestamp) and set `Fdc3:AuthRequired=true`. The seam and the
  `authRequired`/`authenticationFailed` path are complete; only the verifier is missing (and it
  **fails closed** if auth is switched on without one, by design).

### Post-connection policy refusal has no clean FDC3 mapping (open)

- Bridging has no "refused by policy" error member. A post-connection `UNAUTHORIZED` currently maps
  to `ResolveError.IntentDeliveryFailed` (least-wrong). Revisit when attested-registration refusals
  become reachable for remote agents. Comment: `dotnet/src/Fdc3.Core/Protocol/Fdc3ErrorMap.cs`.

### A LOCAL raise's `getResult()` does not settle either — and predates the remote work

- **Measured, 2026-07-28**, in the real container and confirmed against a stashed baseline (so it
  is not fallout from the remote path): a desk raising `CreateFxOrder` at a *container* app with a
  valid payload resolves correctly (`source.appId` right) but its `IntentResolution.getResult()`
  times out. The remote path, now that it goes through the kernel's proxy listener, is the only one
  where `getResult()` works — an asymmetry that will surprise anyone who assumes local is the
  simpler case.
- **Why:** a desk's intent handlers are registered on the platform's **bus plane**, and the native
  listener the container attaches is what OpenFin would settle `getResult()` from. The container
  path returns the handler's result over the bus to the raiser that asked *there*; nothing feeds it
  back into the runtime's own intent-result plumbing.
- **Impact today:** none for the demo's own flows — the MCP surface and the platform API both take
  the bus answer, and no in-repo app awaits a native `getResult()`. It matters for a real desk
  written against plain FDC3, which is exactly the audience the projection is for.
- **Production:** have the container's native intent listener return the handler's result, so the
  local path settles the same way the proxied remote one now does. Tracked as its own item in
  TASKS.md rather than folded into the FDC3 batches — it is a container-integration fix, not a
  bridge one.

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

- **Demo-grade:** the `route` hop history rides OUR bus message only. FDC3 bridging frames are
  spec-fixed, so a route cannot be carried across a socket to a peer agent — a cycle that leaves
  through agent *A*, is re-emitted by *A* as a fresh raise, and returns is bounded by
  `Fdc3:MaxRemoteHops` only for the hops this bridge can see. The in-process guard
  (`IRaiseLoopGuard`) catches the immediate app↔agent re-entry, and nothing catches a longer cycle
  through two cooperating agents.
- **Production:** the honest fix is a standards-track one (a bridging-level correlation or hop
  field), not a private extension — a non-spec field on a conformant frame would break every agent
  that validates it. Until then, per-agent in-flight caps and rate limits (below) are the mitigation.

### Co-hosted `/fdc3` port, not the scan range

- **Demo-grade:** `/fdc3` shares the bridge's existing listener; agents are pointed at the URL.
- **Production:** the spec RECOMMENDS binding a port in **4475–4575** for discovery-by-scanning.
  Reversible by mapping a second Kestrel endpoint. Recorded in `docs/FDC3-COVERAGE.md`.

## Whole spike

### State is in-memory — a restart loses it

- **Demo-grade:** `CapabilityRegistry`, `InMemoryTaskStore`, `DeferredInvocationRegistry`, the FDC3
  `AgentSessionRegistry`, and the fan-out/forward correlation are all in-process. A bridge restart
  loses pending tasks, deferrals, and connected-agent state (apps re-register on reconnect;
  MCP tasks surface a documented "task not found").
- **Production:** back the `ITaskStore` / deferral / registry seams with durable stores if pending
  work must survive a restart.

### No rate limiting or per-agent quotas beyond the structural bounds

- **Demo-grade:** per-agent frame-size (`MaxFrameBytes`) and outbound-queue (`OutboundQueueDepth`)
  bounds give memory isolation; nothing caps request rate or in-flight count per agent.
- **Production:** add requests/sec and max-in-flight quotas per agent (the isolation/chaos suite and
  tunable limits are Stage 5 batch 4).

### No TLS story

- **Demo-grade:** loopback HTTP only.
- **Production:** loopback needs no TLS, but any non-loopback exposure does — out of scope here.

### Single-instance assumptions; secrets; licence key

- One bridge process, one container. Secrets and the placeholder OpenFin licence key in manifests
  are demo values. A real deployment provisions these properly and revisits the single-instance
  assumption.

### Observability gaps

- **Demo-grade:** Serilog + the MCP logging channel narrate lifecycle; no metrics, no distributed
  tracing across the hop chain.
- **Production:** per-agent counters and a trace spanning agent → bridge → kernel → router → app —
  Stage 5 batch 4.
