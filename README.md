# MCP for Container Apps — OpenFin × MCP Bridge Demo

> **🛰️ Presentation material:** a self-contained visual demo of the whole system —
> topology, a replayable approval-lifecycle player, the MCP spec-coverage matrix, and
> the milestone timeline — lives at
> [docs/demo/mcp-bridge-demo.html](docs/demo/mcp-bridge-demo.html). Open it directly in
> any browser (no build, no server); it is the page to share with stakeholders.
> To present it *live*, [docs/demo/PRESENTER.md](docs/demo/PRESENTER.md) is the act-by-act
> runbook (say this / run this / audience sees this, with per-act fallbacks and a reset
> procedure), and `npm run present` is a press-Enter MCP-client driver that fires each act's
> calls — declaring elicitation and sampling so the human-in-the-loop round trips happen live
> without hand-typed JSON.

Frontend apps in an OpenFin container **register their capabilities** (tools backed by
FDC3-style intents, resources backed by interop channels) with a **.NET 10 MCP bridge**
on the same desktop. Any MCP client (Claude Code, Claude Desktop, MCP Inspector, …)
connects to the bridge over **streamable HTTP** and drives real desk UI: populate an FX
order ticket for trader approval, pull indicative quotes, stream the live blotter —
and, in the kernel topology, **launch apps that aren't even running yet**.

Read [ARCHITECTURE.md](ARCHITECTURE.md) for the design: the platform bus, the wire
protocol, capability registration, the two topologies, and the production-grade
posture (retries, backoff, timeouts, correlation ids, heartbeats/TTL, bounded queues,
validation at every boundary). [docs/FLOWS.md](docs/FLOWS.md) has the sequence and
flow diagrams — registration, tool calls hop by hop, launch-on-intent, resource
streaming, and the self-healing flows.

> **Design feedback queue:** open design observations awaiting a deliberate
> decision live in [ARCHITECTURE.md → "Design feedback (open — awaiting a
> decision)"](ARCHITECTURE.md#design-feedback-open--awaiting-a-decision). Reviews
> append there; check it before proposing or starting structural work.

## MCP spec status — read before extending

This bridge is **dual-era** — the spec's own word for "an implementation that supports
both modern and legacy versions" (`spec/mcp/2026-07-28` `basic/versioning.mdx`), where
**Modern** means "protocol versions that convey version, identity, and capabilities as
per-request metadata (revision `2026-07-28` and later)" and **Legacy** means "protocol
versions that establish a session with an `initialize` handshake (`2025-11-25` and
earlier)". Both revisions are vendored verbatim under `spec/`, and "A dual-era server
**MAY** serve both eras concurrently on the same endpoint or process" — which is exactly
what `/mcp` does.

It is built on `ModelContextProtocol.AspNetCore` **2.3.0** plus
`ModelContextProtocol.Extensions.Tasks` 2.3.0, running
`HttpServerSessionMode.StatefulForInitializeClients`, which "tracks a long-lived session
for clients that use the `initialize` handshake and serves clients using the
`2026-07-28` or later protocol revision statelessly on the same endpoint" (SDK API
docs). No `ProtocolVersion` is pinned on the server, so a client's own choice decides
which era it gets. Claude Code's v2 runtime asks for 2026-07-28 and is served
statelessly; MCP Inspector and older agents open with `initialize` and get a session.

What a client actually observes, per era:

| Feature | 2025-11-25 session | 2026-07-28 request |
|---|---|---|
| `tools/list` (deterministic order), `tools/call`, in/out schema validation, annotations, icons, resource links | ✅ | ✅ |
| `resources/list`, `resources/read`, `resources/templates/list`, `completion/complete` | ✅ | ✅ |
| `ttlMs` + `cacheScope` on every cacheable result | ✅ | ✅ |
| MCP Apps views (`ui://` resource, `_meta.ui`, app-only tools), for a client that declares `io.modelcontextprotocol/ui` | ✅ declared in `initialize` | ✅ declared in each request's `_meta` |
| `notifications/progress` on a `progressToken` | ✅ | ✅ |
| `structuredContent` | JSON **objects** only — a scalar or array travels as text | any JSON value (SEP-2106) |
| Elicitation (ambiguity pick, launch consent) | ✅ — the SDK turns the same handler's input request into a real `elicitation/create` | ✅ — `input_required`, answered on the client's retry (SEP-2322) |
| Tasks (`io.modelcontextprotocol/tasks`) | ✗ — a session has nowhere to declare the extension, so the call answers synchronously | ✅ per-request opt-in → `tasks/get` polling, `tasks/cancel` (SEP-2663) |
| `tools/list_changed` / `resources/list_changed` / `resources/updated` | ✅ — pushed unsolicited down the session | ✅ — on a `subscriptions/listen` stream the client holds open, and only the kinds it asked for |
| Subscribing to a resource | ✅ `resources/subscribe` / `unsubscribe` | ✅ — the URI goes in the `subscriptions/listen` filter; the old RPC is refused for this revision |
| `logging/setLevel` + `notifications/message` | ✅ (Deprecated, SEP-2577) | ✗ — removed by the revision |
| Sampling — the desk's "Summarise blotter ▸" | ✅ (Deprecated, SEP-2577) | ✗ — a desk-initiated request has no client request to ride |
| `/readyz` accounting | `mcpSessions` | `mcpListenStreams` — never a session; a modern client that only calls tools appears in neither |

Sampling and Logging are **Deprecated** by SEP-2577, with earliest removal "First
revision released on or after 2027-07-28" (`deprecated.mdx`); they stay because the
sessions that can use them stay. Change delivery reaches both eras: the revision's
instruction was to "Replace the HTTP GET endpoint and
`resources/subscribe`/`resources/unsubscribe` with `subscriptions/listen`: a single
long-lived POST-response stream for opted-in server-to-client change notifications", and
the bridge serves that stream itself (worked example below). The modern era's per-request
log level (`io.modelcontextprotocol/logLevel` in `_meta`) is **deliberately not built**:
it belongs to the Deprecated Logging feature — "New implementations **SHOULD NOT** adopt
it; existing implementations **SHOULD** migrate to … OpenTelemetry for structured
observability" (`server/utilities/logging.mdx`) — and the bridge already publishes the
same lifecycle as metrics and spans. A modern client that wants the bridge's view of its
call joins the trace instead: a W3C `traceparent` in `_meta` (SEP-414) becomes the parent
of the bridge's `mcpbridge.mcp.tool_call` span, closing the client half of the
propagation gap [docs/PRODUCTION-READINESS.md](docs/PRODUCTION-READINESS.md) names.

[docs/SPEC-COVERAGE.md](docs/SPEC-COVERAGE.md) is the per-feature coverage map with the
era column and the file pointers; both eras are gated by the assembled-host suite in
`dotnet/tests/Platform.Server.Tests/Mcp*Tests.cs`, where `McpModernEraTests` pins a
2026-07-28 client and the rest pin 2025-11-25.

## Two topologies, one protocol

| | **app-direct** (v0.1) | **kernel** (v0.2) |
|---|---|---|
| Registration | each app ↔ bridge | apps → **kernel** → one link → bridge |
| Invocation | bridge raises intents itself | bridge → **validated kernel ingress** → **Interop Router** → app |
| Launch-on-intent | — | router opens registry-declared apps on demand |
| Data plane (channels/snapshots) | direct | bus plane: direct. Native plane (OpenFin): each datum rides a PrivateChannel whose provider runs in the kernel window's interop broker, to the router, which republishes it to the bridge; snapshots and listener counts stay direct on the bus. Never through the kernel's registry, ingress or control-plane code |
| App code | identical | identical (apps can't tell which topology they're in) |

Under OpenFin the kernel is the platform provider, hidden by its manifest
(`platform.autoShow: false`); in the dev-browser demo `kernel.html` is an ordinary tab with
its own activity feed. The Interop Router is a separate application, visible in both, with
an activity feed, so you can watch delivery happen.

## Layout

The table below is the map. For *"which component owns this thing?"* — the FDC3 error vocabulary,
the readiness verdict, loop protection, the router seat — search
[docs/CAPABILITIES.md](docs/CAPABILITIES.md), which lists per component what it owns, what it
refuses and how it says so, what it deliberately does not own, and its known gaps. For the
pictures — every process and library with the boundary each arrow crosses, the FDC3 vocabulary map,
and a request traced through the library internals — see [docs/DIAGRAMS.md](docs/DIAGRAMS.md).

| Path | What |
|---|---|
| `packages/interop` | TS interop library: envelope bus over the container's bus hub (OpenFin Channel) **or** dev WebSocket, FDC3-like intent/channel/broadcast router |
| `packages/platform` | TS platform API: `connectPlatform`, `registerIntentTool` / `registerRequestTool` / `registerResource`, heartbeats, auto re-registration |
| `packages/kernel` | TS kernel + Interop Router cores: the container bus hub and its per-recipient policy, registration authority, satellite ingress (stubbed API-key gate), liveness queries, launch-on-intent |
| `apps/fx-trader` | React 19 + Vite demo app (order ticket, pricer, blotter, platform activity feed) |
| `apps/fx-sales` | Second desk: same `create-fx-order` tool (auto-quotes), own `fx://sales/rfqs` resource, instrument broadcast |
| `apps/gallery` | Capability Gallery: the platform API as a graduated ladder — one small rung module per registration method (`src/rungs/rung1…rung9`) |
| `apps/platform-services` | Kernel + Interop Router windows (one Vite server, two pages) + `public/app-registry.json` (the hosted app registry) |
| `packages/fdc3-agent` | Reference FDC3 Desktop Agent Bridging client (the independent second implementation): wire mirror, a `Fdc3Agent` that `findIntent`/`raiseIntent`s over `/fdc3`, golden-parity + live e2e tests |
| `dotnet/src/Platform.Core` | Protocol-neutral core: registry, invocation dispatchers, resource/sampling coordination, bus + protocol (mirrors the TS wire contracts) |
| `dotnet/src/Mcp.Core` | The MCP projection on top: tool + resource-template catalogs, task store, elicitation seam, log routing |
| `dotnet/src/Fdc3.Core` | The FDC3 Desktop Agent Bridging projection: spec-shaped types and the error vocabulary, frame codec, connection registry and quotas, intent catalog/router, peer fan-out, loop guard (references `Platform.Core` only) |
| `dotnet/src/Platform.Hosting` | The `IProtocolSurface` seam the host composes protocol front ends through (so the two server libs never reference each other) |
| `dotnet/src/Mcp.Server` | The MCP front end: dynamic MCP server, `/mcp`, per-session lifecycle, SDK↔wire mapping — `AddMcpSurface()` |
| `dotnet/src/Fdc3.Server` | The FDC3 front end: `/fdc3` WebSocket, socket handler, idle sweep — `AddFdc3Surface()` |
| `dotnet/src/Platform.Server` | ASP.NET Core composition root: Kestrel + Serilog, the platform bus (dev hub at `/bus`), neutral core services, health endpoints — mounts the surfaces |
| `dotnet/tests` | xUnit suite (TS↔C# wire parity, bus semantics, registry TTL, tool routing, delegated trust, resource lifecycle) |
| `manifests/` | OpenFin application manifests (fx-trader, platform-kernel, interop-router) |

## Prerequisites

- Node 22+ and npm — then `npm install`
- .NET 10 SDK
- (container mode only) OpenFin RVM/runtime on Windows

## Quick start

### Everything, one command

```bash
npm run up            # websocket mode: bridge (kernel topology) + all four dev servers,
                      # then opens the kernel/router/desk/gallery pages for you
npm run up:openfin    # container mode: the same system as real OpenFin windows —
                      # kernel platform (broker + bus hub) → router → desks → gallery,
                      # then asks for the bus key the router window shows and starts
                      # the bridge with it
```

Both end with a readiness banner listing the registered apps and the MCP endpoint
(`http://localhost:7346/mcp`); Ctrl+C stops the dev servers and the bridge (in
container mode, close the OpenFin windows separately — they belong to the RVM, not
the script). The OpenFin manifests carry a
**placeholder `licenseKey`** and a shared **`--security-realm=mcp-demo`** (mirrored in
the bridge's `OpenFinSecurityRealm` setting) — both are dev-safe as-is: no OpenFin
license key is needed, and the realm keeps the demo's runtime isolated from any other
OpenFin software on the desktop. In container mode, intent calls ride the native FDC3
fabric (watch for "native fdc3" in the router window).

Everything below runs without OpenFin: dev mode swaps the container's bus hub for a
WebSocket hub hosted by the bridge (`ws://localhost:7346/bus`, mapped only with the dev transport
`Bridge:Transport=wshub`); the protocol, the
registration flow and the MCP surface are identical.

### App-direct demo (one command)

```bash
npm run demo          # bridge + fx-trader, via concurrently
```

Open http://localhost:5173, then connect an MCP client to `http://localhost:7346/mcp`:

```bash
claude mcp add --transport http fx-bridge http://localhost:7346/mcp
# or: npx @modelcontextprotocol/inspector  (Streamable HTTP, through its proxy, which sends no Origin;
#     the bridge serves no CORS, so a browser page cannot call /mcp directly)
```

Things to try — each one is real UI, watch the *Platform Activity* feed:

- `get-fx-quote` `{ "pair": "GBPUSD" }` — answered headlessly by the app's pricer.
- `create-fx-order` `{ "pair": "EURUSD", "side": "BUY", "notional": 5000000 }` — the
  ticket populates with an amber *agent request* banner and returns
  `PENDING_APPROVAL`; click **Approve ▸ Fill** and the trade lands in the blotter.
- Read / subscribe `fx://blotter` — snapshot, then live `resources/updated` stream
  while the producer runs (it stops the moment the last subscriber leaves).
- Kill the tab → TTL eviction + `listChanged`; reload → automatic re-registration.
- Late-load the second desk with `npm run dev -w fx-sales` (see *Notable behaviours*).

#### The capability spectrum: desks vs. gallery

The two desks are the **integrated showcase** — `create-fx-order` alone combines an intent
tool, an output contract, annotations, an icon, a resource link, a deferred/task-shaped
result, and multi-provider merging in one call. That density is the point of the desks, but
it hides where the *floor* is. The **Capability Gallery** (`apps/gallery`) is the other end
of the spectrum: a graduated ladder with **one registration method per rung**
(`src/rungs/rung1-request-tool.ts` … `rung9-sampling.ts`), each a tiny self-contained module
with a banner comment saying what you register, what the agent gets, and when it's fine to
stop. An app team can see the cost of each capability in isolation — rung 1 is ~10 lines.

Add it to either topology with `npm run dev -w gallery` (dev port 5176, registers as
`capability-gallery`). It exposes headless tools (`echo-upper`, `roll-dice`, `desk-clock`),
a UI-driving intent tool (`set-status-banner`), a demand-driven resource (`gallery://ticks`),
a resource template (`gallery://notes/{noteId}`), a human-gated deferred tool
(`confirm-action`), and an *Ask the agent ▸* sampling button. The ladder and a per-rung table
are the spine of [docs/APP-TEAMS.md](docs/APP-TEAMS.md).

#### Worked example: place an order, then follow the link to the fill

Ties three MCP primitives together in one hop — a tool call hands back a resource to
subscribe to:

1. `create-fx-order` `{ "pair": "EURUSD", "side": "BUY", "notional": 5000000 }`. The
   result carries **two** content blocks: the usual text/`structuredContent`
   (`{ "orderId": "ORD-…", "status": "PENDING_APPROVAL", … }`) **and** a
   `resource_link` pointing at `fx://blotter` (name *"FX trade blotter"*). The agent
   never had to know that URI a priori — the desk told it where the fill will land.
2. Follow the link: `resources/subscribe` `fx://blotter`. The producer starts (0→1)
   and you begin receiving `notifications/resources/updated`.
3. In the fx-trader window click **Approve ▸ Fill**. The order books, the blotter
   changes, and the next `resources/updated` fires — `resources/read` `fx://blotter`
   now shows the `ORD-…` row `FILLED` (with an `AGENT` badge). Unsubscribe → the
   producer stops.

Steps 1 and 3 work on either era; step 2 **as written** needs a 2025-11-25 session — a
2026-07-28 client's `resources/subscribe` is refused by the SDK before it reaches the
bridge (`-32601`, "Method 'resources/subscribe' is not available on protocol version
'2026-07-28'"), because "It replaces the former `resources/subscribe` RPC and the HTTP
GET endpoint." A modern client subscribes the modern way and follows the same fill —
next section.

The sales desk does the same with its own resource: `create-fx-order`
`{ …, "targetAppId": "fx-sales" }` returns `QUOTED` plus a `resource_link` to
`fx://sales/rfqs`.

#### Watching `fx://blotter` from a 2026-07-28 client (`subscriptions/listen`)

A modern client holds no session, so there is nothing for the server to push down. It
asks for a stream instead and keeps it open: "`subscriptions/listen` opens a long-lived
notification stream from the server to the client… the stream stays open and delivers
notifications until the client cancels it." One POST to `/mcp` with
`MCP-Protocol-Version: 2026-07-28` and `Accept: application/json, text/event-stream`:

```json
{
  "jsonrpc": "2.0",
  "id": 1,
  "method": "subscriptions/listen",
  "params": {
    "_meta": {
      "io.modelcontextprotocol/protocolVersion": "2026-07-28",
      "io.modelcontextprotocol/clientInfo": { "name": "ExampleClient", "version": "1.0.0" },
      "io.modelcontextprotocol/clientCapabilities": {}
    },
    "notifications": {
      "toolsListChanged": true,
      "resourceSubscriptions": ["fx://blotter"]
    }
  }
}
```

The response body **is** the subscription. Its first frame is the acknowledgement — "The
server **MUST** send `notifications/subscriptions/acknowledged` as the first message
carrying the subscription's ID in `_meta` under `io.modelcontextprotocol/subscriptionId`"
— and it is where you learn what the bridge agreed to, because "The `notifications` field
in the acknowledgment reflects the subset the server agreed to honor. Notification types
the server does not support are omitted":

```json
{
  "jsonrpc": "2.0",
  "method": "notifications/subscriptions/acknowledged",
  "params": {
    "_meta": { "io.modelcontextprotocol/subscriptionId": 1 },
    "notifications": {
      "toolsListChanged": true,
      "resourceSubscriptions": ["fx://blotter"]
    }
  }
}
```

Ask for `promptsListChanged` and it is simply absent from that list — this server has no
prompts to change. Ask for a URI no live app provides and only that URI drops out: the
stream still opens, and the honoured half is a real subscription rather than a polite
nothing.

Real, because the desk finds out about it. The 0→1 transition starts fx-trader's blotter
producer exactly as a session's `resources/subscribe` does. Click **Approve ▸ Fill** and
the update arrives on the open stream, tagged with the subscription id — which is the
listen request's own JSON-RPC `id`, so a client running several streams "can demultiplex
them":

```json
{
  "jsonrpc": "2.0",
  "method": "notifications/resources/updated",
  "params": {
    "_meta": { "io.modelcontextprotocol/subscriptionId": 1 },
    "uri": "fx://blotter"
  }
}
```

Then `resources/read` `fx://blotter` for the new rows, as on either era. Open the second
desk while the stream is up and `notifications/tools/list_changed` arrives on it with the
same tag — because you asked for that kind; `notifications/resources/list_changed` does
not, because you did not.

Closing the stream is the unsubscribe ("The **client** cancels it — close the SSE stream
(HTTP)"): demand falls to 0 and the desk's producer stops. Stop the *bridge* instead and
the listen request is answered with an empty result carrying the same tag, which is how a
client tells a clean shutdown from a dropped connection. Sessions and streams share one
demand count, so a blotter with one 2025-11-25 subscriber and two modern streams shows
the desk **three listeners**, not three audiences — `/readyz` reports the split as
`mcpSessions` and `mcpListenStreams`.

#### Autocomplete an order id and read one order (resource template)

The desk registers a resource **template**, `fx://orders/{orderId}`, so an agent can look
up a *single* order by id — with the id autocompleted from the live blotter. The party
trick is that both the completion and the read are answered by the running frontend, not by
cached bridge state:

1. `resources/templates/list` → one template, `fx://orders/{orderId}` (name *"FX order"*),
   alongside the concrete `fx://blotter` resource.
2. Place and approve a couple of orders first (see the worked example above) so the blotter
   has some `ORD-…` rows. Then `completion/complete` with
   `{ "ref": { "type": "ref/resource", "uri": "fx://orders/{orderId}" },
   "argument": { "name": "orderId", "value": "ORD" } }`. The bridge dispatches this to the
   desk like any invocation; the desk filters its **live blotter** ids by the prefix and
   returns them (capped at 100, with `total`/`hasMore`). Every id it offers is one you can
   read.
3. `resources/read` `fx://orders/ORD-…` (pick one from the completion). The bridge matches
   the concrete URI to the template, routes the read to the desk, and returns *that* order's
   detail from the blotter (`{ orderId, status, pair, side, notional, rate, … }`). Read an
   id that never existed → a clean `NO_HANDLER`/`HANDLER_ERROR` error, never a hang. A URI no live
   app serves is a JSON-RPC `-32602` (Invalid Params) to a 2026-07-28 client and `-32002`
   (Resource not found) to a 2025-11-25 session — the two revisions name "does not exist"
   differently — and every other read failure is `-32603`.

In MCP Inspector, watch the fx-trader *Platform Activity* feed: each completion and read
logs an `order … read` line — the frontend app is doing the work. In the kernel topology the
completion and read ride the validated ingress through the Interop Router exactly like a tool
call (FLOWS "Resource templates + completions").

#### Worked example: an external FDC3 agent raises into the container

An app *outside* the container that already speaks FDC3 can drive the same desk without
learning our tool vocabulary — it connects to `/fdc3` and speaks **Desktop Agent Bridging**.
The reference agent (`packages/fdc3-agent`) is the client:

> **Writing your own client?** [docs/FDC3-WIRE-SPEC.md](docs/FDC3-WIRE-SPEC.md) is the
> self-contained wire specification for `/fdc3` — every frame in both directions with real
> bytes, every error literal and what provokes it, every timeout and limit, and everything we
> deliberately do not implement. It is written for a team outside this repo and stands alone.

```ts
const agent = new Fdc3Agent({ url: 'ws://localhost:7346/fdc3', requestedName: 'acme' });
await agent.connect(); // bridge speaks first (hello) → handshake → bridge assigns the name

// discover: who can resolve this intent?
const appIntent = await agent.findIntent('CreateFxOrder', { type: 'demo.fx.order' });
//   → { intent: { name: 'CreateFxOrder' }, apps: [{ appId: 'fx-trader', instanceId,
//        desktopAgent: 'openfin-container', resultType: 'demo.fx.orderAck' }, …] }

// …and you can narrow by what comes BACK. `resultType` is declared by the app team on the
// intent binding, so this returns only desks that say they answer with an order ack — and
// an app that declared nothing is excluded rather than assumed to match.
await agent.findIntent('CreateFxOrder', { type: 'demo.fx.order' }, 'demo.fx.orderAck');

// raise (pre-targeted — bridged raises always name the app), two-phase:
const { resolution, result } = await agent.raiseIntent(
  'CreateFxOrder',
  { type: 'demo.fx.order', pair: 'EURUSD', side: 'BUY', notional: 5_000_000 },
  { appId: 'fx-trader', desktopAgent: 'openfin-container' },
  (r) => console.log('taken by', r.source.instanceId), // phase 1: IntentResolution
);
// phase 2: result.context — the desk's answer (fx-trader: FILLED after the human approves; fx-sales: QUOTED)
```

The raise lands in the **identical** `create-fx-order` handler an MCP `tools/call` reaches, with
identical bytes — the desks needed no change. Prove it headlessly with the bridge up:
`npx vitest run packages/fdc3-agent/test/e2e.live.test.ts` (registers a desk over `/bus`, then
raises over `/fdc3`). Details in [docs/FDC3-COVERAGE.md](docs/FDC3-COVERAGE.md),
[docs/FDC3-WIRE-SPEC.md](docs/FDC3-WIRE-SPEC.md) (the frames themselves) and FLOWS
"FDC3 raiseIntent from outside".

#### Worked example: an intent whose answer is a live stream (`IntentResult` = Channel)

FDC3 lets a raise answer with a **channel** instead of a value — the caller subscribes and data
arrives until it disconnects. Desk 7 registers `stream-fx-quotes` that way, and the interesting part
is that the *same* registration serves two protocols honestly:

```ts
// The desk (apps/fx-trader/src/platform/boot.ts) — one call, one extra field.
client.registerIntentTool({
  name: 'stream-fx-quotes',
  intent: 'StreamFxQuotes',
  contextType: 'demo.fx.streamRequest',
  resultType: 'channel<demo.fx.quote>',          // ← FDC3's channel-result syntax
  resultChannel: {                                // ← the channel it streams over
    channelId: 'fx.quotes',
    start: (publish) => { const t = setInterval(() => publish(quote()), 1000); return () => clearInterval(t); },
  },
  handler: ({ pair }) => ({ pair, streaming: true }),   // ← what MCP gets
});
```

From the **FDC3** side (`packages/fdc3-agent`, or any bridging client):

```ts
// Discovery: a bare "channel" request matches `channel<X>` declarations too — the spec's one
// non-exact filter rule, and the reason `findIntent(…, 'demo.fx.quote')` would NOT find this desk.
await agent.findIntent('StreamFxQuotes', { type: 'demo.fx.streamRequest' }, 'channel');

const { result } = await agent.raiseIntent(
  'StreamFxQuotes', { type: 'demo.fx.streamRequest', pair: 'EURUSD' },
  { appId: 'fx-trader', desktopAgent: 'openfin-container' },
);
result.channel;            // { id: 'pc-…', type: 'private' } — and no `context`: the arms are exclusive

const sub = agent.subscribeResultChannel(result.channel, 'demo.fx.quote', (q) => console.log(q));
// …quotes arrive. Watch the desk's Platform Activity feed: "first quote-stream subscriber —
// pricer feed started". Nothing streamed before this line: demand begins at the LISTENER.
sub.disconnect();          // …"last quote-stream subscriber left — pricer feed stopped"
```

From the **MCP** side, `tools/call` `stream-fx-quotes` returns `{ pair, streaming: true }`. MCP has
no channel primitive, so the agent gets the handler's acknowledgement rather than a pretend stream —
one tool, two truthful answers.

Prove it headlessly with the bridge up (`npm run bridge`):
`npx vitest run packages/fdc3-agent/test/e2e.live.test.ts`. Details in
[docs/FDC3-COVERAGE.md](docs/FDC3-COVERAGE.md) (*"What `channel<X>` guarantees"* and *"What closes a
result channel"*) and FLOWS *"An intent result that IS a channel"*.

#### Worked example: a container desk raises at a remote agent's app

The other direction. Under OpenFin in kernel topology a desk calls plain FDC3 — no platform
API, no bus, nothing it would not write against any Desktop Agent:

```ts
// Who can chart an instrument? The answer spans the whole desktop.
const appIntent = await fdc3.findIntent('ViewChart', { type: 'fdc3.instrument', ticker: 'AAPL' });
//   → apps: [ { appId: 'fx-trader',  instanceId, desktopAgent: 'openfin-container' },   // a container desk
//             { appId: 'blotter',    instanceId, desktopAgent: 'zenith'            } ]  // an app another agent fronts

// Pick the remote one and raise at it — the `desktopAgent` is the whole difference.
const resolution = await fdc3.raiseIntent('ViewChart', context, { appId: 'blotter', desktopAgent: 'zenith' });
const chart = await resolution.getResult(); // the remote handler's own answer
```

What makes that one list rather than two: the kernel **is** the container's interop broker, so
`findIntent` lands in its `handleInfoForIntent`, which merges its own registry with a
`findIntent` **fan-out** the bridge performs across every connected Desktop Agent (bridging has
no `addIntentListener`, so fan-out is the only discovery the spec defines). A raise naming
another agent never touches a container window: the kernel hands it to the bridge on
`platform/fdc3/remote`, the bridge forwards it down that agent's socket, and the two-phase
answer comes back as one bus response. A peer that does not answer in time is disclosed as an
`errorSource` — narrated on the kernel's activity feed — and never blocks the desk. The
remote app is never registered anywhere: it stays invisible to the MCP surface, structurally.

`getResult()` is the third line above, and it works for the same reason the first two do — the
kernel owns the seam. OpenFin settles that promise from a **local** intent listener, so the kernel
fronts the remote app with a proxy listener of its own and hands the relayed remote result back
through it. A desk therefore never needs a non-standard accessor to reach a remote result, which is
what keeps it a portable FDC3 client.

The same holds when the remote answer is a **stream** rather than a value:

```ts
const resolution = await fdc3.raiseIntent('QuoteStream', instrument, { appId: 'blotter', desktopAgent: 'zenith' });
const channel = await resolution.getResult();       // a real PrivateChannel, not an id
const sub = await channel.addContextListener('demo.fx.quote', (q) => render(q));
// …later
sub.unsubscribe();                                   // the remote producer stops
channel.disconnect();                                // and the channel is over, on both sides
```

A channel cannot be relayed the way a value can — `Channel` is `{ id, type }` and nothing else on the
wire, and the remote channel has no existence inside this container — so the kernel mints a
PrivateChannel of its own and stands between the two ends: the desk's listener and disconnect are
reported out to the creating agent, and the creator's broadcasts come back and are re-broadcast on the
proxy. The producer starts on the *listener*, not on the handover, so taking a channel and ignoring it
costs the remote desk nothing.

FLOWS "Container app raises at a remote agent" and "The other way round: a remote agent's channel,
consumed by a desk", plus [docs/FDC3-COVERAGE.md](docs/FDC3-COVERAGE.md), have the detail — including
the two knowing deviations on this leg: both raise phases arrive together, and the container's channel
events ride one message that the bridge **answers** (the spec's own channel exchanges have no response
frame to refuse on).

#### Reading tool annotations (permission hints)

`tools/list` carries MCP **annotations** the client uses to decide how much
friction a call deserves:

- `get-fx-quote` → `readOnlyHint: true, idempotentHint: true` — a client may run it
  automatically without a confirmation prompt (nothing changes, and asking twice is
  harmless).
- `create-fx-order` → `readOnlyHint: false, destructiveHint: false,
  idempotentHint: false` — it mutates desk state and each call is a distinct order, so
  a careful client should **confirm with the user first**. (It is *not* destructive —
  it only ever appends a ticket — which is itself a useful hint: a client can treat it
  as lower-risk than a delete.)

The hints ride the registration wire unchanged through the kernel and surface on
`Tool.annotations`. Dispatch never branches on them; the one thing that does is a **read** API key
(see "Giving an AI client its API key"), which sees and calls only a tool name that every
providing desk annotates `readOnlyHint: true`.

#### Branded tools and resources (icons)

Each desk registers a small inline data-URI SVG monogram (Desk 7 blue, Desk 4 teal)
on its tools and resources. In **MCP Inspector** they render next to each tool/resource
in the list — desk branding travels with the capability, no asset server needed.
In the kernel topology the *launchable* desk's icon is pushed from `app-registry.json`,
so the merged `create-fx-order` tool shows **both** desks' monograms even while
fx-sales has no window open (see below).

#### Presenting a tool through a view (MCP Apps)

A desk can hand a UI-capable host an interactive HTML **view** to render in place of a tool's
plain result (MCP Apps, SEP-1865, `spec/mcp-apps/v2.0.3/`). The app declares the view and links
tools to it. Nothing about the view is MCP-shaped on the app side:

```ts
platform.registerView({
  name: 'ticket',
  title: 'FX order ticket',
  csp: { connectDomains: ['https://api.example.com'] }, // omit for none: the host's restrictive default
  permissions: ['clipboardWrite'],                       // advisory: feature-detect in the page
  prefersBorder: true,
  html: () => renderTicketHtml(),                        // a complete HTML5 document, read live each time
});
platform.registerIntentTool({ name: 'create-fx-order', /* … */ view: 'ticket' });
platform.registerRequestTool({                          // a button INSIDE the view, never offered to the model
  name: 'approve-order',
  description: 'Approve a pending order',
  input: z.object({ orderId: z.string() }),
  visibility: ['app'],
  handler: ({ orderId }) => approve(orderId),
});
```

What a client then sees depends on what it declared, in either era:

1. A host that declares `capabilities.extensions["io.modelcontextprotocol/ui"] =
   { "mimeTypes": ["text/html;profile=mcp-app"] }`, in `initialize` for a session or in `_meta`
   for a 2026-07-28 request, gets three things:
   - `create-fx-order` with `"_meta": { "ui": { "resourceUri": "ui://mcp-bridge/fx-trader/ticket" } }`.
   - `approve-order` with `"visibility": ["app"]`. The host keeps it from its model.
   - `ui://mcp-bridge/fx-trader/ticket` in `resources/list`. `resources/read` returns the desk's HTML as
     `text`, with `mimeType` `text/html;profile=mcp-app` and `_meta.ui.csp` /
     `permissions: { "clipboardWrite": {} }` / `prefersBorder` beside it.
2. The view's Approve button reaches the bridge as an ordinary `tools/call approve-order`
   relayed by the host, judged by the registered `inputSchema` like any call.
3. A client that does not declare it sees a plain bridge.
   `create-fx-order` has no `_meta.ui`, no `ui://` resource is listed, and `approve-order` is
   absent. Calling it by name anyway is refused, and the desk is never asked.
4. `tools/list` carries `cacheScope: "private"` while any live tool has a view link or a declared
   visibility, and `resources/list` does while any view is live, because each then differs by
   caller. Otherwise both stay `"public"`.

The demo desks do not register a view yet, and the bridge has not been driven against a
rendering host. Claude Code is not one (it is absent from the client matrix in
`spec/mcp/2026-07-28/docs/extensions/client-matrix.mdx`). Use Claude Desktop, claude.ai or
MCPJam. The behaviour above is pinned by `McpAppsTests`, in both eras (FLOWS "MCP Apps view").

### Kernel-topology demo (one command)

```bash
npm run demo:kernel   # bridge (--Bridge:Topology=kernel) + fx-trader + fx-sales + platform-services
```

Then open, each in its own tab:

1. **http://localhost:5175/kernel.html** — the kernel (open this first and keep it
   open: it owns `platform/control` now).
2. **http://localhost:5175/router.html** — the Interop Router.
3. **http://localhost:5173** — fx-trader. Watch it register in the kernel's feed and
   get forwarded to the bridge. **Do not open fx-sales** — leaving it closed is the
   point of the launch demo.

Connect the same MCP client and check the surface:

- `GET http://localhost:7346/readyz` → `"topology": "kernel"` plus a `launchable`
  list pushed from the app registry.
- `create-fx-order`'s `targetAppId` enum offers **both** desks — fx-sales marked
  *"not running — will be launched on demand"*.

Now the headline call: `create-fx-order` with `"targetAppId": "fx-sales"` while
fx-sales has no window.

- **In OpenFin**: the router creates the fx-sales window, waits for its live
  registration, raises the intent, and the call returns `QUOTED` — one call, fully
  automatic.
- **In a dev browser**: popup blockers eat gesture-less `window.open`, so the call
  returns an actionable error and the router window shows a **Launch fx-sales ▸**
  card. Click it (a click is a gesture), the app opens and registers through the
  kernel, and the repeat call returns `QUOTED`. (Some embedded browsers navigate the
  router's own tab instead of opening a new one — just reopen router.html.)

Also worth watching: every intent flows bridge → kernel ingress (stubbed API-key
gate) → router → app, visible hop-by-hop in the two feeds; and resource data never
passes the kernel's own code — subscribe `fx://blotter` and note the kernel feed stays
silent while updates stream. (Under OpenFin each update still crosses the hidden kernel
window, inside the PrivateChannelProvider the runtime's interop broker runs there —
runtime code, not the kernel's.)

#### Watching progress during a launch-on-intent call

Repeat the headline `create-fx-order → fx-sales` call, but have your MCP client attach
a **`progressToken`** (in MCP Inspector, calls carry one automatically; over raw JSON-RPC
put `"_meta": { "progressToken": 42 }` in the `tools/call` params). As the router
launches fx-sales and waits for it to register, the client receives a stream of
`notifications/progress` narrating the hops:

```
progress 1 — received intent CreateFxOrder
progress 2 — launching fx-sales…
progress 3 — waiting for fx-sales to register…
progress 4 — raising CreateFxOrder → fx-sales
```

then the ordinary `QUOTED` result. Progress is advisory — send no token and the call
runs identically (no progress, same result). App-direct topology emits none
by design (no launch, no hops).

#### Turning on the MCP logging channel

The bridge declares the MCP `logging` capability. Send **`logging/setLevel`** with
`{"level":"info"}` (or `"debug"`), then drive the surface — register an app, call a
tool, subscribe a resource, run the launch call above. Each lifecycle event arrives as
`notifications/message`, filtered to your level, tagged with a stable logger name:

```
[info]    bridge.session  mcp session started (transport=wshub, topology=kernel)
[info]    bridge.registry app registered: fx-trader (2 tool(s), 1 resource(s))
[info]    bridge.tools    tool call dispatched: create-fx-order
[info]    bridge.launch   launching fx-sales…
[info]    bridge.tools    tool call ok: create-fx-order → fx-sales in 843ms
[warning] bridge.registry app evicted (no heartbeat): fx-sales (…)
```

Default level is `warning` (quiet until you opt in). The per-envelope hot paths stay
silent by design — this is lifecycle narration, not a packet trace.

Era note: this channel is a **2025-11-25 session** feature and Deprecated (SEP-2577).
The 2026-07-28 revision removes `logging/setLevel` — "Log level is now set per-request
via `io.modelcontextprotocol/logLevel` in `_meta`; servers MUST NOT emit
`notifications/message` for requests that did not include this field" — and a modern
client gets no log channel from this bridge by decision: that per-request lens belongs to
the Deprecated Logging feature, and the bridge's OpenTelemetry metrics and spans (plus a
`traceparent` in `_meta`, which joins the caller's trace) are the migration path the
revision itself names.

#### Being asked instead of erroring: elicitation (pick a desk, consent to a launch)

When your MCP client **renders** an **elicitation** prompt (MCP Inspector does; Claude Code
the Claude Code **desktop app** does not implement elicitation and answers without showing
you anything, so drive this from the Claude Code **CLI** or Inspector),
two moments that would otherwise be an error or a silent action become questions — inside
the same logical tool call, on **either era**: a 2026-07-28 client is asked by being handed
`input_required` and retrying, and a 2025-11-25 session is asked by `elicitation/create`,
from one implementation.

1. **Ambiguity → a pick dialog.** With both desks providing `create-fx-order`
   (both running, or fx-sales merely launchable in kernel topology), call it with
   **no `targetAppId`**. Instead of the fail-fast error, Inspector pops a
   single-select — *"fx-trader (running)"* / *"fx-sales (not running — will be
   launched)"* — and the call proceeds with your pick exactly as if you had passed
   `targetAppId`. Refuse the dialog and the call returns a clean error ("the choice of app
   for … was declined") **naming the candidates and the `targetAppId` retry**, without
   dispatching anything. The message stops short of saying *the user* refused, deliberately:
   a client that cannot render the prompt answers the same way, so the wire cannot tell a
   person's "no" from a client's silence, and the retry route works either way.
2. **Launch → a consent dialog.** In the kernel topology, target (or pick)
   `fx-sales` while it has no window. Before launching, the bridge asks —
   *"'fx-sales' isn't running. Launch it to handle 'create-fx-order'?"* Accept and
   the launch-on-intent flow runs as usual (progress narration and all); refuse and you get
   "launching 'fx-sales' was declined…", the two ways forward, and no window opens.

The honest caveat: this is **capability-gated**, not required. A headless or
minimal client that doesn't declare the `elicitation` capability takes the
non-interactive path — ambiguous calls fail fast with the candidate list (retry with
`targetAppId`), and launches proceed automatically — and no round trip is spent asking.
Human think-time in a dialog is never charged against the app-invocation timeout — the
deadline starts once the answers are in hand. Diagram: FLOWS.md "Elicitation inside a tool call"; design:
ARCHITECTURE "Elicitation: ambiguity and launch consent".

#### The approval as a durable MCP task (get the true FILLED/REJECTED)

`create-fx-order` returns `PENDING_APPROVAL` the instant the ticket populates — but the
*real* outcome only exists after a human clicks **Approve ▸ Fill** or **Reject**, which
can be minutes later. With the MCP **tasks** extension a task-aware client stops guessing
and receives the true terminal result on a task it can poll.

Tasks are the `io.modelcontextprotocol/tasks` extension, opted into **per request** — so
this path needs a **2026-07-28 client**, which is the only era with a per-request `_meta`
to declare it in. Declare the extension in the client capabilities the request carries:

```jsonc
// tools/call
{ "name": "create-fx-order",
  "arguments": { "pair": "EURUSD", "side": "BUY", "notional": 5000000 },
  "_meta": {
    "io.modelcontextprotocol/clientCapabilities": {
      "extensions": { "io.modelcontextprotocol/tasks": {} }   // ← opts this call into a task
    }
  } }
```

1. The call returns **immediately** with a `CreateTaskResult` — `resultType: "task"`,
   carrying `{ taskId, status: "working", ttlMs, pollIntervalMs, … }` rather than the tool
   result — `ttlMs` is the bridge's retention window and `pollIntervalMs`
   (`Bridge:TaskPollIntervalMs`, default 1000, on `/readyz`) the cadence it suggests for a
   human-paced approval.
   `PENDING_APPROVAL` is not the answer; the task is.
2. In the fx-trader window, click **Approve ▸ Fill** (or **Reject**) whenever you like.
   The desk publishes the terminal result out of band, correlated by the order id.
3. Poll it: `tasks/get { taskId }` goes `working` → `completed`, and on the terminal poll
   its `result` field holds the real `CallToolResult` — `{ "orderId": "ORD-…", "status":
   "FILLED", "rate": …, … }` (or `"REJECTED"`). "When the status reaches `completed`, the
   `result` field contains what the original request would have returned synchronously."
   (SDK clients: `CallToolAsTaskAsync` → `GetTaskAsync`.) There is no blocking retrieval —
   SEP-2663 "replaces the blocking `tasks/result` method with polling via `tasks/get`" and
   "removes `tasks/list`".

Two more paths worth trying: **cancel** a waiting task with `tasks/cancel { taskId }`
(status → `cancelled`); and let the approval window lapse (leave the ticket untouched past
`TaskApprovalTimeoutMs`) — the task settles `failed` with "no decision arrived…".

The compatibility half: send the **same call without** declaring the extension and you get
the plain synchronous behaviour byte-for-byte — an immediate `PENDING_APPROVAL` result plus
the `fx://blotter` `resource_link`, and you watch the blotter for the fill. A client that
never declares the extension never learns tasks exist, and the bridge never hands out a
task handle unsolicited even though SEP-2663 permits it. That is also every 2025-11-25
session, which has no per-request `_meta` to opt in with. Diagram: FLOWS.md "Deferred
results (durable approval)"; design: ARCHITECTURE "Why approval is task-shaped".

#### The desk asks the agent: "Summarise blotter ▸" (sampling — the arrow inverts)

Everything above is an agent driving the desk. This one is the reverse: the **desk
consumes the agent**. The fx-trader window has a *Desk Assistant* panel with a
**Summarise blotter ▸** button — clicking it sends the current blotter rows to the
bridge as an MCP **sampling** request (`sampling/createMessage`), the bridge asks the
connected client's LLM to summarise them, and the answer renders back in the desk panel.

The honest caveat first: this needs an MCP client that holds a **2025-11-25 session**
and **declares the `sampling` capability** — MCP Inspector does; Claude clients
historically don't. Both halves are required because a server can only call back into a
client that has a session: a 2026-07-28 client is served per request, is never a
selectable session, and has no in-flight request of its own for a desk-initiated ask to
ride. Sampling is also Deprecated by SEP-2577. With no capable session connected, the
button doesn't hang or crash: the panel shows the
structured error the bridge returned — *"no connected agent client supports sampling —
connect an MCP client that declares the sampling capability (e.g. MCP Inspector) and try
again"*. That degradation is the demo as much as the success path.

With MCP Inspector connected (Streamable HTTP, `http://localhost:7346/mcp`):

1. Give the blotter some rows — subscribe to `fx://blotter` for a minute (the simulated
   flow books trades), or place and approve an order.
2. Click **Summarise blotter ▸** in the fx-trader window. Inspector's *Sampling* tab
   receives the `sampling/createMessage` request (messages = the blotter rows as text,
   a system prompt, `maxTokens`); approve it / provide the completion there.
3. The summary appears in the desk panel, and the *Platform Activity* feed logs the
   round trip. If several clients are connected, the bridge picks the **most recently
   connected** sampling-capable one.

Works identically in the kernel topology — the request rides app → kernel → bridge and
the answer unwinds back along the same correlations (watch the kernel feed log the
forward). Sampling has its own deadline (`SamplingTimeoutMs`, 60s default), so a slow
model never collides with tool timeouts. Text-only by design — the SEP-1577
tools-in-sampling option is a documented gap (ARCHITECTURE "Sampling: the inverted
arrow"); diagram: FLOWS.md "Sampling: the reverse flow".

### Script reference

| Script | What it runs |
|---|---|
| `npm run demo` | app-direct: bridge + fx-trader |
| `npm run demo:kernel` | kernel topology: bridge (kernel mode) + all three dev servers |
| `npm run bridge` / `npm run bridge:kernel` | just the bridge, app-direct / kernel |
| `npm run dev:apps` | just the three dev servers |
| `npm run dev -w fx-sales` | one dev server (late-load demo) |
| `npm run present` | press-Enter MCP-client driver for the live demo (see [docs/demo/PRESENTER.md](docs/demo/PRESENTER.md)) |
| `npm run check` | the whole unit gate in one go: typecheck, every vitest workspace, every xunit project — the first two CI jobs (`.github/workflows/ci.yml`) |
| `npm test` / `dotnet test dotnet` | the two halves of that gate separately; the `*.live.test.ts` suites skip themselves without a bridge on `:7346` |
| `npm run bridge` then `npm test -w packages/fdc3-agent` | the live FDC3 conformance suites against a real bridge — CI's third job does exactly this on a Linux runner, and fails if a suite skipped |

### Seeing the numbers (metrics and traces)

The bridge publishes metrics and spans on one OpenTelemetry meter/source, `OpenFin.McpBridge`.
**Nothing is exported by default** — there is no collector on a dev machine, and this console is
the demo's narration — so reading them is an explicit act. The zero-infrastructure way:

```bash
npm run bridge -- --Telemetry:ConsoleMetrics=true --Telemetry:ConsoleMetricIntervalMs=5000
```

Drive a tool call or two, wait for the next interval, and the snapshot prints. Look for
`mcpbridge.dispatch.duration` (tagged `mcpbridge.topology` — run the same call under
`npm run demo:kernel` to price the extra kernel hop), `mcpbridge.mcp.tool.calls`, and — with FDC3
agents attached — `mcpbridge.fdc3.peer.answer.duration`, which is tagged with each peer agent's
name and is what answers *"which hop spent the budget?"* when a fan-out is slow.

Spans (`--Telemetry:ConsoleTraces=true`) are a separate switch on purpose: one per tool call and
per fan-out drowns the log. With a real collector, `--Telemetry:Otlp=true` exports both; leave
`Telemetry:OtlpEndpoint` unset to honour the standard `OTEL_EXPORTER_OTLP_*` environment
variables.

The span tree does not end at the bridge. The `mcpbridge.dispatch` span leaves on the bus
envelope itself, as a `traceparent` spelled exactly like the HTTP header — so the request the
kernel, router and desk receive names the bridge's span as its parent:

```json
{
  "v": 1, "id": "…", "kind": "request", "topic": "platform/kernel/ingress",
  "source": { "appId": "mcp-bridge", "instanceId": "…" }, "ts": 1760000000000,
  "traceparent": "00-0af7651916cd43dd8448eb211c80319c-00f067aa0ba902b7-01",
  "payload": { "type": "kernel.ingress", "invocation": { … } }
}
```

With `--Telemetry:ConsoleTraces=true` on, the `Activity.TraceId`/`SpanId` printed for the
dispatch span are the two ids in that string. The container legs are the same two switches,
spelled for Vite — set them in the environment the dev servers start with:

```bash
VITE_CONSOLE_TRACES=true npm run dev:apps
```

Each page (kernel, router, desk) then prints its `bus.serve` and `bus.request` spans to its own
console, every one carrying the trace id the MCP client sent and parented to the hop before it
(a caller whose `traceparent` ends in `-00` has asked not to be traced, and the pages obey it
exactly as the bridge does).
`VITE_OTLP_TRACES_URL=http://localhost:4318/v1/traces` exports them to a collector instead,
alongside the bridge's. With neither set, a page records nothing and relays the context through
unchanged. The FDC3 socket frames never carry it at all, on purpose — see ARCHITECTURE.md,
*"Why the trace stops at the FDC3 boundary"*.

Two more switches exist for a deployment rather than a demo. `--Telemetry:MetricCardinalityLimit`
states how many distinct tag combinations each caller-tagged stream may hold before the rest fold
into `otel.metric.overflow` — it defaults to the SDK's own 2000, so it changes nothing until you
lower or raise it. `--Telemetry:AspNetCoreInstrumentation=true` adds a request span around each
call, with the health probes filtered out; it is off by default because this bridge's MCP session
and `subscriptions/listen` streams are long-lived, and a request span over one of those stays open
for as long as the client is attached. Log lines in `logs/` carry `[traceId/spanId]` either way,
so a line joins to the span that produced it.

## Run in the OpenFin container

Start the Vite servers, launch the container, then start the bridge with the bus key the router
window shows:

```bash
npm run dev:apps
npm run openfin:kernel         # launches kernel, router, then fx-trader
# Interop Router window → Bus key → Copy
dotnet run --project dotnet/src/Platform.Server -- --Bridge:Transport=openfin --Bridge:Topology=kernel --Bridge:BusKey=<key>
```

Apps detect `window.fin` and become clients of the **bus hub** the kernel window hosts (the
OpenFin Channel `platform-bus`) instead of the WebSocket — no code changes, same protocol, same MCP
surface. The hub delivers each envelope only to the participants entitled to it (a desk cannot read
another's reply inbox or another app's resource stream), and the bridge, an outside process the
runtime cannot vouch for, is admitted by the key: `Bridge:BusKey` is required with
`Bridge:Transport=openfin`, a wrong one is refused (`/readyz` stays `bus disconnected` and the log
names the refusal), and the kernel mints a new one each time it starts. The kernel window must be
running for anything to use the bus, which is why the container runs only the kernel topology:
`Bridge:Transport=openfin` with `Bridge:Topology=app-direct` refuses to start. App-direct is a
dev-hub topology (`npm run demo`). The kernel manifest is now a
**platform** manifest: the kernel runs as a headless platform provider (`autoShow:
false`) so it can install the interop broker; the router still shows its window for
the demo.

#### Worked example: giving an AI client its API key

Under the container `/mcp` requires a key (`Bridge:McpAuth=ApiKey`, the default and the only value
`Transport=openfin` accepts): a loopback port is reachable by every process on the machine, so a
client proves it is one the user chose. In the **Interop Router** window, under **API keys**, type
a label (`Claude Desktop`), pick a scope, and **Create key**. The full key (`mcpk_…`) is shown once,
with Copy; the provider keeps only its hash, so nothing can show it again. Put it where your client
reads request headers, for example a `.mcp.json` entry:

```jsonc
{
  "mcpServers": {
    "fx-desk": {
      "type": "http",
      "url": "http://localhost:7346/mcp",
      "headers": { "Authorization": "Bearer mcpk_…" }
    }
  }
}
```

Check it by hand:

```bash
curl -si -X POST http://localhost:7346/mcp -H 'Content-Type: application/json' \
  -H 'Accept: application/json, text/event-stream' -H 'MCP-Protocol-Version: 2026-07-28' \
  -H 'Mcp-Method: tools/list' -d '{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{"_meta":{
  "io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientInfo":{"name":"curl","version":"1"},
  "io.modelcontextprotocol/clientCapabilities":{}}}}'
# HTTP/1.1 401 Unauthorized   WWW-Authenticate: Bearer                     (no key)
# add -H 'Authorization: Bearer mcpk_…'  → 200 and the tool list
# a revoked or mistyped key              → 401, WWW-Authenticate: Bearer error="invalid_token"
```

What the scopes mean: a **read-write** key can call every tool; a **read** key sees and calls only
a tool name that **every** desk providing it annotates `readOnlyHint: true` and that no launchable
desk could also answer (here `get-fx-quote`), and any other call is `403` with
`WWW-Authenticate: Bearer error="insufficient_scope", scope="read-write"` — `targetAppId` naming a
read-only desk does not help when another desk providing the same name writes. That is only as
strict as the apps' own annotations, and an order still waits for **Approve** on the desk either
way. **Revoke** in the router window and the next call with that key is a 401 within a second: the
provider pushes the revocation to the bridge, which drops its cached verdict at once **and closes
what the key has open** — its sessions (their GET streams and resource subscriptions; sampling can
no longer pick them) and its `subscriptions/listen` streams. If the kernel window is down the
bridge cannot ask, and answers `503` with `Retry-After: 5` rather than telling your client its good
key is bad. A session (2025-11-25) is bound to the key that opened it, an MCP task is visible only
to the key that created it, and a session's log channel narrates only its own key's tool calls.
`/readyz` reports `"mcpAuth": "ApiKey"`. The keys are a labelled deviation from MCP's OAuth SHOULD
(docs/SPEC-COVERAGE.md, "authorization"). They are a container setting: the dev hub applies no bus
policy, so any local process could mint a key or forge the provider's answer there, and the bridge
refuses `--Bridge:McpAuth=ApiKey` without `--Bridge:Transport=openfin`. On the dev hub `/mcp` is open.

**Native intent delivery (kernel mode, container only).** Under OpenFin the kernel
installs an `interopOverride` broker, and the router delivers intents over a real
`fdc3.raiseIntent` rather than the bus. To watch it: run `npm run openfin:kernel`,
connect your MCP client, and call `create-fx-order` with `"targetAppId": "fx-trader"`.
The router window's activity feed shows the raise as **`CreateFxOrder → fx-trader
(native fdc3)`** — the bus carried only registration and control; the call's data rode
the container's own FDC3 fabric onto the desk's real intent listener, and the desk
behaves exactly as it does over the bus. In the dev-browser kernel demo the same call
shows the bus raise line instead (`interop.native` is undefined there) — the app code
is identical either way.

**Native resource streaming (kernel mode, container only).** Resources get the same
treatment: under OpenFin, subscribe `gallery://ticks` from your MCP client and the
gallery's rung-5 counter starts — but its demand edge is a real FDC3 **PrivateChannel**
(minted by the app as an intent result, consumed by the router), not the bus subscriber
count. The router window shows `stream gallery.ticks → native (1 MCP subscriber(s))`;
unsubscribe and the producer stops the moment the PC listener is removed. The bridge's
cache and `resources/updated` notifications are untouched — the MCP side cannot tell
the native plane exists.

**Container lifecycle as liveness (kernel mode, container only).** The most convincing
thing to try, because it is the failure the heartbeat machinery could never handle well:
**kill a desk outright.** Run `npm run openfin:kernel`, connect your MCP client, and
subscribe to `gallery://ticks` so a producer is actually running. Then open Task Manager,
find the app's renderer process (`OpenFin` → the desk's entry) and **End task** — no
`pagehide`, no unregister, no goodbye.

Watch the kernel window's activity feed. A `LIFECYCLE` line names the entity the runtime
just lost (`window-crashed: evict signal for fx-trader`), immediately followed by an
`EVICT` line (`fx-trader evicted (window-crashed)`) — measured at **~100ms** from the kill,
with the tool gone from the MCP client ~290ms in, against the 15-second TTL. A few more
`LIFECYCLE` lines follow (`application-crashed`, `application-closed`, `window-closed`):
one death is a cascade of events, and only the first had anything to evict. Your MCP client's tool list loses
the desk's tools at once, and the router window shows the stream torn down: the kernel
publishes the same `capabilities.unregister` an app sends on graceful close onto
`platform/control`, which is where the router's `NativeResourceBridge` is listening, so the
dead app's PrivateChannel is disconnected instead of holding demand for a producer nobody
is running. The kernel also asks the runtime to destroy the crashed entity — the spike
measured that as the only thing that actually releases the container's own channel
primitives.

The event name depends on the entity kind — our desks are classic apps (entity type
`window`), so a kill surfaces as `window-crashed`; a platform *view* would surface as
`view-crashed`. The watcher listens for the whole family and narrates everything it sees,
so the feed is also how you find out what your own entity mix emits.

Two variations worth trying. Close the desk's window normally (`window-closed`) and the
same immediate path runs, no destroy needed. Freeze one instead — attach a debugger and
pause the renderer — and the feed shows `not responding — evicting in 15000ms unless it
recovers`: a stall gets a bounded grace period, and resuming the renderer cancels it. In
dev-browser or app-direct mode none of this exists (there is no `fin.System` to listen to);
liveness falls back to heartbeat/TTL exactly as before, which is why the TTL sweep is still
there.

**Attested registration (kernel mode, container only).** The companion to the above: the same
runtime-stamped identity that names a dead window also decides whether a registration is
believed. To see it refuse, open the DevTools console of one running desk (say fx-trader), join the
bus hub as a second client of that desk, and send a registration claiming to be another desk:

```js
const bus = await fin.InterApplicationBus.Channel.connect('platform-bus', { payload: {} });
await bus.dispatch('sub', { topics: ['platform/replies/rogue-1'] });   // claim an inbox
await bus.dispatch('env', { envelope: {
  v: 1, id: 'spoof-1', kind: 'request', topic: 'platform/control', ts: Date.now(),
  source: { appId: 'fx-sales', instanceId: 'rogue-1' },
  payload: { type: 'capabilities.register', registration: {
    appId: 'fx-sales', instanceId: 'rogue-1', appTitle: 'Not really sales', tools: [], resources: []
  } }
} });
// → rejects: "UNAUTHORIZED: send to platform/control refused: source.appId fx-sales is not this
//   connection's app (fx-trader)"
```

The envelope is internally consistent, so a `source` check alone would pass — but the hub knows
this connection is fx-trader (the runtime told it at connect) and refuses before the kernel sees
anything. Behind it the kernel checks the same claim against the same identity, so a registration
that reached it by another route would still be refused, with an `UNAUTHORIZED` line on its feed
naming both sides. Reading someone else's traffic fails the same way:
`await bus.dispatch('sub', { topics: ['platform/replies/<another instanceId>'] })` is refused while
its owner is connected, and subscribing to another app's `platform/channels/<id>` is accepted but
delivers nothing (the kernel feed shows a `withheld` line). The genuine fx-sales registration is
untouched. Then try the honest path:
close fx-sales, call `create-fx-order` with `targetAppId: fx-sales`, and watch launch-on-intent
register it as `[container interop-router/fx-sales]` — a child window of the router, accepted on
the name rule — before the order is quoted.

#### Worked example: ask the bridge what it is actually running (`/readyz`)

Two endpoints, and the difference matters: `/healthz` is **liveness** ("the process answers") and
never consults anything that can legitimately be not-ready, so a supervisor watching it will not
restart a bridge that is merely waiting for its container. `/readyz` is a **verdict plus the live
configuration** — and the configuration half is the useful one, because "what the deployed file
says" and "what this process is running" come apart the moment anyone passes a command-line
override.

```bash
curl -s http://localhost:7346/healthz          # {"status":"ok"} — always, while the process lives
curl -s http://localhost:7346/readyz | jq      # the interesting one
```

A healthy bridge answers `200`:

```jsonc
{
  "status": "ready",
  "transport": "wshub",                  // "openfin" once it has joined the container's fabric
  "topology": "kernel",
  "apps":      [ { "appId": "fx-trader", "tools": 2, "resources": 1 } ],
  "launchable":[ { "appId": "fx-sales", "intents": ["CreateFxOrder"] } ],
  "mcpAuth": "None",                     // "ApiKey" under the container: /mcp wants Authorization: Bearer
  "mcpSessions": 1,
  "mcpListenStreams": 0,
  "fdc3Agents": [ { "name": "acme", "state": "Active", "lastSeen": "2026-07-28T…" } ],
  "limits":     { "appTtlMs": 15000, "hubMaxFrameBytes": 1048576, "webSocketKeepAliveMs": 15000,
                  "openFinLicenseKeyConfigured": true,
                  "busKeyConfigured": true },                 // booleans — never the keys themselves
  "mcpLimits":  { "defaultToolTimeoutMs": 10000, "samplingTimeoutMs": 60000,
                  "taskApprovalTimeoutMs": 300000, "maxCompletionValues (spec-fixed)": 100 },
  "fdc3Limits": { "maxFrameBytes": 1048576, "outboundQueueDepth": 256,
                  "maxInFlightRequestsPerAgent": 64, "maxRequestsPerSecondPerAgent": 200,
                  "peerRequestTimeoutMs": 1500, "authRequired": false }
}
```

Every `503` names its cause rather than leaving you to guess, and the body is the same, so you get
the configuration with the complaint:

```bash
# --Bridge:Transport=openfin and the kernel is not running, the realm is wrong, or the hub refused the key
{ "status": "bus disconnected",
  "reason": "not admitted to the container's bus hub (platform-bus) — is the platform provider running …, and is Bridge:BusKey the key the router window shows?" }

# Ctrl+C in flight: the drain is closing agent sockets, stop sending work here
{ "status": "draining", "reason": "the host is shutting down; connections are being closed" }

# --Fdc3:AuthRequired=true with no verifier composed in: the port answers and admits nobody
{ "status": "surface not ready",
  "reason": "fdc3: requires authentication but no verifier is configured — every agent handshake will be refused" }
```

Try the third yourself — `npm run bridge -- --Fdc3:AuthRequired=true` — and note what does *not*
change: the process starts, `/healthz` is happy, `/mcp` works, and only `/readyz` tells you that
no FDC3 agent will ever connect. That is the configuration that looks secure and is not.

Two states deliberately stay `ready`, and both are worth knowing before you lean on this endpoint.
An **empty container** is one: under `Transport=openfin` the .NET adapter starts a runtime itself
and joins the bus, so a bridge with no desks running is genuinely ready — it has a seat and nothing
to serve. Read `apps` and `launchable` for that question; the verdict answers *"can I reach the
fabric"*, not *"is anyone home"*.

A **degraded** agent is the other. It is still in every fan-out and
recovers on its next frame, so it appears in `fdc3Agents` with `"state": "Degraded"` and changes
nothing about the verdict — a readiness gate that flapped on one slow peer would be worse than no
gate. Verdict table and rationale: [docs/PRODUCTION-READINESS.md](docs/PRODUCTION-READINESS.md).

## Notable behaviours to demo

- **Registration is resilient**: apps retry with jittered backoff until the platform
  is up; a bridge restart triggers re-forwarding (kernel mode: apps never notice — the
  kernel replays from its own store); heartbeats + TTL keep the MCP surface honest,
  and a directed `bridge.resync` recovers apps evicted while alive.
- **Liveness is the container's, not the app's** (kernel mode under OpenFin): a killed or
  closed window is evicted from `fin.System` lifecycle events in milliseconds — bound to
  the instance by the identity the container *attested* at registration, not by anything the app
  claimed — and heartbeat/TTL demotes to the backstop for what the runtime cannot see.
- **Identity is the container's too** (kernel mode under OpenFin): an app registers as itself
  or not at all. The kernel checks the claimed `appId` against the identity the runtime stamped
  on the message, so a desk cannot register as another desk, complete another desk's task, or
  unregister it. Apps the platform launched on demand pass on their window *name* — they are
  child windows of the Interop Router — which is why the name rule exists and why it trusts
  only platform-shipped hosts.
- **Validation is layered**: MCP arguments are checked against the app's registered
  JSON Schema *at the bridge* before anything fires; handler responses are checked
  against the registered `outputSchema` before the MCP client sees them; the app
  re-validates with zod anyway; and in kernel topology every invocation additionally
  passes the ingress gate (stubbed here — see `IngressGate` for what production checks).
- **Resource lifecycle is demand-driven**: producers start on the 0→1 subscriber
  transition and stop at 0; MCP subscriptions *survive provider loss* ("stay armed")
  and streams resume without resubscribing when the app returns.
- **Multi-app intent resolution**: two live apps with the same tool → `targetAppId`
  enum; ambiguous calls get an elicitation **pick dialog** on clients that declare
  the capability, and fail fast with candidates on clients that don't; the kernel
  topology extends the same enum with *launchable* candidates from the hosted app
  registry (launch behind a consent dialog under the same capability gate).
- **Launch-on-intent**: registry-declared latent capability → router opens the view →
  waits for its LIVE registration (the registry is a routing hint, never a schema
  contract) → raises → the pending MCP call completes.
- **Graceful deregistration**: ad-hoc `unregisterTool`/`unregisterResource` (pricer
  toggle in fx-trader), `pagehide` unregister within ~1s, bfcache suspend/resume.

## Architecture naming

**app-direct** (tag `v0.1-app-direct`): every app registers its own capabilities with
the bridge; the bridge raises intents natively. **kernel** (this branch): the
container's kernel aggregates registration and liveness; the bridge becomes a
satellite entering through validated ingress; the Interop Router owns delivery and
launch-on-intent. Both are described in [ARCHITECTURE.md](ARCHITECTURE.md); the
topology is a bridge config switch (`--Bridge:Topology=kernel`), not a fork.
