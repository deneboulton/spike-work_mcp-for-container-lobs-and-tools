# Spike note: FDC3 PrivateChannels vs OpenFin Channels for the demand-driven resource lifecycle

**Status:** design note — deliberation input for the Stage 4 "native container interop
as the delivery plane" candidate ([TASKS.md](../../TASKS.md) → Stage 4 candidates;
assessment in [ARCHITECTURE.md](../../ARCHITECTURE.md) → Design feedback #1). The
runnable spike this note specifies has **not** been built; nothing here changes the
current design. The Stage 4 go/no-go stays with Dene.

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

## Provisional read (not a decision)

The two options fail different needs: PrivateChannels are honest about *demand*
(need 3) but unproven on *liveness* (need 1) and silent on *identity* (need 4);
OpenFin Channels are strong on liveness and identity but measure attachment, not
demand. Two observations sharpen it:

- Need (3) matters because producers doing zero idle work is the whole point of the
  demand-driven contract — it is the property the gallery's rung 5 exists to showcase.
- Need (4) may be satisfiable *outside* the channel: in the proposed topology every
  subscription is brokered by the kernel/router anyway (the satellite never speaks
  FDC3), so the kernel can attest identity at the brokering step regardless of
  which primitive carries the stream.

If the spike confirms OpenFin's FDC3 implementation surfaces `disconnect` reliably on
ungraceful death, **PrivateChannels + kernel-side attestation** covers all five needs
with the portable primitive. If it does not, OpenFin Channels with an explicit
subscribe action layered on top is the honest fallback. That conditional is exactly
what the runnable spike must resolve.

## What the runnable spike must prove

A minimal two-view harness (provider + consumer) under a real OpenFin runtime, per
primitive:

1. 0→1 and →0 edges observed at the provider for: listener added/removed
   (PrivateChannel), client connect/disconnect (Channels).
2. **Ungraceful death**: kill the consumer view (task-manager kill, not close) and
   measure whether/when the provider sees `disconnect` / `onDisconnection` — the
   pass/fail criterion for PrivateChannels. Note OpenFin's shipped interface is
   FDC3-2.0-level, so the harness binds the `onDisconnect` function form there,
   not the 2.2 `addEventListener` form — record which forms the runtime actually
   exposes as a spike output.
3. Frozen consumer (debugger-paused tab): does either primitive signal, or does the
   producer run for a zombie? Compare against our heartbeat/TTL behaviour.
4. Identity: record exactly what each lifecycle event carries, and whether it can be
   forged from the consumer side.
5. Bridge-as-aggregate-consumer: one kernel-held client representing N MCP
   subscribers, proving the count authority stays bridge-side (need 2).

Acceptance for the wider Stage 4 candidate (unchanged, from TASKS.md): the delivery
plane swaps behind the existing seams; app-direct and kernel-bus modes keep working;
`targetAppId` targeting survives; bridge-side validation still gates every call.

## Sources

- [FDC3 PrivateChannel reference](https://fdc3.finos.org/docs/next/api/ref/PrivateChannel) —
  lifecycle events, deprecation of the `on*` function forms in favour of `addEventListener`.
- [FDC3 PrivateChannel.onDisconnect](https://fdc3.finos.org/docs/agent-bridging/ref/PrivateChannel.onDisconnect) —
  termination semantics ("when the remote app terminates, e.g. when its window is closed").
- [OpenFin ChannelProvider](https://developer.openfin.co/docs/javascript/stable/classes/OpenFin.ChannelProvider.html) —
  `onConnection`/`onDisconnection`, identity with `endpointId`, the `connections` list.
- [OpenFin FDC3 2.0 PrivateChannel](https://developer.openfin.co/docs/javascript/stable/interfaces/OpenFin.FDC3.v2_0.PrivateChannel.html) —
  OpenFin ships the portable primitive.
