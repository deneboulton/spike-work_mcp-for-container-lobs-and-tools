# Spike note: FDC3 PrivateChannels vs OpenFin Channels for the demand-driven resource lifecycle

**Status:** spike complete (run 2026-07-16 against a real OpenFin runtime) —
deliberation input for the Stage 4 "native container interop as the delivery plane"
candidate ([TASKS.md](../../TASKS.md) → Stage 4 candidates; assessment in
[ARCHITECTURE.md](../../ARCHITECTURE.md) → Design feedback #1). Harness and captured
evidence live in [`spikes/channel-lifecycle/`](../../spikes/channel-lifecycle/);
results are in the **Spike results** section below. Nothing here changes the current
design. The Stage 4 go/no-go stays with Dene.

## The question

If apps deliver resource data over the container's own interop (instead of our
platform bus), which native primitive carries the **demand-driven producer
lifecycle** — the contract that a resource's producer runs *only* while someone is
subscribed (`start` on the 0→1 subscriber transition, stop on →0)?

This is the one mapping in the delivery-plane proposal with a real unknown. Tool
invocation maps cleanly onto `raiseIntent`; the resource stream's *lifecycle signal*
does not obviously map onto anything.

## What the contract needs

From the current `ResourceHostSpec` semantics (see `packages/platform/src/resourceHost.ts`
and APP-TEAMS.md rung 5):

1. **A trustworthy 0→1 / →0 edge** — the producer must start on first demand and stop
   on last exit, including *ungraceful* exits (crashed view, killed window, frozen tab).
2. **The bridge stays the only subscriber-count authority the MCP side sees** — MCP
   subscribers are aggregated bridge-side into at most one unit of native demand;
   native (in-container) consumers add their own units.
3. **Demand means listening, not merely being attached** — a consumer that connects
   but never listens should not keep a producer running.
4. **Identity for policy** — the kernel's ingress/attestation posture (Design
   feedback #1: "attested identity") wants to know *who* subscribed.
5. **The satellite never speaks FDC3** (standing rule) — whatever primitive is chosen,
   the kernel/router translates; the .NET side sees our envelopes.

## Option A — FDC3 PrivateChannels (portable standard)

A `PrivateChannel` is minted per consumer (`fdc3.createPrivateChannel()`) and typically
handed over as an intent result. The provider observes, per channel:
`addContextListener` (consumer started listening), `unsubscribe` (stopped),
`disconnect` (consumer terminated — window closed — or explicitly disconnected).
In FDC3 ≥2.2 these arrive via `PrivateChannel.addEventListener`; the older
`onAddContextListener`/`onUnsubscribe`/`onDisconnect` functions are deprecated
aliases of the same events.

**Mapping:** subscriber count = number of live private channels with an active
listener. `addContextListener` is +1, `unsubscribe`/`disconnect` is −1.

- ✅ **Listener-granular** — exactly need (3): a connected-but-not-listening consumer
  contributes no demand.
- ✅ Portable FDC3; OpenFin ships it (`OpenFin.FDC3.v2_0.PrivateChannel`).
- ✅ The handover shape (raise intent → get channel as the result) rhymes with our
  existing "tool result carries a resource_link" pattern.
- ⚠️ **Termination detection is DA-quality-dependent.** The spec requires `disconnect`
  notification when the remote app terminates, but *how reliably* a frozen tab or
  killed view surfaces it is an implementation property of the desktop agent — the
  exact class of problem our heartbeat/TTL machinery exists for. Under OpenFin the
  FDC3 implementation rides the runtime, so it *should* inherit runtime liveness;
  the spike must prove it.
- ⚠️ **Identity is implicit** — one channel per consumer, and the provider knows who it
  handed the channel to at intent-raise time, but there is no runtime-stamped identity
  on the lifecycle events themselves.
- ⚠️ One channel object per consumer means the provider fans out each update N times
  (no single broadcast surface).

## Option B — OpenFin Channels (proprietary runtime primitive)

One `ChannelProvider` (`fin.InterApplicationBus.Channel.create`), many
`ChannelClient`s. The provider gets `onConnection(identity)` /
`onDisconnection(identity)` with runtime-stamped `{uuid, name, endpointId}`
(`endpointId` disambiguates multiple clients in one window), plus a maintained
read-only `connections` list and per-client dispatch.

**Mapping:** subscriber count = `connections.length`; +1 on `onConnection`, −1 on
`onDisconnection`.

- ✅ **Runtime-attested identity on every edge** — exactly need (4); connect/disconnect
  events carry who, stamped by the container, not claimed by the app.
- ✅ **Runtime-enforced liveness** — `onDisconnection` fires on crash/kill, not just
  graceful disconnect; the `connections` list cannot go stale the way a heartbeat
  registry can. This directly retires the bfcache-zombie defense for native consumers.
- ✅ One provider, broadcast + targeted dispatch (snapshot to a late joiner without
  re-publishing to everyone).
- ⚠️ **Connection-granular, not listener-granular** — violates need (3) unless the
  protocol layered on top adds explicit subscribe/unsubscribe actions (at which point
  we have rebuilt a piece of our current wire on a proprietary transport).
- ⚠️ Proprietary: app teams write OpenFin-specific code, and nothing transfers to
  another container.

## Spike results (run 2026-07-16, OpenFin runtime `stable`, real kill tests)

Harness: a platform manifest with provider + consumer views in separate renderer
processes (`processAffinity`), a custom platform provider whose `interopOverride`
routes the `GetStream` intent (a bare platform's broker does not implement
`handleFiredIntent` — finding 4 below), and an HTTP log collector giving one
wall-clock timeline. Evidence: [`spikes/channel-lifecycle/results.json`](../../spikes/channel-lifecycle/results.json).

1. **Graceful lifecycle: both primitives are exact.** Channels `onConnection`/
   `onDisconnection` and PrivateChannel `onAddContextListener`/`onUnsubscribe` fired
   within ~2ms of each consumer action, including re-listen after unsubscribe.
2. **Ungraceful death: BOTH primitives are blind.** After a task-manager kill of the
   consumer's renderer, *neither* fired — for the entire observation window (~60s
   in the captured run, reproduced across two independent rounds) the provider's
   `channel.connections` still counted the dead consumer as a live connection, and
   the PrivateChannel kept its listener registered. The runtime's own connection
   registry goes zombie: disconnect semantics key off **entity lifecycle, not process
   liveness**. The provisional conditional this note originally posed ("if OpenFin's
   FDC3 impl surfaces `disconnect` on ungraceful death…") is answered **no — and it
   is not a PrivateChannel-vs-Channels differentiator, because both fail equally.**
3. **The runtime *does* see the crash — on a different surface.** `fin.System`'s
   `view-crashed` event fired **within ~12ms** of the kill, carrying the crashed
   entity's identity (`{uuid, name}`). And destroying the crashed view entity
   (`View.destroy()`) released both primitives instantly: Channels
   `onDisconnection`, PrivateChannel `onUnsubscribe` + `onDisconnect`, and
   `connections` → 0, all within ~15ms of the destroy.
4. **A bare platform cannot route intents.** The default `InteropBroker` does not
   implement `handleFiredIntent` — PrivateChannel handover (intent-result-shaped by
   spec) requires a custom broker (`interopOverride`) or Workspace. The
   kernel-as-broker idea in Design feedback #1 is therefore not optional polish for
   the FDC3 path; it is a prerequisite.
5. **API-form and identity observations.** OpenFin ships the FDC3 2.0-level
   PrivateChannel: the `on*` function forms exist, `addEventListener` (2.2) does
   not. Channels identity is runtime-stamped and rich — `{uuid, name, entityType,
   endpointId, url, connectionUrl}` — with `endpointId` distinguishing reconnects
   of the same view; PrivateChannel lifecycle events carry no identity (only the
   context type).

Not covered (left for a follow-up if the candidate proceeds): the frozen-consumer
case (debugger-paused renderer — likely invisible to `view-crashed` too, which is
what `window-not-responding` and our heartbeat/TTL are for), and the
bridge-as-aggregate-consumer topology proof.

## Read after the spike (still not a decision)

The liveness question dissolved: **neither** primitive detects ungraceful death, and
the runtime's `view-crashed` detects it instantly regardless of primitive — so
whichever primitive carries the stream, the kernel must join channel lifecycle with
runtime crash events (translate `view-crashed` → destroy/evict → demand released).
That machinery is primitive-agnostic and sits exactly where Design feedback #1
already puts the kernel (broker override, lifecycle-as-liveness).

What remains between the primitives:

- **PrivateChannels** measure true demand (listener-granular — need 3), and their
  intent-result handover rhymes with our tool-result-carries-a-resource_link shape;
  identity is only implicit (known at handover). Requires the custom broker
  (finding 4) — which the kernel design wants anyway.
- **OpenFin Channels** carry runtime-attested identity on every edge (need 4) but
  measure attachment, not demand (need 3) — honest demand would need a layered
  subscribe action, i.e. rebuilding part of our current wire on a proprietary
  transport.

With the kernel already obligated to own crash translation and intent brokering,
**PrivateChannels + kernel-side attestation-at-handover** covers the contract with
the portable primitive; Channels' remaining edge is per-edge identity, which the
kernel can reproduce at the brokering step. Recommendation if Stage 4 proceeds:
prototype the delivery plane on PrivateChannels first. The go/no-go and the
prioritisation stay with Dene.

## Acceptance for the wider Stage 4 candidate (unchanged, from TASKS.md)

The delivery plane swaps behind the existing seams; app-direct and kernel-bus modes
keep working; `targetAppId` targeting survives; bridge-side validation still gates
every call.

## Sources

- [FDC3 PrivateChannel reference](https://fdc3.finos.org/docs/next/api/ref/PrivateChannel) —
  lifecycle events, deprecation of the `on*` function forms in favour of `addEventListener`.
- [FDC3 PrivateChannel.onDisconnect](https://fdc3.finos.org/docs/agent-bridging/ref/PrivateChannel.onDisconnect) —
  termination semantics ("when the remote app terminates, e.g. when its window is closed").
- [OpenFin ChannelProvider](https://developer.openfin.co/docs/javascript/stable/classes/OpenFin.ChannelProvider.html) —
  `onConnection`/`onDisconnection`, identity with `endpointId`, the `connections` list.
- [OpenFin FDC3 2.0 PrivateChannel](https://developer.openfin.co/docs/javascript/stable/interfaces/OpenFin.FDC3.v2_0.PrivateChannel.html) —
  OpenFin ships the portable primitive.
