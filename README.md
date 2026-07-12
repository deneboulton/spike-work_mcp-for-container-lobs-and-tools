# MCP for Container Apps — OpenFin × MCP Bridge Demo

Frontend apps in an OpenFin container **register their capabilities** (tools backed by
FDC3-style intents, resources backed by interop channels) with a **.NET 10 MCP bridge**
on the same desktop. Any MCP client (Claude Code, Claude Desktop, MCP Inspector, …)
connects to the bridge over **streamable HTTP** and drives real desk UI: populate an FX
order ticket for trader approval, pull indicative quotes, stream the live blotter.

Read [ARCHITECTURE.md](ARCHITECTURE.md) for the design: the platform bus, the wire
protocol, capability registration, and the production-grade posture (retries, backoff,
timeouts, correlation ids, heartbeats/TTL, bounded queues, validation at every boundary).

## Layout

| Path | What |
|---|---|
| `packages/interop` | TS interop library: envelope bus over OpenFin IAB **or** dev WebSocket, FDC3-like intent/channel/broadcast router |
| `packages/platform` | TS platform API: `connectPlatform`, `registerIntentTool` / `registerRequestTool` / `registerResource`, heartbeats, auto re-registration |
| `apps/fx-trader` | React 19 + Vite demo app (order ticket, pricer, blotter, platform activity feed) |
| `apps/fx-sales` | Second app for the late-load demo: same `create-fx-order` tool (auto-quotes instead of requiring approval), own `fx://sales/rfqs` resource, instrument broadcast |
| `dotnet/src/McpBridge.Core` | Registry, invocation, resource coordination, bus + protocol (mirrors the TS wire contracts) |
| `dotnet/src/McpBridge.Server` | ASP.NET Core host: MCP streamable HTTP at `/mcp`, dev bus hub at `/bus`, health endpoints |
| `dotnet/tests` | xUnit suite (wire compat, bus semantics, registry TTL, tool routing, resource lifecycle) |
| `manifests/` | OpenFin application manifest for container mode |

## Prerequisites

- Node 22+ and npm
- .NET 10 SDK
- (container mode only) OpenFin RVM/runtime on Windows

```bash
npm install
```

## Run the demo (dev mode — no OpenFin needed)

Dev mode swaps the OpenFin InterApplicationBus for a WebSocket hub hosted by the bridge;
everything else (protocol, registration, MCP surface) is identical.

**1. Start the bridge** (MCP endpoint `http://localhost:7346/mcp`, bus `ws://localhost:7346/bus`):

```bash
dotnet run --project dotnet/src/McpBridge.Server
```

**2. Start the app** (http://localhost:5173 — open it in a browser):

```bash
npm run dev
```

The header shows `bus connected · websocket` and `mcp registered` once the app has
registered its capabilities. Watch the *Platform Activity* feed — every intent, snapshot
and lifecycle event shows up there.

**3. Connect an MCP client**, e.g. Claude Code:

```bash
claude mcp add --transport http fx-bridge http://localhost:7346/mcp
```

or MCP Inspector:

```bash
npx @modelcontextprotocol/inspector
# transport: Streamable HTTP, URL: http://localhost:7346/mcp
```

**4. Drive it.** Things to try from the MCP client:

- `get-fx-quote` with `{ "pair": "GBPUSD" }` — answered headlessly by the app's pricer.
- `create-fx-order` with `{ "pair": "EURUSD", "side": "BUY", "notional": 5000000 }` —
  the order ticket populates with an amber *agent request* banner; the tool returns
  `PENDING_APPROVAL`; click **Approve ▸ Fill** and the trade lands in the blotter.
- Read resource `fx://blotter` — snapshot of the blotter, served by the app.
- Subscribe to `fx://blotter` — the app's producer starts (watch the "streaming to 1 MCP
  subscriber" badge), simulated desk flow begins, and `resources/updated` notifications
  stream until the last subscriber leaves.
- Kill the app tab and watch the bridge evict it (~15 s TTL) and emit `listChanged`;
  reload the tab and everything re-registers automatically.

**5. Late-load a second app** (the dynamic-registration stretch goal): with the MCP
session still open, start the sales desk:

```bash
npm run dev -w fx-sales     # http://localhost:5174
```

The bridge pushes `notifications/tools/list_changed` to every live session. Both apps
provide `create-fx-order`, so the tool's schema now includes a `targetAppId` enum —
call without it and the bridge fails fast listing the candidates; target `fx-sales` and
the desk auto-quotes (`QUOTED`, no approval loop), with the RFQ appearing in the new
`fx://sales/rfqs` resource. Click an RFQ row to broadcast the instrument: fx-trader's
pricer re-points to it (FDC3-style context broadcast between apps).

Health/introspection: `GET /healthz`, `GET /readyz` (shows registered apps + MCP sessions).

## Run in the OpenFin container

1. Start the bridge in container mode (connects to the IAB via OpenFin.Net.Adapter):

   ```bash
   dotnet run --project dotnet/src/McpBridge.Server -- --Bridge:Transport=openfin
   ```

2. Start Vite (`npm run dev`), then launch the app inside OpenFin:

   ```bash
   npx openfin-cli --launch --config manifests/fx-trader.manifest.json
   ```

The app detects `window.fin` and rides the InterApplicationBus instead of the WebSocket —
no code changes, same protocol, same MCP surface.

## Tests

```bash
npm test                     # vitest: interop bus/router + platform registration
dotnet test dotnet           # xunit: protocol compat, registry, tool catalog, resources
```

## Notable behaviours to demo

- **Registration is resilient**: apps retry with jittered backoff until the bridge is up;
  a bridge restart (new `bridge.hello` session id) triggers automatic re-registration;
  heartbeats keep the MCP surface honest (dead apps are evicted).
- **Validation is layered**: MCP arguments are checked against the app's registered JSON
  Schema *at the bridge* before any intent fires; the app re-validates with zod anyway.
- **Resource lifecycle is demand-driven**: producers start on the 0→1 subscriber
  transition and stop at 0 — the blotter stream literally does no work when nobody is
  listening, and a restarted producer is told the current count on re-registration.
- **Multi-app intent resolution** (bridge-side, unit-tested): when two apps register the
  same tool, the exposed schema gains `targetAppId` (enum of providers) and ambiguous
  calls fail fast with the candidate list, letting the agent choose the resolver.
- **Outputs are contracts too**: handler responses are validated against the tool's
  registered `outputSchema` at the bridge before the MCP client sees them — an app
  that breaks its own declared contract produces a clear tool error, not silent junk.
- **Graceful deregistration**: `unregisterTool`/`unregisterResource` shrink the surface
  ad hoc (try the pricer online/offline toggle in fx-trader); `pagehide` unregisters
  within ~1s and suspends the dormant page (no back/forward-cache zombies); and MCP
  subscriptions *survive provider loss* — reads fail fast with "offline; subscriptions
  stay armed" and the stream resumes automatically when the app returns, no
  resubscribe needed. A directed `bridge.resync` recovers apps evicted while alive.

## Architecture naming

This version is the **app-direct** model: every app registers its own capabilities
with the bridge and the bridge raises intents/joins channels natively on the platform
bus. The planned production adaptation (registration aggregated through the container's
always-on "kernel" orchestrator, with optional native-FDC3 translation) is described in
[ARCHITECTURE.md](ARCHITECTURE.md) under *Production adaptation: the kernel topology*.
