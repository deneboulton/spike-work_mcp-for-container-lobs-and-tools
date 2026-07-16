# Channel-lifecycle spike harness

Runnable evidence for
[docs/spikes/resource-lifecycle-channels.md](../../docs/spikes/resource-lifecycle-channels.md) —
read that note first; this directory is the apparatus, not the argument.

## What it is

An OpenFin platform with two views in **separate renderer processes**:

- [`provider.html`](provider.html) — creates an OpenFin `ChannelProvider`
  (`spike-stream`) and registers an FDC3 `GetStream` intent listener that mints and
  returns a `PrivateChannel`; logs every lifecycle signal both primitives emit,
  plus a 10s heartbeat of `channel.connections.length` so *silent* zombie state is
  visible in the timeline.
- [`consumer.html`](consumer.html) — scripted phases: Channels
  connect → graceful disconnect → reconnect; then raiseIntent → PrivateChannel →
  listen → unsubscribe → re-listen; then parks, ready to be killed.
- [`platform.html`](platform.html) — custom platform provider. Two jobs: an
  `interopOverride` broker that routes `GetStream` at the provider view (a bare
  platform's `handleFiredIntent` is unimplemented — spike finding), and a command
  poller so the terminal can drive entity-level operations (`destroy-consumer`,
  `quit`) from outside the container.
- [`serve.mjs`](serve.mjs) — static server + log collector + command queue on
  `:5199`. Every view POSTs observations here, giving one wall-clock-ordered
  timeline (`GET /log`).

## Running it

```
node spikes/channel-lifecycle/serve.mjs          # terminal 1
npx openfin-cli --launch --config spikes/channel-lifecycle/platform.manifest.json
```

Wait for `READY-FOR-KILL` in the log, then:

1. Find the consumer renderer's PID in the `processInfo:` log entry.
2. `Stop-Process -Id <pid> -Force` — the ungraceful-death probe. Watch the log:
   both primitives stay silent; `view-crashed` fires immediately.
3. `curl -X POST -d "destroy-consumer" http://localhost:5199/cmd` — entity
   destruction; both primitives now release within milliseconds.
4. `curl -X POST -d "quit" http://localhost:5199/cmd` to tear down.

[`results.json`](results.json) is a captured full run (2026-07-16): graceful
phases, the kill, the `view-crashed` system event, a ~64s zombie window (six 10s
heartbeats still counting the dead consumer), then destroy → release.
