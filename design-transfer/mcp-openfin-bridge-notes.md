# Notes: an MCP bridge for OpenFin container apps

**Version 1, 2026-11-30.**

| Version | Date | Contains |
|---|---|---|
| 1 | 2026-11-30 | The prototype as written up, with update 01 folded in: the target is container-only (section 1); the bus hub that delivers per recipient (sections 4.4, 4.5, 4.7, 5.5, 8.7, 8.11, 9.2); the security picture and its remaining gaps (sections 14, 20); the direction for the MCP front door, including proving the bridge by launching it instead of by a copied key (sections 8.11, 14.1); a launched app's channel result (section 9.4); `tasks/*` without an `Mcp-Name` header (section 10.7); user-issued API keys on `/mcp`, built but not yet proven live (sections 13.1, 14, 14.1). |

Updates are numbered and are folded into the next version rather than read alongside it. Each row says which
updates a version contains, so a regenerated copy can be checked against this table.

These are my notes on a prototype I built to learn how AI agents could use the capabilities of web apps running
in an OpenFin container, through the Model Context Protocol (MCP) 2026-07-28. I wrote them in enough detail that
I could rebuild it from them. They cover the architecture, every contract between the parts, how I implemented
and tested each part, the order I would build it in next time, the defaults it runs with, what I learnt along
the way, and what I left undone.

There is no source code here. Message examples are JSON, the main algorithms are pseudocode I wrote from my
implementation, and the rest is prose and tables. Where something depends on a particular container setup or
vendor product and I did not find out, it is marked **open question**.

---

## Contents

0. [About these notes](#0-about-these-notes)
1. [Starting assumptions, and what a container would need](#1-starting-assumptions-and-what-a-container-would-need)
2. [What was built](#2-what-was-built)
3. [Code layout and technology](#3-code-layout-and-technology)
4. [The platform wire protocol](#4-the-platform-wire-protocol)
5. [Capability registration and liveness](#5-capability-registration-and-liveness)
6. [Invocation](#6-invocation)
7. [Resources](#7-resources)
8. [The container topology](#8-the-container-topology)
9. [FDC3 inside the container](#9-fdc3-inside-the-container)
10. [The MCP front door](#10-the-mcp-front-door)
11. [The FDC3 bridging front door](#11-the-fdc3-bridging-front-door)
12. [Telemetry, health and readiness](#12-telemetry-health-and-readiness)
13. [Configuration and defaults](#13-configuration-and-defaults)
14. [Security, as far as I took it](#14-security-as-far-as-i-took-it)
15. [How I ran it](#15-how-i-ran-it)
16. [Testing](#16-testing)
17. [How I checked behaviour in the real container](#17-how-i-checked-behaviour-in-the-real-container)
18. [The order I would build it in next time](#18-the-order-i-would-build-it-in-next-time)
19. [What I learnt](#19-what-i-learnt)
20. [What I left undone](#20-what-i-left-undone)
- [Appendix A: message catalogue](#appendix-a-message-catalogue)
- [Appendix B: specification map](#appendix-b-specification-map)
- [Appendix C: glossary](#appendix-c-glossary)

---

## 0. About these notes

### 0.1 Names used

| Name used here | What it is |
|---|---|
| **Platform provider** | The OpenFin platform provider window (hidden under OpenFin: its manifest sets `autoShow: false` and opens no windows; in a development browser its page is an ordinary tab): the registration authority and the container's interop broker, which is FDC3's Desktop Agent. It shape-checks the bridge's invocations and passes them through an ingress gate (an allow-all stub in the prototype), and it watches app lifecycle. |
| **Router window** | The window of a separate OpenFin application, launched after the platform provider, that delivers invocations to apps and launches apps that are not running. It was visible in the prototype, with an activity feed, as was the provider page in a development browser. |
| **Bridge** | The external .NET process on the desktop, outside the container. It joins the container over the OpenFin inter-application bus (IAB) and hosts the MCP endpoint and the FDC3 bridging endpoint. |
| **App** | A web app hosted in the container, which registers capabilities and handles calls. |
| **Agent** | An AI agent acting as an MCP client. "Desktop Agent" is the FDC3 term for an implementation of the FDC3 API. |

Examples use a made-up item-tracking domain: a `create-item` tool that pre-fills a form for the user to
approve, a `get-item` lookup, an `app://items/recent` resource and an `app://items/{itemId}` template. Message
types, topic names and option values are the prototype's own.

### 0.2 Conventions

- **MUST**, **SHOULD** and **MAY** in quotations come from the cited specification.
- **Open question** marks something about container runtimes I did not find out.
- **Gap** marks something I deliberately or knowingly left undone (all collected in section 20).
- **Not yet proven live** marks a part I built and unit-tested but had not yet checked in a real container. Values
  that may change once it is checked are marked *(tuning)*. The bus hub (section 8.11) is the main such part.
- **Direction** marks where I would take it next but did not build (section 14.1).
- **Pseudocode** blocks are language-neutral: indentation is scope, `#` starts a comment, and names follow the
  wire contracts in these notes. They give the logic and its order; logging, metrics and error plumbing are
  mostly left out.

### 0.3 Specifications, vendored

I vendored every external specification the prototype implements as verbatim files with a manifest (source,
tag, date, file hashes), and checked every claim about a wire shape, message name, enum member, field name,
required-ness or timeout against the vendored copy before it went into code, tests or documentation. This was
worth the effort: confidently misremembered field names pass every internal test and fail against real clients.

| Specification | Revision | Used for |
|---|---|---|
| Model Context Protocol | 2026-07-28 | The MCP front door (section 10). |
| FDC3 | 2.2.3 | The container's interop model (section 9), standard context schemas, Desktop Agent Bridging (section 11). |
| MCP Apps (`io.modelcontextprotocol/ui`) | 2026-01-26, the Stable revision (with the draft beside it for diffing) | Views: renderable HTML presentations for tools (section 10.12). |

Where a specification has machine-readable schemas, generating or validating types from them beats
transcribing by hand.

---

## 1. Starting assumptions, and what a container would need

I assumed a fairly common starting shape for an OpenFin estate:

- An OpenFin-based web container hosting apps as views or windows, with a platform provider window.
- Interop between apps on **FDC3 1.2**.
- A separate **.NET process** that communicates with the container over the OpenFin IAB through the
  OpenFin .NET adapter.

I built on that shape, with one difference that matters: inside the container,
calls reach apps as **FDC3 2.x intents**, and resource streams ride **FDC3 PrivateChannels** (section 9).

- An agent's call to an intent-bound tool is delivered as `fdc3.raiseIntent(intent, context, { appId })`,
  brokered by the platform provider, and its answer comes back through `IntentResolution.getResult()`.
  FDC3 1.2 has neither: a 1.2 intent handler returns nothing to the raiser.
- A subscribed resource is a PrivateChannel handed back as an intent result, whose listener events start
  and stop the app's producer. PrivateChannels arrived in FDC3 2.0.
- The bridging front door speaks FDC3 Desktop Agent Bridging, which is defined against FDC3 2.x.

So doing this on a 1.2 container would need its interop broker to offer FDC3 2.x to the apps that register
capabilities (the prototype obtains a 2.0 handle per app), without breaking apps that stay on 1.2. **Open
question:** which FDC3 versions a given container's broker can offer, and whether per app.

The prototype also has a platform-bus delivery plane that carries the same calls without the container's FDC3
API (section 8.9). It exists for development in an ordinary browser and as the fallback when no FDC3 fabric
is attached; it is not a substitute for FDC3 2.x in the container.

**The target is container-only.** The design always runs inside the container. Running without one (the development
WebSocket hub of section 4.7, and the app-direct topology with no platform provider) is **scaffolding I used to build
and test in an ordinary browser**, not part of the design. The prototype enforces it: the bridge refuses to start
with the OpenFin transport unless it is also in the container topology, because the bus hub lives in the platform
provider window (section 8.11) and app-direct has no provider window to host it.

---

## 2. What was built

### 2.1 In one paragraph

Apps **register** the capabilities they offer (tools bound to intents or request topics, resources bound to
channels, resource templates) through a small client library. The **platform provider** holds the
capability registry: who offers what, and who is alive. The **bridge** mirrors that registry and projects
it as MCP tools, resources, templates and MCP Apps views on a loopback streamable HTTP endpoint, and as FDC3 intents on a
loopback Desktop Agent Bridging WebSocket. A call from an agent is validated against the app's own schema,
resolved to a provider, sent through the platform provider's ingress to the **router window**, raised by the
router as an FDC3 intent that the provider's interop broker delivers to the app (a request-bound tool goes to the
app's request topic on the bus instead), and answered by the app, which validates the input again and does the
work on screen. A call that changes state
pre-fills the action in the app and completes only when the user approves it there.

### 2.2 Picture

```mermaid
flowchart LR
    subgraph desktop["User's desktop"]
        host["AI host<br/>(MCP client)"]
        peer["Other FDC3<br/>Desktop Agent"]
        subgraph bridge["Bridge (.NET)"]
            mcp["/mcp<br/>MCP front door"]
            fdc3["/fdc3<br/>bridging front door"]
            core["Neutral core<br/>registry mirror · resolver · dispatch"]
        end
        subgraph container["OpenFin container"]
            provider["Platform provider<br/>registry · interop broker · ingress · lifecycle"]
            router["Router window<br/>delivery · launch"]
            app["App<br/>client library · handlers"]
        end
    end
    appd[("App directory<br/>(hosted JSON)")]
    host -- "streamable HTTP, loopback" --> mcp
    peer -- "WebSocket, loopback" --> fdc3
    mcp --> core
    fdc3 --> core
    app -- "register · heartbeat (IAB)" --> provider
    provider -- "consolidated registry (IAB)" --> core
    core -- "invocation via ingress (IAB)" --> provider
    provider -- "router.route (IAB)" --> router
    router -- "fdc3.raiseIntent" --> provider
    provider -- "broker delivers the intent" --> app
    app -. "resource data, PrivateChannel (broker)" .-> provider
    provider -. "PrivateChannel" .-> router
    router -. "republished on the bus channel" .-> core
    core -. "snapshot reads (IAB)" .-> app
    provider -.-> appd
```

### 2.3 Two topologies, one app contract

The same app code runs in two topologies; the difference is who answers the app's control messages.

| | App-direct | Container topology |
|---|---|---|
| Registration | each app ↔ bridge | apps → platform provider → one link → bridge |
| Invocation | bridge sends the call itself | bridge → validated ingress → router window → app |
| Launch-on-intent | none | the router opens apps declared in the app directory |
| Data plane (channel data, snapshots) | direct, app ↔ bridge | under OpenFin, data rides a PrivateChannel through the provider's interop broker to the router, which republishes it to the bridge; on the bus plane, direct. Snapshots and listener counts stay on the bus. Never through the provider's registry or ingress |
| App code | identical | identical; apps cannot tell which topology they are in |

I built app-direct first and kept it as the development and test topology (section 15). The container topology
is the shape a real container deployment would use. Under OpenFin in the container topology, delivery uses the container's native FDC3
fabric; in a development browser the same topology delivers over the platform bus.

### 2.4 The choices that shaped the rest

1. **The capability registry is the centre, and what it records is interop.** Each capability is declared as
   an interop binding: a tool rides an intent or a request topic, a resource rides a channel. MCP tools and
   resources, and the bridging front door's intents, are projections of those bindings, so adding the second
   front door changed nothing in how apps register. In the container, a call and its data travel as the
   container's own interop: FDC3 intents and PrivateChannels through the provider's interop broker (section 9).
2. **Live registration is authoritative; the app directory is launch metadata only.** Schemas belong to the
   running app; a static copy drifts.
3. **One envelope protocol** on the bus for every message, with five kinds (publish, request, response,
   error, progress) and correlated replies on per-participant inboxes.
4. **Control through the provider's control plane; resource data through interop, never through the provider's
   own code.** Registration and invocations pass the provider's registry and ingress. Resource data never does:
   on the bus plane it flows point to point between app and bridge, and in the container it rides a
   PrivateChannel brokered by the provider's interop broker to the router, which republishes it to the bridge.
   Snapshot reads and listener counts stay point to point on the bus in both.
5. **A protocol-neutral core with protocol projections on top**, the dependency pointing one way and enforced
   by project references.
6. **The MCP front door is MCP 2026-07-28:** stateless per request, client capabilities read from each request, and
   every SDK type confined to the MCP server library.
7. **Writes are deferred to the app's screen.** A tool that changes state returns a pending result; the
   final result arrives when the user decides, carried by MCP tasks for clients that ask for them.
8. **Every wire shape exists in both languages** (TypeScript schemas, C# records) with golden-JSON parity
   tests both ways.
9. **Authority is checked against the identity the transport attests, where it attests one.** Under OpenFin the
   bus hub records each connection's runtime identity, refuses a message whose `source` the connection has not
   claimed, and stamps the sender on every delivery. The provider refuses a registration, unregistration or
   `task.complete` whose claimed app id does not match it (sections 8.7, 8.11). Elsewhere the prototype compares
   claims: the development transports cannot attest, and the ingress gate passes everything (section 14).
10. **Nothing load-bearing is advisory, and nothing advisory is load-bearing.** Progress, annotations and
    trace context can be dropped without changing an outcome; registration and results cannot. One exception
    was knowingly left: the deferral completion (`task.complete`) travels as a best-effort publish, so a dropped
    one leaves the task to end with an error result when its approval window (300 s) closes (section 20).

### 2.5 Who owns what

Each construct has exactly one owner. Arrows are the messages between owners: the first diagram shows registration,
calls and approval, the second resource data. Section 2.2 shows the same parts by connection only; sections 8.10,
9.1 and 9.2 show the messages over time.

```mermaid
flowchart TB
    host["AI host, the MCP client<br/>polls tasks, answers input requests"]
    subgraph bridge["Bridge"]
        bcat["Registry mirror and launch directory<br/>resolver and dispatchers<br/>tool, template and view catalogs"]
        btask["Deferral registry and task store"]
    end
    subgraph provider["Platform provider window"]
        preg["Registry with TTL and attested identity<br/>control plane, ingress gate<br/>app directory, lifecycle watcher"]
        pbrk["Interop broker, the FDC3 Desktop Agent<br/>routes every raise"]
    end
    subgraph router["Router window"]
        rdel["Delivery: a bus request or a native raise<br/>launcher, progress narration"]
    end
    subgraph app["App"]
        adef["Capability definitions and handlers<br/>tools, resources, templates, views"]
        adfr["Deferrals<br/>deferralId, resolveDeferred"]
    end
    host -- "/mcp: lists and calls" --> bcat
    host -- "/mcp: tasks" --> btask
    adef -- "register, heartbeat, unregister" --> preg
    preg -- "forwarded registrations<br/>provider.registry, responses" --> bcat
    bcat -- "provider.ingress" --> preg
    preg -- "router.route" --> rdel
    rdel -- "fdc3.raiseIntent" --> pbrk
    pbrk -- "delivers the intent" --> adef
    adef -- "result on the raise's IAB topic" --> rdel
    rdel -- "response" --> preg
    adfr -- "task.complete" --> preg
    preg -- "task.complete" --> btask
```

```mermaid
flowchart TB
    host["AI host, the MCP client<br/>holds its listen stream"]
    subgraph bridge["Bridge"]
        bstream["Listen streams"]
        bres["Resource coordinator<br/>demand count per channel<br/>latest-value cache"]
    end
    subgraph provider["Platform provider window"]
        pbrk["Interop broker<br/>runs every PrivateChannel's provider"]
    end
    subgraph router["Router window"]
        rnrb["Native resource bridge<br/>consumes each stream, republishes it on the bus"]
    end
    subgraph app["App"]
        ares["Resource host<br/>channel id, start and stop, snapshot<br/>creates each stream's PrivateChannel"]
    end
    host -- "/mcp: listen stream" --> bstream
    host -- "/mcp: reads" --> bres
    bstream -- "subscribes, by subscriber key" --> bres
    bres -- "resource updated" --> bstream
    bres -- "channel.listeners" --> rnrb
    rnrb -- "raises the stream intent" --> pbrk
    pbrk -- "delivers the stream intent" --> ares
    ares -- "creates the PrivateChannel, broadcasts on it" --> pbrk
    pbrk -- "forwards each broadcast" --> rnrb
    rnrb -- "channel.data" --> bres
    bres -- "channel.snapshot" --> ares
```

---

## 3. Code layout and technology

### 3.1 Container side (TypeScript)

| Package | Contents |
|---|---|
| **Interop library** | The envelope schemas (zod), the bus over three transports (an OpenFin Channel client of the bus hub, a development WebSocket hub, in-memory), retry and timeout helpers, the error taxonomy, W3C trace-context helpers, and an FDC3-shaped router (intents, channels, broadcast) on the bus. |
| **Platform client library** | What apps call: connect, `registerIntentTool`, `registerRequestTool`, `registerResource`, `registerResourceTemplate`, result helpers (`toolResult`, `deferredResult`, `resolveDeferred`), heartbeats, re-registration, suspension on page hide, and the optional native FDC3 attach. |
| **Provider and router library** | The control plane that answers apps in the container topology, the provider's registry, the ingress gate, the app directory reader, the lifecycle watcher, the bus hub with its policy, key and launch ledger, the interop broker override, the router core, the native resource bridge, and launchers (OpenFin and browser). |
| **Web telemetry** | Optional OpenTelemetry JavaScript wiring for pages, registered only when configured. |
| **Shared contracts** | Schemas for domain results that several apps return from one merged tool, so they share one output contract. |
| **Reference bridging client** | An independent second implementation of the FDC3 bridging wire, used to test the bridge's bridging endpoint end to end. |

Apps and the provider and router pages are React 19 single-page apps built with Vite. zod 4 is the schema
library everywhere, as a peer dependency of the packages that convert app-authored schemas, so an app and the
platform cannot load two incompatible copies.

### 3.2 Bridge (.NET 10)

| Project | Contents | References |
|---|---|---|
| **Platform core** | Wire contracts, the bus connection and transports contract, the capability registry and launch directory, provider resolution, invocation dispatchers (direct and via ingress), the control plane, deferred-invocation correlation, resource demand coordination, diagnostics instruments, trace-context parsing. | JSON Schema evaluator (JsonSchema.Net 9.5), logging abstractions. |
| **MCP core** | Tool catalog (per client: views and visibility), resource-template catalog, view catalog (`ui://` addressing and reads), task store, interaction-gate contract use, MCP diagnostics. | Platform core. |
| **FDC3 core** | Bridging message types, error vocabulary, frame codec, connection state machine and quotas, intent catalog and router, peer fan-out, loop guard, standard context schemas. | Platform core. Never MCP core. |
| **Hosting seam** | The `IProtocolSurface` interface a front end implements to be mounted. | Nothing. |
| **MCP server** | The `/mcp` endpoint and its request handlers, the mapping component, the `subscriptions/listen` handler, the notifier, the progress relay, the task-store adapter, the elicitation gate. The only library that references the MCP SDK. | Platform core, MCP core, hosting seam, `ModelContextProtocol.AspNetCore` 2.3.0, `ModelContextProtocol.Extensions.Tasks` 2.3.0. |
| **FDC3 server** | The `/fdc3` WebSocket endpoint and its origin check before the upgrade, the socket handler, the sweep worker, the remote-intent worker, and a frame-validation endpoint. | Platform core, FDC3 core, hosting seam. |
| **Host** (composition root) | Kestrel, Serilog, transport selection (OpenFin adapter or the development hub at `/bus`), dispatcher selection by topology, `/healthz` and `/readyz`, the OpenTelemetry pipeline, options binding. | Everything, plus `OpenFin.Net.Adapter` 44.146.0, Serilog, OpenTelemetry 1.20.1. |

Test projects: one per core and one for the assembled host. The neutral core's and the FDC3 core's test
projects reference only their core, which keeps each one honest about standing alone; the MCP core's tests also reference
the neutral core's test project, for its shared test helpers. xunit, with the .NET fake time provider and metric collector packages,
the in-process ASP.NET test server, and the OpenTelemetry in-memory exporter.

### 3.3 Rules that keep the layering honest

- **The neutral core never references a projection.** The project reference is the boundary, so the compiler
  keeps it.
- **Placement test:** a type belongs in the neutral core if a second, non-MCP front end would still need it.
  Resource demand coordination looks MCP-shaped but owns channel listener counts, which any front end needs,
  so it is neutral.
- **When a neutral type seems to need an MCP-shaped one,** either it was neutral all along and moves down, or
  the neutral core gets a seam interface stating the need with the implementation above it. The **interaction
  gate** (ask the human to pick or consent) is built that way. A reverse reference is never the answer.
- **The MCP SDK appears only in the MCP server library**, so an SDK upgrade changes only that library. Inside it, the
  request handlers build the SDK's results from what the catalogs return, using one mapping component for the
  conversions they share and the facts read from each request; every other part that meets the SDK converts for one
  neutral seam or event (section 3.4).
- **Interfaces at behavioural seams, concrete types only at the composition root.** Sections 3.4 and 3.5 list the
  parts, their seams and what only each holds. Two kinds of part stay concrete and are built where they are used: a
  lookup table over fixed data, such as the vendored FDC3 schemas, which has no second implementation; and a part one
  parent owns outright, such as the provider registry inside its control plane, or a fallback that applies when
  nothing is composed in (the allow-all ingress gate).
- **Dispose everything ownable; named delegates for events the part does not own; options pattern with validation
  at startup.**

### 3.4 How the bridge is composed

The host is the only composition root. It builds each long-lived part once, registers it against its seam, and
disposes at shutdown every disposable part it built; the few parts that live for one call are built by that call's
handler. Each front door adds its own parts with one call, so the host knows that the two front doors exist but
never names a type in either front door's server library; it names only the metric names their cores publish, to set
the telemetry pipeline's cardinality limits (section 12.4). Two settings choose which implementation fills a seam:

- `Bridge:Transport` chooses the bus transport: the host's OpenFin adapter transport, or the bridge's own seat on the
  development hub.
- `Bridge:Topology` chooses the invocation dispatcher (direct, or through the provider's ingress), and tells the
  control plane which link it answers and whose identity it trusts (section 8.3).

Each box is one library and the parts it holds; each arrow is a project reference, labelled with the seams it is
crossed through. There is no arrow between the two projections: the FDC3 libraries never reference the MCP ones,
and the neutral core references neither.

```mermaid
flowchart TB
    host["<b>Host</b>, the composition root<br/>bridge worker · OpenFin transport · hub endpoint<br/>health and readiness endpoints"]
    hosting["<b>Hosting seam</b><br/>protocol surface · drain signal"]
    mcps["<b>MCP server</b><br/>MCP surface · request handlers · mapping component<br/>listen streams · notifier · task-store adapter · surface worker<br/>per call: elicitation gate, progress relay"]
    fdc3s["<b>FDC3 server</b><br/>FDC3 surface · socket handler · sweep worker<br/>remote-intent worker · agent-channel factory"]
    mcore["<b>MCP core</b><br/>tool catalog · template catalog · view catalog · task store"]
    fcore["<b>FDC3 core</b><br/>agent sessions and their registry · intent request router<br/>intent catalog · peer broker · loop guard<br/>result-channel registry · remote-intent coordinator and gateway<br/>authenticator · schema catalogues · inbound schema reporter"]
    core["<b>Neutral core</b><br/>bus connection · transport seam · development hub and its in-process seat<br/>capability registry · launch directory · control plane<br/>provider resolver · invocation dispatcher<br/>resource coordinator · deferral registry · interaction gate"]
    host -- "protocol surface, drain signal" --> hosting
    mcps -. "implements the protocol surface" .-> hosting
    fdc3s -. "implements the protocol surface" .-> hosting
    host -- "adds the surface" --> mcps
    host -- "adds the surface" --> fdc3s
    host -- "bus, control plane, registry<br/>implements the transport" --> core
    mcps -- "catalogs, task store" --> mcore
    mcps -- "coordinator, registry, launch directory<br/>implements the interaction gate" --> core
    fdc3s -- "session registry, remote-intent coordinator<br/>implements the agent channel" --> fcore
    mcore -- "resolver, dispatcher, deferral registry<br/>registry, interaction gate" --> core
    fcore -- "resolver, dispatcher, registry, bus" --> core
```

**Neutral core.** What any front door needs. Each row is one part, its job, the state only it holds, and the seam
it sits behind.

| Part | Responsible for | Holds | Seam, and what it is given |
|---|---|---|---|
| Bus transport | Moving envelopes over one fabric session: connect, subscribe, send, close. No reconnection, queueing or retries. | The fabric handle and its listeners. | Transport seam. Two implementations: the bridge's in-process seat on the development hub, here in the neutral core, and the OpenFin transport, in the host. |
| Development hub | Routing envelopes between members by topic, never back to the sender. | Its members. | Concrete. Its members are the bridge's in-process seat and, through the host's endpoint, each browser socket. |
| Bus connection | The bridge's one seat on the bus: reconnecting with backoff, queueing while down, correlating requests with replies, delivering by topic (section 4.9). A reply with no payload reads as JSON `null`. | Pending requests, topic handlers, the outbound queue, the session epoch. | Bus-connection seam, given a transport. Consumers see whether it is connected and a connected event, never a reconnecting state, so none special-cases one. |
| Capability registry | Live registrations by app instance, heartbeats, the TTL sweep, and a change event for every mutation that alters what front doors show (section 5.5). | Registrations by instance id. | Registry seam, given a clock. |
| Launch directory | The provider's launch metadata: which apps could be started for an intent. Hints, never contracts; empty in app-direct. | The current list. | Launch-directory seam. Kept apart from the registry so no tool is ever built from a schema no running app declared. |
| Control plane | Answering registrations, heartbeats and unregistrations; replaying current listener counts to an app that registers, so its producers resume; asking a heartbeat sender it does not know to resync; announcing `bridge.hello`; storing pushed launch metadata; settling deferrals on `task.complete`. | Its bus subscriptions, and the bridge's session id, new per process, by which the counterparty detects a restart. | Control-plane seam, given the bus, registry, resource coordinator, launch directory and deferral registry. |
| Provider resolver | The routing rules: who handles a name, how a named target is honoured, when a closed app is still a destination, and whether the arguments satisfy the chosen provider's schema. It reports ambiguity and never settles it, because front doors disagree on what to do about it. | Nothing that changes. | Resolver seam, given the registry and launch directory. One instance, so every front door resolves identically. |
| Invocation dispatcher | Delivering a resolved invocation and returning its reply, with progress. | Nothing that changes. | Dispatcher seam, given the bus. Two implementations, chosen by topology: direct, and through the provider's ingress with layered deadlines (section 6.3). |
| Resource coordinator | Resource semantics over channels: the demand count per channel drives `channel.listeners`, the latest `channel.data` is cached, reads go to the app's snapshot with the cache as fallback, and every update raises a resource-updated event (section 7). | Per channel: latest value and its time, subscriber keys, the provider-missing flag, the bus subscription. | Coordinator seam, given the bus and registry. Subscribers are opaque keys, so it never knows what kind of subscriber a key names. |
| Deferral registry | Pairing a deferred invocation with the `task.complete` that settles it, by `appId:deferralId`. Best effort: an unmatched completion is dropped. | Waiters by key. | Deferral seam, shared: the control plane settles, the tool catalog waits. |
| Interaction gate | The need to ask a person mid-call: pick between apps, consent to a launch. | Nothing. | A seam with no implementation in this library except a no-op that answers "unsupported", so a front door that cannot ask takes the non-interactive path. The MCP server implements it per call. |
| Schema check | The one place a JSON Schema is evaluated, in both directions, capped at five failures. | Nothing. | Concrete and shared. |
| Origin policy | The `Origin` admission rule for `/mcp` and `/fdc3`: no `Origin` (a native client) is admitted; a present one only if listed, and an empty list admits none. | Nothing. | A pure function in the neutral core, because both front doors need it and neither may reference the other. |
| Diagnostics | One meter and one activity source for the process, and the neutral instruments. Each front door creates its own instruments on them (section 12.1). | The instrument registrations. | Concrete; the host disposes it. |

**MCP core and MCP server.** The MCP projection. The core holds the catalogs and the task store, free of the SDK.
The server library is the only one that references the SDK.

| Part | Responsible for | Holds | Seam, and what it is given |
|---|---|---|---|
| Tool catalog | Listing resolver groups as MCP tools (a shared name gains `targetAppId`), and running a call: resolve, ask through the gate, validate, dispatch, wait on a deferral, shape the outcome (section 6.7). | Nothing that changes. | Tool-catalog seam, given the resolver, dispatcher and deferral registry, and the gate for each call. |
| Template catalog | Listing templates from the registry; template reads and completions as invocations (section 7.3). | Nothing that changes. | Template-catalog seam, given the registry and dispatcher. |
| View catalog | Listing views as `ui://` resources; a read as an invocation (section 10.12). | Nothing that changes. | View-catalog seam, given the registry and dispatcher. |
| Task store | Task records: create, status, result, cancel, and an expiry sweep. Cancelling is a state change, and the first settlement wins: a settled record is never overwritten. | Tasks by id, kept for a retention window after settling. | Task-store seam. In memory. A durable implementation keeps the records, but a task still would not survive a restart: the call that settles it and its deferral waiter are in memory too (section 20). |
| MCP surface | Mapping `/mcp` behind the `Origin` check, and the MCP part of `/readyz`. | Nothing. | Implements the hosting seam; the check wraps every endpoint the SDK maps. |
| Request handlers | One handler per MCP method: calling the catalogs or the coordinator through their seams, and building the SDK's result (tools, resources, templates, call results, reads, completions) from what they return. | Nothing. | Registered with the SDK; each takes what it needs from the request's services. |
| Mapping component | The conversions the handlers share (annotations, icons, view metadata, structured content, cache hints), and the facts read from each request (tasks extension declared, views rendered, trace context). | Nothing. | Concrete, inside the server library. |
| Elicitation gate | One call's interaction gate, as multi round-trip input requests (section 10.6). | That call's answers. | Implements the interaction gate; built per call from the request. |
| Progress relay | One call's progress, as throttled `notifications/progress` when the client sent a token (section 10.10). | The time of the last frame sent. | Built per call. |
| Listen streams and handler | The open `subscriptions/listen` streams, and the one way notifications are sent on them; the handler grants, subscribes, acknowledges (writing the acknowledgement itself), holds and releases one stream (section 10.5). | Streams by key. | The handler runs per request and takes the resource coordinator from the request's services; each stream is one subscriber key there. |
| Notifier | Turning registry, launch-directory and resource events into list-changed and resource-updated notifications on the streams that asked for them. A failed send is logged and never propagates. | Its event attachments. | Given the registry, launch directory, coordinator and listen streams. |
| Task-store adapter | Presenting the task store to the SDK's tasks extension, which runs the call in the background and serves `tasks/get`, `tasks/update` and `tasks/cancel`. | The input requests of tasks waiting on the client. | The only place SDK task types meet the task store. |
| MCP surface worker | Attaching the notifier inside its start call, then sweeping expired tasks. | Nothing. | A background service of the server library; see the start order below. |

**FDC3 core and FDC3 server.** The bridging front door (section 11).

| Part | Responsible for | Holds | Seam, and what it is given |
|---|---|---|---|
| Agent session registry | The bridge's half of the connection protocol: accept, name, announce, tear down; one connection step at a time. | Sessions by id and by assigned name; the merged channel state. | Session-registry seam, plus a narrower "peers" view for routing, given the authenticator, intent request router, result-channel registry and bridging schemas. |
| Agent session | One connected agent: state, assigned identity, and a single writer over a bounded queue. | Its queue and pump, liveness times, replies awaited from it, its quota and its request ledger. | Given an agent-channel seam (send, close, is open), so the state machine runs in tests without a socket. |
| Intent request router | Answering an agent's intent frames: the container's half from the intent catalog, the rest by asking peers. | Nothing that outlives a request. | Router seam, given the intent catalog, peer broker and loop guard. |
| Intent catalog | The FDC3 intent surface as a projection of the capability registry: find, find by context, raise. | Nothing that changes. | Catalog seam, given the same resolver and dispatcher as the tool catalog. |
| Peer intent broker | The outbound half: fan a request out to other agents and collate the answers; forward a raise to one. | Nothing that outlives a request. | Broker seam. |
| Raise loop guard | Refusing an outbound raise that would close a loop through the agent that asked. | In-flight inbound raises. | Loop-guard seam. |
| Result-channel registry | PrivateChannel results across agents and the container: who created each, who holds it, routing its frames. | Channels and their holders; a bus subscription per container-created channel. | Result-channel seam, given the bus and registry. |
| Remote-intent coordinator and gateway | The container's requests for what only the bridge can see, the other agents (section 11.9). The coordinator is the seat on the bus, attached in its start call in every topology, and answering only the provider; the gateway answers with no bus vocabulary. | Nothing that outlives a request. | Two seams, given the bus (coordinator) and the peer broker, peers view and loop guard (gateway). |
| Authenticator | Whether a token is required, and verifying one. The prototype's default admits everyone when none is required and refuses everyone when one is (section 11.2). | Nothing. | Authenticator seam. |
| Agent-channel factory | Turning an accepted socket into an agent channel. | Nothing. | A seam so the assembled-host suite can wrap the real channel in one that applies backpressure. |
| FDC3 surface, socket handler, sweep worker, remote-intent worker | Mapping `/fdc3` with its origin check; pumping one socket with guaranteed teardown; driving deadlines and the drain at shutdown; attaching the remote-intent handler before the bus connects. | Nothing. | The surface implements the hosting seam; the workers are hosted services. |
| Schema catalogues | Context and bridging schemas loaded from the vendored files. | The loaded schemas. | Concrete on purpose: a lookup table over fixed files has no second implementation. |
| Inbound schema reporter | Checking inbound frames against the vendored bridging schema off the receive loop, and logging what fails. | A bounded queue of reports that drops the oldest when full. | Concrete, owned by the session registry. |

**Host.**

| Part | Responsible for | Holds | Seam, and what it is given |
|---|---|---|---|
| Bridge worker | Connecting the bus (retrying forever), attaching the control plane, announcing `bridge.hello` every 10 s, sweeping stale registrations. | Nothing. | A hosted service, given the bus, control plane and registry. |
| Protocol surface | One front door's name, endpoint mapping and readiness contribution. | Nothing. | The hosting seam: the host maps every registered surface and gathers readiness without naming an MCP or FDC3 type. |
| Drain signal | Whether the host is shutting down, the one readiness input the host owns. | Nothing. | A seam, so the draining verdict can be asserted in a test host. |
| OpenFin transport | The transport seam as a Channel client of the bus hub, through the OpenFin adapter: it connects with the bus key, and releases the previous client and runtime connection before each new one (section 4.7). | The runtime connection and its Channel client. | Implements the transport seam over a small connector seam, so it is tested without OpenFin. The host is the only project that references the OpenFin adapter. |
| Hub endpoint | Turning each browser WebSocket into a member of the neutral core's development hub, with a per-socket send lock (section 4.7). | One send lock per socket. | Mapped at `/bus` only with the development transport; under OpenFin nothing should join the hub. |

**Start order.** The host calls each hosted service's start in the order the services were registered, and the
composition root registers both front doors before the bridge worker, so that their handlers are attached before the
bus connects: a handler attached after the first message would look like a bridge that ignores it. That order binds
only work done inside a service's start call: since .NET 10 a background service's whole body runs on the thread pool
after its start returns, so an attach at the top of the body would merely be queued first. Both workers therefore
attach in their start calls: the FDC3 remote-intent worker its bus handler, the MCP surface worker its notifier.

### 3.5 How the container side is composed

Each page is its own composition root: the provider page, the router page, and every app. They share the interop
library, and the provider and router pages share the provider and router library. As in section 3.4, a box is a
library or a page with the parts it holds, and an arrow names the seams it is crossed through.

```mermaid
flowchart TB
    ppage["<b>Provider page</b>, a composition root<br/>installs the broker override, then builds the control plane"]
    rpage["<b>Router page</b>, a composition root<br/>builds the router core and, when attached, the native resource bridge"]
    apage["<b>Each app</b>, a composition root<br/>one connect call, then registers what it offers"]
    prlib["<b>Provider and router library</b><br/>broker override · provider control plane · provider registry<br/>lifecycle watcher · app directory · router core<br/>native resource bridge · launchers"]
    clib["<b>Platform client library</b><br/>platform client · resource host · native resource plane<br/>schema conversion"]
    ilib["<b>Interop library</b>: the interop handle<br/>bus · intent router · channel client · broadcast client<br/>native FDC3 handle · transports"]
    ppage -- "hooks for the broker<br/>lifecycle source, app directory" --> prlib
    rpage -- "launcher, app directory, native handle" --> prlib
    ppage -- "connect" --> ilib
    rpage -- "connect, naming the broker under OpenFin" --> ilib
    apage -- "connect, naming the broker under OpenFin" --> clib
    prlib -- "bus, channel client, native handle" --> ilib
    clib -- "interop handle<br/>demand source: bus count or native plane" --> ilib
    prlib -. "lifecycle watcher: system events, window destroy" .-> runtime["OpenFin runtime"]
    ilib -. "transport: the IAB<br/>native handle: the provider's broker" .-> runtime
```

**Interop library** (every page).

| Part | Responsible for | Holds | Seam, and what it is given |
|---|---|---|---|
| Transport | Moving envelopes over one fabric session: connect, subscribe, send, close. No reconnection, queueing or retries, so the bus's policies are the same over every transport. | The fabric handle. | Transport seam, the same contract as the bridge's. Three implementations: an OpenFin Channel client of the bus hub, a WebSocket to the development hub, and in-memory for tests. The connect function picks OpenFin when the runtime is present and the WebSocket otherwise; a caller may pass its own. |
| Bus | The page's seat on the bus, with the bridge's policies: state, reconnection with backoff, a bounded outbound queue, request correlation, delivery by topic. | State (idle, connecting, connected, reconnecting, closed), pending requests, topic handlers, the outbound queue, the session epoch. | Given a transport. |
| Intent router, channel client, broadcast client | FDC3-shaped interop on the bus: raising and listening for intents; channel data, listener counts and serving snapshots; broadcast. | Nothing beyond their bus subscriptions. | Given the bus. |
| Native FDC3 handle | The page's FDC3 handle on the container's broker, attached by the broker's id, and attached again when a watch on the broker's channel sees it reinstalled (one repair at a time, with backoff), announced as a rebound event (section 9.1). | The current handle. | A seam carrying the FDC3 subset the system uses and the broker's id, so the router and the client library run in tests without OpenFin. Attached only when the caller names a broker. |
| Interop handle | The above, composed for one page by one connect function, with a single close. | The current native handle, the rebound events and the broker watch. | What the platform client is given. The router core and the provider control plane take its bus, and the router core and native resource bridge its native handle. |

**Platform client library** (each app).

| Part | Responsible for | Holds | Seam, and what it is given |
|---|---|---|---|
| Platform client | What apps call: registering tools, resources, templates and views; registering again on a new bridge session or a resync; heartbeats; completing deferrals; teardown on page hide (section 5.8). | The app's declared tools, resources, templates and views; their bus and native listeners; resource hosts; the heartbeat timer. | Given an interop handle. |
| Resource host | One channel-backed resource: start the producer on first demand and stop it on last; serve snapshots (section 7.5). | The producer's stop function. | Given a channel client and a demand-source seam: by default the bus `channel.listeners` count, under the container the native resource plane. |
| Native resource plane | One resource's container leg: answering the reserved stream intent with a new PrivateChannel, counting a channel's context listeners as demand, sending data to every live channel, moving to a reinstalled broker (section 9.2). | The live PrivateChannels and the reserved intent's listener. | Implements the demand source, given the native handle. Built only when the handle can create PrivateChannels; otherwise the resource stays on the bus plane. |
| Schema conversion | zod schemas into JSON Schema for registration. | Nothing. | Functions. |

**Provider and router library** (the two container pages).

| Part | Responsible for | Holds | Seam, and what it is given |
|---|---|---|---|
| Provider control plane | Everything the provider answers on the bus: apps' control messages, the bridge's ingress, the router's handler queries, the TTL sweep, evictions, launch metadata, `task.complete`, `bridge.hello` (section 8.8). | The provider registry, which it creates rather than is given; the bridge's session id; its timers and subscriptions. | Given the interop bus and three seams: the ingress gate (one call: an envelope in, a verdict out; the provider page passes none, so the allow-all default applies), the lifecycle source (events, start, stop), and the app directory. |
| Provider registry | Live instances with their registration, times and attested identity; refusing an instance id another app holds; the lookups the broker needs: owner of a resource channel, live handlers of an intent, intents for a context type. | Instances by id. | Concrete, inside the control plane. The broker reads it only through its hooks. |
| Lifecycle watcher | Turning the runtime's window events into evictions, and destroying a crashed window, best effort (section 8.6). | Its subscriptions and grace timers. | Implements the lifecycle source, given two seams of its own: the system event source and the destroy function, both OpenFin by default, so eviction is tested without OpenFin. Built only under OpenFin. |
| Interop broker override | The container's FDC3 Desktop Agent: targeting every local raise at its addressed app (falling back to the uuid alone) and failing a raise with no target; picking the owner for a reserved stream intent; merging the container's and the bridge's discovery; remote raises and remote result channels (sections 9.1, 11.9). | The broker instance, which the runtime owns, and its proxy state for remote work: remote answers waiting for a proxy listener (dropped after 30 s), one proxy intent listener per intent, the proxy PrivateChannels that front remote result channels, and its own FDC3 handle. | Built from hooks, plain functions, so it holds no reference to the registry or the bus. |
| App directory | The hosted app directory, the source of launch metadata and of the entries the router launches. | Its entries, never changed. | Loaded by each page that needs it. Missing, it disables launch-on-intent and nothing else. |
| Router core | Delivering routed invocations (a native raise when attached, the bus otherwise), reporting each launch to the provider before creating the window, launching and waiting for registration, narrating progress (section 8.8). | Its subscription and the current native handle. | Given the bus, a launcher, the app directory and an optional native handle, which it replaces on a rebound. |
| Launcher | Opening an app from its directory entry. | Nothing. | Launcher seam: an OpenFin window launcher or a browser-tab launcher, chosen by environment. |
| Bus hub *(not yet proven live)* | The container's bus: the provider of the `platform-bus` Channel. Admitting connections, holding subscriptions, inbox claims and bindings, and delivering each message per recipient under the bus policy (section 8.11). | Connections with their identity, role and app id; subscriptions; inbox claims and bindings; withheld counters. | Given the bus policy, the bus key, the launch ledger and a registry view. The provider's own bus is an in-process member of it. |
| Bus policy | The three questions the hub asks: may this connection subscribe, send, receive (section 8.11). | Nothing. | Functions over a registry view: owner of a channel id, which apps bind an intent. |
| Launch ledger | Which window names under the router's uuid are apps the router launched (section 8.11). | Entries by (uuid, name): app id, launch id, entity type, pending. | Concrete, shared by the hub and the control plane. |
| Bus key | The secret that admits the bridge. 32 random bytes, generated at provider start, compared in constant time, never logged. | The key. | Shown in the router window for the user to copy. |
| Native resource bridge | The native consumer of resource streams: finding channels by watching registrations and unregistrations on `platform/control`, and asking a heartbeat sender it has not seen to resync (at most once every 10 s); per channel, raising the reserved intent when the bridge's listener count leaves zero, joining the returned PrivateChannel, republishing its data on the bus channel, releasing on zero (section 9.2). | Channels by instance, the instances seen, when each resync was asked, its control subscription; per channel: the listener count, whether it is engaging, whether the count changed while it was, the PrivateChannel and its data listener. | Given the bus and the native handle, which it replaces on a rebound; builds its own channel client. |

**What each page composes, in order.**

- **Provider page:** first, under OpenFin, it creates the `platform-bus` Channel and attaches the hub in the same step,
  failing closed if the name is taken (section 8.11); then tracing; a probe for a broker already installed under this provider's id, which stops the install
  if one answers; the broker override, installed during platform initialisation with hooks that read the
  control plane and the bus through late-bound holders, because both are created after it and the hooks run only
  once apps raise intents; the interop handle; a subscription to remote result-channel pushes, all of which are
  retired when the bus reconnects (a bridge that came back may not know them); the app directory; the lifecycle
  watcher, under OpenFin only; then the control plane, started.
- **Router page:** tracing; the interop handle, attached to the broker under OpenFin; the app directory; the
  launcher; the router core, started; the native resource bridge, only when a native handle is attached. On a
  rebound the router core and the resource bridge take the new handle, and a router that had no handle at boot
  starts its resource bridge then.
- **App:** one connect call builds the interop handle, naming the broker under OpenFin as the router does, and the
  platform client, and starts heartbeats. Registration starts with the app's first register call, debounced 25 ms so a
  burst at startup becomes one message.

---

## 4. The platform wire protocol

### 4.1 The envelope

Every message on the bus, on every transport, is one envelope.

| Field | Type | Required | Meaning |
|---|---|---|---|
| `v` | integer | yes | Protocol version, the literal `1`. |
| `id` | string | yes | Unique message id. |
| `kind` | enum | yes | `publish`, `request`, `response`, `error`, `progress`. |
| `topic` | string | yes | Logical topic (section 4.3). |
| `correlationId` | string | no | On `response`, `error` and `progress`: the `id` of the request answered. |
| `source` | object | yes | `{ appId, instanceId }`: who the sender says it is. A claim, not a proof. |
| `ts` | number | yes | Sender's clock, milliseconds since the Unix epoch. |
| `payload` | any | yes | The body; its shape depends on topic and kind. |
| `traceparent` | string | no | W3C trace context, spelled and cased exactly like the HTTP header. |

```json
{
  "v": 1,
  "id": "3f0c2a7e-…",
  "kind": "request",
  "topic": "platform/intents/CreateItem",
  "source": { "appId": "mcp-bridge", "instanceId": "a91d…" },
  "ts": 1760000000000,
  "traceparent": "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01",
  "payload": { "type": "intent.raise", "intent": "CreateItem", "context": { "type": "app.item", "title": "Example", "priority": 2 } }
}
```

Optional fields are **absent** when unused, never `null`, so a message without them is byte-identical to
what it would be if the field did not exist. That is what lets fields be added without a version change.

### 4.2 Kinds and their rules

| Kind | Settles a request? | Semantics |
|---|---|---|
| `publish` | n/a | Fire-and-forget to a topic. |
| `request` | n/a | Expects exactly one terminal reply, correlated by its `id`. |
| `response` | yes | Successful terminal reply. |
| `error` | yes | Failed terminal reply; the payload is a serialized error (section 4.6). |
| `progress` | **no** | Interim update for an in-flight request; zero or more may precede the terminal reply. Advisory. |

- A requester rejects replies with an unknown or already-settled `correlationId`.
- Every request has a deadline and a cancellation signal. On the deadline the pending entry is removed and
  the caller gets `TIMEOUT`; a late reply is then unknown and dropped.
- On disconnect every pending request fails at once with `DISCONNECTED`; nothing leaks.
- `progress` (section 6.8) is additive: consumers that do not know it ignore it, and it never settles anything.

### 4.3 Topics

| Topic | Carries |
|---|---|
| `platform/control` | Registration, heartbeats, unregistration, hello, resync, deferral completion. |
| `platform/intents/<IntentName>` | Intent raises (request) and their results (response), on the bus plane. |
| `platform/channels/<channelId>` | Channel data, listener counts, snapshot requests. |
| `platform/broadcast/<contextType>` | Fire-and-forget context broadcast between apps. |
| `platform/replies/<instanceId>` | A participant's private reply inbox (section 4.4). Responses, errors and progress go here. |
| `platform/provider/bridge` | The single provider ↔ bridge control link (container topology). |
| `platform/provider/ingress` | The bridge's invocations into the container (container topology). |
| `platform/router/route` | Provider → router hand-off after validation. |
| `platform/provider/query` | The router's liveness queries to the provider. |
| `platform/fdc3/remote` | Container apps' discovery and raises against remote Desktop Agents, requested by the provider (section 11.9). |
| `platform/fdc3/remote/channel` | The bridge's pushes for a result channel a remote agent created, to the provider's proxy PrivateChannel (section 11.10). |
| `platform/views/<appId>/<view>/read` | View reads, answered with the document (section 10.12). |
| *client-derived request topics* | Request-bound tools, template reads and completions: the client library derives each topic from the app id and the capability's name (section 5.1) and sends it in the registration. |

In the container, who may subscribe to, send on and receive from each topic is decided per message by the bus hub's
policy (section 8.11), and anything not in its table is refused.

### 4.4 Correlation and reply inboxes

A requester subscribes to its own `platform/replies/<instanceId>` inbox. A responder publishes the reply there
with `correlationId` set to the request's `id`. Shared topics never carry replies, so a busy topic does not fan
replies out to every subscriber.

**An inbox is private because the hub makes it so,** not because of its name. In the container, the first subscribe
to `platform/replies/<id>` claims it, and binds `<id>` to the claimant's identity, so no other participant can claim it
or receive what is sent there, even across a reconnect, and every message a participant sends must carry an instance
id it has claimed (section 8.11). *Not yet proven live.*

The lesson behind it: on a topic fan-out bus, an inbox is only addressing. My first OpenFin transport published with
`iab.publish(topic, …)` and subscribed with `iab.subscribe({ uuid: '*' }, topic, …)`, so any participant in the
security realm could subscribe to another's inbox, or to a channel topic, and read tool arguments, results and
resource data. Attestation said who *sent* a message; nothing limited who *received* it. The development hub still
works that way, which is acceptable only because it is scaffolding (section 1).

### 4.5 Attested identity

`source` is written by the sender and proves nothing. In the container, every participant is a client of the bus
hub's Channel (section 8.11), and the OpenFin core tells the hub who each connection is, in a form a page cannot
forge. The hub stamps that on every message it delivers, and the prototype uses it as **attested identity**:

- `attested` is a field of the **in-process** envelope type only: `{ uuid, name, entityType?, role? }`. The OpenFin
  transport sets it after parsing, from the hub's `sender` record. It is **absent from every wire schema**, so a sender
  that writes one into its message has it stripped by the schema parse at the boundary (the hub parses too), and every
  transport strips it again on send. A validated field would be a claim; a field only the transport can set is a fact.
- `entityType` is the core's own record (`window`, `view`, `iframe`, or `external connection`). `role` is the hub's
  verdict (`router` or `bridge`) when the connection holds one.
- The development hub and in-memory transports attest nothing. Every consumer treats attestation as optional.

What the core vouches for, and what it does not, found by reading the runtime's own code (version 44.146.101.5):
- **A connection's `uuid` and `name` are the core's,** not the client's. When a client connects to a Channel, the core
  reads only the channel name, the connect payload, an offer and a `connectionUrl` from the client's message, and gives
  the provider `{ ...its own record of the sender, endpointId: <a GUID it generates>, connectionUrl }`. `connectionUrl`
  comes from the client: never trust it.
- **A name is chosen by whoever created the window or view.** `View.create` creates under the *caller's own* uuid with
  any name the caller gives, and windows are the same. Windows, views and frames share one name namespace per uuid, so
  two live entities cannot hold one name at once.
- **An iframe arrives as `entityType: "iframe"`** under its host's uuid, with a name the host page chooses.
- **An outside process names itself, and can borrow any identity.** A process connecting from outside the container
  (the bridge) chooses its own uuid, and the core records it as `{ uuid, name: uuid, entityType: "external connection" }`.
  If its message carries a `requestingIdentity`, the core uses that identity instead and stamps a `runtimeUuid` on it.
  Either way an outside process **carries a marker**, and the marker reaches the Channel provider. My first transport,
  which used the message bus's own sender identity, had no such check, so an outside process could pass the
  attested-registration rule of section 8.7 by naming an app.

```text
OpenFin transport (container side), a client of the hub's Channel:
    connect(): client = Channel.connect("platform-bus", { wait: true, payload: {} })    # waits for the hub to exist
               client.register("env", delivery -> onDelivery(delivery))
               client.onDisconnection(-> signal down, once per session)
    subscribe(topic) / unsubscribe(topic): client.dispatch("sub" | "unsub", { topics: [topic] })
    send(env): client.dispatch("env", { envelope: env without attested })
               on refusal: throw the decoded code (UNAUTHORIZED, PROTOCOL_ERROR, INTERNAL): final, never re-queued
               on any other failure: throw DISCONNECTED (retryable)
    onDelivery({ envelope, sender }):
        env = parse envelope with the envelope schema, or drop it   # the parse strips any forged "attested"
        if env.source.instanceId == myInstanceId: drop             # no loopback (the hub never sends one anyway)
        env.attested = sender                                       # set after parsing, in process only
        deliver env
```

### 4.6 Errors

Every failure that crosses a module or process boundary is a platform error with a stable code; callers branch
on `code`, never on message text. Serialized as the payload of an `error` envelope:

| Field | Type | Meaning |
|---|---|---|
| `code` | string | One of the codes below. |
| `message` | string | Human-readable explanation. |
| `details` | object, optional | Safe-to-serialize context; never echoes payload data the caller did not send. |
| `retryable` | boolean, optional | True when retrying the same operation may succeed (transport faults). Absent means false. |

| Code | Meaning |
|---|---|
| `TIMEOUT` | The operation did not complete within its deadline. |
| `VALIDATION_FAILED` | Input failed schema validation before reaching a handler. |
| `NO_HANDLER` | No live handler for the intent, topic or channel. |
| `AMBIGUOUS_HANDLER` | More than one handler matched and no target was given. |
| `DISCONNECTED` | The transport is not connected and the operation cannot be queued. |
| `HANDLER_ERROR` | A handler threw; its message is preserved, on the native plane as on the bus (section 9.1). |
| `ABORTED` | The operation was cancelled. |
| `PROTOCOL_ERROR` | A malformed or protocol-violating message was received. |
| `UNAUTHORIZED` | A policy refusal that no reshaping of the message gets past; distinct from `VALIDATION_FAILED`, the sender's mistake. Raised by attested registration and the ingress gate (sections 8.4, 8.7). |
| `INTERNAL` | Anything without a more specific code. |

An unknown code from a peer is read as `INTERNAL` (message kept) rather than rejected, in both languages, so a newer
peer cannot break an older one.

### 4.7 Transports

All three implement one contract: publish an envelope to a topic, subscribe and unsubscribe, report connection
state.

- **OpenFin Channel to the bus hub** *(not yet proven live)*. Every participant is a client of one OpenFin Channel,
  `platform-bus`, whose provider is the hub in the platform provider window (section 8.11). I moved off topic
  publish/subscribe on the message bus because it cannot say who receives a message, and because the .NET adapter's
  message bus offers only `Publish(topic, message)` and `Subscribe`/`Unsubscribe`, with no directed send. The Channel
  API is point-to-point and gives the provider the core's identity of each connection. Apps use the runtime's
  JavaScript API; the bridge uses `OpenFin.Net.Adapter` (`IChannels.CreateClient` with `ChannelConnectOptions(name,
  payload)` and `Wait`, then `DispatchAsync`), and presents the bus key in its connect payload. The .NET side hands every
  payload over as a `JsonElement`, because the adapter's own serializer would otherwise rename members to camelCase on
  the way out. A per-connection "down once" guard stops a dying connection signalling twice.
- **Development WebSocket hub** (scaffolding, section 1). The bridge hosts `/bus`, only with the development transport. Every frame is a JSON object discriminated by `type`: `sub` and
  `unsub` carry `topics: [..]`, `env` carries one `envelope`, and `ping` and `pong` carry `ts`. The hub routes each
  envelope to the sockets subscribed to its topic and answers a `ping` with a `pong`. The browser transport pings every
  10 s and declares the session down when no inbound frame arrives within 5 s of a ping. Loopback only, unauthenticated, a 1 MiB frame ceiling checked mid-message,
  a per-socket send lock, and malformed frames logged and skipped. This is what lets the whole system run in an
  ordinary browser with no container (section 15).
- **In-memory.** For unit tests, and for seating fake apps in the bridge's assembled-host tests.

Transport selection in apps is automatic (the runtime's API object present or not). The bridge selects by
configuration (`Bridge:Transport=openfin`, otherwise the hub) and reports the active transport on `/readyz`,
because a bridge on the development hub while the container uses its bus hub looks healthy and receives nothing.

Resilience rules, the same on every transport:

- **Reconnect forever** with exponential backoff and **full jitter**: delay uniform in
  `[0, min(cap, base × 2^attempt)]`. The bus's connection loop uses base 250 ms and cap 15 s; the general retry
  helper defaults to base 250 ms and cap 10 s. Connection-state events on every change.
- **Scope event handlers to the connection that registered them.** A dying socket's late close event must not
  tear down the fresh one.
- **Release the previous connection before opening a new one**, and after a failed open, and in .NET also the
  runtime connection it opened (each disconnect bounded at 5 s *(tuning)*, so a dead runtime cannot wedge the
  reconnect). A close that races an in-flight connect disconnects the new client instead of keeping it. Without this,
  every retry left a hub member behind, and a leaked member could hold the session's own inbox and lock it out for
  good.
- **A refusal is final.** `UNAUTHORIZED`, `PROTOCOL_ERROR` and `INTERNAL` from the hub are answers, not faults: a
  refused publish is dropped with an error log and a refused request fails with that code. Neither is ever re-queued.
- **Buffer outbound publishes while reconnecting**, bounded, dropping the oldest. **Fail requests fast** while
  disconnected; never queue a request.
- **The bus never retries a request.** A request that meets a disconnected bus fails at once with
  `DISCONNECTED`, marked `retryable`, and the decision to retry is the caller's; nothing in the system retries
  one, so an intent is never fired twice. The interop library ships a retry helper (5 attempts, the same
  backoff; it retries a platform error only when it is `retryable`, and any other error always), but no component calls it
  on a request.

### 4.8 Two languages, one contract

- Every message shape exists as a zod schema (TypeScript) and a record (C#).
- **Parity tests in both directions:** the same JSON fixture for each message type is written into both languages'
  tests. Each side binds the fixture and asserts its members, and serializes its own record and asserts the members
  it emits, so a drift between the zod schema and the C# record fails one suite or the other. A shape change comes
  with a new fixture. The fixtures are duplicated in each suite rather than shared files, and the checks are on members, not
  on byte equality.
- **C# discriminators are serialized properties** (expression-bodied `type`). A record whose `type` is not
  emitted makes the peer drop the message silently, which the parity tests catch.
- Breaking changes inside the system are allowed when both sides change together; old shapes are deleted, never kept
  alive beside new ones.

### 4.9 Pseudocode: the bus

The container-side bus (the .NET bus connection follows the same rules). Defaults: request timeout 10 s,
outbound queue 200 publishes (500 in the .NET bus connection), reconnect base 250 ms and cap 15 s.

```text
state = idle | connecting | connected | reconnecting | closed
pending   : map requestId -> { resolve, reject, onProgress? }
handlers  : map topic -> set of handlers
outbound  : bounded queue of publish envelopes (limit 200)
epoch     : integer, incremented per transport session

start():
    state = connecting
    connectLoop()

connectLoop():                                                     # single-flight: a second call joins the running loop
    for attempt = 0, 1, 2, ...:
        if closeRequested: return
        try:
            openSession(); return
        catch:
            sleep(random(0, min(capMs, baseMs * 2^attempt)))      # full jitter; aborted by close()

openSession():
    myEpoch = ++epoch
    transport.connect(onEnvelope, onDown = reason -> onSessionDown(myEpoch, reason))   # releases any previous client
    transport.subscribe("platform/replies/" + myInstanceId)      # the inbox: any failure fails the open
    for topic in handlers.keys:                                   # restore subscriptions, each bounded at 10 s (tuning)
        try transport.subscribe(topic)
        catch final refusal: report "subscribe refused" and skip   # retryable failures fail the open
    if session myEpoch went down meanwhile: fail the open           # never declare connected over a dead session
    reconnected = everConnected; everConnected = true
    state = connected
    flush outbound queue
    emit connected(reconnected)                                    # the client re-registers on reconnect

onSessionDown(sessionEpoch, reason):
    if sessionEpoch != epoch: return                               # a dying or replaced session's late event: ignore
    if closeRequested: return
    fail every pending request with DISCONNECTED (retryable)
    state = reconnecting
    connectLoop()

publish(topic, payload, context = ambient):
    env = envelope(kind = publish, topic, payload, traceparent = traceparentOf(context))
    if state == connected: send(env), and on send failure enqueue(env)
    elif state == closed:  drop with a warning
    else:                  enqueue(env)                            # drop oldest beyond the limit

request(topic, payload, timeoutMs = 10 s, signal?, onProgress?, context = ambient):
    if state != connected: throw DISCONNECTED (retryable)          # never queue a request
    span = start CLIENT span; env = envelope(kind = request, ..., traceparent = traceparentOf(span))
    pending[env.id] = { resolve, reject, onProgress }
    try send(env) catch: remove pending; throw DISCONNECTED
    await the pending promise with a deadline of timeoutMs:
        on deadline: remove pending; throw TIMEOUT                 # a late reply is now uncorrelated, dropped

handleRequests(topic, handler):
    subscribe(topic, env -> if env.kind == request: serve(env, handler))

serve(env, handler):
    replyTopic = "platform/replies/" + env.source.instanceId
    span = start SERVER span parented to env.traceparent
    try:
        result = handler(env.payload, env, spanContext)
        if result is IGNORE: return                                # not mine to answer (e.g. a targeted raise)
        reply = envelope(kind = response, topic = replyTopic, correlationId = env.id, payload = result)
    catch err:
        reply = envelope(kind = error, topic = replyTopic, correlationId = env.id,
                         payload = serialize(asPlatformError(err, default HANDLER_ERROR)))
    send(reply)                                                    # replies carry no traceparent

onEnvelope(env):
    if env.kind in (response, error):
        p = pending.take(env.correlationId); if none: drop        # unknown or already settled
        if env.kind == error: p.reject(deserialize(env.payload)) else p.resolve(env.payload)
    elif env.kind == progress:
        pending[env.correlationId]?.onProgress(env.payload)        # advisory: never settles
    else:
        for h in handlers[env.topic]: call h(env), isolating exceptions
```

---

## 5. Capability registration and liveness

### 5.1 The app-facing API

Apps never write wire messages. They connect and register capabilities one at a time; each call adds to the
app's capability set and schedules a debounced sync, so what looks like bulk registration is a batching
window, not a second mode.

| Method | Produces |
|---|---|
| `connectPlatform({ appId, appTitle?, … })` | A connected client. Registration is retried with jittered backoff until the platform answers. |
| `registerIntentTool({ name, title?, description, input?, output?, intent, contextType, resultType?, resultChannel?, handler?, annotations?, icons?, view?, visibility?, timeoutMs? })` | A tool with an intent binding. With a `handler`, the client wires the intent listener itself, behind input validation, so the intent is declared once. `resultChannel: { channelId, start }` hosts a channel result (section 9.4). |
| `registerRequestTool({ name, title?, description, input?, output?, handler, view?, visibility?, … })` | A tool with a request binding; the client chooses the topic (`platform/tools/<appId>/<toolName>`) and hosts the handler. |
| `registerResource({ uri, name, description?, mimeType?, icons?, channelId, snapshot, start? })` | A channel-backed resource. `snapshot` answers reads; `start(publish)` runs on the 0→1 subscriber edge and returns the stop function called at →0. Returns a host handle for ad-hoc publishes. |
| `registerResourceTemplate({ uriTemplate, name, title?, description?, mimeType?, icons?, timeoutMs?, read, complete? })` | A template; reads are served on `platform/templates/<appId>/<name>/read` and completions on `…/complete/<variable>`. `read` and `complete` keys are type-checked against the variables in the template string. |
| `registerView({ name, title?, description?, html, csp?, permissions?, prefersBorder?, timeoutMs? })` | A renderable view (section 10.12). The client serves reads on `platform/views/<appId>/<name>/read`, answering `{ html }` by calling `html()` on every read. A tool names it with `view`. |
| `unregisterTool(name)`, `unregisterResource(uri)`, `unregisterView(name)` | Removal and re-sync. A tool still naming a removed view is refused by the bridge until it changes. |
| `toolResult(structured, { resourceLinks })`, `deferredResult(…)`, `resolveDeferred(deferralId, result)` | Result helpers (sections 6.5, 6.6). |

- Schemas are zod; the client converts them to JSON Schema with zod's own converter (`target: "draft-2020-12"`,
  `io: "input"`, the `$schema` keyword removed) and refuses an input schema that does not convert to `type: "object"`.
  `input` is optional and defaults to the empty object schema. A resource's `mimeType` defaults to `application/json`.
- Document the **representable subset**: what converts cleanly to JSON Schema and what MCP clients render
  (objects with typed properties, enums, string formats, arrays). Transforms and refinements do not survive
  conversion; validate them in the handler.
- Icon `src` must be an `https:` URL or a `data:image/` URI; the client library refuses anything else when the
  tool or resource is registered. The bridge does not re-check icons.
- Intent-tool handlers receive `(input, meta)`, where `meta` carries the intent and who raised it; request-tool
  handlers receive `input` only.
- The API is taught as a **ladder** in a dedicated gallery app, one small module per rung: (1) a headless
  request tool; (2) an intent tool that drives UI; (3) plus an output schema; (4) plus annotations and icons;
  (5) a subscribable resource; (6) a result with resource links; (7) a template with completions; (8) a
  deferred, approval-shaped result. Each rung adds one concept; most apps stop at
  the second or third. The gallery runs in both topologies and was the main way to exercise each feature in
  isolation.

### 5.2 Registration messages

All on `platform/control`.

**`capabilities.register`** (request; reply is a per-item acknowledgement)

```json
{
  "type": "capabilities.register",
  "registration": {
    "appId": "items-app",
    "instanceId": "7c1e…",
    "appTitle": "Items",
    "tools": [ /* tool definitions */ ],
    "resources": [ /* resource definitions */ ],
    "resourceTemplates": [ /* optional */ ],
    "views": [ /* optional */ ]
  }
}
```

**Tool definition**

| Field | Required | Rule |
|---|---|---|
| `name` | yes | `^[a-zA-Z0-9][a-zA-Z0-9_-]{0,127}$` |
| `title` | no | Display title. |
| `description` | yes | Non-empty; written for a model: what the tool does, when to use it, what it returns. |
| `inputSchema` | yes | JSON Schema object whose `type` is `"object"`. |
| `outputSchema` | no | JSON Schema for the structured result; enforced by the bridge. |
| `timeoutMs` | no | A positive integer, at most 120 000; default 10 000 at the bridge. |
| `annotations` | no | `title`, `readOnlyHint`, `destructiveHint`, `idempotentHint`, `openWorldHint`. Advisory; nothing branches on them. |
| `icons` | no | `[{ src, mimeType?, sizes? }]`; `sizes` is a single string on this wire and is wrapped into the MCP array at the boundary. |
| `view` | no | The `name` of a view in the same registration through which the tool's results are presented (section 10.12). A name, never a URI. |
| `visibility` | no | Who may call the tool: a non-empty, non-repeating subset of `model` and `app`. Omitted means both. |
| `binding` | yes | Below. |

**Tool binding**, discriminated by `type`:

- `intent`: `{ intent, contextType, resultType?, resultChannelId? }`. A call raises `intent` with the arguments
  as a context of type `contextType`. `resultType` is the FDC3 type the raise answers with (section 9.3). A
  channel result type requires `resultChannelId` and the reverse; the registry refuses either alone.
- `request`: `{ topic }`. For capabilities with no interop meaning.

**Resource definition:** `{ uri, name, description?, mimeType?, icons?, binding: { type: "channel", channelId } }`.

**Resource template definition:** `{ uriTemplate, name, title?, description?, mimeType?, icons?, timeoutMs?,
readTopic, completions?: [ { variable, topic } ] }`; RFC 6570 level 1, single-segment variables: a value must not
contain `/`, and matched values are percent-decoded before they are sent to the app.

**View definition:** `{ name, title?, description?, readTopic, timeoutMs?, csp?: { connectDomains?, resourceDomains?,
frameDomains?, baseUriDomains? }, permissions?: [ "camera" | "microphone" | "geolocation" | "clipboardWrite" ],
prefersBorder? }`. The name follows the tool-name rule (it becomes a path segment). The CSP lists and permissions are the
MCP Apps extension's own members; there is no mime type (the extension admits one) and no host-specific `domain`.

**Acknowledgement** (response payload, routed by correlation so it has no discriminator):

```json
{
  "accepted": true,
  "bridgeSessionId": "b7d2…",
  "tools": [ { "name": "create-item", "accepted": true } ],
  "resources": [ { "name": "app://items/recent", "accepted": false, "error": "…" } ]
}
```

Every definition is validated (schema shape, name rules, an absolute resource URI, binding integrity) and accepted
or refused per item, so one bad tool does not cost an app its whole surface. Templates are validated too but not
acknowledged per item: a bad template is dropped, logged, and sets the overall `accepted` to false. Views are treated the
same way: a view with a bad name, a duplicate name, an empty, repeated or unknown permission, or a blank CSP origin is
dropped, and a dropped view takes its tools with it, because a tool whose `view` is not an accepted view of the same
registration is refused per item. A tool with an empty, repeated or unknown `visibility` is refused too.

**In the container topology the first acknowledgement is the provider's, not the bridge's.** The provider parses the
registration's header strictly (type, app id, instance id, title, and that each item list is an array) and refuses a
malformed header whole (`PROTOCOL_ERROR`, with the first three issues). It then judges each tool, resource, template
and view with the shared item schema: a refused tool or resource gets `{ name, accepted: false, error }` in the ack
(the first issue's message), a refused template or view only clears `accepted`, and only the items that parsed are
stored and forwarded to the bridge, without waiting (section 8.3). An item the bridge then refuses is logged at the
bridge and is absent from the surface; the app is not told.

The bridge's per-item checks are the shared schema's item rules (timeouts, titles, icon sources, the output schema's
shape, the result-channel pairing, view permissions and CSP origins, a JSON `null` in a required member), refused per
item (a registration that OMITS a required member fails to bind as a whole, before any item is judged); it is stricter in three places on purpose (an absolute resource URI, a template with a `{variable}`, a description
that is not only spaces). It also refuses a tool whose result channel is a channel one of the registration's accepted resources
streams over (section 9.4). So in both topologies one bad item costs the app that item and nothing else.

**`capabilities.unregister`** (publish): `{ type, appId, instanceId }`.

### 5.3 Hello, heartbeat and resync

| Message | Direction | Payload | When |
|---|---|---|---|
| `bridge.hello` | registry holder → apps | `{ sessionId, heartbeatIntervalMs }` | On start and every 10 s. |
| `heartbeat` | app → registry holder | `{ appId, instanceId, seq }` | Every `heartbeatIntervalMs` (5 s). |
| `bridge.resync` | registry holder → one app | `{ instanceId }` | On a heartbeat from an unknown instance. |

- An app re-registers whenever it sees a **new `sessionId`**, so a registry restart heals itself without
  bookkeeping.
- An instance whose heartbeats lapse beyond the TTL (15 s, swept every 5 s) is evicted, and a sweep that evicts
  anything raises a list-change event.
- **Resync** covers what hello cannot: an app evicted while alive (a frozen background tab, a long pause)
  believes it is still registered, and the session id has not changed. A heartbeat from an unknown instance
  triggers a directed resync, and that instance re-registers.
- Under OpenFin in the container topology, lifecycle events evict immediately and the TTL is the backstop
  (section 8.6).

### 5.4 Deregistration

- **One capability:** registration is a full-set idempotent upsert, so removing one is "register everything
  except it"; the registry diffs by replacement.
- **At close:** on `pagehide` the client sends a best-effort `capabilities.unregister` (the surface updates in
  about a second instead of the TTL) and **suspends**: heartbeats and syncs stop. A page parked in the
  back-forward cache therefore cannot re-register a surface nobody can see. On `pageshow` with `persisted`, it
  resumes and re-registers deliberately.
- **Crash:** lifecycle events or the TTL.

### 5.5 Registry semantics

- **List changes are structural.** A list-change event fires only when the visible surface genuinely changed
  (definitions compared structurally), so idempotent re-registration on every hello is silent. (Reference
  comparison would raise a list-change storm on every hello.)
- **Merged tools.** When several apps register the same tool name, the surface shows **one** tool. Its input
  schema gains an optional `targetAppId` whose `enum` lists the live providers and, in the container topology,
  launchable apps that declare the intent; its description lists the candidates. Providers are ordered by app id
  (ordinal), and the **primary** (the first in that order) provides the advertised title, description, input and
  output schema and annotations; the **answering** provider's `outputSchema` is the one enforced, so providers of one
  merged tool share one output contract, published as a shared schema package. Per app, one instance is
  visible and answers: the one that first registered most recently. Heartbeats and the re-registration every app sends
  on each hello refresh an instance without making it newer, so a restarted app replaces its predecessor at once and
  two live windows of one app never alternate.
- **An instance belongs to one app, in the provider's registry.** In the container topology the provider refuses
  an upsert whose existing entry for that instance id belongs to a different app (`UNAUTHORIZED`); otherwise
  knowing a peer's instance id would be enough to take over its slot. The bridge's own registry does not check:
  in app-direct, a registration carrying a peer's instance id replaces the peer's entry.
- **A channel id has one owner app** *(not yet proven live)*: the first live instance that declares it. The provider
  refuses, item by item, a resource or result channel whose id a live instance of a *different* app already declares
  (`{ name, accepted: false, error: "channel <id> is owned by <app>; one app owns a channel id" }`); other instances
  and restarts of the same app are fine. The bus hub delivers and accepts traffic on a channel topic only for the
  platform roles and that owner (section 8.11). Without it, any app could declare a public channel id in its own
  registration and read the stream. The residual: the first live registrant wins, including while the rightful owner
  is reloading or was evicted, and the owner's own registration of that resource is then refused (section 20).

### 5.6 Who may register what

- **App-direct:** the registration's `appId` and `instanceId` must equal the envelope's sender.
- **Container topology:** the bridge accepts registrations only from the platform provider (delegated
  identity, section 8.3); the provider checks each app against its **attested** identity (section 8.7).
- **Deferral completion and unregistration.** The provider checks `task.complete` and `capabilities.unregister`
  against the attested sender (section 8.7). The bridge checks `task.complete` only in app-direct, and checks
  unregistration nowhere: its registry removes an instance by id whatever app id the message names, so in app-direct
  any participant can unregister any instance. Heartbeats are checked by no one.

### 5.7 Pseudocode: the bridge's registry and control plane

```text
registry: map instanceId -> { registration, lastSeen }

register(registration, bridgeSessionId):
    for each tool:     error = validateTool(tool);   record { name, accepted = (error is none), error }
    for each resource: error = validateResource(r);  record { name = r.uri, accepted, error }
    for each template: error = validateTemplate(t)
    sanitized = registration with only the accepted items
    noOp = registry[instanceId] exists and serialize(existing) == serialize(sanitized)   # structural comparison
    registry[instanceId] = { sanitized, lastSeen = now }
    if not noOp: raise Changed; raise Lifecycle(Registered)
    return { accepted = every item accepted, bridgeSessionId, tools: results, resources: results }

validateTool(tool):
    name matches ^[a-zA-Z0-9][a-zA-Z0-9_-]{0,127}$; description not blank;
    inputSchema is a JSON object with "type": "object";
    intent binding: intent and contextType present; resultType not blank if given;
                    isChannel(resultType) == (resultChannelId present)
    request binding: topic present; any other binding type is refused
validateResource(r):  absolute URI; name present; binding type "channel" with a channelId
validateTemplate(t):  uriTemplate contains {variable}; name present; readTopic present

heartbeat(appId, instanceId):
    if registry[instanceId] missing or its appId != appId: return false
    registry[instanceId].lastSeen = now; return true

unregister(appId, instanceId):
    if registry removes instanceId: raise Changed; raise Lifecycle(Unregistered)

sweep(ttl):                                                       # every SweepIntervalMs
    for each entry with lastSeen < now - ttl: remove; raise Lifecycle(Evicted)
    if any removed: raise Changed

liveByApp(): per appId, the registration of the instance with the latest registeredAt
              # registeredAt: set when an instance first registers, kept across its re-registrations

control plane (topic = platform/control in app-direct, the provider link in the container topology):
    on start, on every bus (re)connect, and every HelloIntervalMs: publish bridge.hello { sessionId, heartbeatIntervalMs }
    on request capabilities.register:
        container topology: require envelope.source.appId == providerAppId, else VALIDATION_FAILED
        app-direct:         require registration.{appId, instanceId} == envelope.source, else VALIDATION_FAILED
        ack = registry.register(registration, sessionId)
        resources.reannounceListenerCounts(registration)          # provider loss: restart producers (section 7.2)
        return ack
    on publish heartbeat:
        if not registry.heartbeat(appId, instanceId): publish bridge.resync { instanceId }
    on publish capabilities.unregister: registry.unregister(appId, instanceId)
    on publish task.complete:
        app-direct: drop unless envelope.source.appId == message.appId   # only the owner completes
        deferrals.tryResolve(appId + ":" + deferralId, result)            # no waiter: dropped, logged
    on publish provider.registry from the provider: launchDirectory.set(apps)
```

### 5.8 Pseudocode: the client library's registration loop

Defaults: debounce 25 ms, registration request timeout 5 s, retry base 500 ms and cap 10 s, initial heartbeat
5 s until the hello says otherwise.

```text
tools, resources, templates, views : the app's capability set
version = 0; ackedVersion = -1; ackedSessionId = ""; suspended = false

on platform/control message:
    if it is bridge.hello:
        if hello.heartbeatIntervalMs != heartbeatIntervalMs: restart heartbeat at the new interval
        if hello.sessionId != ackedSessionId: markDirty()          # registry restarted: re-register
    elif it is bridge.resync and resync.instanceId == myInstanceId:
        markDirty()                                                # this instance was evicted while alive
on bus connected(reconnected = true): markDirty()
on pagehide: publish capabilities.unregister (best effort); suspend()
on pageshow(persisted = true): resume()

registerIntentTool(spec):
    reject icon src that is not https: or data:image/
    input = spec.input or the empty object schema
    add tool { name, description, inputSchema = toJsonSchema(input), outputSchema?, timeoutMs?, annotations?,
               icons?, binding = { intent, contextType, resultType?, resultChannelId? } }
    if spec.resultChannel: host it like a resource (snapshot = null, start = spec.resultChannel.start)
    if spec.handler:
        runValidated(context, meta) = parse context with input or throw VALIDATION_FAILED (first 5 issues);
                                      return spec.handler(parsed, meta)
        bus intents.addIntentListener(spec.intent, runValidated)
        wireNative(native) = native.fdc3.addIntentListener(spec.intent,
                               (ctx, metadata) -> wrapNativeResult(runValidated(ctx,
                                   { intent, raisedBy: metadata.source.appId or "native" })))
        remember wireNative; if native fabric attached now: wireNative(native)
    markDirty()

registerRequestTool(spec):
    topic = "platform/tools/" + appId + "/" + spec.name
    add tool { ..., binding = { type: request, topic } }
    bus.handleRequests(topic, payload -> spec.handler(parse(payload) or throw VALIDATION_FAILED))
    markDirty()

on native fabric rebound(newNative):                               # the broker was replaced (section 19.3)
    for each remembered wireNative: unsubscribe the old native listener; wireNative(newNative)
    for each native resource plane: plane.rebind(newNative)

markDirty():
    version += 1
    restart a 25 ms timer -> kickSync()

kickSync():
    if suspended: return                                           # a hidden page must not talk to the registry
    if no sync loop running: syncLoop()

syncLoop():
    attempt = 0
    while not closed and ackedVersion != version:
        v = version
        try:
            ack = bus.request("platform/control",
                              { type: capabilities.register,
                                registration: { appId, instanceId, appTitle?, tools, resources, resourceTemplates?, views? } },
                              timeout 5 s)
            validate ack shape or throw PROTOCOL_ERROR
            ackedVersion = v; ackedSessionId = ack.bridgeSessionId; attempt = 0
        catch:
            attempt += 1
            sleep(random(0, min(10 s, 500 ms * 2^attempt)))

heartbeat every heartbeatIntervalMs:
    publish platform/control { type: heartbeat, appId, instanceId, seq: seq++ }

suspend():  suspended = true; stop the heartbeat
resume():   suspended = false; start the heartbeat; markDirty()   # this instance unregistered on the way out

resolveDeferred(deferralId, result):
    publish platform/control { type: task.complete, appId, deferralId, result }   # best effort
```

---

## 6. Invocation

### 6.1 The pipeline

An MCP tool call passes these steps in the bridge. The FDC3 front door shares steps 1, 2 and 4 (the same
resolver and dispatcher) and nothing else: it asks no human, relays no progress, and returns the handler's
result as the intent result without unwrapping result wrappers or checking an output schema (section 11.7).

1. **Resolve** the name to a provider: live providers, launchable candidates, an explicit `targetAppId`
   (peeled off the arguments first).
2. **Validate** the arguments against the provider's `inputSchema` (JsonSchema.Net). Invalid input never
   reaches a handler (`VALIDATION_FAILED`, with the evaluator's complaint quoted).
3. **Ask the human, if needed and possible** (section 10.6). The pick between apps comes first, before validation,
   because the arguments are validated against the chosen provider's own schema. Launch consent comes after
   validation, so a call that would fail anyway never costs a consent dialog or a launch.
4. **Dispatch** with a deadline that starts now (human think time excluded). App-direct: publish the request
   directly. Container topology: send `provider.ingress` (section 8.2). The dispatcher is an interface with
   those two implementations, selected by `Bridge:Topology`.
5. **Await** the correlated reply, relaying progress.
6. **Unwrap** a result wrapper if present (sections 6.5, 6.6).
7. **Validate** the structured result against the answering provider's `outputSchema`. Outputs are a contract
   too.
8. **Map** to the front door's result shape.

**Context mapping.** Tool arguments never carry the FDC3 context `type`; the binding owns it. The router (or
the bridge, app-direct) stamps `contextType` onto the payload on the way to the app. The FDC3 front door, whose
inbound contexts do carry `type`, strips it before validating against the same `inputSchema`, and delivery
re-stamps it. A handler therefore receives identical bytes whichever front door the call came through.

### 6.2 Resolution verdicts

The resolver (an interface of its own) groups live providers and launchable candidates per capability, honours
a named target, borrows the primary provider's contract for a launch target, checks the arguments, and
**returns** a verdict without settling it: resolved, ambiguous (live and launchable candidates carried
separately), not found, or invalid. How to break a tie is the front door's business: the MCP front door asks the
user where it can and otherwise fails fast with `AMBIGUOUS_HANDLER` and the candidates; the FDC3 front door's
calls always arrive pre-targeted.

After a pick, the call **re-resolves** with the chosen app instead of replaying the first verdict, so an app
that exited during the user's think time fails cleanly ("no app '<appId>' can handle tool '<name>'", with the remaining candidates) rather than dispatching into a
timeout.

### 6.3 Deadlines

- Per tool: `timeoutMs`, default 10 000, maximum 120 000. Template reads and completions use their own
  `timeoutMs`; snapshots default to 3 000.
- Deadlines **nest inward** in the container topology, so the innermost hop times out first and its error is the one
  the caller sees. With a tool deadline T: the bridge waits for `provider.ingress` for T + 500 ms (an outer grace);
  the provider waits for `router.route` for max(T − 250 ms, 500 ms); the router works to a deadline of T − 250 ms from
  receipt, caps its handler query at min(2 s, remaining), and gives the raise whatever remains. In app-direct the
  bridge's raise or request simply waits T.

```text
dispatch (app-direct):
    intent binding:
        if no target instance: throw NO_HANDLER("'<app>' is not running, and launching apps requires the container topology")
        context = arguments + { type: binding.contextType }
        return bus.request("platform/intents/" + intent, { type: intent.raise, intent, context,
                                                           target: { appId, instanceId } }, timeout T)
    request binding: return bus.request(binding.topic, arguments, timeout T)

dispatch (container topology):
    message = provider.ingress { invocation: { type, intent?, contextType?, topic?, payload: arguments,
                                               target: { appId, instanceId? }, timeoutMs: T } }
    return bus.request("platform/provider/ingress", message, timeout T + 500 ms,
                       onProgress = frame -> progress.report(frame) if the caller wants progress)

both: wrapped in the dispatch span and metrics (topology, binding, target app, outcome ok | timeout | error | cancelled)
```
- Nothing retries a dispatched invocation, at any layer (section 4.7).

### 6.4 Plain results

A handler returns a value, which becomes the structured result (section 10.4 for how it reaches each MCP
revision). A handler that returns nothing sends a reply with no payload (and the native wrapper no value), which the bridge reads
as JSON `null`: the structured result is `null`, so a tool with an output schema that requires an object fails its
output check. A deferral settled with no result reads the same way. The bridging front door maps it to a void result.

### 6.5 Results with resource links

A handler that wants to point the agent at a resource to read or subscribe to next returns a tool-result
wrapper (`toolResult(…)`):

```json
{
  "type": "platform.toolResult",
  "structured": { "itemId": "ITEM-1", "status": "PENDING_APPROVAL" },
  "resourceLinks": [ { "uri": "app://items/recent", "name": "Recent items", "mimeType": "application/json" } ]
}
```

- The namespaced discriminator cannot collide with a domain result's own `type`.
- The bridge validates `structured` (not the wrapper) against `outputSchema` and appends one MCP
  `resource_link` block per link.
- Links cannot ride inside an output-schema-validated result (they would collide with
  `additionalProperties: false`); the wrapper is the only place they can travel.
- The provider forwards replies verbatim, so the wrapper passes through it untouched.

### 6.6 Deferred results: writes wait for the user

A tool that changes state pre-fills the action in the app, where the user approves or rejects it, and answers in
two stages. The handler returns `deferredResult(…)`:

```json
{
  "type": "platform.deferredResult",
  "deferralId": "ITEM-1",
  "immediate": { "itemId": "ITEM-1", "status": "PENDING_APPROVAL" },
  "resourceLinks": [ { "uri": "app://items/recent", "name": "Recent items" } ]
}
```

When the user decides, the app calls `resolveDeferred(deferralId, result)`, which publishes on
`platform/control`:

```json
{ "type": "task.complete", "appId": "items-app", "deferralId": "ITEM-1", "result": { "itemId": "ITEM-1", "status": "APPROVED" } }
```

What the bridge does depends on whether the MCP caller asked for a task on this call (section 10.7):

- **Not task-augmented:** return `immediate` (plus links) at once and drop the deferral. A client that knows
  nothing of tasks sees an ordinary synchronous result such as `PENDING_APPROVAL`. This is the most important
  compatibility rule.
- **Task-augmented:** register the deferral under `appId:deferralId`, hold the call open, and settle the task with
  `result` when `task.complete` arrives, or with an `isError: true` result ("no decision arrived …") when the
  **approval window** (5 minutes) lapses. The deferral is registered only after the pending reply arrives, so a
  `task.complete` that arrives earlier finds no entry and is dropped.

A write that waits for the user, for a client that declared the tasks extension:

```mermaid
sequenceDiagram
    autonumber
    participant H as AI host
    participant B as Bridge
    participant C as Container (provider and router)
    participant A as App
    actor U as User
    H->>B: tools/call create-item, _meta declares the tasks extension
    B-->>H: CreateTaskResult { taskId, status: working, ttlMs, pollIntervalMs }
    B->>C: provider.ingress, then router.route and the raise (section 9.1)
    C->>A: intent delivered
    Note over A: pre-fill the form, mint a deferralId
    A-->>C: deferredResult { deferralId, immediate: PENDING_APPROVAL, resourceLinks }
    C-->>B: response, forwarded verbatim
    Note over B: register appId:deferralId<br/>start the approval window, 300 s
    H->>B: tasks/get
    B-->>H: status: working
    U->>A: Approve
    A->>A: update the linked resource, so subscribers are nudged (section 10.5)
    A->>C: task.complete { appId, deferralId, result } on platform/control
    Note over C: the provider checks the attested sender
    C->>B: task.complete on the provider link
    Note over B: settle the task with the result<br/>validated against the outputSchema
    H->>B: tasks/get
    B-->>H: status: completed, with the result
```

With no decision inside the window, the task completes with an `isError: true` result. A client that did not declare
the tasks extension gets `PENDING_APPROVAL` and the links at once, and the deferral is dropped.

Why it is shaped this way:

- The correlated bus request settles immediately with the pending value, because a response after a response is
  not a shape the request/response model allows. The final result has to travel as a separate control message,
  keyed by an id the app mints.
- `appId` is explicit because in the container topology the provider forwards the message, so the envelope's
  source is the provider.
- **Two clocks:** the raise deadline (how long the app has to put the pending item on screen, seconds) and the
  approval window (how long the user has to decide, minutes), configured separately.
- Only the app that owns a deferral may complete it: its payload becomes the result a client trusts, so a
  spoofed completion is an attack on the approval flow. In the container topology under OpenFin the provider
  checks the claimed `appId` against the attested sender. In app-direct the bridge checks it against the
  envelope's `source.appId`, which the sender also wrote, so there it only catches an inconsistent message. Both
  checks are unit-tested.
- The deferral registry is a map from `appId:deferralId` to a one-shot completion. `register(key)` returns a handle
  whose disposal removes only its own entry; `tryResolve(key, result)` removes and completes the entry, and a
  completion for an unknown or already-settled key is dropped by design (logged).
- **Gap:** `task.complete` is a single best-effort publish; one lost while the bus is down lapses the window and
  the task ends with an error result, although the user's decision stands in the app. Deferrals and tasks live in memory behind
  seams, so a bridge restart loses them and the client's next `tasks/get` answers not found.

### 6.7 Pseudocode: resolution and the tool call

```text
groups():                                                          # also the source of tools/list
    providers = for each app in registry.liveByApp(), for each tool: (app, tool)
    group by tool name; within a group order providers by appId (ordinal); primary = first
    latents(group) = if the primary's binding is an intent:
                         launch directory apps declaring that intent, minus apps already live
                     else none
    order groups by name (ordinal)

resolve(name, args, targetAppId?):
    group = groups().find(name);  if none: NotFound
    if no targetAppId and (|providers| + |latents|) > 1: Ambiguous(group)
    if targetAppId:
        if a live provider has that appId: provider = it; instance = its instanceId
        elif a latent has that appId:      provider = primary; instance = none   # borrow the primary's contract
        else: TargetNotFound(group)
    else: provider = primary; instance = primary's instanceId
    error = jsonSchemaValidate(provider.tool.inputSchema, args); if error: ValidationFailed(error)
    return Resolved({ binding, args, targetAppId = targetAppId or provider.appId, instance,
                      timeout = provider.tool.timeoutMs or DefaultToolTimeoutMs }, provider.tool)
    (every verdict is counted on the resolution metric)

callTool(name, arguments, progress, gate, taskAugmented):
    targetAppId = arguments.remove("targetAppId"); args = the rest
    r = resolve(name, args, targetAppId)
    if r is Ambiguous:
        pick = gate.pickCandidate("More than one app can handle '<name>'. Which should handle this call?",
                                  candidates = live as "<appId> (running)" + latents as "<appId> (not running — will be launched)")
        if pick is Picked:   r = resolve(name, args, pick.id)          # re-resolve against the live registry
        if pick is Declined: return error("the choice … was declined … may mean the client could not ask …
                                           call again with targetAppId set to one of: <candidates>")
        if pick is Unsupported: fall through                           # r stays Ambiguous
    if r is not Resolved: return error by verdict:
        Ambiguous      -> "multiple apps can handle '<name>': <candidates>. Call again with targetAppId …"
        TargetNotFound -> "no app '<target>' can handle tool '<name>'; candidates: …"
        Validation     -> "arguments failed the tool's registered schema: <detail>"
        NotFound       -> "unknown tool '<name>' — it may have been unregistered (app closed?)"
    if r.invocation.instance is none:                                  # a launch
        c = gate.confirm("'<app>' isn't running. Launch it to handle '<name>'?")
        if c is Declined: return error("launching … was declined … open it yourself, or target a running app")
        (Unsupported or Confirmed: proceed)
    try:
        raw = dispatcher.dispatch(r.invocation, progress)              # the deadline starts here
    catch platform error e:
        return error(TIMEOUT -> "the app did not answer within N s — it may be busy or awaiting user input";
                     DISCONNECTED -> "the platform bus is currently disconnected; try again shortly";
                     otherwise "<code>: <message>")
    if raw.type == platform.deferredResult:
        if not taskAugmented: return finalize(raw.immediate or {}, raw.resourceLinks)
        handle = deferrals.register(answeredBy + ":" + raw.deferralId)
        terminal = await handle.completion, cancelled after TaskApprovalTimeoutMs or by the task's cancellation
            on window lapse: return error("… no decision arrived within N s, so the task did not complete")
        return finalize(unwrap(terminal))
    return finalize(unwrap(raw))

unwrap(raw): if raw.type == platform.toolResult: (raw.structured or {}, raw.resourceLinks) else (raw, [])

finalize(structured, links):
    if tool.outputSchema and jsonSchemaValidate(outputSchema, structured) fails:
        return error("the app '<app>' answered, but its response violates the tool's registered outputSchema: …")
    return { isError: false, text: json(structured), structured, links, answeredBy }
```

### 6.8 Progress

Long calls narrate their stages. Launching an app and waiting for its registration is the main one:

```json
{ "type": "invocation.progress", "progress": 3, "message": "waiting for items-app-b to register…" }
```

- A `progress`-kind envelope correlated to the invocation's request id, flowing back along the reply's path
  (router to provider to bridge) without settling it.
- Maps onto MCP `notifications/progress`, relayed only when the client sent a `progressToken`. `progress`
  strictly increases; the router sends no `total`.
- **Advisory, never load-bearing.** Only the router, provider and bridge emit or relay it; emitters bound it,
  relays throttle it (100 ms), and under back-pressure it is dropped, never queued. App-direct emits none.

```text
progress reporter (router side): sink, minIntervalMs = 100, maxUpdates = 20   # the router's values; the class defaults to 50
    report(message, total?):
        if count >= maxUpdates: return false                       # bounded
        if count > 0 and now - lastAt < minIntervalMs: return false  # throttled, dropped
        count += 1; progress += 1; lastAt = now
        sink({ type: invocation.progress, progress, total?, message })   # sink errors are swallowed
        return true
    the sink is bus.reportProgress(requestEnvelope, frame): a progress envelope to the requester's inbox,
    correlated to the request; dropped if the bus is not connected
provider: relays each frame it receives on its router request back to the bridge's ingress request
bridge:   parses the frame and reports it to the MCP layer, which sends notifications/progress
          (strictly increasing, throttled to ProgressThrottleMs) only if the client sent a progressToken
```

---

## 7. Resources

### 7.1 Channel-backed resources

A resource is an app-hosted channel with a **listener-count lifecycle**. On `platform/channels/<channelId>`:

| Message | Kind | Payload | Meaning |
|---|---|---|---|
| `channel.listeners` | publish, bridge → app | `{ channelId, count }` | Current subscriber count. The app starts its producer on 0→1 and stops it on →0. |
| `channel.data` | publish, app → bridge | `{ channelId, data, publishedAt }` | A new value; the bridge caches the latest and notifies subscribers. |
| `channel.snapshot` | request, bridge → app | `{ channelId }` | Current value; reply `{ data, asOf }`. |

1. A client subscribes (section 10.5 for the two mechanisms). The bridge increments the channel's count and
   publishes `channel.listeners`.
2. The app's resource host calls the `start` it was given.
3. Each `channel.data` is cached and turned into a resource-updated notification for each subscriber.
4. Every read, subscribed or not, sends `channel.snapshot` (3 s deadline) to the producing app and falls back to
   the cached latest value if the app is slow or briefly away; with neither, the read fails.
5. The last subscriber leaving publishes 0 and the producer stops. No work is done for an empty audience.

On the bus plane this is direct between app and bridge in both topologies. Under OpenFin in the container
topology the stream itself is interop: demand and data ride an FDC3 PrivateChannel brokered by the provider's
interop broker, and the router republishes the data onto the bus channel, so the bridge's side of the table above
is unchanged (section 9.2). Snapshots stay on the bus in both.

### 7.2 Provider loss

A subscription belongs to the client's relationship with the bridge, not to the providing app. When a provider
disappears mid-subscription, reads fail fast ("the app providing <uri> is currently offline; existing subscriptions stay armed and will resume if it returns"), subscribers get a
resource-updated nudge, and when an app registers the resource again the bridge **replays the current listener
count**, so the producer restarts and the client's stream resumes without resubscribing. A loss of the provider
link in the container topology is a whole-surface event with the same semantics.

### 7.3 Templates and completions

- `resources/read` of a concrete URI matching a template dispatches a request to the template's `readTopic` with
  `{ uri, variables }`, as an ordinary invocation (ingress in the container topology), with the template's
  `timeoutMs` or else the snapshot timeout (3 s) as its deadline.
- `completion/complete` for a variable dispatches `{ variable, value }` to that variable's completion topic, with the same
  deadline rule. Results are capped at 100 values with `total` and `hasMore`; the schema fixes the cap ("Must not exceed
  100 items").
- An offline provider: the template drops from the list, completion degrades to empty, a read fails fast with
  `NO_HANDLER`. An unknown id is a clean structured error, never a hang.
- The app answers a read with any JSON value, which becomes the resource's text with the template's `mimeType`
  (default `application/json`), and a completion with a JSON array of strings or `{ values: [..] }`.
- Two apps registering the same resource URI or the same URI template: the one with the lowest app id serves it, by the
  runtime's default string comparison (merged tools use ordinal comparison).

### 7.4 Pseudocode: the bridge's resource coordinator

```text
channels: map channelId -> { latest?, asOf?, subscribers: set of subscriberKey, uri, providerMissing, busSub? }

liveResources(): every resource in registry.liveByApp()

subscribe(uri, key):                                               # key: a listen-stream key
    def = liveResources().find(uri) or throw NO_HANDLER
    state = channels.getOrAdd(def.channelId)
    state.subscribers.add(key)
    ensureBusSubscription(def.channelId, state, uri)
    publish channel.listeners { channelId, count = |state.subscribers| }

unsubscribe(uri, key):
    channelId = from the live definition, else from a remembered state with that uri
    if state.subscribers.remove(key): publish channel.listeners { count }; dropIfOrphan(channelId)

dropSubscriber(key):                                               # a listen stream closed
    for each channel whose subscribers contain key: remove it; publish the new count; dropIfOrphan

ensureBusSubscription(channelId, state, uri):
    state.uri = uri
    once: subscribe to platform/channels/<channelId>:
        on channel.data for this channel: state.latest = data; state.asOf = publishedAt; raise ResourceUpdated(uri)

read(uri):
    def = liveResources().find(uri)
    if none: throw NO_HANDLER("the app providing <uri> is currently offline; existing subscriptions stay armed …"
                              if a state remembers the uri, else "no live app provides resource <uri>")
    ensureBusSubscription(...)
    try: snapshot = bus.request(channel topic, channel.snapshot { channelId }, SnapshotTimeoutMs)
         cache it; return it (fromCache = false)
    catch platform error: fall through
    if state.latest: return it (fromCache = true)
    throw TIMEOUT("… did not answer the snapshot request and no cached data exists yet")

reannounceListenerCounts(registration):                            # called after every accepted registration
    for each resource in the registration:
        ensureBusSubscription(...)
        if |subscribers| > 0: publish channel.listeners { count }  # the returning app restarts its producer

on registry Changed: reconcile():
    for each remembered channel:
        if a live app provides it: providerMissing = false
        elif it has subscribers and not providerMissing:
            providerMissing = true; raise ResourceUpdated(uri)     # a nudge; subscriptions stay armed
        elif no subscribers: dropIfOrphan(channelId)

dropIfOrphan(channelId): if no live provider and no subscribers: forget the state and its bus subscription
```

### 7.5 Pseudocode: the app's resource host

```text
hostResource(channelId, snapshot, start?, demand?, onPublish?):
    stop = none; lastCount = 0
    publish(data) = onPublish(data) if given, else publish channel.data on the bus channel
    react(count):
        if count > 0 and lastCount == 0 and start and stop is none:
            stop = start(publish)                                  # first subscriber
        elif count == 0 and stop:
            stop(); stop = none                                     # last subscriber left
        lastCount = count
    answer channel.snapshot requests on the channel with snapshot()
    demandSource = demand if given (native plane: PrivateChannel events, section 9.2)
                   else the bus channel.listeners count
    demandSource.observe(react)
    if demand was given: observe the bus count too, but only log it  # exclusive arbitration
    dispose(): stop the producer if running; unsubscribe everything
```

---

## 8. The container topology

The bridge switches topology with `--Bridge:Topology=container`: same binary, same registry, same coordinator. The
app code does not change at all.

### 8.1 Who does what

| Party | Does |
|---|---|
| Platform provider | Answers `platform/control` for apps with the unchanged contract; holds the registry with TTL and lifecycle liveness; checks attested identity; passes the bridge's invocations through the ingress gate; reads the hosted app directory; forwards one consolidated registry to the bridge; pushes launch metadata; forwards `task.complete` to the bridge; is the container's interop broker (section 9.1), so it brokers intent delivery and carries the resource PrivateChannels (section 9.2). |
| Router window | Delivers validated invocations to apps, natively over FDC3 when attached (section 9.1) or over the bus; launches an app that is not running and waits for its live registration; narrates progress; is the native consumer of resource streams (section 9.2). It asks the provider who handles an intent rather than keeping a registry of its own (one source of truth). |
| Bridge | Accepts registrations only from the provider; dispatches invocations through ingress; receives resource data on the bus channel (from the router's republish under OpenFin, from the app on the bus plane) and sends snapshot reads to apps directly. |

Under OpenFin the provider window is hidden and the router window was visible, with an activity feed, so delivery could
be watched; in a development browser both pages are ordinary tabs with activity feeds. The provider page and the router page are two pages of one small web app, which also serves the hosted
app directory JSON.

### 8.2 Messages on the provider link

| Topic | Message | Payload |
|---|---|---|
| `platform/provider/bridge` | forwarded `capabilities.register`, `heartbeat`, `capabilities.unregister`, `task.complete` | As in sections 5 and 6, sent on the apps' behalf. |
| `platform/provider/bridge` | `bridge.hello`, `bridge.resync` | From the bridge to the provider. |
| `platform/provider/bridge` | `provider.registry` (publish) | `{ apps: [ { appId, title?, intents: [..], icons? } ] }`: launch metadata from the app directory. |
| `platform/provider/ingress` | `provider.ingress` (request) | `{ invocation }`; the reply is the handler's result verbatim. |
| `platform/router/route` | `router.route` (request) | `{ invocation }`, after the gate. |
| `platform/provider/query` | `provider.query.handlers` (request) | `{ intent }` → `{ handlers: [ { appId, instanceId } ] }`. |

**Invocation**, discriminated by `type`: `intent` carries `{ intent, contextType, payload, target?, timeoutMs? }`;
`request` carries `{ topic, payload, target?, timeoutMs? }`; `target` is `{ appId, instanceId? }`.

The hosted app directory is a JSON document: `{ apps: [ { appId, title?, url, intents: [..], icons? } ] }`.

### 8.3 Delegated identity and session layering

- **Trust inversion at the bridge.** App-direct's rule (a registration's identity must equal the envelope's
  sender) becomes a delegation rule: the envelope's sender must be the provider, and the registration identity
  is whoever it aggregates for. One conditional in the bridge's control plane is the whole topology change on
  that side. "The sender" is the envelope's own `source.appId`, written by the sender, but in the container the bus
  hub refuses any message whose `source` the connection has not claimed, or whose app id differs from the
  connection's attested one, and a connection with no role or app id cannot send at all (section 8.11). So no other
  participant can pass as the provider. *Not yet proven live.*
- **The provider acknowledges for the bridge.** An app's `capabilities.register` is answered by the provider at once,
  per item (section 5.2); the forward to the bridge is fire-and-forget and healed by the hello replay below. The provider
  relays a heartbeat only for an instance it knows; for an unknown one it publishes `bridge.resync` to that app itself.
- **Two session layers.** Apps re-register when the **provider** restarts (a new `bridge.hello` session id on
  `platform/control`; the message keeps its name so nothing leaks into apps). The provider re-forwards when the
  **bridge** restarts (a new hello on the provider link), and apps never notice.
- **Healing without bookkeeping.** The provider replays **every** registration on **every** bridge hello. It is
  idempotent and the bridge's structural comparison suppresses no-op list changes, so a forward lost to a blip
  heals within one hello interval. `bridge.resync` from the bridge is answered from the provider's own store with
  no app round trip.

### 8.4 Ingress

- From the provider's point of view the bridge is one more external process, so it enters through the same
  ingress as any other rather than a privileged channel. Every invocation passes exactly one gate before anything is
  raised on a platform topic. The gate is an interface returning a verdict per envelope.
- **Gap:** the gate implementation passes everything. The check I had in mind (a credential for the external process,
  authenticated once per connection, mapping to an identity that authorisation decisions key off) I did not build,
  because the development transports do not model a per-connection process identity. What is real is where the gate sits.
- **Credentials ride the session, not the message.** `provider.ingress` deliberately has no key field: a key
  repeated in every payload gets logged, replayed and eventually pasted somewhere it should not be.
- A gate refusal is `UNAUTHORIZED`, never `VALIDATION_FAILED`. The bridge keeps its own validation regardless.

### 8.5 Launch-on-intent

1. The provider pushes `provider.registry` to the bridge, which keeps it in a **launch directory**, separate from
   the registry on purpose: registrations hold contracts (schemas a running app declared); the launch directory
   holds hints (an app id and intent names).
2. Launchable apps appear **only** as extra `targetAppId` candidates on tools a live provider already defines,
   labelled launchable in the tool description and carrying the directory's icons. The surface never promises a
   schema nobody has seen.
3. A call resolved to a launchable app dispatches with no instance id, after consent where the client can be asked
   (section 10.6); without elicitation it launches.
4. The router opens the app (under OpenFin, `fin.Window.create` with the app id as the window name, as a child of
   the router's own application), waits for its **live registration at the provider**, then delivers, narrating
   each stage as progress.
5. The tool's deadline covers the launch.
6. The router honours the explicit target and never shows the container's intent resolver for a bridge-originated
   call.

In a development browser, `window.open` without a user gesture is blocked as a pop-up; the router then shows a
click-to-launch card and the MCP error says so. Allowing pop-ups for the router's own origin makes the launch
automatic there too. An automated browser cannot supply the gesture, and a blocked `window.open` can navigate
the router's own tab and kill its seat (calls then time out); reopening the router page recovers.

### 8.6 Lifecycle liveness

Under OpenFin in the container topology, **the container, not the app, is the liveness authority**.

- A lifecycle watcher in the provider subscribes to `fin.System` events and evicts the registrations bound to a dead
  entity immediately, then makes a **best-effort destroy** of the entity. Eviction fixes the MCP surface;
  destroying is what frees the container's own channel primitives.
- Why this beats heartbeats was measured: after a task-manager kill of an app's renderer, both candidate demand
  primitives (FDC3 PrivateChannels and OpenFin channels) kept counting the dead consumer for
  the whole 60-second observation window, while the runtime's crash event named the entity within about 12 ms and
  destroying it released both within about 15 ms.
- **Which event fires depends on the entity type.** The apps were classic apps (entity type `window`), so a kill
  surfaced as `window-crashed`, not the `view-crashed` I had measured in an earlier experiment on a views-based test harness. One death arrives as a
  cascade (`window-crashed`, `application-crashed`, `application-closed`, `window-closed`), of which only the first
  has anything to evict. The watcher subscribes to the whole family, each subscription individually guarded, evicts
  idempotently, and narrates every event seen, so a live run shows what a given mix of entity types emits.
- **Stalls get a grace period.** `window-not-responding` arms a grace timer (15 s, the watcher's own default, set separately from the TTL), cancelled by
  `window-responding`; evicting on the first stall would make the surface flap on every pause. Cancellation is
  uuid-tolerant, so a missed cancel cannot evict a relaunched app.
- **Every eviction** (lifecycle or TTL) publishes `capabilities.unregister` on **both** the provider link and
  `platform/control`, so the router's native resource bridge tears down that app's PrivateChannel too.
- **Measured:** kill to eviction about 100 ms; kill to the tool disappearing from a connected MCP client about
  290 ms; against a 15 s TTL.
- **The TTL is demoted, not deleted.** It still covers the development browser, unattested instances and deaths
  the runtime never reports.

### 8.7 Attested registration

The provider checks a registration's claimed `appId` against the identity the IAB attested for its sender, with
one helper shared by the three app-to-provider messages that carry authority:

- **Registration** (mints MCP surface), **`task.complete`** (its payload becomes the authoritative task result) and
  **`capabilities.unregister`** (destroys a surface and tears down its native streams; any app can see peers'
  instance ids on the shared control plane). Heartbeats stay ungated: they carry no authority.
- **The rule:** accept `attested.uuid == appId` (an app launched from its own manifest), or `attested.name == appId`
  only when the attested uuid is in an explicit allowlist of platform-shipped hosts. The second case is
  launch-on-intent: the router opens an app as a child window of its **own** application, so a uuid-only rule would
  reject exactly the apps the platform launched itself. A window name is chosen by its creator, so it is believable
  only when the creator is platform code.
- **But a launched app can create windows too** *(not yet proven live)*. An app the router launched is itself a
  window of the router's application, and can create a window or view under the router's uuid with any name it likes
  (section 4.5). So a name under the router's uuid is believed only if the router **recorded that launch** in the
  provider's launch ledger, and only for the entity type the router created (`window`). Senders that carry an outside
  marker, iframes and identities with no name never get an app id, whatever their uuid and name say (section 8.11).
- **Instance hijack:** a rogue can tell the truth about its own app and identity and lie only about which instance
  it is; the registry refuses an upsert whose instance belongs to a different app (section 5.5).
- Unattested planes stay permissive, so enforcement is exactly as strong as the plane a message arrived on. This is a
  container-topology property: in app-direct the bridge sits outside the container's attestation entirely.
- Refusals are logged loudly with both sides, for example "registration of app-b REFUSED — claimed appId app-b but the
  container attests app-a/app-a". Verified live by publishing a self-consistent spoof from one app's console.

### 8.8 Pseudocode: the provider's control plane, router and lifecycle watcher

Provider defaults: heartbeat 5 s, hello 10 s, TTL 15 s, sweep 5 s, forward timeout 3 s,
stall grace 15 s. The provider's registry is separate from the bridge's and keeps each instance's attested identity.

```text
provider registry: map instanceId -> { registration, lastSeenAt, attested? }
    register(reg, attested): if an entry for reg.instanceId exists with a different appId: return false   # hijack
                             store { reg, lastSeenAt = now, attested }; return true
    evictByContainerIdentity({ uuid, name? }):
        remove and return every entry whose attested.uuid == uuid (and attested.name == name, when a name is given)
    liveHandlersOf(intent, contextType?, resultType?): instances with an intent tool matching all three (section 9.3)
    ownerOfResourceChannel(channelId): the instance registering a resource on that channel

provider start:
    serve platform/control requests; subscribe platform/control; subscribe the provider link;
    serve provider.ingress and provider.query.handlers requests
    lifecycle.on(evict, (identity, reason) -> for each evicted in registry.evictByContainerIdentity(identity):
                                                   announceEviction(evicted, reason))
    publish bridge.hello { providerSessionId, heartbeatIntervalMs } on platform/control now, on reconnect, every 10 s
    every 5 s: for each expired in registry.sweep(15 s): announceEviction(expired)

on capabilities.register request from an app:
    parse the header (type, appId, instanceId, appTitle, item lists are arrays), else PROTOCOL_ERROR; nothing forwarded
    judge each tool, resource, template and view with its item schema; keep only those that parse
    require registration.{appId, instanceId} == envelope.source, else VALIDATION_FAILED
    if not attestationVerdict(appId, envelope.attested).ok: log loudly; throw UNAUTHORIZED
    if not registry.register(registration, envelope.attested): throw UNAUTHORIZED (instance belongs to another app)
    forwardRegistration(registration) in the background
    return { accepted: true, bridgeSessionId: providerSessionId, every item accepted }   # the bridge validates items

attestationVerdict(claimedAppId, attested):
    if attested is absent: ok                                     # unattested plane: permissive
    if attestedAppId(attested) == claimedAppId: ok
    else refused("claimed appId X but the container attests uuid/name")

attestedAppId(identity):                                          # shared with the bus hub
    if identity is outside-marked, or not a window or view, or has no name: none
    if identity.uuid in hostingUuids:                             # the router's application
        return ledger.appIdOf(identity.uuid, identity.name, identity.entityType)   # only launches it recorded
    return identity.uuid                                          # an app launched from its own manifest

on provider.query.launch { name, appId, launchId } from the router role:
    if a live window or view already holds (router uuid, name): throw UNAUTHORIZED   # outsiders and iframes don't count
    ledger.record(name, appId, launchId, entityType = window, pending)   # never replaces an existing entry
on provider.query.launchAborted { name, launchId } from the router role:
    ledger.forgetLaunch(name, launchId)                           # only the entry this launch created

on platform/control publish:
    heartbeat:   if registry.heartbeat(instanceId): forward it on the provider link
                 else publish bridge.resync { instanceId } on platform/control
    capabilities.unregister: refuse unless source.appId == appId and attestationVerdict passes;
                 if registry.unregister(...): forward it on the provider link
    task.complete: refuse unless source.appId == appId and attestationVerdict passes; forward on the provider link

announceEviction(instance):                                       # lifecycle or TTL, same path
    publish capabilities.unregister { appId, instanceId } on the provider link AND on platform/control

on the provider link:
    bridge.hello:  remember the bridge session id; forwardAll(); push provider.registry from the app directory
    bridge.resync: forwardRegistration(registry[instanceId]) if present

forwardRegistration(reg): request capabilities.register { reg } on the provider link, timeout 3 s;
                          on failure log "will heal on next bridge hello"
forwardAll(): forwardRegistration(reg) for every live registration, in turn

on provider.ingress request (invocation):
    verdict = ingressGate.validate(envelope); if refused: throw UNAUTHORIZED
    annotate the served span with the intent or topic
    return request router.route { invocation } with timeout max(invocation.timeoutMs (or 10 s) - 250 ms, 500 ms),
           relaying progress frames back to the bridge

on provider.query.handlers { intent }: return { handlers: registry.liveHandlersOf(intent) }
```

```text
router.route(invocation):
    deadline = now + (invocation.timeoutMs or 10 s) - 250 ms
    reporter = progress reporter (throttled, bounded) sending frames to the caller
    if invocation is a request: return bus.request(invocation.topic, payload, remaining(deadline))
    handlers = request provider.query.handlers { intent } with timeout min(2 s, remaining)
    if invocation.target:
        live = handlers matching target.appId (and target.instanceId, if given)
        return raise(live) if found, else launchAndRaise(target.appId)
    if |handlers| == 1: return raise(handlers[0])
    if |handlers| > 1:  throw AMBIGUOUS_HANDLER("address a target")
    launchable = app directory entries declaring the intent
    if |launchable| == 1: return launchAndRaise(it);  if > 1: throw AMBIGUOUS_HANDLER;  else throw NO_HANDLER

launchAndRaise(appId):
    entry = directory.lookup(appId); require it declares the intent, else NO_HANDLER
    under OpenFin: request provider.query.launch { name, appId, launchId }   # before the window exists
                   if refused or failed: send launchAborted (3 tries); fail the launch
    report "launching <app>…"; launcher.launch(entry)             # OpenFin: create the window; browser: window.open
        if the launch fails: send provider.query.launchAborted { name, launchId } (3 tries)
        a blocked launch (retryable) raises launchBlocked so the page can show a click-to-launch card
    report "waiting for <app> to register…"
    while remaining(deadline) > 250 ms:
        if provider.query.handlers now lists appId: return raise(that instance)
        every second: report "still waiting for <app> to register…"
        sleep(min(poll interval, remaining))
    throw TIMEOUT("launched '<app>' but it did not register within the invocation deadline") (retryable)

raise(target):
    require payload to be a JSON object, else PROTOCOL_ERROR
    context = payload + { type: invocation.contextType }
    if native fabric attached:
        report "raising <intent> → <app> (native)"
        within remaining(deadline): r = native.fdc3.raiseIntent(intent, context, { appId: target.appId })
                                   return unwrapNativeResult(r.getResult())
    else:
        return bus.request("platform/intents/" + intent, { type: intent.raise, intent, context, target }, remaining)
```

```text
lifecycle watcher (provider window; inactive without the OpenFin system API):
    crash events = view-crashed, window-crashed, application-crashed
    close events = view-destroyed, window-closed, application-closed
    subscribe to each of those plus window-not-responding and window-responding, each guarded on its own

    on event(payload):
        uuid = payload.uuid; name = payload.name, except none for application-scoped events
        if no uuid: observe and ignore
        if window-responding:      cancel the grace timer(s) for (uuid, name); narrate
        if window-not-responding:  arm a 15 s timer for (uuid, name) unless one is armed;
                                   on expiry: emit evict(uuid, name, "not responding (grace elapsed)", gone = false)
        if crash or close:         cancel timers; emit evict(uuid, name, event, gone = true)
                                   # only a gone window leaves the launch ledger: a frozen one that recovers keeps its app id
                                   if crash: best-effort destroy the entity (log, never throw)
        narrate every event on the activity feed

    cancelGrace(uuid, name):
        if a name is given and a timer exists for it: cancel that one
        otherwise cancel every timer for the uuid                  # uuid-tolerant: a missed cancel cannot evict a relaunch
```

### 8.9 The bus delivery plane

When no native FDC3 fabric is attached (development browser, a container without the provider's broker), the
router delivers an intent invocation as a `request` on `platform/intents/<IntentName>`, as the bridge itself does
in app-direct, where there is no router: the app's
FDC3-shaped bus router hands it to the registered listener, the listener's return value comes back as a correlated
`response`, the same IntentResolution pattern as FDC3 2.x. Request-bound tools, template reads and completions
always ride the bus, on the app's request topics. Trace context rides the bus plane only (section 12.3).

### 8.10 Registration and liveness over time

```mermaid
sequenceDiagram
    autonumber
    participant A as App
    participant P as Platform provider (control plane, registry, lifecycle watcher)
    participant B as Bridge
    P-->>A: bridge.hello { sessionId, heartbeatIntervalMs } on platform/control, at start and every 10 s
    A->>P: capabilities.register { registration }
    Note over P: shape check, source matches, attested identity<br/>the instance belongs to one app
    P->>B: capabilities.register, forwarded on the provider link without waiting
    P-->>A: acknowledgement: every item accepted
    Note over B: validate per item, update the registry<br/>tell listen streams the lists changed
    loop every 5 s
        A->>P: heartbeat { appId, instanceId, seq }
        P->>B: heartbeat, relayed for an instance the provider knows
    end
    B->>P: bridge.hello on the provider link, at connect and every 10 s
    Note over P: replay every registration, push provider.registry
    P->>B: capabilities.register for each live instance
    A->>P: heartbeat from an instance the provider does not know
    P-->>A: bridge.resync { instanceId }
    A->>P: capabilities.register again
    Note over P: the app's window crashes: window-crashed
    P->>B: capabilities.unregister on the provider link
    Note over P: the same unregister on platform/control, so the router drops the app's streams<br/>then a best-effort destroy of the dead window
    Note over P,B: no heartbeat for 15 s: the same eviction, from the TTL sweep
```

### 8.11 The bus hub

*Not yet proven live: built and unit-tested, through three rounds of review, but not yet checked in a real
container. Values marked (tuning) may change when it is.*

**Hub and router are different things.** The hub is the delivery network. It lives in the platform provider window and
knows connections, subscriptions, inbox claims and a policy, and it never interprets a payload. Its only questions are
"may this connection subscribe to, send on, or receive this?". The router stays a participant: it decides which app
handles an invocation, launches apps and republishes resource streams, and it sends and receives through the hub like
any app.

The hub lives in the provider window, not in the bridge, for two reasons. First, the container's own plumbing
(registration, the router, launch) must not depend on the bridge, which is a separate process that may be down.
Second, the provider is already the identity authority and lives for the whole session. The bridge is one client among
many.

```text
 ┌──────────────────── container ─────────────────────┐
 │  Router window       App A         App B           │  participants
 │      │                 │             │             │  (content-aware)
 │  ════╪═════════════════╪═════════════╪══════════   │
 │      ▼                 ▼             ▼             │
 │  ┌──────────────────────────────────────────────┐  │  hub, in the platform
 │  │ Hub: connections · topics · claims · policy  │  │  provider window
 │  │ (content-blind)                              │  │  (delivery only)
 │  └───────────────────────┬──────────────────────┘  │
 └──────────────────────────┼─────────────────────────┘
                            ▼  one Channel client, admitted by key
                         Bridge
```

**Wire.**
- The Channel is named `platform-bus`, and the connect payload is `{ key?: string }`.
- Client → hub actions: `sub { topics: [..] }`, `unsub { topics: [..] }`, `env { envelope }`.
- Hub → client action: `env { envelope, sender }`, where `sender` is `{ uuid, name, entityType?, role? }` from the
  hub's record of the sending connection (section 4.5).
- The action name is the discriminator, so the payloads carry no `type`. Both languages twin them, with parity tests.
- A refusal is a rejected dispatch whose message is `"UNAUTHORIZED: …"`, `"PROTOCOL_ERROR: …"` or `"INTERNAL: …"`.
  The runtime hands a provider's error to the client only as a message string, so the code travels in the text.
- The provider's own bus is an in-process member of the hub. Its traffic never crosses the Channel.

**Admission: who a connection is.**

| Connection | Gets |
|---|---|
| Carries an outside marker and presents the **valid key** | The **bridge** role. Its uuid is ignored. |
| Carries an outside marker and presents **no key** | No role and no app id: open topics and its own inbox only. |
| Presents a key that does **not** match | Refused outright. |
| A **window or view** whose uuid **and** name equal the router's configured identity | The **router** role. The uuid alone is not enough, because apps the router launched share its uuid. |
| Any other **window or view** | An app id, by `attestedAppId` (section 8.8). |
| An **iframe**, an unknown entity type, or an identity with **no name** | No role and no app id. |

A view never gets the bridge role, with a key or without one. The key is 32 random bytes, base64url, generated by the
provider at start, held in memory, compared in constant time and never logged. The user checks it out from the router
window's UI (a hidden field with Show and Copy) and gives it to the bridge as configuration. A provider reload mints a
new key.

The bridge needs *a* credential, because it connects from outside the container and names itself. Without one, any
local process could take the bridge role, which receives every registration, can submit invocations and gets channel
data. The AI clients' keys cannot stand in for it: they say which client is calling the bridge, not which process is
the bridge, and the bridge must hold its place on the bus even when no client is calling. What it does not need is a
key the user manages. The copied key is the prototype's stopgap; the replacement I would build is in section 14.1,
with the copied key kept only for starting the bridge by hand during development.

**The policy.** It answers three questions:
- **`maySubscribe`** refuses only what can never change for that connection;
- **`maySend`**;
- **`mayDeliver`** answers anything that depends on the registry, at delivery time. An app can therefore subscribe
  before its registration lands, and an app that unregisters stops receiving, with no extra code.

It is closed by default:

| Topic | Subscribe | Send | Delivered to |
|---|---|---|---|
| `platform/replies/<id>` | Claims `<id>` (below) | Anyone | The claimant only |
| `platform/control` | Anyone | Anyone | Every subscriber |
| `platform/broadcast/<type>` | Anyone | Anyone | Every subscriber |
| App-scoped request topics (tools, template reads and completions, view reads) | Connections attested as that app | Platform roles | Subscribers attested as that app |
| `platform/intents/<intent>` | App connections | Platform roles | Apps whose live registration binds the intent |
| `platform/channels/<id>` | App connections and roles | Roles, and the channel's owner (section 5.5) | Roles and the owner |
| `platform/sampling` | The provider only | App connections | The provider |
| `platform/provider/*`, `platform/router/route`, `platform/fdc3/remote*` | Platform roles only | Platform roles only | Role subscribers |
| Anything else | Refused | Refused | — |

Other rules:
- Topics are matched on the same builder functions the apps use, by whole path segment, so a rule for app `app-a`
  never matches `app-a-x`.
- The hub never delivers a message back to its sender.
- A refused subscribe or send rejects with `UNAUTHORIZED` naming the topic.
- A delivery withheld by `mayDeliver` is silent to the would-be recipient. It is counted, and logged at most once per
  connection and topic per minute.
- Because some subscribe answers depend on the launch ledger, a refused app-topic subscribe is retried only on
  reconnect. That is acceptable because the router records a launch before the app exists.

**Inbox claims and bindings.**
- The first subscribe to `platform/replies/<id>` claims it, and while another live connection holds it, others are
  refused.
- The first claim also **binds** `<id>` to the claimant's identity key: `role:<role>` for the bridge and router, or
  `<entityType>:<uuid>/<name>` for a window or view. The binding outlives the claim, and only the same identity key
  may claim `<id>` again. Without it, a brief drop of the bridge's connection let any app claim the bridge's inbox,
  because instance ids are not secret: they appear on the control topic.
- A binding is dropped after 10 minutes unheld *(tuning)*, or when the instance unregisters or is evicted. A
  re-registration cancels a scheduled drop.
- **Sender binding:** every message must carry a `source.instanceId` the connection has claimed. An app connection's
  `source.appId` must also equal its attested app id. That ends `source` spoofing on the bus.

**The launch ledger** (section 8.7).
- Before creating a window, the router reports `{ name, appId, launchId }`, and only the router role may report.
- The provider refuses a report for a name a live window or view already holds. Outside connections and iframes do not
  count: an outside process can present any name without occupying the runtime's namespace, and counting it would let
  it block launches.
- An entry records the entity type the router creates (`window`) and starts **pending**. It stops being pending when a
  matching window connects (again ignoring outsiders and iframes). A pending entry with no connection after 120 s
  *(tuning)* is dropped.
- A report never replaces an existing entry. An abort removes an entry only if its launch created it, and the router
  retries an abort three times, including when its own report timed out. The pending expiry is the backstop.
- An entry is forgotten only when the container says the window is gone (closed, destroyed or crashed). It is never
  forgotten on a liveness eviction, because a window that froze and recovered must keep its app id.

**Failure and lifecycle.**
- **The provider claims `platform-bus` as the first step of its boot**, before platform initialisation, which
  `Channel.create` does not need. It attaches its connection handler in the same step, because a provider with no
  handler yet admits everyone.
- If the name is taken (`Channel creation failed: channelName "platform-bus" is already in use.`), the provider **fails
  closed**: no hub, no in-process member, a security entry in its activity feed, an error log, and a "bus compromised"
  state in its UI. It does not retry and has no fallback. It still installs the FDC3 broker, so that channel name
  cannot be taken as well.
- On disconnect, the hub drops the connection's subscriptions and releases its claims. Bindings stay.
- A provider reload kills the hub. Every client sees the disconnection, and the bus's reconnect loop (with `wait: true`)
  finds the new hub. That is the same reload trap the native broker already had (section 19.3), now on the bus too.

**Costs.**
- One extra hop per message, into the provider window and back out, where the runtime used to fan out directly. It is
  unmeasured, so measure it before relying on the bus for anything high-rate.
- The provider window becomes the bus's single point of delivery, as it already was for native FDC3.

```text
admit(identity, payload):
    if payload is malformed or identity has no endpointId: refuse PROTOCOL_ERROR
    outside = identity.entityType == "external connection" or identity.runtimeUuid present
    if payload.key present:
        if not key.matches(payload.key): refuse UNAUTHORIZED          # a wrong key is never quietly ignored
        if outside: role = bridge
    if role unset and not outside and identity.entityType in {window, view} and identity.name present:
        if identity.uuid == router.uuid and identity.name == router.name: role = router
        else: appId = attestedAppId(identity)
    record member { endpointId, identity, role, appId, subs: {}, claims: {} }
    if appId: ledger.markConnected(identity.uuid, identity.name, identity.entityType)

onSub(member, topic):
    if topic is an inbox "platform/replies/<id>":
        if another live member holds <id>: refuse UNAUTHORIZED
        if <id> is bound to an identity key other than member's: refuse UNAUTHORIZED
        claim <id> for member; bind <id> to member's identity key if unbound
    elif not policy.maySubscribe(member, topic): refuse UNAUTHORIZED
    member.subs.add(topic)

onEnv(member, envelope):
    envelope = parse with the wire schema                             # drops any sender-written "attested"
    if envelope.source.instanceId not in member.claims: refuse UNAUTHORIZED
    if member.appId and envelope.source.appId != member.appId: refuse UNAUTHORIZED
    if not policy.maySend(member, envelope): refuse UNAUTHORIZED
    for each other member subscribed to envelope.topic:
        if policy.mayDeliver(other, envelope): dispatch(other, "env", { envelope, sender: record(member) })
        else: count withheld; log at most once per (other, topic) per minute

onDisconnect(member):
    drop member.subs; release member.claims                           # bindings persist (10 min, or unregister)
```

---

## 9. FDC3 inside the container

### 9.1 Native intent delivery

Under OpenFin in the container topology, an intent invocation is a real `fdc3.raiseIntent` on the container's own
fabric:

- **The platform provider is the interop broker.** Its page initialises the platform with an `interopOverride`
  broker whose `handleFiredIntent` targets the addressed app programmatically (`setIntentTarget`) and never shows a
  resolver; no target means fail fast. This is a prerequisite, not polish: a bare OpenFin platform's
  `handleFiredIntent` is unimplemented, so without the override every `raiseIntent` rejects.
- **The router raises natively when attached:** `fdc3.raiseIntent(intent, context, { appId })`, then
  `getResult()`, both raced against the remaining deadline so a slow app surfaces as a clean `TIMEOUT`. Faults and
  results are normalised through the platform error taxonomy at that seam.
- **A native listener never throws.** In the runtime used, a listener whose handler throws publishes `{ error: true }`
  on the result topic, `getResult()` rejects with `IntentHandlerRejected` and the handler's code and message are lost,
  and the broker marks that listener NOT READY, so later raises of the intent at that app park (below). So the client's
  native listener catches every fault, validation included, and returns it inside the result envelope as
  `{ type: "platform.nativeResult", fault: { code, message, … } }`; the router turns `fault` back into the platform
  error, so `HANDLER_ERROR` and `VALIDATION_FAILED` arrive with their messages. The member is `fault` and never
  `error`, because `getResult()` rejects any result with a truthy `error` before reading anything else. The
  provider's own proxy listener and the resource plane's stream listener follow the same rule and answer with no result
  rather than throw.
- **Apps are dual-wired.** When the client library attaches to the broker (`fin.Interop.connectSync(<platform uuid>)`
  and an FDC3 2.0 handle), each `handler`-carrying intent tool is also registered with `fdc3.addIntentListener`, with
  the identical validate-then-run body. An app's handler is reachable on both planes with no app code change; that is
  the reason the handler-on-spec registration API exists.
- **Attach is opportunistic.** The native fabric's absence is a normal mode, so the attach returns nothing rather than
  throwing and every consumer degrades to the bus plane; a failed native wire can never break registration or boot.
  But a native raise does **not** fall back to the bus per call: a half-attached container fails the call, as a
  `TIMEOUT` (see the addressing bullets below).
- **The raise goes through the broker; the result does not.** In the runtime used (44.146.101.5), the raise is sent to
  the broker, whose `handleFiredIntent` picks the target. The handling app's listener wrapper then publishes the
  handler's return value on a per-resolution IAB topic (`intentResolutionResultId`), and the raiser's `getResult()`
  subscribes to that topic. So an intent's answer travels app → raiser over IAB publish and subscribe, not through
  the provider window.
- **`raiseIntent` itself waits for the handler.** In the same runtime, for a target whose listener is ready, the
  override's `handleFiredIntent` awaits `setIntentTarget`, which awaits the delivery to the app, and that delivery
  completes only when the app's listener wrapper has run the handler and published its result. So the raiser's `IntentResolution` arrives after the handler
  has returned, and the handler's value also travels back to the provider as the delivery's reply, where it is
  discarded. A deadline on `getResult()` alone would not bound a slow handler; the router races one deadline over both
  calls.
- **Results must be context-shaped.** In that runtime, `getResult()` throws `NoResultReturned` for a result that is
  not an object, or that is neither a channel nor an object with a string `type`; a null result is void. So the
  app-side native listener wraps every handler result in a `{ type: "platform.nativeResult", value? }` envelope (or the
  `fault` arm above) and the router unwraps it at the raise seam. Neither apps nor the bridge see it.
- **Addressing:** in the runtime used, the broker's `setIntentTarget` finds the target by window name alone and ignores
  the uuid. Manifests set uuid equal to the app id and a classic app's primary window name equals its uuid, so
  `{ uuid: appId, name: appId }` reaches the app's primary window, and a window the router launches is reachable
  because its name is the app id (its uuid is the router's). Native targeting is by app only; an invocation's instance
  id has no native mapping (the bus plane honours it).
- **A raise at a listener that is not ready waits in the broker.** `setIntentTarget` never rejects. With no ready
  listener for that intent under that window name, it parks the intent, and delivers the last parked one when such a
  listener registers. So a raise at an app with no ready native listener (not attached, or mid-rebind) does not fail
  fast: the router's deadline answers `TIMEOUT`. To stop the parked intent running later, after the caller was told it
  timed out, the router stamps the invocation's absolute deadline on the raise's context as `"platform.deadline"`
  (epoch ms); the client's listener strips that member before validation and the handler, and if the deadline has
  passed it returns the `fault` arm with `TIMEOUT` without running the handler. Observed live: a raise parked past its
  deadline was delivered 4.3 s late and refused, and the handler did not run.
- **Raiser attribution:** the runtime delivered no `metadata.source.appId` to native listeners, so a native call's
  raiser is recorded as `native`. Attestation does not fix this: it attests bus senders, and this gap is inside the
  fabric's own delivery.
- Only `handler`-carrying specs are dual-wired. An app that wires its own decoupled listener is bus-only.

A call end to end, under OpenFin in the container topology:

```mermaid
sequenceDiagram
    autonumber
    participant H as AI host
    participant B as Bridge
    participant P as Platform provider (control plane and broker)
    participant R as Router window
    participant A as App
    H->>B: tools/call create-item { arguments, targetAppId? }
    Note over B: resolve, asking the user to pick if ambiguous<br/>validate against the chosen app's inputSchema<br/>ask launch consent if that app is closed
    B->>P: provider.ingress { invocation } on the bus, deadline T + 500 ms
    Note over P: shape check, ingress gate
    P->>R: router.route { invocation } on the bus, deadline max(T - 250, 500) ms
    R->>P: provider.query.handlers { intent }
    P-->>R: { handlers }
    R->>P: fdc3.raiseIntent(intent, context with its type and platform.deadline, { appId })
    Note over P: broker handleFiredIntent, then setIntentTarget(app)
    P->>A: intent delivered to the app's listener
    Note over A: validate, run the handler<br/>the form is pre-filled on screen
    A-->>R: result wrapped as platform.nativeResult, on the raise's IAB result topic
    A-->>P: the delivery completes, its value discarded
    P-->>R: IntentResolution: raiseIntent resolves only now
    Note over R: getResult(), unwrap, map faults to platform errors
    R-->>P: response on the bus
    P-->>B: response, forwarded verbatim
    Note over B: unwrap a result wrapper<br/>validate against the outputSchema
    B-->>H: tool result: text, structuredContent, resource links
```

Progress frames travel back the same way as the response (router, provider, bridge) before it, on every call, and
reach the client as `notifications/progress` when it sent a `progressToken`.

Pseudocode for the broker override installed by the provider:

```text
platform init with interopOverride = broker subclass:
    handleFiredIntent(intent, clientIdentity):
        target = intent.metadata.target or intent.target
        appId = target (if a string) or target.appId; agent = target.desktopAgent
        if agent is set and agent != containerAgentName: return raiseRemote(intent, appId, agent)   # section 11.9
        appId = appId or resolveIntentTarget(intent.name).appId   # reserved stream intents: owner from the registry
        if no appId: throw "no target on intent raise — routes programmatically only, no resolver"
        setIntentTarget(intent, { uuid: appId, name: appId })      # the runtime matches on name; parks if not ready
        return { source: { appId } }
    handleInfoForIntent / handleInfoForIntentsByContext:
        answer from registry.liveHandlersOf / liveIntentsForContextType, reading a top-level resultType and the
        context's type (section 9.3 says what the runtime actually passes), merged with the bridge's peers-only
        fan-out (section 11.9)
```

#### Pseudocode: the broker-reload defences

```text
probeInteropBroker(platformUuid):                                 # before fin.Platform.init
    if the IAB channel enumeration API is missing: return unknown
    try: channels = getAllChannels()
         return installed if any channel is named "interop-broker-" + platformUuid else absent
    catch: return unknown                                          # "could not look" is not "nothing there"
provider boot: if probe == installed: refuse to initialise, loudly (log, activity feed, banner)

watchInteropBroker(platformUuid) in every app and in the router:
    on IAB channel "connected" event for "interop-broker-" + platformUuid:
        attach a new native handle; emit rebound(newHandle)        # client rewires listeners and resource planes
                                                                   # router: rebindNative(newHandle)
    on its "disconnected" event: log that native delivery is down until it returns
```

### 9.2 Resource streams on PrivateChannels

- Each resource stream is a **reserved per-channel intent**, `platform.GetResourceStream:<channelId>`, with context
  type `platform.resource.request`. Intent names are free strings, so the suffix makes each stream intent unique and
  the provider's broker resolves its owner from the live registry with no new wire shape and no resolver.
- When the fabric is attached, `registerResource` also wires that intent. Each raise mints a **PrivateChannel**
  returned as the intent result (the only handover shape FDC3 gives one), and the channel's own events
  (`onAddContextListener`, `onUnsubscribe`, `onDisconnect`) drive the same `start`/stop contract the app already wrote.
- **The stream is the Desktop Agent's.** FDC3 defines a Desktop Agent as a component that "serves as a launcher
  and message router (broker)" for its apps (FDC3 2.2 API specification). In OpenFin the Desktop Agent is the
  interop broker that platform initialisation installs in the platform provider window, as an IAB channel provider
  named `interop-broker-<platform uuid>`. In the runtime used (44.146.101.5), `createPrivateChannel()` asks that
  broker to create the PrivateChannel's own channel provider, so the provider runs **in the platform provider
  window**, and the app and the router connect to it as clients. A broadcast is a dispatch to that provider, which
  checks the context, keeps it as the last context, and forwards it to every connected listener. So every datum on
  this plane travels app → platform provider window → router: the stream is interop brokered by the provider, on
  the same fabric that carries the intent calls. Only the handover's result skips the broker: the channel reaches the router
  as an intent result, which the app publishes on the raise's own IAB result topic (section 9.1). It also dies with the broker when the provider window reloads.
- **The router, not the provider's own code, is the native consumer.** A native resource bridge in the router window
  turns the bridge's MCP demand into PrivateChannel lifecycle and republishes the data onto the bus channel. The
  provider's registry, ingress and control plane never handle a datum, and the bridge's cache and notifications are
  untouched: the MCP side cannot tell the native plane exists.
- **Demand arbitration is exclusive.** Under the native plane the app reacts to the PrivateChannel events only and
  ignores the bus listener count (the router is itself a bus subscriber, so reacting to both would double-count). The
  app's producer publishes on the PrivateChannel only; the router's republish is the single bus copy per datum.
  (Publishing on both would double every update.)
- **Snapshots stay on the bus**, and there is no channel pooling: minted on 0→1, disconnected on →0.
- **Discovery heals restarts.** The router learns channel ids by watching registrations on `platform/control`, so a
  router that starts after an app registered knows nothing of it; a heartbeat from an unseen instance earns a
  `bridge.resync` and the app re-registers.
- A failed handover is retried with jittered backoff (1 s doubling to a 15 s cap) while the bridge's count stays above
  zero; the retry is cancelled on a count of zero, a disengage, a rebind or a stop. Until it succeeds a natively attached
  app's producer stays stopped (its resource host takes demand from the native plane only), so reads work through
  snapshots but no updates flow. Observed live: with channel creation broken, retries ran up to the cap, and once it
  was restored the stream started on the next retry without the subscriber re-subscribing. A fabric without
  `createPrivateChannel` keeps the app bus-only. An app whose attach succeeded while the router's failed stalls its
  producer rather than double-running it (the safe direction).

```text
app side, per resource (createNativeResourcePlane):
    if the fabric cannot create PrivateChannels: return none          # the resource stays bus-only
    intent = "platform.GetResourceStream:" + channelId
    live = set of PrivateChannels; listening = subset with a context listener
    addIntentListener(intent, () ->
        pc = createPrivateChannel()
        live.add(pc)
        pc.onAddContextListener(-> listening.add(pc); emit(|listening|))
        pc.onUnsubscribe(-> if listening.remove(pc): emit(|listening|))
        pc.onDisconnect(-> live.remove(pc); if listening.remove(pc): emit(|listening|))
        return pc)                                                       # handed back as the intent result
    demand.observe(onCount): emit = onCount; onCount(|listening|)        # seeds the resource host (section 7.5)
    broadcast(data): for pc in live: pc.broadcast({ type: platform.resource.data, channelId, data })
    rebind(newFabric): disconnect every pc; clear; report the lost demand; unsubscribe; re-wire on newFabric

router side (native resource bridge):
    watch platform/control:
        capabilities.register  -> remember the instance; watch each of its resource channels; unwatch dropped ones
        capabilities.unregister -> forget the instance; unwatch its channels
        heartbeat from an instance never seen -> publish bridge.resync for it (at most once per 10 s)   # restart healing
    watch(channelId): follow the bridge's channel.listeners count for that channel
    onCount(channelId, count):
        if an engage is in flight: mark dirty and return
        if count > 0 and the previous count was 0 and not engaged: engage(channelId)
        elif count == 0 and engaged: disengage
    engage(channelId):
        within 3 s: pc = raiseIntent("platform.GetResourceStream:" + channelId,
                                     { type: platform.resource.request, channelId }).getResult()
        if demand vanished meanwhile: pc.disconnect(); return
        pc.addContextListener(platform.resource.data, ctx -> publish channel.data(channelId, ctx.data) on the bus)
        on failure: log; retry after backoffDelay(attempt) (1 s doubling, 15 s cap) while count > 0
        finally: if marked dirty, re-evaluate engage or disengage against the latest count
    disengage: unsubscribe the data listener; pc.disconnect()
    rebindNative(newFabric): disengage everything; re-engage channels that were engaged and still have demand
```

A subscription over its lifetime, under OpenFin:

```mermaid
sequenceDiagram
    autonumber
    participant H as AI host
    participant B as Bridge (resource coordinator)
    participant R as Router window (native resource bridge)
    participant P as Platform provider window (broker)
    participant A as App (resource host)
    H->>B: subscriptions/listen { notifications: { resourceSubscriptions: [ app://items/recent ] } }
    Note over B: subscribe first: demand 0 to 1
    B-->>R: channel.listeners { count: 1 } on the bus
    B-->>H: notifications/subscriptions/acknowledged
    R->>P: fdc3.raiseIntent(platform.GetResourceStream:channelId), no target
    Note over P: owner of the channel from the registry<br/>then setIntentTarget(app)
    P->>A: intent delivered
    A->>P: createPrivateChannel(): the broker runs its provider
    A-->>R: { type: private, id } on the raise's IAB result topic
    R->>P: join the channel, addContextListener(platform.resource.data)
    P-->>A: onAddContextListener
    Note over A: start(publish): the producer runs
    loop every change on screen
        A->>P: broadcast platform.resource.data { data }
        P->>R: forwarded to the router's listener
        R-->>B: channel.data { channelId, data, publishedAt } on the bus
        Note over B: cache the latest value
        B-->>H: notifications/resources/updated { uri }
        H->>B: resources/read
        B->>A: channel.snapshot { channelId } on the bus, direct
        A-->>B: { data, asOf }
        B-->>H: contents
    end
    H-xB: closes the stream
    Note over B: demand 1 to 0
    B-->>R: channel.listeners { count: 0 } on the bus
    R->>P: unsubscribe, disconnect
    P-->>A: onUnsubscribe, onDisconnect
    Note over A: the producer stops
```

In a development browser there is no broker: the app watches `channel.listeners` itself and publishes `channel.data` on
the bus directly; the rest is the same.

**Where the data goes.** A PrivateChannel is private in FDC3's sense: only parties holding the channel can join it.
- That holds from the app, through the broker, to the router.
- The router then republishes every datum as `channel.data` on `platform/channels/<channelId>`. The channel id is
  public, because it is in the app's registration on `platform/control`, so privacy past the router depends on the bus.
- In the container, the bus hub delivers that topic **only to the platform roles and the channel's owner**, and
  accepts traffic on it only from them (sections 5.5 and 8.11, *not yet proven live*). A foreign app can neither read
  the stream, nor ask the owner for a snapshot, nor forge updates.
- The broker in the platform provider window sees every datum, by design, since it runs the channel's provider. So does
  the bridge, whose cache holds it. They are the trusted platform.
- Past the bridge, the data reaches any `/mcp` caller who reads the resource. With API keys on, that means a caller
  holding a valid key (section 14.1, *not yet proven live*); the key is not yet bound to the program using it.

### 9.3 Declared result types

- An intent binding's `resultType` is **declared, never derived** from an output schema or a tool name, which would
  invent a claim no app made.
- Result-typed discovery filters by **exact string equality**, as the FDC3 conformance tests do, with one exception:
  a request for `"channel"` matches any `channel<X>` declaration; a request for `"channel<X>"` does not match a bare
  `"channel"` declaration.
- **An app that declared nothing is unknown**, and unknown is not a match: excluded from result-typed discovery,
  discoverable otherwise.
- The rule is applied **per app**, not per merged tool, on both origins. On the container side the provider reads the
  result type where the runtime used puts it: `metadata.resultType` for `findIntent`, and a `{ context, metadata:
  { resultType } }` wrapper in place of the context for a result-typed `findIntentsByContext` (a plain context
  otherwise). It unwraps the wrapper, filters its own registry by the result type, and sends the bridge the real
  context and the result type. One difference stays on purpose: the provider lists only live handlers, where the
  bridge's discovery adds launchable apps, because a container raise cannot launch an app (the broker parks a raise at
  a closed app, section 9.1).

### 9.4 Results that are channels

An intent's result can be a channel. Because the binding names the app-hosted channel (`resultChannelId`), **the
platform, not the handler, mints the returned channel**: a per-raise private channel id over the app's channel. The
handler still runs, and its value is what an MCP call of the same tool receives (MCP has no channel primitive).

- Demand uses the resource plane's messages: the result-channel registry publishes the number of listening holders as
  the app channel's `channel.listeners` count, and each `channel.data` is repeated to each listening holder. That count
  is absolute and separate from the resource coordinator's, so a result channel's id must not also back a resource:
  each would overwrite the other's count. The bridge refuses such a tool per item. The app hosts a result channel
  exactly like a resource.
- Teardown is always an event: holder disconnect or unsubscribe, the holder's socket closing, the creating agent's
  socket closing, or the creating app instance going away (driven by registry state, so a missed notification cannot
  strand a channel). The state read is the creating instance's own registration, not which instance is visible for the
  app, so a second window opening does not close the first window's channels.
- Across agents (section 11.10), result channels are keyed by (creating agent, channel id), never the id alone.
- **A raise that has to launch its app learns the binding only afterwards.** A launch target has no registration when
  the raise is accepted, so the channel declaration cannot be read up front. Reading it then answers a launched app's
  `channel<X>` with its handler's plain value. The bridge reads the launched app's provider back after the dispatch:
  - by intent across every group that declares it, since the app may register the intent under its own tool name;
  - waiting up to 2 s for the registry to catch up, because the provider forwards a registration without waiting;
  - then naming the real instance and minting the channel for it.
  
  If the instance never appears, the answer names the app id and carries no channel, never a channel for an instance
  no lookup would find.

---

## 10. The MCP front door

### 10.1 Endpoint and SDK

- One endpoint, `/mcp`, streamable HTTP, on the bridge's Kestrel listener bound to `http://localhost:7346`.
  There is no stdio transport.
- Built on `ModelContextProtocol.AspNetCore` 2.3.0 plus `ModelContextProtocol.Extensions.Tasks` 2.3.0, with a
  **fully dynamic** server: tools, resources and templates are listed and called through handlers over the live
  registry, never attribute-discovered.
- **The surface is MCP 2026-07-28.** There is no `initialize` handshake and no session: a client finds the server
  with `server/discover`, and every request carries its own protocol version and client capabilities in `_meta`.
  The transport runs in the SDK's `StatefulForInitializeClients` mode, which "serves clients using the `2026-07-28`
  or later protocol revision statelessly"; that mode also accepts `initialize`-handshake clients of the earlier
  revision, which I do not cover here. No protocol version is pinned on the server. The SDK's `Stateless` mode
  serves per-request clients only and does not support unsolicited server-to-client messages or server-to-client
  requests (the SDK points to MRTR instead); the bridge has not been run in that mode, so whether the listen stream and the tasks extension
  behave the same there is unverified.
- **What the server declares** (in `server/discover`): server info `mcp-bridge`, version `0.1.0`; capabilities
  `tools { listChanged }`, `resources { subscribe, listChanged }`, `completions`, `logging`, and
  `extensions { "io.modelcontextprotocol/ui": {} }`, with the tasks extension added by the SDK's tasks support
  (section 10.7). `logging` is declared for the earlier revision's clients; the 2026-07-28 revision removed
  `logging/setLevel` (changelog). The server instructions tell an agent that tools and resources come from apps running
  in a container on this desktop and change as apps start and stop (list changes are sent), that intent-backed tools
  drive real UI a person is watching, so a result such as `PENDING_APPROVAL` means a person must approve in the app,
  and that resources can be subscribed to for live updates.

### 10.2 What the 2026-07-28 revision asks of the bridge

| Concern | What the bridge does |
|---|---|
| Client capabilities | Read per request from `_meta`, on the request-scoped server the SDK hands each handler; the schema says "Servers MUST NOT infer capabilities from prior requests". |
| `structuredContent` | Any JSON value: the revision loosened it "to allow any JSON value" (changelog), so an object, an array or a scalar result is sent as structured content beside its text block. |
| Tasks | A per-request extension, `io.modelcontextprotocol/tasks` (SEP-2663), declared in the request's `_meta` (section 10.7). |
| Change notifications | Only on a `subscriptions/listen` stream the client holds open, and only the kinds it was granted (section 10.5). |
| Asking the user | Multi round-trip requests: an `input_required` result and a retry carrying the answers (section 10.6). |
| Caching hints | `ttlMs` and `cacheScope` on every list and read result (SEP-2549, section 10.4). |
| Sampling, logging | Deprecated by SEP-2577 and not offered (section 10.9). |

### 10.3 Mapping isolation

- **The request handlers and one mapping component** (`McpSurfaceMap`) are where SDK types meet platform types. Each
  handler builds the SDK's result from what a catalog or the coordinator returns. The mapping component holds the
  conversions they share (annotations, icons, view metadata, structured content, cache hints) and the facts read from
  each request (whether it declares the tasks extension, whether the client renders views, the trace context in
  `_meta`).
- The other parts of the server library that meet the SDK each convert for one seam or event: the elicitation gate (the
  interaction gate), the task-store adapter (the task store), the progress relay, the listen streams and the notifier
  (section 3.4).
- Everything below the server library (the catalogs, the resolver, the dispatchers, the coordinator) knows nothing of
  the SDK's types, so an SDK upgrade touches one library.

### 10.4 Tools

- `tools/list` is the registry, sorted once with ordinal comparison (the 2026-07-28 text: servers "SHOULD return
  tools from `tools/list` in a deterministic order to enable client-side caching").
- Merged tools carry the `targetAppId` enum, and the description lists each candidate as
  `<appId> (<title>, running)` or `<appId> (<title>, not running — will be launched on demand)`. Annotations and icons
  map straight through, a merged tool combining every provider's icons and then each launchable candidate's directory
  icons, de-duplicated.
- `server/discover` is cacheable too, and carries the SDK's defaults, `ttlMs: 0` and `cacheScope` `private`, because the
  bridge sets neither.
- Every other cacheable result (`tools/list`, `resources/list`, `resources/templates/list`, `resources/read`) carries
  `ttlMs: 0`, because the surface is a live projection of open windows (the text: a zero value "SHOULD be considered
  immediately stale"), with `cacheScope` `private` for reads and `public` for the lists while every caller gets the same
  list. `tools/list` turns `private` while any live tool has a view link or a declared visibility, and `resources/list`
  while any view is live, because those lists then differ per client (section 10.12). The revision requires the fields
  (SEP-2549).
- **The list is per client.** A client that renders MCP Apps views gets each tool's `_meta.ui` and the app-only tools;
  any other client gets plain tools without them (section 10.12).
- `listChanged` is advertised for tools and resources, and the bridge's own listen handler (section 10.5) delivers it.
  A client told there is no list-change support never opens a stream, so check what a client is actually told.

**Calling** runs the pipeline of section 6.1 and maps the outcome:

| Outcome | MCP result |
|---|---|
| Success | A text block with the result's JSON, then one `resource_link` per link; `structuredContent` carrying the result whatever its JSON type; `isError: false`. |
| Resolution failure (unknown tool, ambiguous, target not found, invalid arguments) | `isError: true`, written for an agent deciding what to do next: the tool, the candidates it could target, the schema complaint quoted. |
| Output-schema violation | `isError: true`: the app answered but broke its contract; logged as a provider defect. |
| `TIMEOUT` | `isError: true`: the app did not answer within N seconds; it may be busy or awaiting user input. |
| `DISCONNECTED` | `isError: true`: the platform bus is disconnected; try again shortly. |
| Other platform errors | `isError: true` with `code: message`. |
| A declined pick or launch | `isError: true`, worded as in 10.6. |
| A pick or consent answer that is not an `accept` carrying the expected field | Read as a decline: `isError: true`, worded as in 10.6. |

Every non-answer is `isError`; the error text is the agent's only guidance.

### 10.5 Resources and subscriptions

- `resources/list` and `resources/read` (snapshot-first, cache as fallback). A client that renders views also finds the
  live `ui://` views in `resources/list`; a read of a view URI is served for any client (section 10.12).
- **A read is resolved in a fixed order:** a view URI first, then a URI matching a resource template, then a
  channel-backed resource. A failed read is a JSON-RPC error whose message is `CODE: message` (for example
  `NO_HANDLER: …`), not a tool-style `isError` result. A URI no live app serves (`NO_HANDLER`, whether
  nobody provides it or its provider is offline) is the revision's "does not exist" case: "If the requested resource does
  not exist, servers **MUST** return a JSON-RPC error with code `-32602` (Invalid Params). Servers **SHOULD** return
  `-32603` for internal errors." The bridge throws the SDK's protocol exception with `-32602` for it, and every other
  read failure is `-32603`.
- **Subscribing** is `subscriptions/listen`, which "opens a long-lived notification stream from the server to the
  client … It replaces the former `resources/subscribe` RPC and the HTTP GET endpoint"; the client names
  `toolsListChanged`, `promptsListChanged`, `resourcesListChanged` and `resourceSubscriptions` URIs, and "The server
  **MUST NOT** send notification types the client has not explicitly requested."

**The bridge owns the listen stream.** It installs its own handler through the SDK's full-replacement hook ("the
handler is solely responsible for the entire lifetime of the stream"), because the SDK's built-in handler does not
implement resource subscriptions (from my reading of the SDK 2.3.0 source; the SDK's documentation does
not say). The handler:

1. **Grants only what there is a source for:** tool and resource list changes when asked; each requested URI a live app
   provides; never prompts. An unknown URI is omitted from the acknowledgement rather than failing the request ("The
   `notifications` field in the acknowledgment reflects the subset the server agreed to honor").
2. **Acknowledges first:** `notifications/subscriptions/acknowledged`, with the subscription id in `_meta` under
   `io.modelcontextprotocol/subscriptionId`, before anything else; every later send awaits a gate that opens on the
   acknowledgement, so an update racing the handler queues instead of overtaking it.
3. **Tags every frame** with the id, which is the listen request's JSON-RPC id and so is unique only per client; the
   internal subscriber key is a fresh id per stream (two clients may both use `1`).
4. **Releases demand however the stream ends:** a client's close arrives as cancellation; a vanished stream is the normal
   end of a subscription, never an error.
5. **On shutdown, answers the listen request** with an empty result carrying the tag ("it **SHOULD** respond to the
   original `subscriptions/listen` request with an empty result before closing the stream").

**One demand count.** The resource coordinator keys subscribers by an opaque subscriber key, one per stream, and knows
nothing of MCP. Two streams on one URI are two listeners: the app sees 1, 2 and back down. A key with no live stream is a
subscriber that left between lookup and send: skipped, never an error. `/readyz` reports `mcpListenStreams`; a client
that only calls tools holds no stream.

Pseudocode for the listen handler and the notifier:

```text
onSubscriptionsListen(request, ct):                               # replaces the SDK's handler entirely
    requested = request.params.notifications
    key = "listen:" + newGuid()                                   # never the JSON-RPC id: unique only per client
    granted = { toolsListChanged: true if requested,
                resourcesListChanged: true if requested }         # prompts: never granted
    stream = { key, id = request.jsonRpcId, server = request.server, granted, acknowledged = new latch }
    streams.add(stream)
    try:
        honoured = []
        for uri in requested.resourceSubscriptions:
            try coordinator.subscribe(uri, key); honoured.add(uri)
            catch platform error: log and omit it                  # unknown URI: left out of the grant
        if honoured not empty: granted.resourceSubscriptions = honoured
        send notifications/subscriptions/acknowledged
             { notifications: granted, _meta: { io.modelcontextprotocol/subscriptionId: stream.id } }
        stream.acknowledged.open()
        wait until the client closes the stream (ct cancelled) or the host begins stopping
    finally:
        streams.remove(key); coordinator.dropSubscriber(key); stream.acknowledged.cancel()
    return empty result { _meta: { io.modelcontextprotocol/subscriptionId: stream.id } }   # the clean close

sendOnStream(stream, method, params):
    await stream.acknowledged                                      # nothing overtakes the acknowledgement
    send notification method with params._meta[subscriptionId] = stream.id

notifier:
    on registry Changed (raised on a structurally different registration, an unregistration or an eviction)
    and on launch-directory changes (tools only):
        for each listen stream: send only the kinds in stream.granted
    on coordinator ResourceUpdated(uri):
        for key in coordinator.subscribersFor(uri):
            if a live stream has that key: sendOnStream(stream, notifications/resources/updated, { uri })
            else: skip it                                          # it left between lookup and send
    a send to a dead or stalled stream is fire-and-forget: logged, never queued
```

### 10.6 Elicitation: ambiguity and launch consent

- **Ambiguity:** several apps can answer and none was named. Interactive: a pick dialog. Otherwise: fail fast with the
  candidates and the `targetAppId` retry.
- **Launch:** the target is launchable but not running. Interactive: consent first. Otherwise: launch.
- **Capability-gated**, per call: ask only if the request's `_meta` client capabilities declare `elicitation`. Clients
  without it get the fail-fast candidate list and the automatic launch.
- **When:** the pick before the arguments are validated (they are validated against the chosen app's schema), launch
  consent after; the invocation deadline starts after the last answer, so human think time is excluded.
- **Multi round-trip requests (MRTR, SEP-2322).** The handler never waits for a human: it raises a neutral
  "interaction required" exception, which the call handler converts to the SDK's input-required result
  (`resultType: "input_required"` with the request in `inputRequests`); the client retries the same call with
  `inputResponses`, and the handler runs again with the answers.
- **The seam** is the interaction gate in the neutral core (*pick one of these*, *confirm this*; answers picked or
  confirmed, declined, or unsupported). "Unsupported" is a result, not an exception, so the no-capability path costs one
  check and no traffic.
- **The prompt** is a SEP-1330 titled single-select, `oneOf` of `{ const, title }`, with titles such as
  "items-app (running)" and "items-app-b (not running — will be launched)".
- **`requestState` carries earlier answers.** A retry carries only the round it answers, so without carried state a
  pick followed by a launch consent would ask for the pick again on the third round, until the SDK's ten-round limit.
  Every answer so far is therefore emitted as plain-JSON `requestState` (the text: "Servers are free to encode the state
  in any format"; integrity protection may be omitted "only when tampering can cause nothing worse than request
  failure"). The picked id is never trusted from state: it is re-resolved against live candidates exactly like
  `targetAppId`.
- **A refusal is never reported as the person's decision.** The protocol has accept, decline and cancel, and no "could
  not ask"; a client that declares the capability but renders nothing can only refuse. Messages say the choice "was
  declined", that this may mean the client could not ask, and always give a route that needs no human (the candidates
  and the `targetAppId` retry; for a launch, open the app or target a running one).
- Pseudocode for the gate, built per call:

```text
gate(request):
    answers = {}
    if request.params.requestState: answers += parse(requestState)    # earlier rounds; malformed state is ignored
    for (key, response) in request.params.inputResponses: answers[key] = response.raw   # this round
    canAsk = server supports MRTR and request._meta client capabilities declare elicitation

pickCandidate(prompt, candidates):
    if answers has "pick":
        r = answers["pick"] as an elicitation result
        if r.action == "accept" and r.content.target is a non-empty string: return Picked(r.content.target)
        return Declined
    if not canAsk: return Unsupported
    throw InteractionRequired(key = "pick", prompt, candidates)

confirm(prompt):
    if answers has "confirm": return Confirmed if answers["confirm"].action == "accept" else Declined
    if not canAsk: return Unsupported
    throw InteractionRequired(key = "confirm", prompt)

toInputRequired(required):                                         # in the one frame that may name SDK types
    return the SDK's input-required result:
        inputRequests = { required.key: elicitation {
            message = prompt,
            requestedSchema = candidates ? { properties: { target: titled single-select "App",
                                             oneOf = [ { const: id, title: label } … ] }, required: [target] }
                                         : empty schema } }
        requestState = serialize(answers)                          # carries every answer so far

tools/call handler:
    try: outcome = callTool(..., gate, ...)
    catch InteractionRequired e: throw gate.toInputRequired(e)     # the SDK returns input_required
```

- **Tasks plus elicitation:** the SDK (2.3.0) does not compose the two. A task-augmented call that would need a pick
  or a launch consent gets a task handle that fails at once (`-32600` as observed on SDK 2.2.0; the message "MRTR and tasks cannot be
  composed via [McpServerTool] yet" is in the 2.3.0 assembly too)
  before any app is raised. In the container topology a merged tool with two candidates is always ambiguous, so a tasked
  call must name `targetAppId`. I pinned the refusal in a test so that the day the SDK lifts it shows up as a red build.

### 10.7 Tasks: approval as a durable task

- **Per-request opt-in is the only switch:** the client declares `extensions["io.modelcontextprotocol/tasks"]` in the
  request's `_meta` client capabilities. Declared: every tool call runs as a task, because the SDK's default
  execution-mode selector treats every tool as task-capable and the bridge sets none. A deferred write holds its task
  open on the deferral (section 6.6); any other outcome, an error or a refusal included, becomes the task's result at
  once. Not declared: the immediate value returns synchronously. The extension lets a server choose per request; the
  prototype's choice is every call from a declaring client and none from any other, because the opt-in is the only signal
  that the caller can poll rather than needing an answer now.
- **The SDK owns the lifecycle.** `WithTasks(store)` installs the extension as a call-tool filter that augments even the
  fully dynamic call handler: it creates the task, returns the handle, runs the call in the background under a
  cancellation token that `tasks/cancel` trips, settles the store, and serves `tasks/get`, `tasks/update` and
  `tasks/cancel` (the extension has no `tasks/result` or `tasks/list`).
- **Those three must not demand an `Mcp-Name` header.** The transport page requires it only for "`tools/call`,
  `resources/read`, `prompts/get` requests", and the tasks extension page defines none. The SDK's extension registers
  its three methods with a `taskId` routing parameter, which makes its HTTP layer refuse them with `-32020` unless the
  header is sent. Its own client sends one, so tests that use only the SDK never notice. The bridge replaces those
  handlers, after the extension has configured them, with copies that have no routing parameter; `Mcp-Method` is still
  checked. I found it only by driving tasks with raw requests in the real container.
- **A store seam:** the neutral task store in the MCP core, fronted by an adapter in the server library, the only place
  SDK task types appear. The handle carries `ttlMs` (the retention window, 300 000) and `pollIntervalMs` (1 000).
- **Two clocks:** the approval wait (300 000) is linked to the task's cancellation, so `tasks/cancel` gives
  `cancelled`. A lapsed window gives an ordinary `isError: true` tool result, which the SDK reports as a `completed`
  task (its completed result "includes tool calls that returned results with `isError: true`"; `failed` is for a
  JSON-RPC error).
- The terminal result passes the same output validation as a synchronous one.

### 10.8 Templates and completions

`resources/templates/list`, expansion reads and `completion/complete` (section 7.3). Completion answers only
resource-template references; any other reference gets an empty completion. The 100-value completion cap is a constant, reported on `/readyz` as spec-fixed so nobody
tries to tune it.

### 10.9 Sampling and logging: not offered

The 2026-07-28 revision deprecates both features (SEP-2577), and the bridge offers neither: no sampling requests to the
client, no `logging/setLevel`, no per-request log level.

**This costs a 2026-07-28 user one workflow: an app asking the connected agent's model for a completion**, for example a
button in an app that asks for a summary. Every other workflow the system exposes (tools, resources, templates, views,
the pick between apps, launch consent, approval of writes, change notification and progress) reaches a 2026-07-28
client, some by a different mechanism and approval with more (a held-open task). The revision leaves no way to keep
this one for a flow the app starts. It says "Servers **MUST** send server-to-client requests (such as `roots/list`,
`sampling/createMessage`, or `elicitation/create`) using the MRTR pattern. The previous pattern of server-initiated
requests is no longer supported", so a server can ask only inside a request the client made, and a button pressed in an
app is not one. Its sampling notice says "New implementations **SHOULD NOT** adopt it; existing implementations
**SHOULD** migrate to integrating directly with LLM provider APIs": an app that needs a model calls one itself. Asking
for a completion inside a client's own tool call, as an MRTR input request, is allowed by the revision (though deprecated)
and not built.

For logging, the revision's advice is "New implementations
**SHOULD NOT** adopt it; existing implementations **SHOULD** migrate to logging to `stderr` for stdio transports, or to
OpenTelemetry for structured observability", and the bridge publishes registration and invocation lifecycle as
metrics and spans instead (section 12). The revision's per-request log level (`io.modelcontextprotocol/logLevel` in
`_meta`) is not built.

### 10.10 Progress

`invocation.progress` maps to `notifications/progress` on the call's response stream when the request's `_meta` carries
a `progressToken`, throttled to 100 ms; frames inside the window are dropped, never queued. Request-scoped notifications
"continue to flow on the response stream of the request they relate to, not the `subscriptions/listen` stream" (the
2026-07-28 changelog). No assembled-host test pins progress for a 2026-07-28 request.

### 10.11 Trace context from the client

SEP-414 reserves the `_meta` keys `traceparent`, `tracestate` and `baggage`. A call's `traceparent` is read from `_meta`
and parents the bridge's tool-call span, through the same parser as the envelope field; a malformed value is treated as
absent. `baggage` is not read (nothing consumes it).

### 10.12 Views (MCP Apps)

An app can give its tools a renderable HTML presentation that an MCP Apps host shows in a sandboxed frame. The extension,
`io.modelcontextprotocol/ui`, declares a UI as an ordinary resource: the "URI MUST start with `ui://` scheme", the
"`mimeType` MUST be `text/html;profile=mcp-app`", a tool points at it through `_meta.ui.resourceUri`, and the "Host MUST
use `resources/read`" to fetch it.

- **The view is neutral; its address is MCP's.** The registration wire carries what any front end that renders UI would
  need: a name, a title and description, the topic the document is read from, a read deadline, a content policy (CSP
  origins by directive), the browser permissions asked for, and a border preference (section 5.2). The `ui://` URI,
  `_meta.ui` and the profile mime type are added in the MCP projection. A tool names its view with `view` and states who
  may call it with `visibility`; the two are independent, because an app-only tool is typically a button inside some view
  and has no presentation of its own.
- **Addressing:** `ui://mcp-bridge/<appId>/<viewName>`, the app id percent-escaped as a path segment. It is kept out of the
  authority on purpose: a standard URI parser lowercases an authority and rejects an escaped one, so a host could read a
  different URI from the one listed. The view name needs no escaping, because it obeys the tool-name rule.
- **A read is an invocation.** A `resources/read` of a view URI dispatches a request to the view's read topic with
  `{ name }`, through the ordinary dispatcher, so it works unchanged in both topologies and the bridge never holds app
  content. The app answers `{ html }`; the extension requires one complete HTML5 document there, but the bridge checks
  only that `html` is a string, and fails the read with `HANDLER_ERROR` when it is not, rather than give a host
  something that would render blank. Deadline: the view's `timeoutMs`, otherwise
  the snapshot timeout (3 s).
- **Whether a client renders views is decided per request.** It does when its capabilities carry
  `extensions["io.modelcontextprotocol/ui"]` with a `mimeTypes` list that includes the profile, the extension's own server
  check transliterated. The capabilities are read from the request's own `_meta`, on the request-scoped server. Settings that are not an object with that list read as "does not
  render", never as an error that would fail every list and call the client makes.
- **The server advertises the extension** as `extensions: { "io.modelcontextprotocol/ui": {} }` ("an empty
  object indicates no settings").
- **A client that renders views** gets each tool's `_meta.ui` (`resourceUri`, `visibility`), app-only tools included,
  because its host keeps them from the model ("Host MUST NOT include tools in the agent's tool list when their visibility
  does not include `"model"`"). It also finds the views in `resources/list`, each with `_meta.ui` (`csp`, `permissions`,
  `prefersBorder`), the same object the read content carries. Absent members are omitted, never written empty: an omitted
  `csp` obliges the host to apply the extension's restrictive default.
- **Any other client** gets plain tools without app-only ones ("If host does not support MCP Apps, tool behaves as standard
  tool", and an app-only tool has no text form), and no views in `resources/list` ("Servers MAY omit UI-only resources").
  It is refused a call to an app-only tool, judged twice: before resolution, when no live provider lets the model call it,
  so no ambiguity is ever put about a tool the caller was not shown; and after resolution, against the provider that would
  answer, because a merged tool can mix visibilities.
- **Reads are not gated on the capability.** A `ui://` URI is learned only from a listing or a tool link, and the document
  is harmless to a client that cannot render it.
- **A view is never privileged.** A call relayed from a view passes the same input-schema gate as any other call.
- **Lists that depend on the caller go out `private`** (section 10.4), so a shared cache never hands an iframe-only action
  to a model.
- **`_meta.ui` is written by hand from the vendored specification types,** not with the SDK's Apps package. That package
  serialises the CSP base-URI list as `baseUris` and permissions as `allow: string[]` (checked in
  2.2.0; recorded unchanged in 2.3.0), where the extension says `baseUriDomains` and an object of empty objects (`{ "camera": {} }`), so a host built on
  the reference SDK would silently drop both. The package is not referenced. Only the nested `_meta.ui` form is written;
  the extension deprecates the flat `_meta["ui/resourceUri"]`.
- **"App" visibility is per server, and the bridge is one server.** The extension scopes it to "the same server connection
  only", and every app shares the bridge, so one app's view may call another app's app-only tool, and nothing on the call
  says which frame sent it. An app that must accept only its own view's calls checks in its handler.
- **A merged tool presents through its primary's view**, as it already advertises the primary's schema and annotations.
- **The FDC3 front door ignores views and visibility:** an app-only tool is still raisable as an intent by a Desktop Agent.
  Visibility is a statement about MCP hosts and their models, and a Desktop Agent is neither.
- **Status:** every behaviour above is covered by the assembled-host suite. I never saw it on a rendering host,
  and no app in the prototype declares a view.

### 10.13 What real clients did

Client support for optional features varies and changes. Observed against the bridge, with the client version each
observation was made on:

| Client | Observed |
|---|---|
| A commercial desktop AI agent app (version noted at the time) | Called `server/discover` first, negotiated 2026-07-28 and was served statelessly. Opened a listen stream immediately on connect and reopened it by itself after a bridge restart. Asked for list changes only, never a resource URI, so it re-read resources rather than subscribing. Did not declare the tasks extension, so writes returned `PENDING_APPROVAL` synchronously. Refused every elicitation within milliseconds without rendering it; the vendor's public issue tracker attributes this to the desktop app not implementing elicitation and says another form of the same product does (I have not checked that first-hand). |
| C# MCP client SDK (2.2.0) | Drove a task end to end. Has no API for the listen stream (re-checked at 2.3.0). |
| TypeScript MCP client SDK (2.0.0) | No runtime for the tasks extension (a task-shaped result throws an unsupported-result-type error), so test drivers speak the tasks wire with raw requests. Its auto-fulfilment answered MRTR elicitation with no glue. At 2.4.0 only a handshake and a tool call were re-run. |

One transport detail found the same way: the C# SDK 2.2.0 server refused a raw `tasks/get` poll without an `Mcp-Name`
header, although the transport page lists it only for "`tools/call`, `resources/read`, `prompts/get` requests" (not
re-checked at 2.3.0). I kept what a client was observed to do, with version and date, separate from what the bridge
offers.

---

## 11. The FDC3 bridging front door

A second front door on the same registry lets other FDC3 Desktop Agents (other containers, other vendors'
desktops, or an adapter that gives AI hosts generic FDC3 verbs) discover and raise intents against container apps,
and lets container apps reach theirs. It speaks FDC3 **Desktop Agent Bridging**, which the specification publishes as
experimental and exempt from FDC3's versioning and deprecation policies, so every specification-shaped type and the
frame codec live in the FDC3 core and a wire migration stays a leaf change.

### 11.1 Endpoint

- `/fdc3`, a WebSocket on the bridge's existing loopback listener, mapped only when `Fdc3:Enabled`.
- A non-WebSocket request gets 400; a disabled surface is not mapped at all (404 rather than a rude answer).
- `POST /fdc3/validate` takes one bridging frame and returns the vendored schema's verdict (`valid`, the schema it was
  held to, detail), with a direction parameter for frames a client parses. 400 is only for a body that is not one JSON
  object or an unknown direction, never for a frame that merely fails its schema.

### 11.2 Identity and admission

- **The bridge assigns identity; an agent only proposes it.** The handshake carries a requested name; the bridge
  answers with the assigned name in `connectedAgentsUpdate` and stamps `meta.source.desktopAgent` on everything it
  forwards. Two agents never share a name: `Fdc3:DuplicateNamePolicy` derives one (`acme` → `acme-2`) or refuses.
  The requested name is sanitised first: characters other than ASCII letters, digits, `-`, `_` and `.` become `-`,
  leading and trailing `-` are trimmed, the name is capped at 64 characters, and an empty result becomes `agent`.
  Derivation tries `-2` up to `-99` and then refuses, and the container's own agent name is reserved. So an agent can be
  assigned a name other than the one it asked for.
  The container itself is an agent named by `Fdc3:ContainerAgentName`.
- **Remote apps are never registered** in the capability registry. Bridging has no listener-declaration message, so a
  remote agent never declares its apps; registering them would be a non-standard extension and would leak remote apps
  onto the MCP surface. Remote apps are discovered by asking.
- **Authentication** sits behind an authenticator seam whose default accepts every agent (`Fdc3:AuthRequired=false`).
  With `AuthRequired=true` and no verifier composed in, the surface **fails closed**: sockets are accepted,
  `authRequired` is advertised, every handshake is refused, and `/readyz` answers 503 `surface not ready` (section
  12.5). An authentication failure is queued as `authenticationFailed` before the close, and never distinguishes
  "unknown key" from "bad signature" (a precise failure on a loopback socket is a free oracle).
- **Origin allowlist.** A browser-hosted agent can reach `ws://localhost` from an `https` page without a mixed-content
  block (measured), and WebSocket handshakes are not subject to CORS, so any page could otherwise join.
  `Fdc3:AllowedOrigins` is checked **before the upgrade** and a refusal is a readable 403 plus a warning naming the
  origin. An absent `Origin` admits (native agents send none), which makes this scoping, not authentication. An empty
  list, the default, admits no browser origin, so a page must be listed to join. `/mcp` applies the same rule with
  `Bridge:McpAllowedOrigins`, because the MCP transport requires it: "Servers **MUST** validate the `Origin` header
  on all incoming connections to prevent DNS rebinding attacks", and "If the `Origin` header is present and invalid, servers
  **MUST** respond with HTTP 403 Forbidden." Listing an origin there is necessary, not sufficient, for a browser page:
  the bridge sends no CORS headers, so an ordinary browser's preflight fails and the call never reaches `/mcp`. There is no wildcard syntax. It deliberately does not use the framework's own WebSocket origin option, which is listener-wide and
  would also apply to the development hub on `/bus`.

### 11.3 Connection state machine and limits

States: `Connecting → Authenticating → Active ⇄ Degraded → Draining → Closed`, with `Rejected` reachable only before
`Active`.

| Mechanism | Default | Rule |
|---|---|---|
| Handshake timeout | 10 000 ms | |
| Agent silence TTL | 60 000 ms | Silence demotes to `Degraded`. |
| Outbound queue per session | 256 frames | Bounded. A refused enqueue demotes the session, in the send primitive itself rather than in each caller. |
| Degraded grace | 30 000 ms | The sweep (every 5 000 ms) is the single closer; nothing closes out of band on a second refusal; a session whose queue drained recovers. |
| Frame ceiling | 1 MiB | Accumulated bytes checked mid-message, so a never-terminated message cannot grow; an oversized frame closes only its own socket. |
| Peer request deadline | 1 500 ms | The specification's own figure for a bridge waiting on an agent ("a recommended maximum timeout of 1500ms SHOULD be used"), and inside the 3 000 ms it recommends a client wait, so a peer's silence is spent by the bridge, not inherited by the asker. |
| Forwarded raise deadline | 60 000 ms | Longer than discovery because a raise's result can wait on a human; a dropped target socket fails it sooner. |
| In-flight requests per agent | 64 | Taken at the entry to an intent request, released through a lease in a `finally` on every path. |
| Requests per second per agent | 200 | Fixed window (up to 2× across a boundary). |
| Maximum remote hops | 4 | On the platform's own bus message, never on a bridging frame. |
| Drain on shutdown | 2 000 ms | Every agent drained concurrently and closed with a normal-closure code and a stated reason. |

- Each socket has its own receive loop; slow work runs in the background with frame contents copied out first.
- Quotas belong to the **connection**, not the agent name, so a reconnect cannot reset an allowance and a healthy
  agent never inherits a dead session's holdings. They bound one agent's share of dispatch, and deliberately do not
  apply to frames an agent sends in reply to a bridge-initiated request (throttling those would turn healthy peers into
  error sources).
- A quota refusal is answered `ResolveError.ResolverUnavailable`, the only member meaning "not currently able"; the
  reason goes to the log and to a rejected-requests metric.
- Close reasons map to RFC 6455 statuses (a frame too large 1009, a protocol error 1002, an authorisation refusal 1008,
  an unresponsive agent 1001, otherwise 1000) and are truncated to 120 UTF-8 bytes without splitting a surrogate pair.
- Two protocol violations close the socket as a protocol error: a frame that is not one JSON object with `type`,
  `payload` and `meta`, and any frame other than `handshake` before the handshake.

### 11.4 Routing

- A request routes by `meta.destination` first, falling back to `payload.app`. A destination naming the container's own
  agent means the registry and no peer; an unconnected destination is refused (`DesktopAgentNotFound`), never widened
  to a fan-out.
- **`findIntent` fans out** to the container's catalog and every connected agent in parallel, each within the peer
  deadline, collating with the specification's `meta.sources` and `meta.errorSources` (and positionally paired
  `meta.errorDetails`). A slow peer becomes an error source, never a stall.
- **Discovery with nothing found.** `findIntent` answers `NoAppsFound` only when there are no apps and no peer failed;
  with only failing peers it answers an empty success carrying `errorSources`. `findIntentsByContext` follows the same rule,
  as the API asks: `NoAppsFound` "should be used" when no intents with associated apps are found.
- **Raises are two-phase.** `IntentResolution.source.instanceId` must be set, so for a running provider phase 1
  (`raiseIntentResponse`) answers early and phase 2 carries the result; a launch target's resolution rides its
  completed result. A raise always arrives pre-targeted; the bridge never resolves ambiguity.
- **Request/response exchanges not implemented still answer.** `open`, `findInstances` and `getAppMetadata` answer
  `ResolverUnavailable` (each is a second route to something an intent workflow already has); silence would cost the
  caller its whole timeout. `broadcast`, which the specification defines without a response, is
  dropped. The PrivateChannel event messages are handled for a known result channel (section 11.10) and ignored
  otherwise.
- **One id, one answer.** A repeated agent-supplied `requestUuid` is not dispatched while the first is in flight; a
  repeat after resolution is a fresh request, matching where the specification ends the obligation ("MUST retain a
  record of `requestUuid` fields for request message, until the request is fully resolved").

### 11.5 Errors

- The error vocabulary is a **type**: values obtainable only by a membership check against the specification's
  generated union. A free string field invites prose, which an agent that validates frames rejects.
- Resolution failures map to `ResolveError`, result failures to `ResultError`, bridge-level failures to the bridging
  errors (for example a peer that never answers is named in `errorSources` with `ResponseToBridgeTimedOut`; a peer that
  dies mid-raise fails the caller at once with `AgentDisconnected`; a target's malformed answer becomes
  `MalformedMessage` with the responder as the error source rather than being relayed).
- Human explanations go to the log, and on the platform's own bus to a separate detail field.
- **Platform outcomes map to FDC3 errors in one place.** A failed resolution, or a dispatch failure before the target
  answered, is a resolution-phase error on `raiseIntentResponse`; a failure after the target answered is a result-phase
  error:

| Platform outcome | FDC3 error |
|---|---|
| Resolution: not found | `NoAppsFound` |
| Resolution: target not found | `TargetAppUnavailable` |
| Resolution: arguments invalid, or `VALIDATION_FAILED` | `MalformedContext` |
| Resolution: ambiguous | `ResolverUnavailable` |
| `HANDLER_ERROR` | `IntentHandlerRejected` |
| `TIMEOUT` | `NoResultReturned` after resolution, otherwise `IntentDeliveryFailed` |
| `DISCONNECTED` | `NoResultReturned` after resolution, otherwise `TargetInstanceUnavailable` |
| `NO_HANDLER`, `UNAUTHORIZED`, anything else | `IntentDeliveryFailed` |

### 11.6 Schemas

- **Everything emitted is validated against the vendored bridging schema** for its type in tests, and every inbound
  frame is checked at runtime according to `Fdc3:InboundSchemaCheck`: not at all under `off`; reported off the receive
  loop under `warn` (default); and under `refuse`, a violating request that has a `requestUuid` is answered
  `MalformedMessage` on its response type, a violating frame before the handshake closes the socket, and a violating
  response is still routed to whoever awaits it. Forwarded requests keep the originating app in `meta.source`, augmented with the `desktopAgent` stamp
  (never replaced by it), and carry the `meta.destination` their schema requires.
- One schema registry serves every vendored schema set, private and refusing network fetches. Three draft-07
  constructs a 2020-12 evaluator cannot honour are rewritten in one place, with their reasons.
- Both catalogs are constructed eagerly, so absent vendored schemas fail the host at startup rather than per frame.

### 11.7 Context validation

- Raised contexts are validated against the **standard FDC3 context schemas**, shipped with the software from the
  vendored specification. The validator refuses to start without them and never fetches from the network, even though
  their `$id`s are live URLs.
- **Leniently, as the standard requires:** the base context allows additional properties; derived types define a
  minimum set of fields; an unknown `type` degrades to the base schema; a namespaced custom type is legitimate.
- **Two gates, in order:** the standard-context check (a fact about the context, the same for every candidate), then
  the target app's `inputSchema` (a fact about the app). FDC3 gives both the error `MalformedContext`; the detail and
  the log distinguish them.
- Results are gated by neither the standard schemas nor the app's `outputSchema` on this front door: a JSON object
  the handler returned is delivered as the context result as it stands, anything else as void (the MCP front door is
  where `outputSchema` is enforced). Result wrappers pass through as they stand: a handler that returns
  `toolResult(…)` or `deferredResult(…)` gives a remote agent a context of type `platform.toolResult` or
  `platform.deferredResult`, links included (the captured `raiseIntentResultResponse` example is exactly that: a
  pending item with its resource link). Only the wrapper's envelope is fixed; its payload is the app's. A deferral's
  later `task.complete` reaches no FDC3 caller.

### 11.8 What one agent can rely on when another misbehaves

Checked against the assembled host with several agents at once: a healthy agent completes discovery and a forwarded
raise inside its budget while another floods the bridge; a peer that never answers yields partial results at the peer
deadline; a peer that dies mid-raise fails the caller immediately; a half-open socket is degraded at the TTL and closed
after the grace, with the departure broadcast; duplicate names resolve under both policies; an oversized frame closes
only its sender; shutdown closes every agent inside a bounded drain.

### 11.9 The container as an asker

Container apps discover and raise against remote agents through their ordinary FDC3 API; the provider's broker asks the
bridge over `platform/fdc3/remote`, a topic owned by the FDC3 surface rather than the neutral provider link, and the
bridge pushes a remote result channel's traffic back on `platform/fdc3/remote/channel`. The messages are in
Appendix A.5.

- One fan-out implementation serves both origins (socket and container).
- The two-phase raise collapses to one bus response, because the bus settles a request once and progress frames are
  advisory; `instanceId` is load-bearing.
- **Loop protection lives on the platform's own messages and in bridge state, never on FDC3 frames:** a self-target
  refusal and an in-process raise loop guard keyed by (app, agent) for the immediate re-entry. There is no hop history
  on the requests: only the provider sends them and bridging frames cannot carry one across a peer, so it could only ever
  hold the container itself, which the self-target refusal covers. A cycle through two cooperating peer agents is bounded
  by per-agent quotas (section 20).
- **Only the provider asks.** A request whose envelope source is not the provider's app id is refused `UNAUTHORIZED` (a
  claim, as with delegated registration). The topic is served in every topology and with bridging on or off: the
  provider's broker asks whenever it is installed, an app-direct bridge beside a running provider window included, and
  waits on its own deadlines, so silence would cost every container discovery that wait, while an answer with no agents
  connected is cheap and correct (empty discovery, `DesktopAgentNotFound` for a raise).
- The provider merges its own registry's answer with the bridge's **peers-only** fan-out (asking about the container
  too would list every app twice). A slow bridge costs only the remote half of discovery.
- **The result leg needs a local listener.** OpenFin settles a raiser's `getResult()` from a local intent listener, and a
  remote app has no window. The provider registers a proxy intent listener per intent name, targets the already-answered
  raise at itself, and returns the relayed remote result, correlated by a token on its copy of the context. Parked
  results are swept after 30 s, and a late delivery is rejected rather than returned empty.

### 11.10 Channel results across agents

A channel crosses a bridge as `{ id, type }` only, so the bridge holds the mapping (the specification requires tracking
the receiving app against the private channel id until it disconnects). Result channels are keyed by (creating agent,
channel id), never the id alone, because ids are unique only per minting agent. Standing (creator or holder) is checked
once, at the frame boundary, before any effect. When a remote agent creates the channel and a container app holds it,
the provider mints its own PrivateChannel as a proxy and relays events both ways.

### 11.11 Trace context stops at the socket

Bridging frames are fixed by the specification; a non-standard field breaks every agent that validates them. A
container-origin request carrying `traceparent` on the bus parents the bridge's raise and fan-out spans, but nothing goes
on the socket. Per-hop timing across agents is the peer answer duration metric instead (section 12.2).

### 11.12 Pseudocode: admission, routing and fan-out

```text
quota per connection (maxInFlight 64, maxPerSecond 200):
    tryAdmit():
        if now - windowStart >= 1 s: windowStart = now; windowCount = 0      # fixed window
        if windowCount >= maxPerSecond: reject(Rate)
        if inFlight >= maxInFlight:    reject(InFlight)
        windowCount += 1; inFlight += 1
        return a lease tagged with the current generation; disposing it once decrements inFlight
    releaseAll() (session teardown): inFlight = 0; generation += 1          # stale leases release nothing

on an agent's request frame (findIntent, findIntentsByContext, raiseIntent):
    destination = meta.destination.desktopAgent, else payload.app.desktopAgent
    if quota.tryAdmit() rejects: send ResolveError.ResolverUnavailable; count it by reason; return
    if the request ledger already holds this requestUuid in flight: release the lease, count it as a duplicate,
        log it, and do not dispatch (one id, one answer)
    copy what is needed out of the frame; run the rest in the background; release the lease in finally

routeDiscovery(destination):
    none                    -> ask the container and every other active peer
    == containerAgentName   -> ask the container only
    a connected agent       -> ask that peer only
    otherwise               -> send DesktopAgentNotFound

findIntent(intent, context?, resultType?):
    route = routeDiscovery(destination)
    collation = new collation
    if route asks the container: local = intent catalog answer; if any: collation.sources += containerAgentName
    if route asks peers: fanOut(findIntentRequest, …, onSuccess = bind and merge apps stamped with the peer's name)
    if no apps and no peer failed: send ResolveError.NoAppsFound   # only failing peers: an empty success with errorSources
    else send findIntentResponse with the apps and meta { sources, errorSources, errorDetails }

fanOut(requestType, payload, targets):
    in parallel, for each target peer:
        uuid = newGuid(); await responses for uuid on that peer's session
        if the peer's outbound queue refuses the frame: error source (never sent)
        wait up to PeerRequestTimeoutMs (1 500 ms):
            no answer           -> errorSources += peer; errorDetails += ResponseToBridgeTimedOut
            an error answer     -> errorSources += peer; errorDetails += its error literal
            an unbindable answer -> errorSources += peer; errorDetails += MalformedMessage
            otherwise           -> sources += peer
        record the peer answer duration either way

raiseIntent(intent, context, app):
    require meta.source and meta.destination, else MalformedMessage
    if app.desktopAgent is another agent:
        validate the context leniently, else MalformedContext
        target = that connected agent, else DesktopAgentNotFound; the asker itself -> TargetAppUnavailable
        forwardRaise(target) in the background
    else: local raise in the background (standard-context check, then inputSchema, then dispatch; section 11.7)
          answer phase 1 raiseIntentResponse { intentResolution with source.instanceId }, then phase 2 the result

forwardRaise(target):
    uuid = newGuid(); send raiseIntentRequest with meta.destination = { appId, instanceId, desktopAgent }
    on raiseIntentResponse:       relay it to the asker (phase 1); keep waiting
    on raiseIntentResultResponse: relay it (phase 2); done
    on an error, or an answer that does not bind: relay one failure (MalformedMessage for unbindable); done
    no answer within ForwardRaiseTimeoutMs (60 s): ResponseToBridgeTimedOut
    queue refused: IntentDeliveryFailed
    (exactly one terminal relay per raise)
```

### 11.13 Testing it

An independent second implementation of the bridging client (a small TypeScript package with its own mirror of the wire
types, golden-parity tests against the bridge's frames, and a live end-to-end suite that registers its own headless app
under a real app id) was the conformance partner. A test double in the .NET suite evaluates every frame the bridge sends
against the vendored schema for its type.

---

## 12. Telemetry, health and readiness

### 12.1 Where the instruments live

- The neutral core owns the bridge's single `Meter` and single `ActivitySource` (both named `OpenFin.McpBridge`), the
  tag-key constants both front ends slice by, and the protocol-neutral instruments. It takes **no OpenTelemetry
  package**: `Meter` and `ActivitySource` are base-library types, and a meter nobody listens to does no work.
- The host is the only project that references the OpenTelemetry SDK, and it subscribes **by name**. Swapping the
  telemetry stack touches one project.
- Diagnostics are an injected object, not a static, so a test builds its own and a metric collector bound to it sees
  nothing from any other test; that is what made the diagnostics suites safe to run in parallel.
- Each front end creates its instruments on the core's meter, so one subscription captures both and an FDC3 raise and
  an MCP call can be sliced by the same tag keys.
- Instrumented classes take diagnostics as an **optional** constructor parameter: instrumentation is never the reason a
  call site changes, and the cores still run and test with no telemetry at all.

### 12.2 Instruments and spans

| Instrument | Answers |
|---|---|
| `mcpbridge.resolution.count` | Which capability is unroutable, and why (resolved, ambiguous, not found, target not found, validation failed). |
| `mcpbridge.dispatch.duration`, `mcpbridge.dispatch.active` | How long the container takes, by topology, binding, target app and outcome. |
| `mcpbridge.mcp.tool.calls`, `mcpbridge.mcp.tool.duration` | The MCP surface, by tool and outcome. |
| `mcpbridge.fdc3.agents.connected`, `.connections`, `.disconnections` | Who is attached over bridging, and why a socket was refused. |
| `mcpbridge.fdc3.requests.active` | In-flight intent work per direction (socket origin, container origin). |
| `mcpbridge.fdc3.raise.duration`, `.fanout.duration` | What a bridging caller waited for. |
| `mcpbridge.fdc3.peer.answer.duration`, `.peer.failures` | **Which hop spent the budget**, per peer agent, recorded even for a peer that answered nothing. |
| `mcpbridge.fdc3.requests.rejected` | Which per-agent quota is firing (in-flight or rate). Deliberately **not** tagged by agent: it is the instrument an abusive client drives hardest, so the offender goes to the log. |
| `mcpbridge.fdc3.outbound.drops` | What slow-consumer isolation cost. |
| `mcpbridge.fdc3.inbound.schema_violations` | Which inbound frame types break the vendored bridging schema (under the warn policy), by frame type; not tagged by agent, so the warning log names the agent. |

Spans: `mcpbridge.mcp.tool_call`, `mcpbridge.dispatch`, `mcpbridge.fdc3.raise`, `mcpbridge.fdc3.fanout`,
`mcpbridge.fdc3.raise.forward`. Resolution is counted, not spanned: it is a synchronous decision, not a hop that can
spend a budget.

### 12.3 Trace context end to end

- **In:** an MCP client's `traceparent` in `_meta` parents `mcpbridge.mcp.tool_call` (section 10.11).
- **Out, on the platform's own bus:** the bus connection stamps the ambient span on every request and publish it
  mints, as an outgoing HTTP client stamps a header; the sender never passes a context. Replies, errors and progress
  carry none: W3C defines no response-side propagation, and what is ambient on the bridge's receive path (on the
  development hub, the peer socket's connection-lifetime activity, unsampled, in an unrelated trace) is not the
  bridge's to hand on. So `mcpbridge.dispatch` leaves the bridge as the parent of whatever the container records, in
  both topologies. `tracestate` does not travel.
- **Parsing:** `Activity.Id` in W3C format is the header value and `ActivityContext.TryParse` is the parser, so the core
  stays free of OpenTelemetry packages; the MCP surface routes its `_meta` keys through the same parser, giving one
  leniency rule.
- **Container side:** the libraries take only `@opentelemetry/api` (a no-op until something registers). The bus opens a
  `SERVER` span per request it serves (`bus.serve`, parented to the envelope's context) and a `CLIENT` span per request
  it sends (`bus.request`, whose context becomes the outgoing `traceparent`); a publish carries the context and opens no
  span. The provider and router annotate the span they serve under with the intent and target app.
- **Explicit threading in the browser.** .NET's `Activity.Current` flows across `await`; a browser's context does not
  without a zone-patching context manager, which a bus library must not impose on every page. A served handler receives
  its context as an argument and passes it on.
- **The W3C string is rendered and parsed by hand** on the container side, because the API's global propagator is itself
  a no-op until an SDK sets one and would strip the context at every hop on an unconfigured page.
- Two properties pinned by tests: a page with nothing registered relays the context unchanged (the no-op tracer hands a
  valid parent through verbatim), and a page with an SDK registered replaces it with its own span, so provider → router
  → app nest beneath `mcpbridge.dispatch` in one trace.
- Pseudocode for the two halves:

```text
container side (no global propagator):
    TRACEPARENT = ^([0-9a-f]{2})-([0-9a-f]{32})-([0-9a-f]{16})-([0-9a-f]{2})$
    contextFromTraceparent(tp):
        if tp is absent or does not match: return the root context              # malformed = absent
        if version == "ff" or traceId is all zeros or spanId is all zeros: return the root context
        return root context with a remote span context { traceId, spanId, traceFlags = hex(flags) }
    traceparentOf(ctx):
        sc = span context of ctx; if none or invalid: return absent
        return "00-" + traceId + "-" + spanId + "-" + two-digit hex(traceFlags)
    bus.publish:  envelope.traceparent = traceparentOf(caller's context or the active one)   # no span opened
    bus.request:  span = CLIENT "bus.request" (topic, kind) under the caller's context;
                  envelope.traceparent = traceparentOf(span); end the span on settle with OK or the error code
    bus.serve:    span = SERVER "bus.serve" (topic, kind, source app) parented to contextFromTraceparent(envelope);
                  run the handler with that context passed explicitly; replies carry no traceparent

bridge side (base library only):
    current():  Activity.Current's id when its format is W3C, else absent     # stamped on every request and publish
    parse(tp):  ActivityContext.TryParse(tp, isRemote = true), else the default (absent) context
    the MCP surface routes _meta.traceparent through parse(); the tool-call span starts under it
```

- **Where it cannot follow:** a natively delivered intent (the container's FDC3 API has no field for it); bridging frames
  (section 11.11). **Gap:** an app's intent handler does not receive the context, so a bus request an app makes inside a
  handler starts a fresh trace (the bus spans still show the handler's duration).

### 12.4 Export

- The pipeline is built by default with **no exporter on**: an OTLP exporter aimed at a collector that does not exist
  spends every interval failing, and a console exporter would drown the bridge's own narration.
  `Telemetry:ConsoleMetrics` and `Telemetry:ConsoleTraces` are zero-infrastructure switches; `Telemetry:Otlp` is the
  deployment one (honouring the standard `OTEL_EXPORTER_OTLP_*` variables when no endpoint is set).
- Pages: a small telemetry module registers the OpenTelemetry JavaScript SDK at boot only when a console-traces flag or
  an OTLP traces URL is set (Vite environment variables), and registers nothing otherwise. Point both halves at one
  collector and a call lands in one trace.
- **The sampler is stated, not defaulted.** ASP.NET opens its own request activity around every request. The bridge
  does not instrument ASP.NET, so nothing samples that activity, yet it is the ambient parent of every span the bridge
  starts while serving a call. The SDK's default `ParentBased(AlwaysOn)` drops children of an unsampled parent, so it
  would discard **every** bridge span while metrics, which inherit no sampling verdict, still print. The configured sampler treats an unsampled **local** parent as a hosting
  artefact (record anyway) and an unsampled **remote** parent as an upstream decision (obey). A test asserts what an
  exporter receives, because a test that supplies its own listener proves only that a span is created.
- The host's telemetry wiring, as configured:

```text
if Telemetry:Enabled:
    metrics: subscribe to the meter by name
             for each of the seven caller-tagged streams (named by constants beside their instruments):
                 add a view with CardinalityLimit = Telemetry:MetricCardinalityLimit
             if ConsoleMetrics: console exporter every ConsoleMetricIntervalMs
             if Otlp: OTLP exporter (endpoint from options, else the standard OTEL_EXPORTER_OTLP_* variables)
    tracing: subscribe to the activity source by name
             if AspNetCoreInstrumentation: instrument requests, filtering out /healthz and /readyz by path segment
             sampler = ParentBased(root = AlwaysOn,
                                   remoteParentSampled = AlwaysOn, remoteParentNotSampled = AlwaysOff,
                                   localParentSampled = AlwaysOn,  localParentNotSampled = AlwaysOn)
             if ConsoleTraces: console exporter
             if Otlp: OTLP exporter
```

- **Cardinality.** Seven streams are tagged by a name rather than by a fixed vocabulary: tool and capability names, and
  bridging agent names. **A tool or capability name that resolved to nothing is recorded as `(unknown)`**, chosen from
  the resolution verdict (parenthesised, so the tool-name rule means no registration can collide), so a typo loop or a
  scanner mints one series instead of one per attempt; the verbatim name stays where an unbounded string costs nothing,
  on the tool-call span and in a warning log line. Tool and capability tags are then bounded by what apps registered.
  Past the SDK's per-stream limit, genuine series fold into `otel.metric.overflow` and the instrument stops answering
  its question, so `Telemetry:MetricCardinalityLimit` (default 2 000, the SDK's own) states the budget as a per-stream
  view over exactly those seven, named by constants beside each instrument: the backstop for more registrations than a
  collector affords. **Gap:** the bridging agent name is bounded by nothing; only the budget limits it.
- **Logs:** Serilog with a two-stage bootstrap (so a startup validation failure is logged). The rolling file sink stamps
  `[TraceId/SpanId]` on every line, joining a log line to its span, including the MCP SDK's own lines; the console sink
  stays clean because it is the live narration. The ids populate even with tracing off (ASP.NET creates its request
  activity regardless), so without an exporter they correlate lines to each other only.
- **ASP.NET request tracing is available and off** (`Telemetry:AspNetCoreInstrumentation`): a listen stream is a long
  request, and a span over it stays open for the client's lifetime and reads as a stall. When on,
  `/healthz` and `/readyz` are filtered by path segment, because routing is case-insensitive and ignores a trailing slash
  and string equality would let `/readyz/` through. No HTTP-client instrumentation: the bridge makes no outbound HTTP
  calls of its own.

### 12.5 Health and readiness

- **`GET /healthz`**: liveness. `200 {"status":"ok"}` whenever the process answers; it consults nothing that can
  legitimately be not ready.
- **`GET /readyz`**: a verdict plus the configuration the process is actually running. 200 with `status: "ready"`, or 503
  with a `status` a script can branch on and a `reason` a human can act on. The body is the same either way.

| `status` | Code | Meaning |
|---|---|---|
| `ready` | 200 | On the bus, no surface objecting. |
| `draining` | 503 | Shutdown has begun. Checked first: a draining host's dead bus is a consequence. |
| `bus disconnected` | 503 | No seat on the bus; under the OpenFin transport the reason names the runtime and security realm. |
| `surface not ready` | 503 | A surface reports it structurally cannot serve, prefixed with its name. The only such state: FDC3 `AuthRequired=true` with no verifier. |

- The body carries `transport`, `topology`, live `apps`, `launchable` apps, `mcpListenStreams`,
  `fdc3Agents` (name, state, last seen), and the effective limits: `limits` (host), `mcpLimits` (deadlines, the task
  windows, the progress throttle, the spec-fixed completion cap), `fdc3Limits` (every bound and timeout, `authRequired`, `allowedOrigins`,
  `inboundSchemaCheck`). Bounds and booleans only; the OpenFin licence key appears as "configured: true", never the key.
- **Readiness is a verdict each surface returns**, not a listing the host interprets. Each surface contributes detail keys
  the host forwards without understanding, plus its own judgement; the host adds only the verdicts it alone can see
  (draining, via a drain-signal seam so the rule is testable, and a disconnected bus).
- **Degraded but serving is ready.** A degraded bridging agent is still in every fan-out and recovers on its next frame;
  flapping the process out of rotation for it is worse than the condition.
- **Ready means "can reach the fabric", not "someone is home".** Under the OpenFin transport the adapter starts a runtime
  if none is up and joins the bus, so a bridge with no apps running is ready. "The apps are gone" is read from `apps` and
  `launchable`.
- The MCP surface can never report not ready: no connected client is its normal state, and an empty registry is an honest empty
  tool list.

```text
GET /readyz:
    body = { transport, topology, apps, launchable, limits }
    verdicts = []
    for each protocol surface:
        verdicts += surface.contributeReadiness(body)   # writes its own keys (mcpListenStreams, fdc3Agents,
                                                        # mcpLimits, fdc3Limits) and returns Ready or NotReady(reason)
    if host drain signal is set:   status = "draining", reason = "the host is shutting down; connections are being closed"
    elif bus not connected:        status = "bus disconnected", reason names the OpenFin runtime and realm when configured
    elif any verdict is NotReady:  status = "surface not ready", reason = join("; ", "<surface>: <reason>")
    else:                          status = "ready"
    respond 200 if ready, else 503, with the same body plus { status, reason? }

FDC3 surface verdict: NotReady("requires authentication but no verifier is configured — every agent handshake will be
refused") when AuthRequired and the authenticator cannot verify; otherwise Ready (degraded agents included).
MCP surface verdict: always Ready.
```

---

## 13. Configuration and defaults

All options bind with validation at startup (ranges, required values, allowed values, URLs); an invalid configuration
fails the process at startup, logged by the bootstrap logger. The effective transport, topology and timing, size and
quota limits of the bridge, the MCP surface and the bridging surface are reported on `/readyz` (section 12.5).

### 13.1 Bridge (`Bridge:`)

| Option | Default | Notes |
|---|---|---|
| `Transport` | `wshub` | `openfin` joins the container's bus hub over its Channel (section 8.11), and requires `Topology=container`. |
| `Topology` | `app-direct` | `container` for the container topology. App-direct exists only on the development hub (section 1). |
| `BusKey` | none | Required with `Transport=openfin`: the key the user checks out from the router window. Redacted from logs and from the options' string form; `/readyz` reports only whether one is configured. |
| Provider app id | (the provider's app id) | Whose envelopes are trusted as the provider in the container topology. |
| `HeartbeatIntervalMs` | 5 000 | Announced to apps in `bridge.hello`. |
| `AppTtlMs` | 15 000 | |
| `SweepIntervalMs` | 5 000 | |
| `HelloIntervalMs` | 10 000 | |
| `DefaultToolTimeoutMs` | 10 000 | Per-tool override up to 120 000. |
| `SnapshotTimeoutMs` | 3 000 | Also the default deadline for a view read (section 10.12). |
| `HubMaxFrameBytes` | 1 MiB | Development hub. A separate knob from the bridging ceiling: two transports, two populations. |
| `WebSocketKeepAliveMs` | 15 000 | One policy for every socket the host accepts. |
| `TaskApprovalTimeoutMs` | 300 000 | The approval window. |
| `TaskRetentionMs` | 300 000 | Advertised as the task's `ttlMs`. |
| `TaskPollIntervalMs` | 1 000 | Advertised as `pollIntervalMs`. |
| `McpAuth` | `ApiKey` with the OpenFin transport, `None` otherwise | `ApiKey` makes `/mcp` require a user-issued key (section 14.1) and is refused on the development hub. `/readyz` reports `mcpAuth`. *Not yet proven live.* |
| `McpAllowedOrigins` | empty | Browser origins admitted to `/mcp`; empty admits none, and a client sending no `Origin` is always admitted. No CORS is served, so a listed origin helps a proxy, not a page in an ordinary browser. |
| `ProgressThrottleMs` | 100 | |
| `OpenFinRuntimeVersion` | `stable` | |
| `OpenFinLicenseKey`, `OpenFinSecurityRealm` | (set locally) | The realm must match the manifests' `--security-realm`; the bridge joins the same realm as the apps. |

Listener: Kestrel on `http://localhost:7346`. Container side, defaults that matter: bus request timeout 10 s; bus
reconnect backoff base 250 ms, cap 15 s, full jitter; outbound publish queue 200; the retry helper base 250 ms, cap 10 s,
5 attempts; registration retry base 500 ms, cap 10 s, request timeout 5 s, debounce 25 ms; deadline chain T + 500 ms at
the bridge, max(T − 250 ms, 500 ms) at the provider, T − 250 ms at the router (section 6.3); provider forward timeout
3 s; at most 20 progress reports per call (the router's cap; the reporter's own default is 50); the provider's deadlines
for asking the bridge: discovery 3 s, remote raise 65 s, channel events 3 s; the router's launch registration poll
300 ms; native attach timeout 3 s; broker re-attach 8 attempts with backoff from 250 ms to 4 s, then it gives up;
WebSocket connect timeout 5 s.

### 13.2 FDC3 bridging (`Fdc3:`)

| Option | Default |
|---|---|
| `Enabled` | true |
| `BridgeVersion` | `0.1.0` (advertised in the handshake) |
| `SupportedFdc3Versions` | Empty in code and required non-empty, so startup fails without configuration; the shipped configuration sets `["2.2"]` |
| `AuthRequired` | false |
| `AllowedOrigins` | empty, which admits no browser origin |
| `ContainerAgentName` | the container agent's name |
| `DuplicateNamePolicy` | `derive` |
| `InboundSchemaCheck` | `warn` |
| `HandshakeTimeoutMs` | 10 000 |
| `AgentTtlMs` | 60 000 |
| `DegradedGraceMs` | 30 000 |
| `SweepIntervalMs` | 5 000 |
| `OutboundQueueDepth` | 256 |
| `MaxFrameBytes` | 1 MiB |
| `MaxInFlightRequestsPerAgent` | 64 |
| `MaxRequestsPerSecondPerAgent` | 200 |
| `PeerRequestTimeoutMs` | 1 500 |
| `ForwardRaiseTimeoutMs` | 60 000 |
| `DrainTimeoutMs` | 2 000 |

### 13.3 Telemetry (`Telemetry:`)

| Option | Default |
|---|---|
| `Enabled` | true (pipeline built, no exporter) |
| `ServiceName` | `mcp-bridge` |
| `OtlpEndpoint` | unset; must be a URL when set (unset, the standard `OTEL_EXPORTER_OTLP_*` variables apply) |
| `ConsoleMetrics` | false |
| `ConsoleMetricIntervalMs` | 15 000 |
| `ConsoleTraces` | false |
| `MetricCardinalityLimit` | 2 000 |
| `AspNetCoreInstrumentation` | false |
| `Otlp` | false |

---

## 14. Security, as far as I took it

| Boundary | What it establishes | What the prototype does |
|---|---|---|
| **Container fabric** (the bus hub's Channel) | Each connection's runtime identity, with an entity type and an outside marker (section 4.5). | Delivery per recipient under a closed policy, private inboxes, sender binding, one owner per channel id, the bridge admitted by key, the launch ledger (section 8.11, *not yet proven live*); attested registration, completion and unregistration (section 8.7); attestation off every wire schema. |
| **Loopback edge** (`/mcp`, `/fdc3`, `/bus`, `/healthz`, `/readyz`) | Nothing about the caller: every local process can reach it, and so can a web page in the user's browser. | Loopback binding; an `Origin` check on `/mcp` and `/fdc3` that admits no browser page unless listed; a fail-closed authentication seam on `/fdc3`. |

- **Writes wait for the user on the app's own screen** (section 6.6). The agent can request a write; it cannot approve
  one, and a spoofed completion is refused.
- **No raw pass-through:** every call is a registered capability with arguments its schema allows, validated before
  dispatch, and every result is validated against its output schema. Apps re-validate with zod anyway.
- **Views carry the app's content policy to the host** (CSP origins, permissions) and the host enforces it; an omitted policy
  gets the extension's restrictive default. App-only visibility is per server, so one app's view can call another app's
  app-only tool (section 10.12).
- **Annotations are advisory**, and elicitation is used only for convenience (pick, launch consent), never as approval.
- **Errors carry only safe context**; readiness reports bounds and booleans, never key material.
- **Gaps:**
  - Host filtering is off (`AllowedHosts: "*"`); the `Origin` check is the DNS-rebinding defence.
  - `/mcp` serves no CORS, so a browser-hosted MCP client cannot call it directly even when its origin is listed.
  - `/mcp` authentication by user-issued API keys is built but not yet proven live (section 14.1). Until it is, the
    front door is the weakest link: everything the hub keeps private on the bus can be read through it.
  - A key is not yet bound to the program that uses it, so a copied key works from anywhere until it is revoked
    (section 14.1, process-bound keys).
  - MRTR's `requestState` travels through the client unprotected, so a client can forge an answer to a launch-consent
    or pick-an-app question without a human seeing it. Protecting it with a keyed hash, bound to the request and the
    caller's key, is the fix I would make.
  - An outside process that creates `platform-bus` before the provider does, while using `requestingIdentity` to name
    the provider window, looks exactly like the provider to clients. The runtime builds a client's record of a
    channel's provider through `getEntityIdentity`, which drops the outside markers when a window with that uuid and
    name exists. The provider claims the name first in its boot and fails closed if it is taken, so the attack is loud,
    but apps that connected before the alarm have already sent it traffic. It is the same exposure as taking the FDC3
    broker's own channel name.
  - The bus key reaches the bridge as configuration, and I passed it on the command line, which other processes of the
    same user can read. An environment variable or a file only the user can read is better; section 14.1 has the
    stronger alternative.
  - Native FDC3 intent results travel the runtime's own per-raise result topic on the message bus, outside the hub.
    **Open question:** whether another participant can discover that topic.
  - Registrations on `platform/control` and broadcast contexts are readable by every participant, by declaration.
  - The provider's ingress gate passes everything (section 8.4), and it does not check who sent the ingress request.
  - In app-direct (development hub only), the bridge attests nothing, so its checks compare one claim with another
    (section 8.3).
  - `/bus`, the development hub, accepts any local WebSocket client, checks no `Origin` and delivers by topic to any
    subscriber; it is scaffolding, mapped only with the development transport (section 1).
  - Same-user malware is out of scope: code running as the user can read process memory, attach debuggers, and read
    configuration and logs. The design separates participants inside the container; it does not defend a compromised
    account.
  - The bridge does not check who sends `capabilities.unregister`; in app-direct any participant can remove any
    instance (section 5.6).
  - The bridging authenticator has no verifier for the specification's JWT scheme; by default every agent is accepted.
  - With `Fdc3:AuthRequired` false (the default), `/fdc3` admits any local process as an agent; the `Origin` check
    keeps browser pages out, not local processes.
  - With keys on, MCP tasks belong to the key that created them (section 14.1). With keys off (development only), any
    caller that knows a task id can poll or cancel it.
  - `/healthz` and `/readyz` are unauthenticated, which is acceptable only on loopback.
  - No TLS: loopback HTTP only.

### 14.1 The front door: API keys, and where I would take it next

*The first part, user-issued API keys, is designed in full, built and unit-tested through two review rounds. It is
**not yet proven live**, and its last review fixes were still in progress. Everything after "Process-bound keys" is
**direction**: ideas I worked through, not built.*

#### User-issued API keys

**The spec's position.** From the vendored MCP 2026-07-28 authorization page
(`spec/mcp/2026-07-28/docs/specification/2026-07-28/basic/authorization/index.mdx`):
- "Authorization is **OPTIONAL** for MCP implementations. When supported: Implementations using an HTTP-based
  transport **SHOULD** conform to this specification." Conforming means OAuth 2.1.
- "Invalid or expired tokens **MUST** receive a HTTP 401 response."
- Its status table gives 401 for "Authorization required or token invalid" and 403 for "Invalid scopes or insufficient
  permissions".

A key the user pastes in has no authorization server, no protected-resource metadata and no audience, so it is a
**deliberate, labelled departure from that SHOULD**. It keeps everything that still applies:
- the `Authorization: Bearer` header on every request ("authorization **MUST** be included in every HTTP request");
- 401 for a missing or invalid key;
- 403 with `WWW-Authenticate: Bearer error="insufficient_scope"` for a scope refusal.

Responses omit `resource_metadata`, because there is no metadata document to point at. For a loopback server a pasted
key is the honest first step. It can grow into OAuth later behind the same check.

**Keys.**
- The user creates a key in the router window: a label, and a scope of `read` or `read-write`.
- The full key is shown once. Its format is `mcpk_` plus 32 random bytes in base64url; the prefix lets a log scanner
  spot one.
- The provider stores only `{ keyId, label, scope, createdAt, lastUsedAt, sha256 }`, in its own window's local
  storage, so keys survive a container restart. `keyId` is a separate random id, never derived from the secret.
- A 256-bit random secret needs no salt: hashing it only means the stored form is not the key. Comparison is constant
  time.
- The router window lists keys (label, scope, created, last used) and revokes them. Listing, creating and revoking are
  requests only the router role may make.

**Verifying a request.**
- The bridge hashes the presented key and asks the provider over the hub: `provider.query.apiKeyVerify { sha256 }` →
  `{ valid: true, keyId, label, scope }` or `{ valid: false }`. Only the bridge role may ask, and the provider re-checks
  the attested role itself.
- The bridge caches a verdict by hash: 30 s for valid, 5 s for invalid *(tuning)*. An in-flight answer that a
  revocation overtook is never cached. The whole cache is cleared on reconnect.
- When the provider cannot be reached, the answer is **503 with `Retry-After`, not 401**. A 401 would tell the client
  its key is bad and send the user off to replace a good one.

**Wiring in the server.**
- An ASP.NET authentication scheme, run by `/mcp`'s own request wrapper **after** the `Origin` check. The
  authorization middleware runs before endpoint code, so it would turn a bad `Origin` into 401 where the transport
  requires 403.
- On success it sets the request's user, with the key id as the name identifier and the label and scope as claims.
- That gives session binding for free: the SDK remembers the name identifier of the user who opened a 2025-11-25
  session, and refuses a later request from a different user with 403.
- Keys run only with the container's own transport. The development hub has no bus policy, so any local process
  could mint keys or forge a verify reply there, and the bridge refuses to start with keys on it.

**Scopes, failing closed.** A `read` key sees and calls a tool only if **every** live app providing that tool name
marks it `readOnlyHint: true`, **and** no launchable app also provides it.
- Checking only the first app's annotation let a read key reach a write implementation, by naming another app as the
  target. A launchable app's annotations are unknowable until it starts.
- The check runs in three places: the `tools/list` filter, an HTTP gate that answers 403 before the SDK sees the call,
  and again inside resolution against the provider actually chosen. The last one is there because a human
  disambiguation step can run between the first check and dispatch.
- `readOnlyHint` is each app's own declaration, so a read key is only as strict as the apps' annotations. Writes still
  wait for approval on the app's own screen.

**Revocation closes what is open.**
- The provider pushes `apiKeyRevoked { keyId }` to the bridge. The bridge drops cached verdicts for that key, and
  closes that key's open sessions, GET streams and listen streams.
- Sampling never targets a revoked key's session. Before this, a revoked client could keep receiving sampling prompts
  carrying app data down a stream it had opened earlier.
- Revoked key ids are remembered for the life of the process, so a session that authenticated just before the revoke
  is closed on arrival. Each registry inserts first and then checks, so the two cannot interleave badly.
- A reconnect to the provider closes every keyed session and stream, in case a revocation was missed while the link
  was down. Clients reconnect and re-verify.

**Tasks belong to keys.**
- A task records the key that created it. `tasks/get`, `tasks/update` and `tasks/cancel` from any other key behave
  exactly as for an unknown task (same answer, same timing), so a task's existence never leaks.
- Cancel needed one more step. The SDK's cancel handler trips the task's cancellation token by id, whatever the store
  answered, so a store-only check would still let another key cancel a running call. The bridge rewrites a foreign
  cancel to an id that names no task before the SDK's handler runs.

**Audit.**
- The tool-call span carries the key id. It is not a metric tag, because keys are user-created and grow over time.
- Logs carry the key id and label, never the key or its hash.
- Log narration of tool calls, launches and subscriptions goes only to the caller's own key's sessions.

#### Process-bound keys
- On first use the provider binds a key to the client's declared `io.modelcontextprotocol/clientInfo` and to the OS
  process that owns the loopback connection: its executable and code signer, found through the OS connection table.
- A later use from a different process or client is refused, the key is revoked, and the container alerts the user.
  That is the rule "a key seen with a second client has leaked".
- Restarting a client is fine. An update that moves its executable revokes the key, so the alert says how to
  regenerate it. Binding on the signer rather than the path avoids most of these.
- **Weak for clients hosted by a shared runtime** (`node.exe`), and blind to malware running inside the bound client.
- **Stretch: pairing from real attempts.** A request with no key, or an unbound one, is held, and the container shows
  "*this program* wants to connect". The user picks it, and the key is generated already bound, so there is no
  first-use window. The container cannot list the machine's processes itself (the runtime's `getProcessList` covers
  only its own applications), so the bridge supplies the candidates.

**Proving the bridge without a copied key.** This replaces the key the user copies from the router window
(section 8.11).
- **Launch.** The provider launches the bridge itself with the runtime's external-process launch, which checks the
  executable's signature before starting it (the core checks `publicKey`, `serial`, `subject`, `thumbprint` and
  `trusted`). The container then knows exactly what it started.
- **First connect.** The provider hands the bridge a **one-time token**, which the bridge presents on its first hub
  connect. A token read by another process is useless once spent. If a thief uses it first, the real bridge's connect
  fails, which raises an alarm instead of leaking silently.
- **Reconnects.** A one-time token is spent on first use, but the bridge reconnects whenever its connection drops. So
  each successful admission hands the bridge a fresh token for its next reconnect: a rolling credential, never
  reusable.
- **Provider reload.** A reload relaunches the bridge with a new token.
- **What the user does:** nothing. There is no key to copy and nothing long-lived to leak.
- **Development fallback.** The copied key stays only for starting the bridge by hand.
**What the provider can know about a process it launched**, from the runtime's code (core 44.146.101.5, .NET adapter
44.146.0):
- **At launch:**
  - the signature check passed;
  - a process uuid, which the caller may choose. The core keeps the process's pid internally, but hands the caller only
    that uuid;
  - the launch arguments. They are the only channel the launch API offers for handing the bridge anything, and other
    processes of the same user can read them.
- **Afterwards:**
  - the launching window gets `external-process-started` and `external-process-exited` events, with the exit code;
  - it can terminate the process;
  - a `lifetime` option ties the process to the launching window or application, so the process dies with it;
  - every outside connection's connect and disconnect is announced by uuid.
- **The link it cannot make:** the runtime never ties the launched process to its later outside connection. An outside
  connection authenticates on its own. The .NET adapter always uses the runtime's `file-token` scheme: the core names
  a file in the user's profile and a token, and the process proves itself by writing the token there. That proves "a
  process of this user", not "the process I launched". The pid the adapter sends is self-reported. The runtime also
  has a sponsored path, where an app pre-registers a connection uuid and receives a token for it
  (`registerExternalConnection`), but the adapter never sends a token, so the bridge cannot use it.
- **One thing the runtime does enforce:** a connection uuid can be held by only one live outside connection at a time
  ("Application with specified UUID already exists"). A connection that *borrows* an identity through
  `requestingIdentity` carries a `runtimeUuid`, while a direct connection does not.

**So the design becomes:**
- The provider launches the bridge with a chosen connection uuid and a one-time token in its arguments.
- The bridge connects to the runtime as that uuid straight away.
- The hub admits the bridge role only to an outside connection with **that uuid, no `runtimeUuid`, and the valid
  token**. Each admission issues the next reconnect token.
- The role is withdrawn when the launched process exits or that uuid disconnects.
- **The residual is a race:** a same-user process that reads the arguments and connects as that uuid first. The runtime
  then refuses the real bridge's connect, because the uuid is taken. The bridge exits with a distinct code, and the
  provider sees the exit event, refuses the bridge role to whoever holds the uuid, and alerts the user. The race is
  loud, not silent.
- **Open question:** whether a newer .NET adapter, or a lower-level connection, can use the sponsored-token path. That
  would let the runtime itself check the token at connect time.

**Port squatting.** A process that holds the `/mcp` port receives whatever an AI client sends to it, because
off-the-shelf clients verify a server only through TLS. But it **never reaches the container**:
- it holds no launch token, so it cannot join the hub as the bridge, reach any tool or resource, or verify a key;
- a harvested key is revoked when used, through the process binding.

Container-side measures:
- the bridge reports to the provider whether it bound its port, and if not, the container alerts the user and
  suspends their keys;
- the bridge starts with the container and binds exclusively;
- the bridge never falls back to another port.

On a **managed desktop**, where a trusted certificate authority can be installed, TLS on `/mcp` closes the residual.
On an **unmanaged desktop** it cannot, so the residual stays. There I would make keys read-only and short-lived by
default, and keep writes waiting for approval on the app's own screen.

**Where the container's job ends.** What a user's own AI client sends to a squatter on that user's own machine was
already outside the container: it is the client's request, and any app data in it had already been delivered to a
client the user authorised. So the line I drew is:
1. nothing leaves the container except to an authenticated, bound client;
2. a squatter gets no access to the container;
3. the container alerts the user when it detects one.

**The cleaner shape, which I did not try:** an MCP endpoint hosted remotely, with OAuth sign-in, relayed to the user's
container over an outbound link the container holds. Nothing would listen on the desktop at all, and it is the path
the MCP specification's authorization section is written for.

---

## 15. How I ran it

### 15.1 Prerequisites

Node 22.12 or later on the 22 line, 24, or 26 and later (the range the test runner supports), with npm workspaces; the .NET 10 SDK; for container mode, the OpenFin runtime on Windows and the
OpenFin CLI (`openfin-cli`) as a dev dependency.

### 15.2 Running without a container

Everything except the native FDC3 plane, lifecycle eviction and attestation runs in an ordinary browser. The bridge
hosts the development WebSocket hub at `ws://localhost:7346/bus`, apps detect that the OpenFin API is absent and ride
the hub, and the protocol, registration flow and MCP surface are identical.

- **App-direct:** the bridge (default options) plus one app's Vite dev server.
- **Container topology in a browser:** the bridge with `--Bridge:Topology=container`, the apps' dev servers, and the
  provider and router pages, opened in this order: the provider page first (it owns `platform/control`), then the
  router page, then the apps. Leaving a launchable app closed exercises launch-on-intent; allowing pop-ups for the router
  page's origin makes the launch automatic.
- One command starts the bridge and every dev server and opens the pages, ending with a readiness banner listing the
  registered apps and the MCP endpoint.
- Any MCP 2026-07-28 client connects at `http://localhost:7346/mcp`.

### 15.3 Running in the container

The steps I used:

1. Start the dev servers.
2. Launch, waiting for each: the platform provider manifest, then the router manifest, then the apps (OpenFin CLI,
   `--launch --config <manifest>`).
3. Copy the bus key from the router window (Show, then Copy).
4. Start the bridge **last**, on the container's fabric, with `--Bridge:Transport=openfin --Bridge:Topology=container`
   and the key in `Bridge:BusKey`. Without the transport option the bridge sits on its development hub and the
   container never joins it; `/readyz` reports `transport` and whether a key is configured, which is worth checking
   rather than assuming. A provider reload mints a new key, so the bridge needs it again.

Manifests:

- The provider's manifest is a **platform** manifest (`platform` with `uuid`, `providerUrl`, `autoShow: false`,
  `defaultViewOptions`), so the provider is a headless platform provider that can install the interop broker.
- The router and each app have their own classic-app manifest (`startup_app` with `uuid` equal to the app id).
- Every manifest's `runtime` names the same version and the same `--security-realm` argument (the runtime is shared per
  security realm, so they must match), and the bridge's `OpenFinSecurityRealm` names the same realm. A shared realm also
  isolates the system from other OpenFin software on the desktop.

### 15.4 Things that waste a day

- **A running bridge locks its assemblies.** Stopping it before `dotnet build` avoids that.
- **`dotnet run --no-build` after only `dotnet test` runs a stale host.** Building the whole solution before restarting avoids it.
- **A build that dies mid-write can leave a zero-byte cache file** in the host project's intermediate output
  (`rpswa.dswa.cache.json` under `obj/`), and every later build fails with a stack trace that names neither
  (`MSB4018 … DefineStaticWebAssets`, "The input does not contain any JSON tokens"), surviving no-incremental builds and
  build-server shutdown. Deleting the zero-byte JSON files under the build output fixes it.
- **Old Vite dev servers survive restarts of whatever started them** on their ports; they serve live from the working tree, so reusing
  them is fine.
- **A launch-on-intent `window.open` can navigate the router's own tab** in a browser, killing the router's seat (calls
  then time out). Reopening the router page recovers.
- **A reloaded provider window recovers, but not instantly** (section 19.3). I learnt to measure only on a freshly
  launched container.

---

## 16. Testing

### 16.1 Suites

| Suite | Covers |
|---|---|
| TypeScript unit (vitest, per package) | The bus, transports, retry, router; the client library's registration, heartbeats, suspension, hosts; the provider's control plane, registry, lifecycle watcher, broker override, router core, native resource bridge; telemetry propagation against a real in-memory OpenTelemetry SDK. |
| .NET unit (xunit, one project per core) | Wire contracts and parity; bus semantics; registry TTL and structural list changes; resolution; dispatch; delegated trust; resource lifecycle; the tool catalog, templates, task store; the bridging state machine, quotas, routing, schemas. Fake time for every deadline and sweep. |
| Wire parity | The same JSON fixture per message type, duplicated in each language's tests, bound and asserted member by member, and each side's own record serialized and checked (section 4.8). |
| Assembled host (xunit) | The real composition root on the in-process test server, a fake app seated on the in-memory bus, driven by the **MCP SDK's own client over streamable HTTP**: tools, validation, resources and subscriptions, templates and completions, MCP Apps views, elicitation, tasks, readiness, telemetry, shutdown, protocol abuse, slow consumers, the validation endpoint. |
| Live (`*.live.test.ts`) | The reference bridging client and other end-to-end suites against a running bridge; they skip themselves when no bridge is on `:7346`. |

One command runs every unit suite (typecheck, every vitest workspace, every xunit project). I also ran it in CI as two
jobs, plus a third that starts the bridge on a Linux machine and runs the live bridging conformance suites, failing if a
suite skipped.

### 16.2 The protocol revision, gated

The assembled-host suite drives the real host with the SDK's own client negotiating 2026-07-28. It pins tools and their
listing, structured content, resources and templates, listen streams, elicitation, tasks, trace context and views. Some
behaviours are pinned only against `initialize`-handshake clients in the same suite (resource links, output-schema
violations, app error codes, the 100-value completion cap), and two are pinned by no assembled-host test: progress
notifications and the task's status when an approval window lapses.

The SDK's client has no API for `subscriptions/listen` (its subscribe call issues `resources/subscribe`, which the
server refuses for a 2026-07-28 request), so those tests speak the stream on the wire: one POST with the headers the
transport page requires, held open, its server-sent events parsed as they arrive. Every assertion is about bytes a real
client would see.

### 16.3 Practices I followed

- **Red first** for every client-observable protocol behaviour.
- **Mutation-checking every guard:** I broke the guard and watched its test fail. A test that still passes with its guard removed
  covers nothing. Done for identity checks, spoofed completions, schema refusals, the carried `requestState`, the
  sampler.
- **Known third-party limitations pinned as tests** that go red when lifted (the SDK refusing to compose tasks with
  elicitation).
- **Deterministic back-pressure.** The in-process test server applies no back-pressure, so a slow consumer cannot be
  reproduced by out-producing a pump. Socket-to-channel creation sits behind a factory seam, and the tests substitute a
  channel that parks.
- **Telemetry is asserted at the exporter** (the OpenTelemetry in-memory exporter), with an observer that cannot mask
  the SDK's sampling verdict.
- **Spoofing tests in both topologies.**

### 16.4 Wire capture against documentation

Unit suites construct records directly, so they cannot catch a documented JSON example that shows a member the system
never sends: an example can advertise a member no frame carries while every unit test passes.
A capture script drives the running system, records real bridging frames, and with `--check` fails if any JSON example
in the wire documentation contains a member absent from the captured frame of that type. I ran it after any change on
the bridging wire.

### 16.5 Tests that want opposite worlds

The capture script needs a browser app registered. The live bridging suite registers its **own** headless app under the
same app id with different context bindings. With both up, the live suite fails on `NoAppsFound` and on a find that
should have rejected, failures that read exactly like a discovery regression. The fix was to close the real app
(eviction takes about a second) before the live suite, and open it before capturing.

### 16.6 Scheduler-dependent flakes

Tests that assume a background pump has already drained a bounded queue fail intermittently on a two-core CI machine while
passing on multi-core development machines. Reproducing beat guessing: I started the test process with its processor
affinity set to one CPU (child test-host processes inherit it) and ran it six to eight times; a real flake showed
within a few. Worth doing over the whole suite before touching a connection layer's pumps, queues or teardown.

### 16.7 How I decided something was finished

I counted a feature as finished only when its wire contracts existed in both languages with golden parity tests both
ways; I had run it end to end over streamable HTTP against a real MCP client, in each topology it touches; and I had
written it up alongside (a sequence diagram, a worked example with real calls and expected output, and a note on any
design choice and why). The write-up discipline was what kept these notes accurate.

---

## 17. How I checked behaviour in the real container

Unit and live suites check wire shapes and behaviour; neither shows what the OpenFin runtime actually does. I checked
claims about the container (an intent reaching a real app, `getResult()`, the interop broker, lifecycle events) by
driving the real windows. The recipe I used:

1. **Temporarily** add `--remote-debugging-port=9222` to the runtime arguments in **every** manifest (the runtime is
   shared per security realm, so they must match). I reverted it afterwards; it is not something to leave in.
2. Start the dev servers, then launch in order, waiting for each: provider, router, apps.
3. Start the bridge **last** with `--Bridge:Topology=container --Bridge:Transport=openfin` and the bus key copied from
   the router window, and check `transport` on `/readyz`.
4. Drive a window over the Chrome DevTools Protocol: `GET http://localhost:9222/json/list`, pick the target by URL,
   connect to its `webSocketDebuggerUrl`, and send `Runtime.evaluate` with `awaitPromise: true, returnByValue: true`.
   Obtain an app's FDC3 handle exactly as the app's own boot does, `fin.Interop.connectSync('<platform uuid>', {})`
   then `getFDC3Sync('2.0')`, so calls go through the real broker.
5. **Bounding every in-page promise** (`Promise.race` with a timeout); an unsettled `getResult()` otherwise hangs the call
   with no diagnosis.
6. **Asserting on the app's own DOM**, not just the response. A raise that "succeeded" and a record that appeared are
   different claims, and a careless substring check will match a button label rather than the record.
7. Start from a **freshly launched** container, and re-run anything measured on one that was reloaded.

I drove the MCP side with a real client for each feature, approving on the app's screen myself and polling a task to
its final result. Container behaviours I saw this way: native delivery (the router's feed
shows "(native fdc3)"), PrivateChannel streaming (the producer runs only while subscribed, one notification per datum),
kill-to-eviction (an End Task on the app's renderer), attested registration (a spoof published from one app's console),
and launch-on-intent (a child window of the router accepted on the name rule). The stall grace (section 8.6) was not
exercised in a live container; only the lifecycle watcher's unit tests cover it.

The checks the bus hub (section 8.11) still needs in a live container, from a freshly launched one:
- one app's subscribe to another app's inbox is refused with `UNAUTHORIZED`;
- a foreign app subscribed to another app's channel topic receives nothing while the stream reaches the bridge;
- tool calls, resource streams and approval tasks still work end to end;
- a bridge with a wrong key is refused, and `/readyz` shows it down;
- with the bridge stopped, apps still register with the provider;
- the router window's runtime name matches the configured router identity (the core names an application's main
  window after its uuid).

---

## 18. The order I would build it in next time

Looking back, this is the order I would follow if I started again. Each step depends only on the ones before it, and
each ends in something I could check end to end before moving on: against a real MCP 2026-07-28 client over
streamable HTTP for the MCP surface, and in the real container (section 17) for anything that is a claim about the
container.

1. **The specifications and the wire.** Vendoring the MCP 2026-07-28 revision, FDC3 2.2 and the MCP Apps extension,
   then defining the envelope, its kinds, the error taxonomy and the registration messages in both languages, with
   parity tests both ways.
2. **The bus.** One transport contract with three implementations (in-memory for tests, the development hub, the
   OpenFin Channel to the bus hub) and the resilience rules of section 4.7. Build the hub's policy and inbox rules
   test-first before the container work, because every later step rides on them.
3. **Registration and liveness, app-direct.** The client library's registration loop, the bridge's registry with TTL,
   hello, heartbeat and resync, structural list changes, deregistration and back-forward-cache suspension.
4. **The MCP front door for tools.** Resolution, validation, dispatch with deadlines, result mapping and caching hints,
   driven from the start by the assembled-host suite with the SDK's own client.
5. **Resources.** Channel-backed resources with listener-count demand, snapshot-first reads, and the bridge-owned listen
   stream.
6. **The container topology.** The provider's control plane and registry, delegated identity, the ingress gate seam, the
   router with launch-on-intent, and the dispatcher seam in the bridge, with the apps unchanged.
7. **The rest of the MCP surface.** Deferred results and tasks, elicitation as multi round-trip requests, templates and
   completions, progress, annotations, icons and resource links, and views.
8. **The container's own FDC3.** The broker override and native intent delivery, dual-wired app listeners, result
   wrapping, the broker-reload defences, then resource streams on PrivateChannels.
9. **Container-owned liveness and attestation.** The lifecycle watcher, eviction on container events with the TTL as
   backstop, and attested registration.
10. **The FDC3 bridging front door.** Connection and admission, routing and fan-out, schema validation, the container as
    an asker, and channel results across agents.
11. **Telemetry and readiness.** One meter and activity source, the stated sampler, the cardinality budget, trace context
    on the envelope and from `_meta`, and the `/healthz` and `/readyz` verdicts.

---

## 19. What I learnt

Each line is something I would do again, with the reason it mattered.

### 19.1 Wire and protocol

- **Serialize every discriminator.** A C# record whose `type` is not emitted is a silently dropped message.
- **Declare every optional envelope field in every schema**, even ones nothing reads: a stripping parser removes
  undeclared keys at each hop without a trace (this would have silently dropped `traceparent`).
- **Attestation is a fact only if no message can carry it.** Keep it off every wire schema; strip it on send, because
  relaying it would launder a container-enforced fact back into a forgeable claim.
- **Hold emitted frames to the external schema**, not to my own golden files, which only encode what I believed.
- **Make an external error vocabulary a type.**
- **Silence is an answer only where the specification defines no response.**
- **One id, one answer.**
- **A response after a response is not a shape.** Deferred completion is a separate message keyed by an app-minted id.
- **Credentials ride sessions, never messages.**
- **Check every protocol claim against the vendored specification, verbatim**, quotations included.

### 19.2 Liveness and lifecycle

- **Heartbeats infer; the container knows.** Lifecycle events evict in milliseconds; keep the TTL as the backstop.
- **One death is a cascade**, and the event depends on the entity type (`window-crashed` for classic apps, `view-crashed`
  for views). Idempotent eviction; subscribe to the whole family.
- **Do not evict on the first stall.**
- **Destroy the corpse**: it is the only thing that releases the container's channel primitives.
- **Channel primitives are blind to a killed renderer** for at least a minute.
- **The back-forward cache creates zombies.** Suspend on `pagehide`.
- **Scope event handlers to their connection.**
- **Idempotent re-registration must be silent.**

### 19.3 The container

- **The interop broker is an instance, not an address.** Platform initialisation constructs the broker on an IAB channel
  provider it creates as `interop-broker-<uuid>` (runtime 44.146.101.5), so every app's interop handle is a client of that
  one provider **instance**, and so is every PrivateChannel the broker hosts. If the provider window reloads, a new provider takes the same name and every existing client keeps
  accepting calls while delivering nothing: no handler runs, nothing throws, `getResult()` never settles. Defences I built: the provider
  probes for an existing broker before initialising and refuses loudly (log, activity feed, banner), with a **tri-state**
  probe ("could not look" is not "nothing there"); apps watch for the provider's creation and re-attach (new handle,
  listeners and resource planes rewired), edge-triggered and bounded. Delivery resumed about 4 seconds after a reload; a raise
  inside that window still fails silently.
- **A bare platform's broker does not handle fired intents**; install the override.
- **Native results need a `type`**; wrap them.
- **Native listeners get no raiser identity.**
- **The IAB identity callback shape differs from older documentation.** Accept both; degrade to unattested.
- **A window name is chosen by its creator**, hence the hosting-application allowlist. And any window of that
  application can create more windows and views under its uuid with any name, hence the launch ledger.
- **Topic fan-out cannot keep anything private.** An inbox on a fan-out bus is only addressing; privacy needs
  delivery per recipient, which in OpenFin means a Channel, the one point-to-point primitive both the JavaScript API
  and the .NET adapter offer.
- **Read the runtime's code for identity, not its documentation.** What I learnt there:
  - a Channel connection's uuid and name come from the core;
  - an outside process names itself and can borrow any identity through `requestingIdentity`, but always carries a
    marker;
  - the marker is dropped from a channel *provider's* record;
  - windows, views and frames share one name namespace per uuid;
  - an iframe arrives under its host's uuid.
- **Claim shared names first.** `Channel.create` works before platform initialisation, and a provider with no
  connection handler yet admits everyone, so create and attach in one step, first thing.
- **Never let the resolver UI appear for an agent's call.**
- **Measure on a freshly launched container.**

### 19.4 MCP

- **Isolate the SDK in one library**, with the shared conversions in one mapping component and one adapter per seam, so an SDK
  upgrade changes one library and the client-observable suite
  shows exactly which behaviours moved.
- **When the protocol changes, migrate behind the seams and delete the old shapes in the same change.**
- **Measure the SDK's built-in handlers before relying on them** (the listen handler, the task augmentation).
- **A retry carries only its own round.** Multi-step elicitation needs `requestState`.
- **Never trust state the client returns.**
- **A client is told only what it asked for.**
- **Hosts declare capabilities they do not implement**; never report a refusal as the person's decision.
- **The SDK may require headers beyond the transport page** (`Mcp-Name` on `tasks/get`, observed on 2.2.0).
- **There is no SSE resumability**; a broken response stream loses its request, and clients reopen listen streams.

### 19.5 Telemetry

- **State the sampler**, and test at the exporter.
- **Budget caller-tagged streams**, and bound the values.
- **Keep request tracing off for long-lived streams**; filter probes by segment.

---

## 20. What I left undone

Things I deliberately or knowingly did not build or did not settle:

| Gap | Where |
|---|---|
| Host filtering is off on the loopback listener. | 14 |
| `/mcp` serves no CORS: a browser-hosted MCP client must go through a proxy. | 11.2, 14 |
| A registration that omits a required member fails to bind as a whole; only a present-but-invalid member is refused per item. | 5.2 |
| `/mcp` API keys are built but not yet proven live; keys are not yet bound to the program that uses them. | 14, 14.1 |
| The bus hub is built and unit-tested but not yet proven in a real container; its tuning values may move. | 8.11, 17 |
| An outside process that creates `platform-bus` before the provider looks like the provider to clients; the provider fails closed when it finds the name taken, but early clients have already connected. | 8.11, 14 |
| The first live registrant owns a channel id, including while the rightful owner is reloading or evicted. | 5.5 |
| The bus key travels as configuration, and I passed it on the command line. | 14, 14.1 |
| Native FDC3 intent results ride the runtime's per-raise result topic outside the hub; whether it can be discovered is an open question. | 9.1, 14 |
| The hub's extra hop per message is unmeasured. | 8.11 |
| The provider's ingress gate passes everything and does not check who sent the request; no per-process credential or authorisation check. | 8.4 |
| In app-direct (development hub only), the bridge attests nothing, so its identity checks compare one claim with another. | 8.3, 14 |
| The bridge's registry does not refuse an instance hijack; only the provider's does, so app-direct has no such check. | 5.5 |
| `/bus`, the development hub, accepts any local WebSocket client and delivers by topic (it is scaffolding, mapped only with the development transport). | 1, 14 |
| The bridging authenticator has no JWT verifier; every agent is accepted by default. | 11.2 |
| `task.complete` is a single best-effort publish. | 6.6 |
| Tasks, deferrals and bridging correlation are in memory; a bridge restart loses pending work. | 6.6 |
| Native delivery targets by app only (no instance), and native listeners get no raiser identity. | 9.1 |
| App handlers do not receive trace context. | 12.3 |
| The bridging agent-name metric tag is unbounded; only the per-stream budget limits it (tool and capability names that matched nothing are bucketed). | 12.4 |
| Tasks combined with elicitation are refused by the SDK. | 10.6 |
| The container's bridging agent name is configured in two places, `Fdc3:ContainerAgentName` in the bridge and a default (`openfin-container`) in the provider's broker; renaming one side only makes them disagree (the failure is a refusal, not a loop). | 11.2, 11.9 |
| Remote-raise loop protection cannot span a peer agent (bridging frames cannot carry a hop field); per-agent quotas bound the damage. | 11.9 |
| `/fdc3` is co-hosted on the bridge's listener rather than in the range the specification says bridges "SHOULD default to" (4475–4575) for discovery by scanning. | 11.1 |
| Discovery is fan-out with no cache, so a caller's discovery inherits peer latency. | 11.4 |
| A post-connection policy refusal has no bridging error member; `IntentDeliveryFailed` is used. | 11.5 |
| MCP Apps views were never seen on a rendering host, and no app in the prototype declares a view. | 10.12 |
| In the container topology an app is never told that the bridge refused one of its items (section 5.2). | 5.2, 8.3 |
| The bridge does not check the sender of `capabilities.unregister`; in app-direct any participant can unregister any instance. | 5.6, 14 |
| A native raise at a listener that is not ready still parks in the broker until the router's deadline; the caller gets `TIMEOUT` rather than a fast failure (the late delivery is refused, section 9.1). | 9.1 |
| MCP tasks are owned by their key only when keys are on; with keys off (development only) any caller with a task id can poll or cancel it. | 14, 14.1 |
| MRTR `requestState` is unprotected, so a client can forge a launch-consent or pick-an-app answer. | 14 |
| A cycle of remote raises through two cooperating peer agents is bounded only by per-agent quotas. | 11.9 |
| Single process, single container; no TLS. | 13, 14 |

---

## Appendix A: message catalogue

### A.1 Platform bus

| Message (`type`) | Topic | Kind | From → to | Payload | Section |
|---|---|---|---|---|---|
| `capabilities.register` | `platform/control` | request | app → registry holder | `{ registration: { appId, instanceId, appTitle?, tools, resources, resourceTemplates?, views? } }`; reply `{ accepted, bridgeSessionId, tools: [ { name, accepted, error? } ], resources: [ … ] }` | 5.2 |
| `capabilities.unregister` | `platform/control` | publish | app → registry holder; provider → all on eviction | `{ appId, instanceId }` | 5.2, 8.6 |
| `heartbeat` | `platform/control` | publish | app → registry holder | `{ appId, instanceId, seq }` | 5.3 |
| `bridge.hello` | `platform/control` | publish | registry holder → apps | `{ sessionId, heartbeatIntervalMs }` | 5.3 |
| `bridge.resync` | `platform/control` | publish | registry holder → one app | `{ instanceId }` | 5.3 |
| `task.complete` | `platform/control` | publish | app → registry holder | `{ appId, deferralId, result }` | 6.6 |
| `intent.raise` | `platform/intents/<IntentName>` | request | router (or bridge, app-direct) → app | `{ intent, context, target? }`; reply is the handler's result | 6.1, 8.9 |
| (request-bound call) | `platform/tools/<appId>/<tool>` | request | router (or bridge) → app | The tool arguments | 5.1 |
| (template read) | `platform/templates/<appId>/<name>/read` | request | router (or bridge) → app | `{ uri, variables }`; reply any JSON value | 7.3 |
| (view read) | `platform/views/<appId>/<view>/read` | request | bridge (via ingress and the router in the container topology) → app | `{ name }`; reply `{ html }` | 10.12 |
| (completion) | `platform/templates/<appId>/<name>/complete/<variable>` | request | router (or bridge) → app | `{ variable, value }`; reply an array of strings or `{ values }` | 7.3 |
| `invocation.progress` | requester's reply inbox | progress | router or provider → bridge | `{ progress, total?, message? }` | 6.8 |
| `platform.toolResult` | inside a response | — | app → bridge | `{ structured?, resourceLinks? }` | 6.5 |
| `platform.deferredResult` | inside a response | — | app → bridge | `{ deferralId, immediate?, resourceLinks? }` | 6.6 |
| `platform.nativeResult` | inside a native intent result | — | app → router | `{ type, value? }` wraps a handler result so the runtime's `getResult()` does not reject it with `NoResultReturned`; `{ type, fault }` carries a failure (code, message) in place of a throw | 9.1 |
| `platform.deadline` | a member of a native raise's context | — | router → app | The invocation's absolute deadline (epoch ms); stripped before validation; a delivery past it is refused with `TIMEOUT` | 9.1 |
| `channel.listeners` | `platform/channels/<channelId>` | publish | bridge → app | `{ channelId, count }` | 7.1 |
| `channel.data` | `platform/channels/<channelId>` | publish | app (or router, native plane) → bridge | `{ channelId, data, publishedAt }` | 7.1, 9.2 |
| `channel.snapshot` | `platform/channels/<channelId>` | request | bridge → app | `{ channelId }`; reply `{ data, asOf }` | 7.1 |
| `broadcast` | `platform/broadcast/<contextType>` | publish | app → apps | `{ type: "broadcast", context }` | 4.3 |
| forwarded control messages | `platform/provider/bridge` | as originally | provider → bridge | `capabilities.register`, `heartbeat`, `capabilities.unregister`, `task.complete` | 8.2 |
| `bridge.hello`, `bridge.resync` | `platform/provider/bridge` | publish | bridge → provider | As above | 8.3 |
| `provider.registry` | `platform/provider/bridge` | publish | provider → bridge | `{ apps: [ { appId, title?, intents, icons? } ] }` | 8.2, 8.5 |
| `provider.ingress` | `platform/provider/ingress` | request | bridge → provider | `{ invocation }`; reply is the handler's result verbatim | 8.2, 8.4 |
| `router.route` | `platform/router/route` | request | provider → router | `{ invocation }` | 8.2 |
| `provider.query.handlers` | `platform/provider/query` | request | router → provider | `{ intent }`; reply `{ handlers: [ { appId, instanceId } ] }` | 8.2 |
| `provider.query.busKey` | `platform/provider/query` | request | router → provider | `{}`; reply `{ key }`, shown in the router window for the user to copy | 8.11 |
| `provider.query.launch` | `platform/provider/query` | request | router → provider | `{ name, appId, launchId }`; reply `{ recorded }`; `UNAUTHORIZED` if a live window or view holds the name | 8.7, 8.11 |
| `provider.query.launchAborted` | `platform/provider/query` | request | router → provider | `{ name, launchId }`; reply `{ recorded }` | 8.11 |

Every reply (response, error, progress) goes to the requester's `platform/replies/<instanceId>` inbox with
`correlationId` set to the request's `id`.

In the container every message above travels inside the bus hub's Channel actions (section 8.11), not as a topic
publish:

| Action | Direction | Payload |
|---|---|---|
| connect payload | client → hub | `{ key? }` |
| `sub`, `unsub` | client → hub | `{ topics: [ … ] }` |
| `env` | client → hub | `{ envelope }` |
| `env` | hub → client | `{ envelope, sender: { uuid, name, entityType?, role? } }` |
| refusal | hub → client | A rejected dispatch whose message is `"UNAUTHORIZED: …"`, `"PROTOCOL_ERROR: …"` or `"INTERNAL: …"` |

### A.2 Native FDC3 plane

| Item | Value |
|---|---|
| Intent delivery | `fdc3.raiseIntent(intent, context, { appId })`, routed by the provider's broker (`handleFiredIntent` → `setIntentTarget`) |
| Intent result | Published by the handling app on a per-resolution IAB topic that the raiser's `getResult()` subscribes to |
| Resource stream intent | `platform.GetResourceStream:<channelId>` with context type `platform.resource.request` |
| Resource stream result | A PrivateChannel whose listener events drive the producer |
| Resource stream data | PrivateChannel broadcasts, relayed by the channel's provider, which the broker runs in the platform provider window, to the router |

### A.3 MCP (2026-07-28)

| Method, notification or result | Use |
|---|---|
| `server/discover` | How a client finds the server; there is no `initialize`. |
| `tools/list`, `tools/call` | The tool surface (section 10.4). |
| `resources/list`, `resources/read`, `resources/templates/list`, `completion/complete` | Resources, views and templates (sections 10.5, 10.8, 10.12). |
| `subscriptions/listen`, `notifications/subscriptions/acknowledged` | The only server-to-client stream (section 10.5). |
| `notifications/tools/list_changed`, `notifications/resources/list_changed`, `notifications/resources/updated` | On a listen stream, only the kinds granted. |
| `input_required` result, retried with `inputResponses` and `requestState` | Elicitation (section 10.6). |
| `tasks/get`, `tasks/update`, `tasks/cancel` | The tasks extension (section 10.7). |
| `notifications/progress` | On the call's own response stream (section 10.10). |
| The `io.modelcontextprotocol/ui` extension, `ui://` resources, `_meta.ui` on tools and resources | MCP Apps views (section 10.12). |

### A.4 FDC3 Desktop Agent Bridging

Connection: `hello` → `handshake` → `connectedAgentsUpdate` (or `authenticationFailed`). Answered: `findIntent`
(fan-out, `meta.sources`, `meta.errorSources`, `meta.errorDetails`), `raiseIntent` (two-phase: `raiseIntentResponse`, then
the result), and `open`, `findInstances`, `getAppMetadata` (answered `ResolverUnavailable`). Dropped: `broadcast` (no response
defined). PrivateChannel event messages: routed for a known result channel (section 11.10), otherwise ignored. Frame shapes come from the vendored bridging schemas.

---

### A.5 Container ↔ bridge FDC3 messages

Requests ride `platform/fdc3/remote` (provider → bridge, request/response); pushes for a remote result channel ride
`platform/fdc3/remote/channel` (bridge → provider, publish). They are the platform's own messages, not bridging frames,
with the FDC3 shapes (`AppIdentifier`, `AppIntent`, `IntentResolution`, `IntentResult`, the error literals) carried
inside them.

| Message (`type`) | Payload | Reply |
|---|---|---|
| `fdc3.remote.findIntent` | `{ intent, context?, resultType?, source? }` | `{ appIntent, sources?, errorSources?, errorDetails? }` |
| `fdc3.remote.findIntentsByContext` | `{ context, resultType?, source? }` | `{ appIntents: [..], sources?, errorSources?, errorDetails? }` |
| `fdc3.remote.raiseIntent` | `{ intent, context, app: { appId, instanceId?, desktopAgent? }, source? }` | `{ resolution?, result?: { context? \| channel? }, error?, errorDetail?, errorPhase?: "resolution" \| "result", source?: { desktopAgent } }` |
| `fdc3.remote.channelEvent` | `{ event: "addContextListener" \| "unsubscribe" \| "disconnect", channelId, desktopAgent, contextType? }` | `{ accepted, reason? }` |
| `fdc3.remote.channel.broadcast` (push) | `{ channelId, desktopAgent, context }` | — |
| `fdc3.remote.channel.closed` (push) | `{ channelId, desktopAgent, reason? }` | — |

- `source` names the raising container app (`{ appId, instanceId?, desktopAgent? }`). Only the provider may send these
  requests (section 11.9).
- `errorDetails` pairs positionally with `errorSources`. `error` is one of the specification's error literals;
  `errorDetail` is the human explanation, kept separate so the literal stays a literal.
- A channel crosses as `{ id, type, displayMetadata? }`, keyed with the creating agent's name (section 11.10).
- The provider correlates a remote answer back to the raise through a reserved field it stamps on its own copy of the
  context, `platform.remoteRaiseToken`, using the FDC3 "nothing" context type (`fdc3.nothing`) when the raise carried no
  context, so the token always rides something context-shaped.

## Appendix B: specification map

### B.1 MCP 2026-07-28, as the bridge uses it

| Feature | In the revision | Source |
|---|---|---|
| Lifecycle | No `initialize` and no session; version and client capabilities in each request's `_meta`; `server/discover` | SEP-2575, SEP-2567 |
| Tools | Deterministic `tools/list` order (SHOULD) | — |
| `structuredContent` | Any JSON value | SEP-2106 |
| Schemas | Any JSON Schema 2020-12 keywords | SEP-2106 |
| Caching hints | `ttlMs`, `cacheScope` required on list and read results | SEP-2549 |
| Change notifications and resource subscription | Only on a granted `subscriptions/listen` stream | SEP-2575 |
| Stream resumability | None: `Last-Event-ID` is not supported | changelog |
| Standard headers | `Mcp-Method` on all requests; `Mcp-Name` on `tools/call`, `resources/read`, `prompts/get` | SEP-2243 |
| Elicitation | Multi round-trip (`input_required`, `inputResponses`, `requestState`); titled single-select schemas | SEP-2322; titled enums from SEP-1330 (2025-11-25 changelog) |
| Tasks | The `io.modelcontextprotocol/tasks` extension | SEP-2663 |
| Sampling, logging | Deprecated | SEP-2577 |
| Progress | On the request's own response stream | changelog |
| Trace context | `traceparent`, `tracestate`, `baggage` reserved in `_meta` | SEP-414 |
| Icons | On tools and resources | SEP-973 (2025-11-25 changelog); present in the 2026-07-28 schema |
| Transport security | `Origin` validation (MUST), localhost binding (SHOULD), authentication (SHOULD) | transport page |
| UI extension | MCP Apps, `io.modelcontextprotocol/ui`, Stable revision 2026-01-26 | SEP-1865 |

### B.2 What the prototype serves

| Feature | Served |
|---|---|
| Tools, schemas, annotations, icons, resource links, caching hints | yes |
| Progress | yes (no assembled-host test pins it) |
| Resources, templates, completions | yes |
| `structuredContent` | any JSON value |
| Elicitation | yes (MRTR) |
| Tasks | yes (per-request extension) |
| Change notifications and resource subscription | yes (listen stream) |
| Sampling, logging | not offered |
| Trace context from `_meta` | read |
| MCP Apps views | yes (implemented; never seen on a rendering host) |
| Prompts, roots, pagination | not built |

---

## Appendix C: glossary

| Term | Meaning |
|---|---|
| **App-direct** | The development topology: apps register with the bridge directly. |
| **Approval window** | How long the user has to decide on a deferred write; separate from the raise deadline. |
| **Attested identity** | The sender identity the OpenFin runtime reports for a bus connection, stamped on each message by the bus hub, as opposed to the identity the message claims. |
| **Bus hub** | The provider of the `platform-bus` Channel in the platform provider window, which delivers each bus message per recipient under a policy (section 8.11). |
| **Launch ledger** | The provider's record of which window names under the router's uuid are apps the router launched (section 8.11). |
| **Binding** | How a capability reaches its app: an intent, a request topic, or a channel. |
| **Bridge** | The .NET process hosting the MCP and FDC3 bridging front doors. |
| **Container topology** | The topology meant for a real container: the platform provider aggregates registrations, the bridge enters through ingress, the router delivers. |
| **Deferral** | A pending result an app returns while the user decides; completed by `task.complete`. |
| **Demand count** | The number of subscribers to a resource, which starts and stops its producer. |
| **Front door** | A protocol endpoint that projects the registry: `/mcp`, `/fdc3`. |
| **Hosting-application allowlist** | Platform applications trusted to name the windows they create, so a window name can stand for an app. |
| **IAB** | The OpenFin inter-application bus. |
| **Interaction gate** | The neutral seam through which the core asks a human to pick or consent. |
| **Launch directory** | The bridge's store of launchable apps and their intents; hints, not contracts. |
| **Listen stream** | A held-open 2026-07-28 `subscriptions/listen` request carrying change notifications. |
| **Merged tool** | One tool name offered by several apps, shown once with a `targetAppId` argument. |
| **MRTR** | Multi round-trip requests: the 2026-07-28 pattern for asking the client for input mid-call. |
| **Native plane** | Delivery over the container's own FDC3 API, brokered by the platform provider, rather than the platform bus. |
| **Platform provider** | The OpenFin platform provider window (hidden under OpenFin): registry, interop broker (FDC3's Desktop Agent, which brokers intents and hosts PrivateChannels), ingress, lifecycle. |
| **Router window** | The window of a separate OpenFin application (visible in the prototype) that delivers invocations, launches apps and consumes native resource streams. |
| **Surface** | A front end mounted by the bridge's host through the protocol-surface seam. |
| **TTL** | The heartbeat silence after which a registration is evicted. |
| **View** | A renderable HTML presentation an app declares for its tools, projected as an MCP Apps `ui://` resource. |
| **Visibility** | Who may call a tool: the model, a view (`app`), or both. |