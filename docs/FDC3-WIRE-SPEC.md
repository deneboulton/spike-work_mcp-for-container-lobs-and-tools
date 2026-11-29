# FDC3 wire specification — what this bridge serves, and what it requires of you

For a team building a client **outside** the OpenFin container, with no access to this repo.
Everything here is written from the **server's** side: *this is what we send, this is what we
require, this is how we fail.* You should be able to write a conforming client from this
document alone.

## This is a WebSocket surface, not an HTTP API

The FDC3 surface is **one WebSocket endpoint** carrying **FDC3 Desktop Agent Bridging**
envelopes:

```
ws://localhost:7346/fdc3
```

There is no REST here. No `POST /intents`, no path per operation, no status codes carrying
meaning. Every interaction is a JSON frame of the form `{ type, payload, meta }` sent as a
WebSocket **text** message, and correlation is by UUIDs inside `meta` — not by the transport.
A single socket multiplexes any number of in-flight exchanges in both directions, and **you
open the socket but the bridge sends the first message**: an HTTP client that opens a
connection and posts a request is not speaking this protocol.

The only HTTP this server exposes is:

| Method + path | What it is |
|---|---|
| `GET /healthz` | Liveness. `200 {"status":"ok"}` if the process is up. |
| `GET /readyz` | Readiness **verdict plus the live configuration**, including `fdc3Agents` (every connected agent's assigned name, state and last-seen) and `fdc3Limits` (every bound and timeout as this process is actually running them). `503` when the surface is misconfigured — see [Readiness](#8-readiness-and-what-it-tells-you). |
| `POST /fdc3/validate` | **For you, while building.** Send one frame as the body; get the vendored schema's verdict back as JSON — `valid`, the schema(s) it was held to, and the first violations when it failed. `?direction=bridge-to-agent` checks a frame you *parse* instead. See [8.1](#81-post-fdc3validate-the-schemas-verdict-before-you-connect). |
| `POST/GET/DELETE /mcp` | An unrelated surface: Model Context Protocol over streamable HTTP, for AI clients. Nothing in this document applies to it. |
| `GET /fdc3` **without** an `Upgrade: websocket` header | `400 Bad Request`, body `expected a websocket upgrade`. This is the whole of `/fdc3`'s HTTP behaviour. |

## Every agent is served identically. One agent is not connected.

**You are a peer here, not a guest.** This bridge routes between all connected Desktop Agents
symmetrically: your apps are discovered the same way any other agent's are, your raises are
forwarded the same way, and no agent is privileged in resolution, ordering or collation. Nothing
in this document is specific to who you are.

There is exactly one thing about this deployment you cannot infer from the standard, and it is
worth a paragraph up front because it is easy to build the wrong model around. The standard says:

> "This Standard assumes that Desktop Agent Bridging is implemented via a **standalone**
> 'bridge' which each agent connects to and will use to route messages to or from other
> agents."
> — `agent-bridging/spec.md`

This bridge is **co-hosted** rather than standalone: the same process also fronts one Desktop
Agent — an OpenFin container, which you will see as the agent name `openfin-container` — that
reaches it in-process instead of over a socket.

**The only consequence for you is that one agent is absent from the agent list while still
appearing everywhere else.** `allAgents` reports **socket-connected** agents, so a co-hosted agent
is not in it, is never announced joining or leaving, and cannot be watched for liveness that way —
yet it is a normal `desktopAgent` value on candidates and a normal raise target. Measured, with one
other agent connected: `allAgents: ["probe-one"]`, while `findIntent` returned apps stamped
`openfin-container`.

So, two rules that are good practice against *any* bridge and required against this one:

- **Treat the `desktopAgent` on a candidate as authoritative on its own.** Never resolve it against
  `allAgents` and discard what is missing.
- **Use `findIntent` to answer "are those apps there?"**, not the connected-agents list.

Two smaller notes. A co-hosted agent's name is **permanently reserved** — ask for `openfin-container`
and you are assigned something else (measured: `openfin-container-2`, close enough to mislead, so
compare assigned names exactly rather than by pattern). And its `meta.source.desktopAgent` is
stamped from configuration rather than, as the standard puts it, "based on the connection that the
message was received from" — there being no connection. The anti-spoofing guarantee is unaffected:
the name is unassignable, so no connected agent can send under it.

None of this is detectable by validating frames — it is a property of the deployment, not the wire.

## The scope is intent workflows, and here is the whole inventory

The standard defines twelve message exchanges:

> "The exchanges defined are: `broadcast`, `findInstances`, `findIntent`,
> `findIntentsByContext`, `getAppMetadata`, `open`, `raiseIntent`, and the `PrivateChannel.*`
> messages."
> — `agent-bridging/spec.md`

This bridge serves **intent workflows** — discovery, raising, and the result a raise hands back —
and that scope decides every row below. Nothing here is a partial implementation of something
larger; the exchanges outside the scope are refused or dropped deliberately, and consistently.

| Exchange | Here | What you do about it |
|---|---|---|
| `findIntent` | ✅ served | — |
| `findIntentsByContext` | ✅ served | — |
| `raiseIntent` | ✅ served | Must be pre-targeted, per the standard |
| `PrivateChannel.broadcast` / `.onAddContextListener` / `.onUnsubscribe` / `.onDisconnect` | ✅ served | **Only for a channel handed back as an intent result.** There is no `getOrCreateChannel` here, so a private channel only ever reaches you as the `Channel` arm of an `IntentResult` |
| `open` | ⛔ refused | `ResolverUnavailable`. Launching an app *without* an intent is outside the scope; raising at a candidate with no `instanceId` already launches it |
| `findInstances` | ⛔ refused | `ResolverUnavailable`. `findIntent` candidates carry `instanceId` when running — that is your instance information |
| `getAppMetadata` | ⛔ refused | `ResolverUnavailable`. A `findIntent` candidate **is** an `AppMetadata` |
| `broadcast` (user/app channels) | 🔇 dropped | No response frame exists in the standard for it. Your broadcast reaches nothing and you are told nothing |
| `PrivateChannel.eventListenerAdded` / `.eventListenerRemoved` | 🔇 dropped | Also "Request only". They exist to let a creator suppress events nobody listens for; this bridge always forwards |

The ⛔ rows fail you fast rather than hanging you — that distinction, and why the 🔇 rows are
silent instead, is [§7](#7-what-we-do-not-send-and-do-not-implement). **User and app channels are
not implemented at all**, though channel *state* is still synchronised at connect because the
connection protocol requires it to connect at all
([1.4](#14-step-3-handshake-you-to-bridge)).

> ### ⚠️ Read this before you build: Desktop Agent Bridging is `@experimental`
>
> Quoted verbatim from the vendored standard
> (`spec/fdc3/v2.2.3/website/docs/agent-bridging/spec.md`):
>
> > "Desktop Agent Bridging is an experimental feature added to FDC3 in 2.1, hence, its
> > design may change in the future and it is exempted from the FDC3 Standard's normal
> > versioning and deprecation polices in order to facilitate any necessary change."
>
> and:
>
> > "As such, it is currently optional for the purposes of compliance and is exempted from
> > the normal versioning and deprecation polices in order to facilitate any refinement
> > needed."
>
> Practical consequence for you: **breaking wire changes may arrive without a major FDC3
> release.** Pin the version you built against, keep your frame construction and parsing in
> one module, and expect to migrate. This bridge implements exactly **one** FDC3 revision at
> a time; today that is **v2.2.3**, and it advertises `supportedFDC3Versions: ["2.2"]` in its
> opening frame. Check that field on every connection rather than assuming it.

Every claim below about a message shape, field name, required-ness, enum member or
recommended timeout is checked against the verbatim vendored spec under
`spec/fdc3/v2.2.3/` and cited with its path. Claims about *this bridge's* behaviour (limits,
defaults, which literals it actually emits, what it does not implement) are checked against
the implementation.

---

## Contents

- [Every agent is served identically. One agent is not connected.](#every-agent-is-served-identically-one-agent-is-not-connected)
- [The scope is intent workflows, and here is the whole inventory](#the-scope-is-intent-workflows-and-here-is-the-whole-inventory)
- [1. Connecting](#1-connecting)
  - [1.1 The endpoint and its binding](#11-the-endpoint-and-its-binding)
    - [If your Desktop Agent lives in a browser page](#if-your-desktop-agent-lives-in-a-browser-page)
  - [1.2 The lifecycle, end to end](#12-the-lifecycle-end-to-end)
  - [1.3 Step 2, `hello` (bridge to you)](#13-step-2-hello-bridge-to-you)
  - [1.4 Step 3, `handshake` (you to bridge)](#14-step-3-handshake-you-to-bridge)
  - [1.5 Step 4: authentication, and the name you are *given*](#15-step-4-authentication-and-the-name-you-are-given)
  - [1.6 Step 6, `connectedAgentsUpdate` (bridge to everyone)](#16-step-6-connectedagentsupdate-bridge-to-everyone)
  - [1.7 Step 7: departures](#17-step-7-departures)
  - [1.8 Connection state machine](#18-connection-state-machine)
  - [1.9 Connection failure variants](#19-connection-failure-variants)
- [2. The envelope, field by field](#2-the-envelope-field-by-field)
  - [2.1 The four envelopes and two error variants](#21-the-four-envelopes-and-two-error-variants)
  - [2.2 `meta` fields by direction](#22-meta-fields-by-direction)
  - [2.3 Identity types](#23-identity-types)
  - [2.4 Rules that bite](#24-rules-that-bite)
- [3. The intent surface](#3-the-intent-surface)
  - [3.1 `findIntent`](#31-findintent)
  - [3.2 `findIntentsByContext`](#32-findintentsbycontext)
  - [3.3 `raiseIntent`: the two-phase exchange](#33-raiseintent-the-two-phase-exchange)
  - [3.4 `IntentResult`: all three arms](#34-intentresult-all-three-arms)
  - [3.5 The channel arm: the four `PrivateChannel.*` frames](#35-the-channel-arm-the-four-privatechannel-frames)
  - [3.6 Serving what the bridge asks *you*](#36-serving-what-the-bridge-asks-you)
- [4. Discovery semantics you will otherwise get wrong](#4-discovery-semantics-you-will-otherwise-get-wrong)
- [5. Failure: the whole surface](#5-failure-the-whole-surface)
  - [5.1 The closed 24-member error union](#51-the-closed-24-member-error-union)
  - [5.2 Every literal this bridge emits, and what provokes it](#52-every-literal-this-bridge-emits-and-what-provokes-it)
  - [5.3 Malformed frames: two different treatments](#53-malformed-frames-two-different-treatments)
  - [5.4 Partial fan-out results](#54-partial-fan-out-results)
  - [5.5 Quotas, and how to back off](#55-quotas-and-how-to-back-off)
  - [5.6 The frame-size ceiling](#56-the-frame-size-ceiling)
  - [5.7 Deadlines that close your socket](#57-deadlines-that-close-your-socket)
  - [5.8 Name collisions](#58-name-collisions)
  - [5.9 Duplicate `requestUuid`: a hazard you own](#59-duplicate-requestuuid-a-hazard-you-own)
  - [5.10 Shutdown, half-open sockets, and an absent container](#510-shutdown-half-open-sockets-and-an-absent-container)
  - [5.11 Client-side error handling and retry](#511-client-side-error-handling-and-retry)
- [6. Every timeout and limit](#6-every-timeout-and-limit)
- [7. What we do NOT send and do NOT implement](#7-what-we-do-not-send-and-do-not-implement)
- [8. Readiness, and what it tells you](#8-readiness-and-what-it-tells-you)
- [9. A working reference client](#9-a-working-reference-client)
- [A note on provenance](#a-note-on-provenance)

---

## A note on provenance

Two different kinds of claim appear in this document, and they are evidenced differently.

**Claims about the standard** are quoted verbatim from the vendored copy of FDC3 v2.2.3 under
`spec/`, with the file named. Nothing here is written from memory of the spec.

**Claims about this bridge's bytes** are held to `docs/wire-capture.json`, produced by driving a
running bridge with two real agents and the demo desk:

```bash
npm run capture:wire -- --check
```

Two strengths of evidence, and it is worth knowing which you are reading. Most `bridge → you`
examples are **verbatim captures**, pasted from that file. A few are **composites** that stage
something a single run does not produce — [5.4](#54-partial-fan-out-results) shows two agents
failing in two different ways, where the capture has one. Every one of them, verbatim or
composite, is **structurally checked**: `--check` re-reads this document, extracts each JSON
example, and fails if it shows a member the bridge did not send. So a composite may name agents
that never existed, but it cannot invent a field. **Run it after changing anything on the wire.**

This exists because prose is not evidence, and this document proved it. An example here once
claimed to be "exact bytes as the bridge sends them" while the bridge had, on every connection
it had ever served, advertised `supportedFDC3Versions: ["2.2","2.2"]` — a duplicate caused by a
configuration-binding defect. The audit that verified all 36 spec quotes could not catch it,
because it compared this document against the *standard* rather than against the *process*. The
same pass found two further inventions: a `demo.fx.orderAck` result context no desk ever sent
([3.3](#33-raiseintent-the-two-phase-exchange)), and a timestamp precision stated as exactly
seven digits when trailing zeros are trimmed ([1.3](#13-step-2-hello-bridge-to-you)).

Examples showing what **you** send are constructed, not captured — they are inputs, and the
bridge's acceptance of them is asserted by the test suites rather than by a recording.

A third kind appears once, in the close-code table in [1.9](#19-connection-failure-variants): two rows whose
**reason text** is observed but whose **numeral** is the .NET status enum, because the assembled-host
suite runs over an in-process transport with no RFC 6455 framing. That row says so where it stands.
It is called out here because "captured" and "asserted" are different strengths of evidence, and
this document's whole argument is that you should be able to tell which one you are reading.

---

## 1. Connecting

### 1.1 The endpoint and its binding

| Fact | Value |
|---|---|
| URL | `ws://localhost:7346/fdc3` |
| Who connects | **You do.** The bridge is the WebSocket *server*; it never dials out to an agent. |
| Binding | The server listens on `http://localhost:7346` only — loopback. |
| Subprotocol | None requested, none required. Do not send `Sec-WebSocket-Protocol`. |
| Frame type | WebSocket **text**, UTF-8 JSON. One frame = exactly one message. |
| Off switch | The route is **not mapped at all** when the surface is disabled, so you get a `404`, not a rejection on an accepted socket. |

Loopback is the standard's requirement:

> "The bridge MUST run on the same machine as the Desktop Agents, and the websocket MUST be
> bound to the loopback adapter IP address (127.0.0.1), ensuring that the websocket is not
> exposed to wider networks."
> — `spec/fdc3/v2.2.3/website/docs/agent-bridging/spec.md`

**Two things follow that you must plan for.**

First, **you cannot discover us by scanning.** The standard says:

> "Bridge implementations SHOULD default to binding the websocket server to a port in the
> recommended port range 4475 - 4575, enabling simple discovery of a running bridge via
> attempting socket connections to ports in that range…"
> — ibid.

We knowingly deviate: `/fdc3` is co-hosted on this process's existing listener (one process,
one port, one lifecycle), which is **outside** 4475–4575. **Configure the URL; do not scan.**
A client that only knows how to scan the recommended range will never find this bridge.

Second, **loopback is not an authorisation boundary.** Every process on the desktop can open
this socket. The standard offers optional JWT authentication for exactly that reason; see
[1.5](#15-step-4-authentication-and-the-name-you-are-given).

#### If your Desktop Agent lives in a browser page

A Desktop Agent need not be a desktop process, and this bridge supports the shape where it is
not: **a web portal page hosting its own JavaScript Desktop Agent** on behalf of the child apps
it frames. Everything else in this document applies to you unchanged — you are a peer like any
other, you dial the socket, you get `hello`.

Two facts are worth having up front, because neither is in the standard.

**`ws://localhost` is reachable from an `https://` page.** Loopback is a potentially-trustworthy
origin, so mixed-content blocking does not apply and no browser flag is needed. *Measured, not
assumed:* from `https://example.com` in a current browser, `new WebSocket('ws://localhost:7346/fdc3')`
connected and received `hello` with no console warning and `isSecureContext === true`.

**You may need to be on an allowlist.** A WebSocket handshake is not subject to CORS — the browser
sends `Origin` but enforces nothing on it — so without a local policy any page the user visits could
complete the connection protocol and raise intents across their desktop. This bridge therefore
supports an operator-configured origin allowlist (`Fdc3:AllowedOrigins`):

| Situation | What happens |
|---|---|
| No allowlist configured (**the default**) | Every origin admitted. |
| Allowlist configured, your origin on it | Admitted. |
| Allowlist configured, your origin not on it | **`403 Forbidden` on the HTTP handshake**, body `origin not allowed`. No socket, so no close code and no `hello` — see [1.9](#19-connection-failure-variants). |
| No `Origin` header sent at all | Admitted regardless of the allowlist. This is how native agents are unaffected; browsers cannot use it, since they always send the header. |

Matching is on the whole origin — scheme, host and port — case-insensitively, with a trailing
slash tolerated. **There are no wildcards.** `https://portal.example.com` does not admit
`https://app.portal.example.com`, nor `http://portal.example.com` (different scheme), nor
`https://portal.example.com:8443` (different port). If you are deployed across several hosts or
environments, every origin must be listed. `GET /readyz` reports the list actually in force under
`fdc3Limits.allowedOrigins`, which is the fastest way to settle an argument about what the process
bound versus what someone believes they shipped.

Note what this is not: because an absent header is admitted, any *native* process can decline to
send one and walk past the allowlist. It scopes browsers, which is the threat it is for. Your
authorisation boundary is still JWT authentication ([1.5](#15-step-4-authentication-and-the-name-you-are-given)).

If the socket is refused or dropped, the standard's own retry guidance applies:

> "the Desktop Agent SHOULD reset to the beginning of the range, SHOULD pause its attempts to
> connect and resume later (a minimum wait period of 5 seconds SHOULD be used)"
> — ibid.

and

> "Desktop Agents SHOULD be capable of connecting to the bridge once they are already running
> (rather than purely at startup)."
> — ibid.

Both apply here. The bridge may start after you, or restart under you. Reconnect on a
**≥ 5 s** backoff, and treat a reconnect as a **fresh session** — see
[5.10](#510-shutdown-half-open-sockets-and-an-absent-container).

### 1.2 The lifecycle, end to end

```mermaid
sequenceDiagram
    autonumber
    participant C as Your client
    participant B as Bridge (/fdc3)
    participant P as Other connected agents

    C->>B: WebSocket upgrade (step 1)
    Note over B: socket accepted#59; a session exists but has no name
    B->>C: hello {desktopAgentBridgeVersion, supportedFDC3Versions, authRequired, authToken?}
    Note over C: verify type === "hello" && payload.desktopAgentBridgeVersion<br/>check supportedFDC3Versions#59; note authRequired
    C->>B: handshake {implementationMetadata, requestedName, channelsState, authToken?}<br/>meta{requestUuid: H, timestamp}
    Note over B: steps 3-6 run as ONE atomic unit:<br/>authenticate → assign a name → merge channel state → announce
    B->>C: connectedAgentsUpdate {addAgent: "<assigned>", allAgents, channelsState?}<br/>meta{requestUuid: H, responseUuid, timestamp}
    B->>P: connectedAgentsUpdate {addAgent: "<assigned>", allAgents, channelsState?}
    Note over C: YOU ARE NOW ACTIVE.<br/>Your name is payload.addAgent — not what you requested.
    C--xB: socket closes (either side)
    B->>P: connectedAgentsUpdate {removeAgent: "<assigned>", allAgents}<br/>meta{requestUuid === responseUuid}
```

Three properties of this flow are counter-intuitive and are worth stating as rules:

1. **You dial; the bridge speaks first.** The connection is always yours to open — the
   standard has "the bridge acting as the websocket server and each connected Desktop Agent
   as a client" (`agent-bridging/spec.md`), and the bridge never dials out to you. But once
   your socket is accepted, `hello` arrives unsolicited: do not send anything until you have
   seen it. Those are separate facts, and reading the second as "the bridge connects to me"
   is the classic misreading of this protocol.
2. **The bridge assigns your name.** `handshake.payload.requestedName` is a *proposal*. The
   name you actually hold arrives later, in `connectedAgentsUpdate.payload.addAgent`.
3. **Your join is announced to everybody**, and so is your departure. Agent population is
   not private between you and the bridge.

### 1.3 Step 2, `hello` (bridge to you)

Schema: `spec/fdc3/v2.2.3/packages/fdc3-schema/schemas/bridging/connectionStep2Hello.schema.json`.

Exact bytes as the bridge sends them (pretty-printed here; on the wire it is one compact
line):

```json
{
  "type": "hello",
  "payload": {
    "desktopAgentBridgeVersion": "0.1.0",
    "supportedFDC3Versions": ["2.2"],
    "authRequired": false
  },
  "meta": {
    "timestamp": "2026-07-30T09:14:02.1174820+00:00"
  }
}
```

| Field | Type | Required | Notes |
|---|---|---|---|
| `type` | `"hello"` | ✔ | |
| `payload.desktopAgentBridgeVersion` | string | ✔ | **This bridge's** version, not FDC3's. Currently `0.1.0`. Log it; do not branch on it. |
| `payload.supportedFDC3Versions` | string[] | ✔ | Exactly one entry today: `["2.2"]`. Note the shouty spelling — `supportedFDC3Versions`, not `supportedFdc3Versions`. |
| `payload.authRequired` | boolean | ✔ | Default configuration is `false`. |
| `payload.authToken` | string | ✕ | The **bridge's own** JWT, so you can verify *us*. Absent in the default configuration (no verifier ships), so plan for its absence. |
| `meta.timestamp` | ISO 8601 date-time | ✔ | The only `meta` member on this message — `additionalProperties: false` and `required: ["timestamp"]`. There is no `requestUuid`, because `hello` answers nothing. |

**Validate that you reached a bridge**, using the check the standard prescribes:

> "A Desktop Agent can use the structure of this message to determine that it has connected to
> a Desktop Agent Bridge (i.e by checking `msg.type === "hello" && msg.payload.desktopAgentBridgeVersion`)"
> — `agent-bridging/spec.md`

**Timestamps** — *captured from a live session, not inferred.* The bridge serialises every
`timestamp` as ISO 8601 extended format with an explicit UTC offset (**`+00:00`**, never `Z`)
and **up to seven** fractional-second digits, e.g. `2026-07-31T12:58:12.7951432+00:00`.

**The count varies, and that is the trap.** Trailing zeros are trimmed, so a frame whose
fraction happens to end in one carries six digits — `2026-07-31T12:52:51.420052+00:00` is a
real `hello` from the same run as the seven-digit example above. In one 16-frame capture, two
frames were short. A client that pins `\.\d{7}` therefore rejects roughly one frame in eight,
intermittently, in a way that looks like a bridge fault. Which is the general rule below.

Two things follow, and the second catches people out:

- **Parse it as a date-time; never pattern-match it.** The offset form and the fractional
  precision are consequences of the server's serialiser, not guarantees of this protocol.
- **Seven fractional digits is more than a milliseconds-only parser expects.** Anything
  RFC 3339-conformant handles it (JavaScript's `Date.parse`, `java.time.OffsetDateTime`,
  Python's `datetime.fromisoformat` on 3.11+); a hand-rolled `%Y-%m-%dT%H:%M:%S.%f` or a
  strict `SSS` millisecond pattern will not.

Inbound, the bridge accepts any value your JSON date-time parser would produce, including the
`Z` form (`2026-07-30T09:14:02.000Z`).

### 1.4 Step 3, `handshake` (you to bridge)

Schema: `…/bridging/connectionStep3Handshake.schema.json`. Required payload members:
`implementationMetadata`, `requestedName`, `channelsState`. Required meta:
`requestUuid`, `timestamp`.

The minimum frame this bridge accepts:

```json
{
  "type": "handshake",
  "payload": {
    "implementationMetadata": {
      "fdc3Version": "2.2",
      "provider": "acme-desktop",
      "providerVersion": "3.1.0",
      "optionalFeatures": {
        "OriginatingAppMetadata": false,
        "UserChannelMembershipAPIs": false,
        "DesktopAgentBridging": true
      }
    },
    "requestedName": "acme",
    "channelsState": {}
  },
  "meta": {
    "requestUuid": "0f0c02b6-2d5a-4a3f-9f0e-2f6bb9c9d1aa",
    "timestamp": "2026-07-30T09:14:02.204Z"
  }
}
```

| Field | Type | Required | Notes |
|---|---|---|---|
| `payload.implementationMetadata.fdc3Version` | string | ✔ | Numeric semver, e.g. `2.2`. |
| `payload.implementationMetadata.provider` | string | ✔ | Your implementation's name. Logged, and republished to every other agent in `allAgents`. |
| `payload.implementationMetadata.providerVersion` | string | ✕ | |
| `payload.implementationMetadata.optionalFeatures` | object | ✔ | **All three members are required** by the schema: `OriginatingAppMetadata`, `UserChannelMembershipAPIs`, `DesktopAgentBridging`. Note the PascalCase keys — they are literal. Omitting one makes the frame malformed and **costs you the socket** (see [5.3](#53-malformed-frames-two-different-treatments)). |
| `payload.requestedName` | string | ✔ | A *proposal*. See [1.5](#15-step-4-authentication-and-the-name-you-are-given) and [5.8](#58-name-collisions). |
| `payload.channelsState` | `Record<string, Context[]>` | ✔ | Your User and App channel state — "a mapping of channel id to an array of Context objects, one per type found in the channel, most recent first" (`agent-bridging/spec.md`). **`{}` is valid and is the honest value if you have no channels.** The member itself is required; omitting it is malformed. |
| `payload.authToken` | string | ✕ | Send only when `hello.payload.authRequired` was `true`. |
| `meta.requestUuid` | string | ✔ | Version-4 UUID recommended by the standard. **Keep it**: the bridge quotes it back on the `connectedAgentsUpdate` that names you, and that is how you recognise your own join. |
| `meta.timestamp` | ISO 8601 | ✔ | |

`channelsState` is merged into the bridge's own view and republished, per the standard's
verbatim merge algorithm (existing state wins; previously unseen context types are appended).
This bridge implements that merge, but note the scope: **channel state synchronisation is
part of connecting; channel *messaging* is not implemented** — see
[section 7](#7-what-we-do-not-send-and-do-not-implement).

### 1.5 Step 4: authentication, and the name you are *given*

**Authentication.** When `hello.payload.authRequired` is `true`, put a JWT in
`handshake.payload.authToken`. The standard's payload shape:

```json
{ "sub": "65141135-7200-47d3-9777-eb8786dd31c7", "iat": "2022-07-06T10:11:43.492Z" }
```

> "Note that the `sub` SHOULD be a UUID that does NOT need to match the name requested by the
> Desktop Agent. It will be used to identify the key pair that should be used to validate the
> JWT token."
> — `agent-bridging/spec.md`

**As shipped, this bridge has no JWT verifier.** The consequences are asymmetric and both
matter to you:

- With `authRequired: false` (the default), **any local process is admitted**. Do not treat
  a successful connection as evidence that anything was authenticated.
- With `authRequired: true` and no verifier composed in, the bridge **fails closed**: it
  advertises `authRequired: true`, accepts your socket, and refuses **every** handshake.
  `/readyz` reports `503` in that configuration precisely because everything else looks
  healthy.

**Failure frame.** A refused handshake gets `authenticationFailed`, then the socket closes.

```json
{
  "type": "authenticationFailed",
  "payload": { "message": "authentication is required but no verifier is configured" },
  "meta": {
    "requestUuid": "0f0c02b6-2d5a-4a3f-9f0e-2f6bb9c9d1aa",
    "responseUuid": "c1f1a0d2-77b1-4e0a-9c1c-9f7ee0bdb501",
    "timestamp": "2026-07-30T09:14:02.2318190+00:00"
  }
}
```

> "If the signature can't be verified, the bridge should respond with the below
> authentication failed message and the socket should be disconnected by the bridge"
> — `agent-bridging/spec.md`

So: **this frame is always immediately followed by a close.** There is no retry window on the
same socket. The close status is `1008` (policy violation), and the close reason carries the
same message truncated to fit RFC 6455's 123-byte limit.

*A schema subtlety, since you may read the file and conclude otherwise:*
`connectionStep4AuthenticationFailed.schema.json`'s own base declares `required: ["type","meta"]`,
which reads as making `payload` optional. It is not — the file `allOf`s
`connectionStep.schema.json`, whose `required` is `["type","payload","meta"]`, and the intersection
of an `allOf` is the binding constraint. This bridge always sends `payload.message`.

`payload.message` is **for your log, not your control flow.** It deliberately does not
disclose *which* check failed — unknown key, bad signature, or a name that could not be
granted all produce the same class of message. On a socket any local process can probe, a
precise failure would be a free oracle. Two distinct causes reach you as
`authenticationFailed` today:

| Cause | `payload.message` |
|---|---|
| Authentication failed (or `authRequired` with no verifier) | the authenticator's message, e.g. `authentication is required but no verifier is configured` |
| The requested name could not be granted under `reject` policy | `the requested agent name is unavailable` |

**Name assignment.** On success:

> "the Desktop Agent Bridge should assign the Desktop Agent the name requested in the
> `handshake` message, unless another agent is already connected with that name in which case
> it should generate a new name which MAY be derived from the requested name. Note that the
> assigned name is not communicated to the connecting agent until step 6."
> — `agent-bridging/spec.md`

and, normatively:

> "The bridge is ultimately responsible for assigning each Desktop Agent a name and for
> routing messages using those names. Desktop Agents MUST accept the name they are assigned by
> the bridge."
> — ibid.

**What this bridge does to your requested name, in order:**

1. **Sanitises it.** Characters outside `[A-Za-z0-9]`, `-`, `_`, `.` are replaced with `-`;
   the result is trimmed of leading/trailing `-`, capped at **64 characters**, and an
   empty/blank request becomes `agent`. (The standard states no charset rule; this is a local
   choice, made narrow because names appear in structured identifiers where `/` and `:` are
   structure, and a name able to forge structure is a hazard.)
2. **Checks it is free.** Taken names include every connected agent's name **and the
   container's own reserved name, `openfin-container`**, which is permanently claimed. That
   name belongs to the container's Desktop Agent, which runs *inside* the OpenFin container and
   has no socket to this bridge — the bridge answers on its behalf, so no connecting agent may
   be assigned the name and impersonate it. Ask to be called `openfin-container` and you will be
   called something else.
3. **Derives or refuses**, per `DuplicateNamePolicy` — see [5.8](#58-name-collisions).

**Design your client so the assigned name is the only name it uses.** Everything the bridge
routes — `meta.source.desktopAgent` on requests forwarded to you, the `desktopAgent` on app
identifiers, the target of a raise aimed at you — uses the assigned name.

### 1.6 Step 6, `connectedAgentsUpdate` (bridge to everyone)

Schema: `…/bridging/connectionStep6ConnectedAgentsUpdate.schema.json`. `required: ["allAgents"]`;
`addAgent`, `removeAgent` and `channelsState` are all optional, because one message shape
serves joins and leaves alike.

Your join, as you receive it:

```json
{
  "type": "connectedAgentsUpdate",
  "payload": {
    "addAgent": "acme",
    "allAgents": [
      {
        "fdc3Version": "2.2",
        "provider": "acme-desktop",
        "providerVersion": "3.1.0",
        "optionalFeatures": {
          "OriginatingAppMetadata": false,
          "UserChannelMembershipAPIs": false,
          "DesktopAgentBridging": true
        },
        "desktopAgent": "acme"
      }
    ]
  },
  "meta": {
    "requestUuid": "0f0c02b6-2d5a-4a3f-9f0e-2f6bb9c9d1aa",
    "responseUuid": "6a0c4c6e-9f3f-4a01-8bb4-0e5b6d0f1e77",
    "timestamp": "2026-07-30T09:14:02.2405510+00:00"
  }
}
```

| Field | Type | Required | Notes |
|---|---|---|---|
| `payload.addAgent` | string | ✕ | Set on a join. *"Should be set when an agent first connects to the bridge and provide its assigned name."* **This is where you learn your own name.** |
| `payload.removeAgent` | string | ✕ | Set on a leave. |
| `payload.allAgents` | `DesktopAgentImplementationMetadata[]` | ✔ | Every currently-**socket-connected** agent's handshake metadata **plus a required `desktopAgent`** carrying the bridge-assigned name. Ordered by name. **`openfin-container` is never in this array** — it has no socket, and yet its apps are the ones most of your candidates will name. See [Every agent is served identically](#every-agent-is-served-identically-one-agent-is-not-connected); this is the single place that framing is most likely to break a client. |
| `payload.channelsState` | `Record<string, Context[]>` | ✕ | The merged state, *"SHOULD only be set when an agent is connecting to the bridge"*. This bridge sets it on joins when the merged state is non-empty, and **omits it on leaves** — *"If any agents remain connected, then the `channelState` does not change and can be omitted."* |
| `meta.requestUuid` | string | ✔ | On a join, **the same value as your `handshake`'s `requestUuid`** — *"For a new connection, should be the same as the handshake requestUuid."* This is your correlation. |
| `meta.responseUuid` | string | ✔ | Fresh per message. |
| `meta.timestamp` | ISO 8601 | ✔ | |

**How to recognise your own join, precisely:** a `connectedAgentsUpdate` whose
`meta.requestUuid` equals your handshake's `requestUuid` **and** whose `payload.addAgent` is
present. Both conditions: you will also receive `connectedAgentsUpdate` frames for *other*
agents joining and leaving, which carry unrelated uuids.

You will keep receiving this message for the life of the connection. Treat it as your live
view of the desktop's agent population.

### 1.7 Step 7: departures

The same message, with `removeAgent`, broadcast to every **remaining** agent:

```json
{
  "type": "connectedAgentsUpdate",
  "payload": {
    "removeAgent": "acme",
    "allAgents": []
  },
  "meta": {
    "requestUuid": "9be1c2e4-5f0a-4d2b-8f22-31b0b3a4c8e1",
    "responseUuid": "9be1c2e4-5f0a-4d2b-8f22-31b0b3a4c8e1",
    "timestamp": "2026-07-30T09:31:44.5501120+00:00"
  }
}
```

Note `requestUuid === responseUuid` — *"Should be the same as the responseUuid for a
disconnection"*, because a departure answers no request.

Two behaviours to plan for:

- **You do not receive your own departure notice.** By the time the broadcast goes out your
  name has been removed from the routing table and your socket is being closed. Learn about
  your own disconnection from the socket, not from a frame.
- **When the last agent leaves, nothing is broadcast at all** and the bridge discards its
  merged channel state — *"if the last agent disconnects the bridge SHOULD discard its
  internal `channelState`, instead of issuing the update."*

### 1.8 Connection state machine

The bridge tracks each socket through these states. Names here are the bridge's own; you
cannot observe them on the wire, but every timeout and every close you *can* observe is a
transition in this machine, and `/readyz` reports the current state per agent.

```mermaid
stateDiagram-v2
    [*] --> Connecting: socket accepted, hello sent
    Connecting --> Authenticating: handshake received
    Connecting --> Rejected: non-handshake frame first
    Connecting --> Rejected: undecodable / oversized frame
    Connecting --> Rejected: schema-invalid frame (Fdc3:InboundSchemaCheck=refuse only)
    Connecting --> Rejected: HandshakeTimeoutMs elapsed (10s)
    Authenticating --> Rejected: auth failed → authenticationFailed + close
    Authenticating --> Rejected: name refused (reject policy) → authenticationFailed + close
    Authenticating --> Rejected: HandshakeTimeoutMs elapsed
    Authenticating --> Active: name assigned, channel state merged, join announced
    Active --> Degraded: silent past AgentTtlMs (60s)
    Active --> Degraded: outbound queue full (OutboundQueueDepth = 256)
    Degraded --> Active: any inbound frame AND queue below its bound
    Degraded --> Active: queue drained (sweep-observed)
    Degraded --> Draining: DegradedGraceMs elapsed (30s)
    Active --> Draining: socket closed, protocol error, or bridge shutdown
    Draining --> Closed: queued frames flushed within DrainTimeoutMs (2s), then close
    Rejected --> [*]
    Closed --> [*]

    note right of Degraded
      Still fully served: still in fan-out,
      still routable, recovers automatically.
      Not reported as unhealthy.
    end note
    note right of Rejected
      Never joined ⇒ no join was announced,
      so no departure is announced either.
    end note
```

Two facts worth internalising:

- **`Degraded` is not a failure.** A degraded agent stays in discovery fan-out and stays a
  valid raise target; it recovers on its next frame provided its outbound queue is no longer
  at its bound. You cannot observe the state, and you do not need to.
- **Every time-driven transition is observed by a periodic sweep** running every
  `SweepIntervalMs` (default **5 s**). So a deadline's *effective* latency is its value plus
  up to one sweep interval: the 10 s handshake deadline can fire at up to ~15 s. Do not build
  a client that depends on a deadline firing at exactly its nominal value.

### 1.9 Connection failure variants

```mermaid
sequenceDiagram
    autonumber
    participant C as Your client
    participant B as Bridge

    rect rgb(250,240,240)
    Note over C,B: (a) auth failure — one frame, then close
    C->>B: handshake {authToken: bad}
    B->>C: authenticationFailed {message}
    B--xC: close 1008 PolicyViolation
    end

    rect rgb(250,240,240)
    Note over C,B: (b) name refused under DuplicateNamePolicy=reject
    C->>B: handshake {requestedName: "acme"} — already held
    B->>C: authenticationFailed {message: "the requested agent name is unavailable"}
    B--xC: close 1008
    end

    rect rgb(250,240,240)
    Note over C,B: (c) wrong first frame — NO error frame at all
    B->>C: hello
    C->>B: findIntentRequest, before handshaking
    B--xC: close 1002 ProtocolError, reason "expected handshake"
    end

    rect rgb(250,240,240)
    Note over C,B: (d) malformed handshake — NO error frame
    C->>B: handshake {missing optionalFeatures}
    B--xC: close 1002 ProtocolError, reason "MalformedMessage"
    end

    rect rgb(250,240,240)
    Note over C,B: (e) silence — the handshake deadline
    B->>C: hello
    Note over C: …nothing sent…
    B--xC: close 1002 after HandshakeTimeoutMs (+ up to one sweep)
    end

    rect rgb(250,240,240)
    Note over C,B: (f) oversized frame, at any time
    C->>B: frame > MaxFrameBytes (1 MiB)
    B--xC: close 1009 MessageTooBig, reason "frame too large"
    end

    rect rgb(250,240,240)
    Note over C,B: (g) origin refused — before the upgrade, so no socket exists
    C->>B: GET /fdc3 Upgrade: websocket, Origin: https://not-allowed.test
    B->>C: 403 Forbidden, body "origin not allowed"
    end
```

**(g) is the one failure here that is not a close code**, because it happens before the upgrade:
there is no socket to close and no `hello` was spent. Browser clients see it as an opaque
connection error on the `WebSocket` object — the status is in the network panel, not in the
`error` event — so if a page-hosted agent fails to connect and the server logged nothing about
a protocol violation, check the allowlist first ([1.1](#11-the-endpoint-and-its-binding)).

The important asymmetry, because a client written from the standard alone will expect
otherwise: **before you are `Active` there is no correlation to answer on, so a malformed or
out-of-order frame closes the socket instead of producing an error frame.** After you are
`Active`, a malformed *intent request* is answered with an error frame and your socket
survives. See [5.3](#53-malformed-frames-two-different-treatments).

Close codes you may observe. **Every reason text below is a string the bridge actually sends**,
never a paraphrase — and the numerals are evidenced two different ways, which is worth knowing
before you rely on one.

Four rows were **captured over a raw socket**: the condition in the last column was provoked
against a running bridge and the numeral read off the close frame that came back. The two `1000`
variants are **pinned by the test suite** instead — `ShutdownTests` drives the assembled host
in-process and asserts `WebSocketCloseStatus.NormalClosure` (the enum member behind `1000`)
together with the exact reason, once for the bridge's own drain and once for an agent that closed
its own half. So for that row the reason text is observed and the numeral is the .NET constant,
not a byte off a wire; provoking it by hand would need a graceful stop of a *detached* bridge, and
killing one instead gives you `1006`, a different row (below).

| Code | Meaning here | Reason text (examples) | Evidence: provoked by, or pinned by |
|---|---|---|---|
| `1000` Normal | Orderly: you closed your own half, or the bridge is shutting down | `bye` when you closed first; `bridge shutting down` when the bridge did | Both asserted by `ShutdownTests` (see above), not hand-captured |
| `1001` Endpoint unavailable | You stopped reading, or went silent past TTL + grace | `unresponsive`, `socket closed`, `socket error` | Connected, then sent nothing past `AgentTtlMs` + `DegradedGraceMs` |
| `1002` Protocol error | Bad frame, wrong step, junk bytes, handshake deadline | `MalformedMessage`, `expected handshake`, `handshake timeout`, `frame received in a terminal state` | Sent `not json at all`; sent a `findIntentRequest` before handshaking |
| `1008` Policy violation | Authentication failed, or name refused | the authenticator's message, e.g. `the requested agent name is unavailable` | Second agent requesting a taken name under `DuplicateNamePolicy=reject`. **Preceded by an `authenticationFailed` frame** carrying the same message — read that before the socket goes |
| `1009` Message too big | Frame exceeded `MaxFrameBytes` | `frame too large` | Sent a ~1.1 MB frame |

**And one that is not the bridge's to send: `1006`.** If the bridge process is *killed* rather
than asked to stop, there is no close handshake and your client synthesises `1006` (abnormal
closure) with an **empty reason**. Captured, and worth branching on: `1000` means it left on
purpose and will be back when restarted, `1006` means it vanished. Treat `1006` and `1001` as
reconnect-with-backoff; treat `1002`, `1008` and `1009` as *fix your client first*, since
reconnecting unchanged reproduces them immediately.

Close reasons are truncated to 120 UTF-8 bytes. Log them; do not parse them.

---

## 2. The envelope, field by field

Every message in both directions — including the connection steps — has the same three-member
shape:

> "All messages sent or received by the Desktop Agent Bridge will be encoded in JSON and will
> have the same basic structure (including those already defined in the connection protocol)"
> — `agent-bridging/spec.md`

```typescript
{
  type: string,      // what this message is about
  payload: { … },    // the arguments or the answer
  meta: { … }        // identity, correlation, provenance
}
```

`agentRequest.schema.json` sets `required: ["type", "payload", "meta"]` and
`additionalProperties: false` on the envelope. This bridge enforces exactly that at the frame
codec, before anything else happens:

| Structural rule | Enforced how |
|---|---|
| ≤ `MaxFrameBytes` (1 MiB) | Checked twice — while accumulating WebSocket continuation frames, and again in the codec |
| Well-formed JSON, **and nothing after the value** | Trailing content after the JSON object is rejected: one frame is one message |
| Root is an object | Rejected otherwise |
| `type` present, a non-empty string | Rejected otherwise |
| `payload` present, **an object** | Rejected otherwise. A payload of `null`, an array, or a scalar is malformed — even for messages whose payload is logically empty, send `{}` |
| `meta` present, an object | Rejected otherwise |

Anything failing these closes your socket (see [5.3](#53-malformed-frames-two-different-treatments)).

### 2.1 The four envelopes and two error variants

The schemas — and this bridge — keep **direction** and **success/error** as separate shapes.
That matters because the *same* `type` string appears in more than one of them.

| Envelope | Direction | Schema | Distinguishing feature |
|---|---|---|---|
| `agentRequest` | you → bridge | `bridging/agentRequest.schema.json` | `meta.source` **optional**, may be app- or agent-shaped |
| `bridgeRequest` | bridge → you | `bridging/bridgeRequest.schema.json` | `meta.source` **required**, and stamped by the bridge |
| `agentResponse` | you → bridge | `bridging/agentResponse.schema.json` | `meta.responseUuid` present; no `source`, no `destination` |
| `agentErrorResponse` | you → bridge | `bridging/agentErrorResponse.schema.json` | `payload.error` present |
| `bridgeResponse` | bridge → you | `bridging/bridgeResponse.schema.json` | `meta.sources` / `errorSources` / `errorDetails` |
| `bridgeErrorResponse` | bridge → you | `bridging/bridgeErrorResponse.schema.json` | `payload.error` present; `errorSources` + `errorDetails` **required**; **no `sources` member at all** |

**How to tell a response apart from an error response**, which is the branch your client needs
on every reply: a **string** `payload.error` member. That is exactly the test the bridge
applies to your replies, and the one to apply to ours. Do not use the presence of
`meta.errorSources` — a *successful* collated response carries `errorSources` too, for the
peers that failed while others succeeded (see [5.4](#54-partial-fan-out-results)).

**Request vs response**, from the standard:

> "**if** the message is a request (`meta.requestUuid` is set, but `meta.responseUuid` is not)
> … **else if** the message is a response (both `meta.requestUuid` and `meta.responseUuid`
> are set)"
> — `agent-bridging/spec.md`

### 2.2 `meta` fields by direction

| Field | Type | `agentRequest` (you→bridge) | `bridgeRequest` (bridge→you) | `agentResponse` (you→bridge) | `bridgeResponse` (bridge→you) | `bridgeErrorResponse` (bridge→you) |
|---|---|---|---|---|---|---|
| `requestUuid` | string | **required** | **required** | **required** (quote ours) | **required** (quotes yours) | **required** |
| `timestamp` | ISO 8601 | **required** | **required** | **required** | **required** | **required** |
| `responseUuid` | string | — | — | **required** | **required** (bridge-minted) | **required** |
| `source` | `AppIdentifier` \| `DesktopAgentIdentifier` | optional | **required**, bridge-stamped | — (do not send) | — (replaced by `sources`) | — |
| `destination` | `BridgeParticipantIdentifier` | optional (**the routing key — see below**) | optional (set on repeated `PrivateChannel.broadcast`) | — | — | — |
| `sources` | `DesktopAgentIdentifier[]` | — | — | — | optional | **absent by schema** |
| `errorSources` | `DesktopAgentIdentifier[]` | — | — | — | optional | **required** |
| `errorDetails` | error-literal[] | — | — | optional | optional | **required** |

Notes on the ones that catch people out.

**⚠️ The per-exchange schemas require more of `meta` than the generic envelope does, and this
bridge does not enforce the difference.** The table above is the *generic* `agentRequest` shape
(`required: ["requestUuid", "timestamp"]`). Three exchanges tighten it in their own schemas:

| Schema | `meta.required` |
|---|---|
| `bridging/raiseIntentAgentRequest.schema.json` | `["requestUuid", "timestamp", "destination", "source"]` |
| `bridging/openAgentRequest.schema.json` | `["source"]` |
| `bridging/broadcastAgentRequest.schema.json` | `["source"]` |

So **a `raiseIntentRequest` must carry both `meta.source` and `meta.destination`, and this bridge
enforces it**: omit either and you get `BridgingError.MalformedMessage` on `raiseIntentResponse`,
quoting your `requestUuid`, before anything is forwarded. That follows from the standard making
validation a MUST — *"It is the Bridge's responsibility to validate all messages that flow to and
from Desktop Agents. When a request message is malformed the bridge MUST send a bridge error
response message with `BridgingError.MalformedMessage` error to the sender."*

Presence is what is checked, not shape. On the generic envelope `source` is a `oneOf
[AppIdentifier, DesktopAgentIdentifier]`, so an agent-only source is accepted; a `destination`
without a `desktopAgent` is accepted, because `:531` makes that member a SHOULD (such a request is
then answered locally — see [2.2](#22-meta-fields-by-direction)); and a `destination` without an
`appId` is accepted too. Know, though, that the raise's **own** base schema narrows both:
`meta.source` to `AppRequestSource` (an `AppIdentifier`) and `meta.destination` to
`AppDestination` — `allOf [DesktopAgentIdentifier, AppIdentifier]`, so **both** `appId` and
`desktopAgent` (`bridging/common.schema.json`). Send them that way. The schema check
([5.3](#53-malformed-frames-two-different-treatments)) reports the narrower violation under the
default `warn` posture and refuses it under `refuse`; the enforcement described here does neither.

The other two tightened exchanges are ones this bridge does not serve at all, so their `source`
requirement never bites you here.

(For the record, since a client author reading the schemas may wonder: `findIntentAgentRequest`'s
`meta` node carries `unevaluatedProperties: false` while listing only `requestUuid`, `timestamp`
and `source`. That does **not** forbid `meta.destination` — the file declares draft-07, where the
keyword does not exist and is ignored, and under later drafts the `allOf` branch against
`agentRequest.schema.json` evaluates `destination` anyway. Targeting a discovery request is safe;
see [3.1](#31-findintent).)

**`meta.source` is a claim inbound and a fact outbound.** On the generic envelope it is optional,
and the bridge treats it as advisory. On anything the bridge forwards to you it is required and
authoritative:

> "the `desktopAgent` properties of the `meta.source` field MUST be provided, and should be
> overwritten by the Bridge (based on the connection that the message was received from) to
> prevent spoofing of request message origins."
> — `agent-bridging/spec.md`

So **you cannot forge who asked, and you should not try to.** What the bridge forwards is your
`meta.source` **augmented**, not replaced: the `appId` and `instanceId` you sent, with `desktopAgent`
set to your assigned name — *"Augment request messages with `meta.source.desktopAgent`
information"* (`agent-bridging/spec.md`). That app identity is also what the bridge reads from a
`raiseIntentRequest`: if you send `source: { appId, instanceId? }`, that app is recorded as the
holder of any result channel the raise returns, and becomes the `meta.destination` on frames
repeated to you on that channel. On the generic envelope `RequestSource` is a
`oneOf [AppIdentifier, DesktopAgentIdentifier]` (`bridging/common.schema.json`), so an agent-only
source is accepted — but note that of the exchanges this bridge forwards, every one except
`findIntent` narrows it to `AppRequestSource`, an `AppIdentifier`, in its own base schema
(`findInstances` and `getAppMetadata` keep the wide form, and are answered here, not forwarded).
Under the default `warn` posture this bridge does not refuse an agent-only source on those; it
forwards it as it is, and the agent you raised at then receives a frame its schema rejects. Under
`refuse` it is refused here instead ([5.3](#53-malformed-frames-two-different-treatments)). Either
way: **send an app identity.**

**`meta.destination` is the routing key — set it.** The standard asks a Desktop Agent to copy
an API call's target into `meta.destination`:

> "If the FDC3 API call underlying the request message includes a target … it is the
> responsibility of the Desktop Agent to copy that argument into the `meta.destination` field
> of the message and to ensure that it includes a `meta.destination.desktopAgent` value."
> — `agent-bridging/spec.md`

This bridge reads `meta.destination.desktopAgent` **first**, and falls back to
`payload.app.desktopAgent` when the frame carries no destination. For a conformant
`raiseIntentRequest` the two agree, so either spelling routes it; the fallback exists for
clients that send only the payload target.

Three consequences worth knowing:

- **A destination naming a connected agent scopes the request to that agent alone.**
  `findIntent` and `findIntentsByContext` are otherwise fanned out to every connected agent and
  collated. With a destination, only the named agent is asked and `meta.sources` names only it.
  Since discovery has no `payload.app`, this is the **only** way to target a discovery request.
- **A destination naming `openfin-container` means the container's own apps and no peer** — the
  container is an addressable agent like any other.
- **A destination naming an agent that is not connected is refused**, with
  `ResolveError.DesktopAgentNotFound`, rather than silently widened to everyone. Same literal as
  a pre-targeted raise at an unknown agent.

A `destination` that names an app but carries no `desktopAgent` reads as **absent**, and the
request is answered locally. That is the standard's own reading of such a target — *"the Desktop
Agent should assume that the call relates to a local application and does not need to send it to
the bridge"* — applied to a frame that reached us anyway.

**Every response envelope is closed (`additionalProperties: false`), on both the frame and its
`meta`.** Verified against the schemas rather than assumed, because it decides how you should
parse: `bridgeResponse` is `required: ["type","payload","meta"]` with `meta`
`required: ["requestUuid","responseUuid","timestamp"]` and only `sources`/`errorSources`/
`errorDetails` beyond that; `bridgeErrorResponse` additionally makes **`errorSources` and
`errorDetails` required** and has **no `sources` member at all**. So you may parse strictly — no
frame this bridge emits carries an undeclared member — and you should, because the closed shape is
what makes a drift on our side your test failure rather than your silent misreading.

The one asymmetry worth knowing on the **inbound** side: `bridgeRequest` (what the bridge sends
*you* when it fans out or forwards) has `meta` `required: ["requestUuid","timestamp","source"]` —
`source` is **always** present: the asking app as it disclosed itself, with `desktopAgent` the
bridge's own stamp of which agent it came from. `destination` is present on every forwarded
`raiseIntentRequest` — its schema requires it, and the bridge rebuilds it from the target it resolved,
so `desktopAgent` there is the target's assigned name — and absent on forwarded discovery requests.

**`meta.errorDetails` items are error *literals*, not messages.** See
[5.1](#51-the-closed-24-member-error-union). The schema types them
`api/common.schema.json#/$defs/ErrorMessages`; the field name reads like an invitation to
explain, and it is not one.

### 2.3 Identity types

From `spec/fdc3/v2.2.3/packages/fdc3-schema/schemas/api/api.schema.json`, which the bridging
schemas `$ref` rather than redefining.

**`AppIdentifier`** — required `["appId"]`:

```json
{ "appId": "fx-trader", "instanceId": "inst-7c1a", "desktopAgent": "openfin-container" }
```

> "Identifies an application, or instance of an application, and is used to target FDC3 API
> calls… Will always include at least an `appId` field"

`desktopAgent` is the third addressing level bridging adds: *"The Desktop Agent that the app
is available on. Used in Desktop Agent Bridging to identify the Desktop Agent to target."*

**`DesktopAgentIdentifier`** — required `["desktopAgent"]`:

```json
{ "desktopAgent": "acme" }
```

Every `sources` / `errorSources` entry the bridge emits is this shape.

**`BridgeParticipantIdentifier`** — *"Represents identifiers that MUST include the Desktop
Agent name and MAY identify a specific app or instance."* Used for `meta.destination`, and for
`meta.source` on `bridgeRequest`s.

**`DesktopAgentImplementationMetadata`** — your handshake's `implementationMetadata` plus a
**required** `desktopAgent`. This is what appears in `allAgents`. The asymmetry is the whole
anti-impersonation story in type form: the metadata *you* send cannot carry a name; the
metadata the *bridge* publishes must.

### 2.4 Rules that bite

- **Field names are literal.** `supportedFDC3Versions`, `OriginatingAppMetadata`,
  `UserChannelMembershipAPIs`, `DesktopAgentBridging` — no naming policy derives these. The
  bridge is **case-sensitive**; `supportedFdc3Versions` is a different, unrecognised field.
- **`additionalProperties: false` is nearly universal** in these schemas. Under the default
  `warn` posture this bridge does not *reject* your extra fields (a peer implementing a later
  experimental revision should not be refused wholesale over one key) — it reports them — and
  under `refuse` it does reject them ([5.3](#53-malformed-frames-two-different-treatments)).
  Either way it never round-trips them: it re-emits only what it models. Do not use an extra
  field as a channel for anything.
- **Omit optionals; do not send `null`.** The bridge omits null members rather than writing
  `null`. Mirror that. The **one exception** is
  `PrivateChannel.onAddContextListener` / `.onUnsubscribe`, whose `contextType` is
  *required and nullable*: an untyped listener MUST send an explicit `"contextType": null`,
  and a frame that omits the member is malformed. Required-and-nullable is not the same as
  optional, and this is the field where the difference is load-bearing.
- **Generate `requestUuid` as a v4 (random) UUID.** The standard recommends it explicitly,
  because agents share a machine and a clock. And read [5.9](#59-duplicate-requestuuid-a-hazard-you-own)
  before you reuse one.
- **One frame, one message.** No batching, no newline-delimited multiples, no trailing
  content.

---

## 3. The intent surface

Three request types, four response types. That is the whole of it.

| You send | Exchange type (per the standard) | You receive |
|---|---|---|
| `findIntentRequest` | **Request Response (collated)** | one `findIntentResponse` |
| `findIntentsByContextRequest` | **Request Response (collated)** | one `findIntentsByContextResponse` |
| `raiseIntentRequest` | **Request Multiple Response (single)** | `raiseIntentResponse`, **then** `raiseIntentResultResponse` |
| `PrivateChannel.broadcast` / `.onAddContextListener` / `.onUnsubscribe` / `.onDisconnect` | **Request only** | *nothing* |

Exchange types are quoted from each `agent-bridging/ref/*.md` page's *"Message Exchange
Type"* line.

The bridge answers a discovery request from two sources at once: the **container's own apps** (a
live registry query) and **every other connected agent** (fanned out in parallel). Your one
response is the collation of both — unless you set `meta.destination`, which scopes the request to
the one agent you name. See [2.2](#22-meta-fields-by-direction).

### 3.1 `findIntent`

Payload schema: `api/findIntentRequest.schema.json#/$defs/FindIntentRequestPayload`,
`required: ["intent"]`.

**Request:**

```json
{
  "type": "findIntentRequest",
  "payload": {
    "intent": "CreateFxOrder",
    "context": { "type": "demo.fx.order" },
    "resultType": "demo.fx.orderAck"
  },
  "meta": {
    "requestUuid": "3f5a0f60-0a4b-4f6a-8f8a-2c2b6b1f9a10",
    "timestamp": "2026-07-30T09:16:10.442Z",
    "source": { "appId": "acme-blotter", "instanceId": "blotter-1" }
  }
}
```

| Field | Type | Required | Effect |
|---|---|---|---|
| `payload.intent` | string | ✔ | Exact match, ordinal. |
| `payload.context` | `Context` (object with a string `type`) | ✕ | Only the `type` is used, to filter by the input context type each app binds. |
| `payload.resultType` | string | ✕ | Filters by declared output type. Read [section 4](#4-discovery-semantics-you-will-otherwise-get-wrong) before you use this. |

**Success response** — payload schema
`api/findIntentResponse.schema.json#/$defs/FindIntentSuccessResponsePayload`,
`required: ["appIntent"]`:

```json
{
  "type": "findIntentResponse",
  "payload": {
    "appIntent": {
      "intent": { "name": "CreateFxOrder" },
      "apps": [
        {
          "appId": "fx-trader",
          "instanceId": "inst-7c1a",
          "desktopAgent": "openfin-container",
          "title": "FX Trader",
          "resultType": "demo.fx.orderAck"
        },
        {
          "appId": "fx-sales",
          "desktopAgent": "openfin-container",
          "title": "FX Sales"
        },
        {
          "appId": "zenith-charts",
          "instanceId": "chart-1",
          "desktopAgent": "zenith",
          "title": "Zenith Charts"
        }
      ]
    }
  },
  "meta": {
    "requestUuid": "3f5a0f60-0a4b-4f6a-8f8a-2c2b6b1f9a10",
    "responseUuid": "0c9a4a1f-1c22-4a53-9c1b-b3d3a1f2ee40",
    "timestamp": "2026-07-30T09:16:10.9931100+00:00",
    "sources": [{ "desktopAgent": "openfin-container" }, { "desktopAgent": "zenith" }]
  }
}
```

Read that carefully:

- **`desktopAgent` is present on every candidate, and the bridge put it there** — not the
  agent that owns the app. The standard assigns the job to the bridge (*"the `AppMetadata`
  elements in the `AppIntent` do not have a `desktopAgent` field yet, and the `meta` element
  does not contain a `sources` element, both of which the bridge will add"* —
  `agent-bridging/ref/findIntent.md`). **Always carry it into your follow-up raise.** A
  candidate without it is indistinguishable from a local app, and your raise will resolve
  locally.
- **`instanceId` present means running; absent means launchable-but-not-running.** For
  container apps a candidate with no `instanceId` is a latent app the container can launch on
  demand. Raising at it works; it just launches first, which changes the *timing* of the two
  phases — see [3.3](#33-raiseintent-the-two-phase-exchange).
- **`resultType` is each app's own declaration**, absent when that app declared none.
- **`meta.sources` names who contributed.** One entry per answering agent. The container
  answers as `openfin-container`.
- `apps` may contain candidates from several agents in one array. It is not grouped.

**Failure.** `ResolveError.NoAppsFound` is returned only when there were **no candidates and
no failed peers**:

```json
{
  "type": "findIntentResponse",
  "payload": { "error": "NoAppsFound" },
  "meta": {
    "requestUuid": "3f5a0f60-0a4b-4f6a-8f8a-2c2b6b1f9a10",
    "responseUuid": "b64f5c1e-53b7-4d19-8b5e-3f9c0a1d2b33",
    "timestamp": "2026-07-30T09:16:10.9950000+00:00",
    "errorSources": [{ "desktopAgent": "openfin-container" }],
    "errorDetails": ["NoAppsFound"]
  }
}
```

If *any* peer failed, you get a **success** response with an empty `apps` array plus
`errorSources`/`errorDetails` instead — because "nobody has it" and "we could not ask
everybody" are different answers, and you are entitled to tell them apart. See
[5.4](#54-partial-fan-out-results).

```mermaid
sequenceDiagram
    autonumber
    participant C as Your client (agent "acme")
    participant B as Bridge
    participant K as Container registry
    participant Z as Agent "zenith"
    participant S as Agent "slowpoke"

    C->>B: findIntentRequest {intent, context?, resultType?} meta{requestUuid: R}
    par local
        B->>K: registry query (live providers + launchable latents)
        K-->>B: candidates, already stamped desktopAgent=openfin-container
    and fan-out, each on its own 1500ms budget
        B->>Z: findIntentRequest meta{requestUuid: Z1, source{desktopAgent: "acme"}}
        Z-->>B: findIntentResponse {appIntent} meta{requestUuid: Z1, responseUuid}
        B->>S: findIntentRequest meta{requestUuid: S1, source{desktopAgent: "acme"}}
        Note over S: …silent…
    end
    Note over B: stamp desktopAgent on zenith's apps#59;<br/>slowpoke → errorSources + "ResponseToBridgeTimedOut"
    B-->>C: findIntentResponse {appIntent{apps: container + zenith}}<br/>meta{requestUuid: R, sources: [...], errorSources: [slowpoke], errorDetails: ["ResponseToBridgeTimedOut"]}
```

Note what the diagram shows about the fan-out: **the bridge mints its own `requestUuid` for
each peer leg.** Yours is never reused outbound, and the peers never see it.

**Asking one agent instead of all of them.** Set `meta.destination.desktopAgent` and the request
is put to that agent alone — the standard's single-destination branch (*"forward it to the
specified destination agent, annotate the request as requiring only a response from the specified
agent, await the response or the specified timeout"*). Discovery payloads have no `app` member, so
this is the only way to scope a discovery request at all:

```json
{
  "type": "findIntentRequest",
  "payload": { "intent": "ViewChart" },
  "meta": {
    "requestUuid": "3f5a0f60-0a4b-4f6a-8f8a-2c2b6b1f9a10",
    "timestamp": "2026-07-30T09:16:10.9820000+00:00",
    "destination": { "desktopAgent": "zenith" }
  }
}
```

What changes: `meta.sources` names only that agent; no other agent is asked, so no other agent
can contribute candidates or spend your budget. Naming `openfin-container` scopes it to the
container's own apps. Naming an agent that is not connected is refused with
`ResolveError.DesktopAgentNotFound` — it is **not** widened back to a fan-out, so a stale agent
name gives you an answer rather than a silently broader one.

**What "no match" looks like on a targeted query, which is not what you would guess.** You get a
**success with an empty `apps` array**, not `NoAppsFound` — because the agent you targeted answers
the bridge with its own `NoAppsFound`, which makes it an `errorSource`, and `NoAppsFound` is
returned only when there were no candidates **and** no failed peers ([3.1](#31-findintent)). That
rule does not special-case a single destination: the one agent you asked is still "a peer that
failed". So handle the empty array; `meta.errorDetails` will carry `NoAppsFound` if you want the
distinction.

**The bridge does not re-filter what a peer sends.** `resultType` and context filtering are applied
to *container* apps by the bridge and to a remote agent's apps by **that agent**, which is the only
party that knows them. A peer that filters sloppily therefore returns candidates that do not match
your query, and they reach you unaltered. This is deliberate — a bridge second-guessing a peer's own
declarations would be inventing facts — so **re-check `resultType` on candidates before you rely on
it**, exactly as you would validate any other remote claim.

### 3.2 `findIntentsByContext`

Payload schema `api/findIntentsByContextRequest.schema.json#/$defs/FindIntentsByContextRequestPayload`,
`required: ["context"]`. Context-first discovery: *which intents can anything do with this?*

**Request:**

```json
{
  "type": "findIntentsByContextRequest",
  "payload": { "context": { "type": "demo.fx.order" } },
  "meta": {
    "requestUuid": "a1c3e5f7-2b4d-4e6f-8a0b-1c3d5e7f9a1b",
    "timestamp": "2026-07-30T09:17:02.100Z"
  }
}
```

**Success response** — `required: ["appIntents"]`, one `AppIntent` per intent name, sorted by
intent name:

```json
{
  "type": "findIntentsByContextResponse",
  "payload": {
    "appIntents": [
      {
        "intent": { "name": "CreateFxOrder" },
        "apps": [
          { "appId": "fx-trader", "instanceId": "inst-7c1a", "desktopAgent": "openfin-container", "title": "FX Trader", "resultType": "demo.fx.orderAck" }
        ]
      },
      {
        "intent": { "name": "ViewFxOrder" },
        "apps": [
          { "appId": "fx-sales", "instanceId": "inst-2b90", "desktopAgent": "openfin-container", "title": "FX Sales" }
        ]
      }
    ]
  },
  "meta": {
    "requestUuid": "a1c3e5f7-2b4d-4e6f-8a0b-1c3d5e7f9a1b",
    "responseUuid": "5d5c0e8a-2f10-4d0c-9c6e-7a2b3c4d5e6f",
    "timestamp": "2026-07-30T09:17:02.6612040+00:00",
    "sources": [{ "desktopAgent": "openfin-container" }]
  }
}
```

Differences from `findIntent` that will surprise you:

- **`context` is required here.** Omitting it is a malformed payload.
- **An empty `appIntents` array is a success, not an error.** This exchange never answers
  `NoAppsFound`: nothing matching yields `{"appIntents": []}` with whatever
  `sources`/`errorSources` applied. `findIntent` *does* answer `NoAppsFound`. The asymmetry is
  real; handle both.
- **An intent whose every candidate the `resultType` filter removed is omitted entirely**, not
  returned with an empty `apps` array — the array form agrees with `findIntent`'s
  "no candidates ⇒ not an answer".

`meta.destination` works exactly as it does on `findIntent` — see
[3.1](#31-findintent) — including the `DesktopAgentNotFound` refusal for an agent that is not
connected.

### 3.3 `raiseIntent`: the two-phase exchange

This is the only exchange where **one request produces two responses**.

**A bridged raise must be pre-targeted.** The bridging payload
(`bridging/raiseIntentAgentRequest.schema.json`) makes `app` **required** —
`required: ["intent", "context", "app"]` — where the plain API request leaves it optional:

> "For Desktop Agent Bridging, a `raiseIntent` message exchange MUST always pass an
> `app: AppIdentifier` argument to target the intent. … this message exchange assumes that
> resolution has already taken place on the source Desktop Agent."
> — `agent-bridging/ref/raiseIntent.md`

**The bridge never resolves ambiguity for you.** If you do not know which app you want, run
`findIntent` first, choose (involving your user if you must), then raise at the chosen
candidate. And note the standard's rule about a target with no `instanceId`: *"if no
`instanceId` is set in the `AppIdentifier`, then it should be interpreted to mean 'spawn a new
instance of the target application'"*.

**Request:**

```json
{
  "type": "raiseIntentRequest",
  "payload": {
    "intent": "CreateFxOrder",
    "context": {
      "type": "demo.fx.order",
      "pair": "EURUSD",
      "side": "BUY",
      "notional": 5000000
    },
    "app": { "appId": "fx-trader", "instanceId": "inst-7c1a", "desktopAgent": "openfin-container" }
  },
  "meta": {
    "requestUuid": "7c11a2e3-4b5d-4f60-a718-9d0e1f2a3b4c",
    "timestamp": "2026-07-30T09:18:44.010Z",
    "source": { "appId": "acme-blotter", "instanceId": "blotter-1" },
    "destination": { "appId": "fx-trader", "instanceId": "inst-7c1a", "desktopAgent": "openfin-container" }
  }
}
```

| Field | Type | Required | Notes |
|---|---|---|---|
| `payload.intent` | string | ✔ | |
| `payload.context` | `Context` | ✔ | Must be an object with a string `type`. Validated — see below. |
| `payload.app` | `AppIdentifier` | ✔ | **And `appId` must be non-empty**: a payload with `app: {}` is refused as malformed. Its `desktopAgent` decides where the raise goes, unless `meta.destination.desktopAgent` is set — that wins. Send both, as the standard asks; they should agree. If you route by `meta.destination` and leave `desktopAgent` off `app`, the forwarded `payload.app` carries the target's assigned name — its schema (`AppDestination`) requires one. |
| `meta.source` | `AppIdentifier` \| `DesktopAgentIdentifier` | **✔** | `raiseIntentAgentRequest.schema.json` makes it `required` and this bridge **enforces** it — omit it and the raise is refused `MalformedMessage`. The same schema types it `AppRequestSource`, an `AppIdentifier`; an agent-only source is accepted here but forwarded as it is, which a strict target refuses (see [2.2](#22-meta-fields-by-direction)). Its `appId`/`instanceId` also become your identity as a result-channel holder. |
| `meta.destination` | `AppDestination` = `appId` **and** `desktopAgent` | **✔** | Required by the raise schema and its presence **enforced**. Its shape is `AppDestination` (`allOf [DesktopAgentIdentifier, AppIdentifier]`, `bridging/common.schema.json`), so send **both** members — the standard's own example duplicates the `app` argument here. An agent-only destination is accepted and routed, and reported by the warn-only schema check. It is also the routing key read first — see [2.2](#22-meta-fields-by-direction). |

**Where your raise goes**, decided from `meta.destination.desktopAgent` when you set one and from
`payload.app.desktopAgent` otherwise. The table reads on whichever applied:

| The deciding `desktopAgent` | Destination |
|---|---|
| absent, or `openfin-container` | The **container's** apps — the same handler an MCP `tools/call` reaches |
| the name of another connected agent | **Forwarded** down that agent's socket; its two phases are relayed straight back to you |
| your **own** assigned name | Refused: `TargetAppUnavailable` |
| a name no connected agent holds | Refused: `DesktopAgentNotFound` |

**Phase 1 — `raiseIntentResponse`** carries an `IntentResolution`
(`api/raiseIntentResponse.schema.json#/$defs/RaiseIntentSuccessResponsePayload`,
`required: ["intentResolution"]`): *who took it*.

```json
{
  "type": "raiseIntentResponse",
  "payload": {
    "intentResolution": {
      "intent": "CreateFxOrder",
      "source": { "appId": "fx-trader", "instanceId": "inst-7c1a", "desktopAgent": "openfin-container" }
    }
  },
  "meta": {
    "requestUuid": "7c11a2e3-4b5d-4f60-a718-9d0e1f2a3b4c",
    "responseUuid": "e2f3a4b5-6c7d-4e8f-9a0b-1c2d3e4f5a6b",
    "timestamp": "2026-07-30T09:18:44.1204410+00:00",
    "sources": [{ "desktopAgent": "openfin-container" }]
  }
}
```

`IntentResolution` requires `["intent", "source"]`, and the schema is emphatic about the
source: *"`source.instanceId` MUST be set, indicating the specific app instance that received
the intent."* This bridge always sets it.

**Phase 2 — `raiseIntentResultResponse`** carries the `IntentResult`
(`required: ["intentResult"]`): *the answer*. It **quotes the same `requestUuid`** as phase 1
and as your original request, with a fresh `responseUuid`.

Captured from the demo desk answering the raise above:

```json
{
  "type": "raiseIntentResultResponse",
  "payload": {
    "intentResult": {
      "context": {
        "type": "platform.deferredResult",
        "deferralId": "ORD-MS8Y7B20",
        "immediate": {
          "orderId": "ORD-MS8Y7B20",
          "status": "PENDING_APPROVAL",
          "deskMessage": "Ticket ORD-MS8Y7B20 populated on Desk 7 and awaiting trader approval."
        },
        "resourceLinks": [
          {
            "uri": "fx://blotter",
            "name": "FX trade blotter",
            "title": "Desk 7 blotter",
            "description": "Subscribe to watch ORD-MS8Y7B20 settle once the trader approves.",
            "mimeType": "application/json"
          }
        ]
      }
    }
  },
  "meta": {
    "requestUuid": "3d5b1f6b-e95c-427e-b6af-d5e3698691af",
    "responseUuid": "aacf762e-e153-4ba1-b322-9cb6ec9e2c02",
    "timestamp": "2026-07-31T12:58:12.7951432+00:00",
    "sources": [{ "desktopAgent": "openfin-container" }]
  }
}
```

**Do not read the payload shape as a contract.** `intentResult.context` is whatever context the
answering app returns, and the demo desk's `CreateFxOrder` is approval-gated, so what comes back
is an *acknowledgement that a ticket exists* rather than a filled order — note `PENDING_APPROVAL`
and the `resourceLinks` pointing at where the outcome will appear. A capability that answers
immediately would put its own context here instead. What **is** fixed is the envelope: the
`intentResult` wrapper, the quoted `requestUuid`, and `meta.sources`.

An earlier revision of this document showed an invented `demo.fx.orderAck` context here, which
no desk ever sent. Every example in this section is now taken from `docs/wire-capture.json` —
see [Provenance](#a-note-on-provenance).

```mermaid
sequenceDiagram
    autonumber
    participant C as Your client
    participant B as Bridge
    participant A as Target app (container desk)

    C->>B: raiseIntentRequest {intent, context, app} meta{requestUuid: R}
    Note over B: gate 1 — context vs the STANDARD schema its `type` names<br/>gate 2 — context vs the target app's registered inputSchema<br/>then resolve the target
    B-->>C: raiseIntentResponse {intentResolution{source{instanceId}}} meta{requestUuid: R, responseUuid: X}
    Note over C: PHASE 1. Keep your correlation entry OPEN.<br/>This is not the answer.
    B->>A: deliver the intent
    Note over A: may take a long time — a human may be approving it
    A-->>B: handler result
    B-->>C: raiseIntentResultResponse {intentResult} meta{requestUuid: R, responseUuid: Y}
    Note over C: PHASE 2. Terminal. Settle now.
```

**Client rules for the two-phase raise — get these wrong and you will hang or leak:**

1. **Do not settle on phase 1.** Keep your pending entry keyed on `requestUuid` open until a
   `raiseIntentResultResponse` **or** an error arrives.
2. **An error can arrive on *either* phase, and the `type` tells you which.** An error whose
   `type` is `raiseIntentResponse` means it never got delivered (a `ResolveError`); an error
   whose `type` is `raiseIntentResultResponse` means it was delivered and the *handler* failed
   (a `ResultError`). Both are terminal. This mirrors FDC3's own split: a `raiseIntent`
   rejection versus a `getResult()` rejection.
3. **Phase 1 may be skipped when the target must be launched.** If the container has to launch
   a cold app, the instance id does not exist until it registers — and
   `source.instanceId` MUST be set — so **resolution and result arrive together**, phase 1
   immediately before phase 2. Your code must tolerate the two responses arriving in the same
   tick, and must not require a gap.
4. **Budget generously.** A raise can legitimately wait on a human. The bridge's own ceiling on
   a *forwarded* raise is **60 s** (`ForwardRaiseTimeoutMs`), and there is no bridge-side
   ceiling on a container raise beyond the container's own tool timeout. The standard's
   recommended 3000 ms client wait is calibrated for discovery, **not** for a raise; a 3 s
   raise timeout will abandon perfectly healthy approvals. Use a long timeout, and expect
   phase 2 much later than phase 1.
5. **You may have many raises in flight on one socket.** Correlate strictly by `requestUuid`;
   never by `type` or intent name.

**Context validation, and the one literal it produces.** Every raise's context passes two
gates before anything is dispatched, and **both** answer with `ResolveError.MalformedContext`
on `raiseIntentResponse`:

| Gate | What it checks | Applies to |
|---|---|---|
| 1 | The context against the **FDC3 standard context schema** its `type` names, from `spec/fdc3/v2.2.3/packages/fdc3-context/schemas/context/`. An **unknown** `type` degrades to the base `context.schema.json` and passes. Extra fields are **always** accepted — the base context is `"additionalProperties": true`, and the standard blesses extension: *"this can always be extended with custom fields as appropriate"* (`context/spec.md`). | every raise, including one forwarded to another agent |
| 2 | The context body against the **target app's own registered input schema** | container targets only |

You cannot tell the two apart from the wire — FDC3 has exactly one member for an unusable
context. The distinguishing sentence goes to the bridge's log. Practically: an
`fdc3.instrument` with no `id` fails gate 1 wherever it was going; a well-formed context a
particular desk will not accept fails gate 2.

### 3.4 `IntentResult`: all three arms

`api.schema.json#/definitions/IntentResult` is an `anyOf` over `{ context }`, `{ channel }`,
and `{}`, **each arm `additionalProperties: false`**. So **at most one member is ever
present**, and you must handle all three.

**Arm 1 — context.** The app's structured answer:

```json
{ "intentResult": { "context": { "type": "demo.fx.orderAck", "orderId": "ORD-40913", "status": "FILLED" } } }
```

Note: a container app's result context is delivered **as-is** — it is the app's own domain
object. This bridge does **not** validate result contexts against any schema, and does not
require them to carry a `type` (the input side does; the result side does not). Be lenient
when parsing.

**Arm 2 — void.** *Handled; nothing to return.* An **empty object**:

```json
{ "intentResult": {} }
```

The standard is explicit that this is the shape: *"return an empty payload object if the
`IntentHandler` returned void"* (`agent-bridging/spec.md`). A client that treats a missing
`context` as an error will reject a perfectly successful raise.

**Arm 3 — channel.** A stream instead of a value:

```json
{ "intentResult": { "channel": { "id": "pc-9f2c0b41d2e04a6d8f1e7c3b5a90d2e6", "type": "private" } } }
```

`api.schema.json#/definitions/Channel` requires `["id", "type"]`, with `type` one of
`["app", "private", "user"]`, and — the detail that drives everything else —
`"additionalProperties": false`. **A channel crosses this wire as an id and nothing else.**
There is nowhere on the frame to carry who owns it, what it streams, or how to reach it, so
the bridge holds that mapping. That is not a convenience; the standard requires it:

> "For applications receiving a private channel as an `IntentResult`, the `AppIdentifier` with
> `desktopAgent` field MUST be tracked against the private channel's id. This data MUST be
> retained until the receiving application sends a `disconnect` message, after which it can be
> discarded."
> — `agent-bridging/spec.md`

Facts about the channels this bridge hands you:

- `type` is always `"private"`. This surface never mints `app` or `user` channels.
- The id is **opaque and per-raise**, of the form `pc-<32 hex>`. Two raises of the same
  streaming intent get two different ids over the same underlying stream, so your
  `disconnect` can never tear down somebody else's subscription.
- **Nothing streams until you listen.** Demand begins at `onAddContextListener`, not at
  handover. A channel you receive and never subscribe to starts no producer and delivers
  nothing.
- **Knowing an id is not holding the channel.** Exactly two parties may send on a result
  channel: its **creator** (streaming outward) and a **holder** it was handed to. A
  `PrivateChannel.*` frame from anyone else — all four types, including `broadcast` — is dropped
  before it has any effect, and in particular is **never relayed to the creator**, so an id you
  learned by other means buys you nothing. The drop is silent: these are "Request only"
  exchanges, so there is no frame to refuse on. It is logged bridge-side.
- **Two agents may safely mint the same id.** The bridge tracks a channel by *(creating agent,
  id)*, not by id alone, which matches the standard's own scope — a channel id need only be
  unique within the agent that mints it. So if you front apps and mint your own ids, you do not
  need to coordinate with other agents, and another agent's `quotes-1` will never displace yours.
  **The one case you must avoid** is on the *receiving* side: if you hold two channels with the
  same id from two different agents, your `PrivateChannel.*` frames for that id are **refused**,
  because a frame carries the id and nothing else and neither you nor the bridge can say which one
  you meant. It is a limitation of `Channel` being `{id, type}` with no owner field. If you hold
  channels from multiple agents, key your own bookkeeping on *(desktopAgent of the resolution's
  source, channel id)* and disconnect one before accepting a second of the same id.

### 3.5 The channel arm: the four `PrivateChannel.*` frames

Once you hold a channel, its traffic uses the standard's own exchanges. **All four are
"Request only"** — quoted from each `agent-bridging/ref/PrivateChannel.*.md` page's *Message
Exchange Type* line. That single fact drives most of what follows.

| `type` | Direction(s) | Payload required members |
|---|---|---|
| `PrivateChannel.onAddContextListener` | you → bridge (you are a holder); bridge → you (you are the creator) | `["channelId", "contextType"]`, `contextType` is `oneOf [string, null]` |
| `PrivateChannel.onUnsubscribe` | same | same |
| `PrivateChannel.onDisconnect` | same, **and** bridge → you when your stream is being retired | `["channelId"]` |
| `PrivateChannel.broadcast` | bridge → you (data on a channel you hold); you → bridge (data on a channel you created) | `["channelId", "context"]` |

**What "Request only" means for you, concretely:**

- **There is no response frame. Ever.** No ack, no error, no confirmation.
- **An unroutable frame is dropped in silence.** Broadcast on a channel that no longer exists,
  or on one you do not hold, and *nothing at all* comes back. The standard provides no frame
  to refuse on, so the bridge logs it and moves on. If you need to know a channel has ended,
  wait for `PrivateChannel.onDisconnect` — the bridge does send that (see below).
- **These frames are not charged against your intent quotas.** Quotas exist to be answered
  with a retryable refusal, and there is no response frame to refuse on, so shedding them
  would be invisible data loss. What bounds this traffic instead is your per-session outbound
  queue — see [5.5](#55-quotas-and-how-to-back-off).

**Subscribing** (you → bridge). An untyped listener sends an explicit `null`:

```json
{
  "type": "PrivateChannel.onAddContextListener",
  "payload": { "channelId": "pc-9f2c0b41d2e04a6d8f1e7c3b5a90d2e6", "contextType": "demo.fx.quote" },
  "meta": {
    "requestUuid": "b0d1e2f3-a4b5-4c6d-8e9f-0a1b2c3d4e5f",
    "timestamp": "2026-07-30T09:20:00.001Z"
  }
}
```

**Data arriving** (bridge → you). One frame per context, per listening holder:

```json
{
  "type": "PrivateChannel.broadcast",
  "payload": {
    "channelId": "pc-9f2c0b41d2e04a6d8f1e7c3b5a90d2e6",
    "context": { "type": "demo.fx.quote", "pair": "EURUSD", "mid": 1.0842 }
  },
  "meta": {
    "requestUuid": "26fd7d02-3d4c-4b8e-9a1f-2c3d4e5f6a7b",
    "timestamp": "2026-07-30T09:20:01.0034410+00:00",
    "source": { "appId": "fx-trader", "instanceId": "inst-7c1a", "desktopAgent": "openfin-container" },
    "destination": { "appId": "acme-blotter", "instanceId": "blotter-1", "desktopAgent": "acme" }
  }
}
```

`meta.source` is the **creator** — *"The source information on repeated messages should be
unmodified to ensure that the message is attributed to the original source."* `meta.destination`
narrows the repeat to one holder, as the standard describes: *"the broadcast message should be
repeated once for each subscriber, and modified such that it includes a destination, specified
as a full `AppIdentifier`"* (`agent-bridging/ref/PrivateChannel.broadcast.md`).

**One implementation note on this frame, so it does not surprise you.** The bridge emits
`destination` **only when it knows who to name** — it is present when the bridge is repeating a
creator's stream to identified holders, and absent when a creating agent broadcast once for
everyone. Do not require it.

The payload carries exactly `channelId` and `context`, which is what the schema's
`additionalProperties: false` admits and no more. You may validate it strictly, and the
reference client does — its schema rejects an extra member rather than stripping one, because a
client that silently launders a malformed frame cannot be evidence that the frame was well
formed.

**Ending a subscription.** Two different endings, and the difference matters:

| Frame you send | Meaning | Channel afterwards |
|---|---|---|
| `PrivateChannel.onUnsubscribe` | Stop the data | Still yours. You may `onAddContextListener` again. |
| `PrivateChannel.onDisconnect` | Done with the channel entirely | Released. The bridge discards its tracking once no holder remains — the standard's retention rule ends exactly here. |

**Endings you are *told* about.** The bridge sends you `PrivateChannel.onDisconnect` when a
stream you hold is retired for a reason that is not your own doing — the creating agent's
socket closed, the creating app was evicted or crashed, or the bridge is shutting down. The
design commitment is that **an ending is a message, never data merely stopping**:

```json
{
  "type": "PrivateChannel.onDisconnect",
  "payload": { "channelId": "pc-9f2c0b41d2e04a6d8f1e7c3b5a90d2e6" },
  "meta": {
    "requestUuid": "44e5f6a7-b8c9-4d0e-9f1a-2b3c4d5e6f70",
    "timestamp": "2026-07-30T09:44:12.6620410+00:00",
    "source": { "appId": "fx-trader", "instanceId": "inst-7c1a", "desktopAgent": "openfin-container" }
  }
}
```

**Result channels are one-way (creator → holder).** If you hold a channel created by a
**container app** and you broadcast onto it, the frame is **dropped** with a warning — that
channel's underlying data plane means "the producer produced" to every other reader of it. If
you hold a channel created by **another agent**, your broadcast *is* relayed to that agent,
which is then responsible for fanning it out. Either way you get no response, so do not build
a request/reply protocol on top of a result channel.

```mermaid
sequenceDiagram
    autonumber
    participant C as Your client (holder)
    participant B as Bridge
    participant A as Creating app / agent

    C->>B: raiseIntentRequest {intent: "StreamFxQuotes", …}
    B-->>C: raiseIntentResponse {intentResolution}
    B-->>C: raiseIntentResultResponse {intentResult{channel{id, type:"private"}}}
    Note over C,B: you hold the channel. Nothing is streaming yet.
    C->>B: PrivateChannel.onAddContextListener {channelId, contextType}
    B->>A: demand 0 → 1 — producer starts
    loop while you are listening
        A->>B: one datum
        B->>C: PrivateChannel.broadcast {channelId, context} meta{source, destination?}
    end
    alt you pause
        C->>B: PrivateChannel.onUnsubscribe {channelId, contextType}
        B->>A: demand → 0 — producer stops (channel survives)
    else you are done
        C->>B: PrivateChannel.onDisconnect {channelId}
        B->>A: demand → 0, holder released
        Note over B: no holders left ⇒ channel discarded
    else the creator goes away first
        A--xB: creator's socket closes / app evicted
        B->>C: PrivateChannel.onDisconnect {channelId}
        Note over C: your stream ended — as a MESSAGE, not as silence
    end
```

### 3.6 Serving what the bridge asks *you*

The bridge is a hub, so the traffic runs both ways: it will forward **you** a
`findIntentRequest`, a `findIntentsByContextRequest`, or a `raiseIntentRequest` when another
agent (or a container app) is looking for, or raising at, an app *you* front.

**There is no way to declare your apps.** This is the single most important structural fact
about bridging, and clients written from an FDC3 API mental model get it wrong:

> The exchanges defined are: `broadcast`, `findInstances`, `findIntent`,
> `findIntentsByContext`, `getAppMetadata`, `open`, `raiseIntent`, and the `PrivateChannel.*`
> messages.
> — `agent-bridging/spec.md`, *Individual message exchanges*

**`addIntentListener` is not in that list, and there is no bridging variant of it.** It exists
only in the *api* schemas, for an app talking to its own local agent. So:

- You never register anything with the bridge.
- Your apps are discoverable **only** because the bridge fans a `findIntent` out to you and
  **you answer it**. A client that connects and waits to be asked to register will simply
  never be discovered.
- Consequently there is no cache to invalidate and no registration to keep alive. Answer
  every fan-out promptly.

**How to answer.** Send an `agentResponse` (or `agentErrorResponse`) quoting **the bridge's**
`requestUuid` — not one of yours — with a fresh `responseUuid`, and no `source` or
`destination`:

```json
{
  "type": "findIntentResponse",
  "payload": {
    "appIntent": {
      "intent": { "name": "ViewChart" },
      "apps": [{ "appId": "zenith-charts", "instanceId": "chart-1", "title": "Zenith Charts" }]
    }
  },
  "meta": {
    "requestUuid": "<the requestUuid the bridge sent you>",
    "responseUuid": "f1e2d3c4-b5a6-4978-8a9b-0c1d2e3f4a5b",
    "timestamp": "2026-07-30T09:21:31.882Z"
  }
}
```

**The mistake to avoid in that payload:** `AppIntent.intent` is an `IntentMetadata` **object**,
not a string. `AppIntent` requires `["apps", "intent"]`; `IntentMetadata` requires `["name"]`.
Send `"intent": "ViewChart"` and the bridge's bind fails, so **your agent becomes an
`errorSource`** on that fan-out with `MalformedMessage` — the asking client sees a partial
result and never learns your apps existed.

**Rules for serving:**

| Rule | Why |
|---|---|
| Answer within **1500 ms** (`PeerRequestTimeoutMs`) | Past that the bridge stops waiting and records you as `ResponseToBridgeTimedOut`. The standard's *"recommended maximum timeout of 1500ms"* is the same number. |
| You need **not** stamp `desktopAgent` on your apps | The bridge stamps it, and *"should be overwritten by the Bridge"*. A value you *do* set is preserved — useful only if you front a further agent's apps. |
| Set `instanceId` on a running app | It is what distinguishes a live instance from a launchable one to the asker. |
| For a raise, answer **both phases** | `raiseIntentResponse` with an `IntentResolution` whose `source.instanceId` is set, then `raiseIntentResultResponse` with an `IntentResult`. |
| Your replies are **never throttled** | Quotas apply only to requests you *initiate*. Answering a fan-out is doing what the bridge asked; throttling that would make a cooperative peer an `errorSource`. |
| A malformed reply is **contained** | The bridge binds your `intentResolution` / `intentResult` before relaying, and refuses rather than forwarding: *"where responses to requests from other agents are malformed, the bridge MUST send a bridge error response message with `BridgingError.MalformedMessage` to the sender and record `BridgingError.MalformedMessage` as the error response from the responder"*. So a bug in your reply costs *your* agent its contribution, not the asker's parser. |

---

## 4. Discovery semantics you will otherwise get wrong

Three rules about `resultType`. Each is the spec's, each is pinned to the FDC3 conformance
suite, and each is a trap.

**(1) `resultType` matching is ordinal string equality.** Not a prefix, not a subtype
relation, not case-insensitive. The standard makes filtering mandatory:

> "An optional input context object and/or `resultType` argument may be specified, which the
> resolver MUST use to filter the returned applications such that each supports the specified
> input and result types"
> — `spec/fdc3/v2.2.3/website/docs/api/ref/DesktopAgent.md`

and the conformance suite fixes the comparison to an exact type name:
`findIntent("cTestingIntent", testContextX, "testContextZ")` returns only the app registered
`cTestingIntent(testContextX) => testContextZ`
(`spec/fdc3/v2.2.3/website/docs/api/conformance/Intents-Tests.md`).

**(2) The `channel` widening is one-way.** This is the single exception to exact matching:

> "If intent resolution to an app returning a channel is requested without a specified context
> type, the desktop agent MUST include both apps that are registered as returning a channel
> and those registered as returning a channel with a specific type in the response"
> — `api/ref/DesktopAgent.md`

So:

| You request | Matches `resultType: "channel"` | Matches `resultType: "channel<X>"` |
|---|---|---|
| `"channel"` | ✔ | ✔ |
| `"channel<X>"` | ✕ | ✔ (exact) |
| `"X"` | ✕ | ✕ — **a channel of `X` is not `X`** |

The conformance suite pins both halves against the same app set (app **E** declares
`=> channel`, app **F** declares `=> channel<testContextZ>`):
`findIntent(…, "channel")` returns E and F, `findIntent(…, "channel<testContextZ>")` returns F
alone. Widening only that way is deliberate: an app that promised "a channel" has not promised
one carrying `X`, and widening the other way would hand you a stream of the wrong type.

The practical consequence, which costs people an afternoon: **to find a streaming provider,
ask for `"channel"`** (or for the exact `"channel<X>"` string). Asking for the *context type*
`X` will not find it.

**(3) An app that declared no result type is excluded from any result-typed query.** It stays
fully discoverable when you ask *without* `resultType`. This is the same conformance table's
answer — app **G**, registered with no result type, is excluded from every result-typed search
of the intent it shares — and it is the honest reading: silence means *"we do not know what
this returns"*, and treating unknown as "matches" would break the MUST in the direction that
hurts you, handing a caller who asked for a chart an app that may never produce one.

A consequence specific to this bridge: **a launchable-but-not-running container app carries no
declaration at all** (it is a directory entry, not a registration), so it cannot declare a
result type and is excluded from result-typed discovery for the same reason. **Result-typed
discovery therefore sees only what is currently running.** If you need latent apps too, query
without `resultType` and filter yourself.

**And one about context type.** `payload.context`'s only use in discovery is its `type`, matched
against the input context type each app binds — also ordinal equality. So **a wrong context
type is indistinguishable from "nobody handles this intent"**: both produce no candidates, and
`findIntent` answers `NoAppsFound`. When debugging an empty result, check the context type
before concluding the app is gone.

---

## 5. Failure: the whole surface

### 5.1 The closed 24-member error union

Two fields carry errors, and **both are typed the same closed union**: `payload.error`, and
every item of `meta.errorDetails`. The schema types `errorDetails` items as
`api/common.schema.json#/$defs/ErrorMessages` — a `oneOf` over `ChannelError`, `OpenError`,
`ResolveError`, `ResultError` and `BridgingError` — and the standard's own generated
TypeScript flattens both into the identical union
(`spec/fdc3/v2.2.3/packages/fdc3-schema/generated/bridging/BridgingTypes.ts`,
`ResponseErrorDetail`).

**Prose is never valid in either field.** `"errorDetails"` reads like an invitation to
explain; it is not one. It is a machine-readable **per-source verdict**, positionally paired
with `errorSources`: *"Should be the same length as the `errorSources` array and ordered the
same"* (`agent-bridging/spec.md`). A conforming agent that validates its frames will reject a
sentence there — and this bridge does too, in **both** directions: a non-member in a field it
is binding is a bind failure.

The complete admissible set, verbatim from `BridgingTypes.ts#ResponseErrorDetail`:

| Group | Members |
|---|---|
| `ChannelError` | `AccessDenied`, `CreationFailed`, `MalformedContext`, `NoChannelFound`, `ApiTimeout`, `InvalidArguments` |
| `OpenError` | `AppNotFound`, `AppTimeout`, `DesktopAgentNotFound`, `ErrorOnLaunch`, `ResolverUnavailable` |
| `ResolveError` | `IntentDeliveryFailed`, `NoAppsFound`, `ResolverTimeout`, `TargetAppUnavailable`, `TargetInstanceUnavailable`, `UserCancelledResolution`, `IntentListenerConflict` |
| `ResultError` | `IntentHandlerRejected`, `NoResultReturned` |
| `BridgingError` | `AgentDisconnected`, `NotConnectedToBridge`, `ResponseToBridgeTimedOut`, `MalformedMessage` |

Twenty-four members. Note that some literals belong to more than one enum (`MalformedContext`,
`ApiTimeout`, `InvalidArguments`, `DesktopAgentNotFound`, `ResolverUnavailable`); the wire
carries the literal, so the group is only a way of talking about it.

> **Mind the spelling of one member.** The TypeScript *key* is `ResponseTimedOut` and the wire
> *value* is `"ResponseToBridgeTimedOut"` — `agent-bridging/spec.md` writes
> `ResponseTimedOut = 'ResponseToBridgeTimedOut',` and the bridging prose then cites the key.
> `api.schema.json` and every generated type carry the value, and **the value is what
> travels**. Transcribing from the prose puts a string on the wire that no schema admits.

**Where the human explanation went.** There is no conformant field for it on a bridging frame,
so it is not on the wire at all. The bridge logs it at every emission site — *"no app registers
intent 'X'"*, *"agent `acme` exceeded its quota of 200 request(s)/second"* — and that is the
half worth reading when something is wrong. If you are debugging, read the bridge's log; the
frame will only ever tell you the category.

### 5.2 Every literal this bridge emits, and what provokes it

The bridge can *receive* any of the 24 (a peer's own literal is carried through a collated
response rather than re-derived — the remote agent knows why its handler failed and the bridge
does not). It **emits** twelve. Everything the bridge sends you is in this table.

| Literal | On which message | Exactly what provokes it |
|---|---|---|
| `MalformedMessage` | `findIntentResponse` / `findIntentsByContextResponse` / `raiseIntentResponse`, matching your request's type | Your request did not satisfy **that exchange's** schema: a **required member missing**, a wrong type, `app.appId` empty on a raise, or — raise only — a missing `meta.source` or `meta.destination`, both of which its schema requires. Also emitted as your per-source `errorDetails` item on a fan-out when **you** answered unbindably; and to a raise's origin when the **target agent's** `intentResolution` or `intentResult` did not bind. |
| `NoAppsFound` | `findIntentResponse`; `raiseIntentResponse` | Discovery found **no candidates and no failed peers**. On a raise: the intent is registered by no container app at all. |
| `TargetAppUnavailable` | `raiseIntentResponse` | The named app does not resolve that intent, is neither running nor launchable, **or** you targeted **your own** agent name (an agent cannot raise at itself through the bridge). |
| `TargetInstanceUnavailable` | `raiseIntentResponse` | The target instance vanished mid-flight, **before** resolution could be answered. |
| `DesktopAgentNotFound` | `raiseIntentResponse`; `findIntentResponse` / `findIntentsByContextResponse` | The deciding `desktopAgent` (`meta.destination` first, then `payload.app` on a raise) names no currently connected agent. Includes the case where that agent disconnected between your `findIntent` and your raise, and a discovery request targeted with `meta.destination` at an agent that has gone. |
| `MalformedContext` | `raiseIntentResponse` | Either context gate failed — the standard context schema its `type` names, or the target app's registered input schema. **The two are wire-indistinguishable.** |
| `IntentDeliveryFailed` | `raiseIntentResponse` | Delivery began and did not complete: no handler took it; a timeout **before** resolution; the target agent's outbound queue was full so the forward never left; a **post-connection policy refusal**; or a peer sent an error literal that is not a union member (this is the sanitising fallback). |
| `ResolverUnavailable` | matching your request's type | **A per-agent quota refusal** (in-flight or rate), **an unexpected internal error** in the bridge, **an exchange this bridge does not implement** (`open`, `findInstances`, `getAppMetadata` — see [§7](#7-what-we-do-not-send-and-do-not-implement)), **or a raise that ended without producing an answer** (an internal fault, or a shutdown that cancelled it mid-flight — the bridge answers rather than leaving you waiting). **Wire-indistinguishable** — see below. |
| `IntentHandlerRejected` | `raiseIntentResultResponse` | The handler ran and threw. Delivery succeeded; the work failed. |
| `NoResultReturned` | `raiseIntentResultResponse` | The handler was reached but produced nothing in time, or the instance vanished **after** resolution. Also: a channel-typed intent on a host that cannot serve the channel arm. |
| `ResponseToBridgeTimedOut` | `errorDetails` item; `raiseIntentResponse`/`…ResultResponse` on a forwarded raise | A peer held the whole budget and said nothing — `PeerRequestTimeoutMs` for a fan-out leg, `ForwardRaiseTimeoutMs` for a forwarded raise. **A peer whose send queue was full lands here too**: your experience is identical (nobody answered), and the difference is the operator's fact, not yours. |
| `AgentDisconnected` | `errorDetails` item; `raiseIntentResponse`/`…ResultResponse` on a forwarded raise | The peer or target agent's **socket dropped** while the bridge was awaiting it. This fires **immediately** on socket close rather than waiting out the deadline — a dropped socket is a stronger signal than any timer. |

**Never emitted by this bridge** (though admissible inbound, so keep your parser permissive):
`NotConnectedToBridge`, `ResolverTimeout`, `UserCancelledResolution`, `ApiTimeout`,
`InvalidArguments`, `IntentListenerConflict`, and every `ChannelError`/`OpenError` member other
than the two shared literals above.

**Four places where you cannot branch on the literal, and must not try.** These are honest
consequences of a closed vocabulary that has no member for the situation, and closing them
would mean inventing a literal or adding a field — which breaks every agent that validates its
frames:

| Ambiguity | What you receive | What to do instead |
|---|---|---|
| A **quota refusal** vs the bridge's **internal-error** path | Both: `ResolverUnavailable` | Treat `ResolverUnavailable` as *retryable after a backoff*. That is right for a quota and harmless for an internal error. |
| An **unimplemented exchange** vs either of the above | All: `ResolverUnavailable` | The exception to the backoff advice, and the one case worth hard-coding: `open`, `findInstances` and `getAppMetadata` are **permanently** unavailable here, so retrying them only burns your quota. Do not call them; take instance and metadata from `findIntent` candidates, which carry both. |
| A **policy refusal** (a post-connection authorisation denial) vs a genuine **delivery failure** | Both: `IntentDeliveryFailed` | Do not retry aggressively. Surface it to the user as "could not be delivered". The reason reaches the container's own log and activity feed, not you. |
| **Standard-context** malformation vs the **target app's** input-schema rejection | Both: `MalformedContext` | Validate against the standard schemas yourself before sending — that eliminates the first cause, so what remains is the target's own contract. |

### 5.3 Malformed frames: two different treatments

The standard asks for one behaviour:

> "It is the Bridge's responsibility to validate all messages that flow to and from Desktop
> Agents. When a request message is malformed the bridge MUST send a bridge error response
> message with `BridgingError.MalformedMessage` error to the sender."
> — `agent-bridging/spec.md`

This bridge splits malformation into two tiers, because before the handshake there is no
correlation to answer *on*, and a peer that cannot frame a message is not one to hold a slot
open for.

| Tier | What counts | What you get | Socket |
|---|---|---|---|
| **Frame-level** | Oversized; not JSON; trailing content after the JSON value; root not an object; `type` missing or not a non-empty string; `payload` missing or not an object; `meta` missing or not an object | **No frame.** A WebSocket close: `1009` for oversized, `1002` otherwise, reason `MalformedMessage` or `frame too large` | **closed** |
| **Pre-handshake sequencing** | Any frame other than `handshake` while `Connecting`; a `handshake` that does not bind | **No frame.** Close `1002`, reason `expected handshake` or `MalformedMessage` | **closed** |
| **Payload-level, once `Active`** | A structurally valid `findIntentRequest` / `findIntentsByContextRequest` / `raiseIntentRequest` whose payload does not bind — **including a missing required member** | `bridgeErrorResponse` with `payload.error: "MalformedMessage"`, `type` matching your request, `meta.requestUuid` quoting yours | **survives** |
| **Unimplemented but well-formed** | Any other `type` on an `Active` socket — `broadcastRequest`, `openRequest`, `findInstancesRequest`, `getAppMetadataRequest`, `PrivateChannel.eventListenerAdded`/`…Removed` | **Silently dropped.** No response, no error, no close | **survives** |

Three consequences for your client:

1. **A missing required member is the malformation that matters.** `payload: null` and
   `payload: {}` fail at different tiers: `null` is not an object, so it is frame-level and
   costs you the socket; `{}` on a `findIntentRequest` is payload-level and gets you a
   `MalformedMessage` response. Build your frames from a schema, not by hand.
2. **A request with no `meta.requestUuid` gets nothing at all.** There is no correlation to
   answer on, so it is dropped — and if it also failed the frame checks, the socket goes. The
   standard says the same: *"Desktop Agent Bridge implementations should consider request
   messages that omit `meta.requestUuid` … to be invalid and should discard them."*
3. **Silence is a legitimate answer to an unimplemented `type`.** Do not wait on a response you
   will never get. Check [section 7](#7-what-we-do-not-send-and-do-not-implement) for the
   complete list of what falls into that hole. This is a deliberate deviation from the MUST
   above: dropping a frame for a feature the bridge advertises no support for is judged
   honest, and is not a reason to kill an otherwise healthy agent.

**And one thing that happens alongside all four tiers: every frame you send is evaluated against
its vendored schema, and what that verdict is *for* is a deployment's choice
(`Fdc3:InboundSchemaCheck`, on `/readyz`).** Under the default `warn` a violation is logged and
counted (`mcpbridge.fdc3.inbound.schema_violations`, by frame type) and **never refused** — the
tiers above are hand-written checks and they alone decide; `off` skips the evaluation; `refuse`
acts on it, per the table below. So under `warn` a `raiseIntentRequest` whose
`meta.source` names only an agent is accepted and forwarded, and the bridge's log says its
schema wanted an `AppIdentifier` there. The refusal the standard's MUST asks for is a decision
about forward compatibility as much as conformance — an agent built for a later FDC3 revision
carries members these schemas close against — so it is a deployment's choice:
`Fdc3:InboundSchemaCheck=refuse`. Under it the schema's verdict is taken on the receive loop and
acted on, and **what a refusal looks like does not change** — only what counts as malformed widens
to the whole schema:

| Under `refuse`, a schema-invalid… | Gets |
|---|---|
| request of an exchange that has a response (`findIntent*`, `raiseIntent`, `open`, `findInstances`, `getAppMetadata`) | `bridgeErrorResponse`, `payload.error: "MalformedMessage"`, `type` matching your request, your `requestUuid` quoted; socket **survives** |
| Request-only frame (`broadcastRequest`, every `PrivateChannel.*`) | the **generic** `bridgeErrorResponse` shape with `type` set to **your request's type**, `payload.error: "MalformedMessage"`, your `requestUuid` quoted — *"For 'request only' message exchanges, no specific error response schema is provided. Hence, the generic Bridge Error Response Message schema should be used for such messages (with the type set to match the request message type)"* (`agent-bridging/spec.md`); socket **survives** |
| request with no `requestUuid` | **dropped**, logged — nothing to correlate a refusal to; socket survives |
| `handshake` | close `1002`, reason `MalformedMessage` — the same as an unbindable one |
| response to a request the bridge made | **not judged here**: routed to the waiter that asked, which applies bind-or-`MalformedMessage` |

Check `fdc3Limits.inboundSchemaCheck` on `/readyz` to know which posture you are talking to;
[8.1](#81-post-fdc3validate-the-schemas-verdict-before-you-connect) gives you the same verdict on
demand, before you connect, whichever it is.

One more thing that will not happen: **a late response is discarded, not delivered.** If a
peer answers after its deadline, the bridge drops it — *"discard the response message (as it is
a delayed to a request that has timed out or is otherwise invalid)"*. So your collated response
is final: no second, better answer arrives on the same `requestUuid`.

### 5.4 Partial fan-out results

This is the part of bridging most worth understanding properly, because it is how you tell
*"nobody has that intent"* from *"we could not ask everybody"* — and those warrant completely
different behaviour in your client.

Three `meta` arrays, and the invariant that connects them:

| Array | Meaning | Length rule |
|---|---|---|
| `sources` | Agents that answered normally | one entry per contributing agent |
| `errorSources` | Agents that timed out, errored, or disconnected | one entry per failed agent |
| `errorDetails` | The per-agent verdict, **positionally paired** with `errorSources` | *"Should be the same length as the `errorSources` array and ordered the same"* |

**Read `errorDetails[i]` as the verdict on `errorSources[i]`.** Never as an overall verdict.

**Any success at all produces a success response.** The standard is explicit:

> "API calls that require a collated response from all agents where at least one agent returns
> a successful response, will result in a successful response from the Desktop Agent Bridge
> (i.e. no `error` element should be included), with the agents returning errors listed in the
> `errorSources` array and the error message strings they returned … listed in the
> `errorDetails` array"
> — `agent-bridging/spec.md`

A partial `findIntent` therefore looks like this — note that there is **no `payload.error`**,
and that `apps` is populated from the agents that did answer:

```json
{
  "type": "findIntentResponse",
  "payload": {
    "appIntent": {
      "intent": { "name": "ViewChart" },
      "apps": [
        { "appId": "chart-desk", "instanceId": "inst-3f", "desktopAgent": "openfin-container", "title": "Chart Desk" }
      ]
    }
  },
  "meta": {
    "requestUuid": "3f5a0f60-0a4b-4f6a-8f8a-2c2b6b1f9a10",
    "responseUuid": "aa1b2c3d-4e5f-4061-8a7b-8c9d0e1f2a3b",
    "timestamp": "2026-07-30T09:24:55.1180220+00:00",
    "sources": [{ "desktopAgent": "openfin-container" }],
    "errorSources": [{ "desktopAgent": "slowpoke" }, { "desktopAgent": "brokenagent" }],
    "errorDetails": ["ResponseToBridgeTimedOut", "MalformedMessage"]
  }
}
```

**When every source fails you get the error shape instead** — and note it has **no `sources`
member at all**, because by definition nothing succeeded:

```json
{
  "type": "findIntentResponse",
  "payload": { "error": "ResponseToBridgeTimedOut" },
  "meta": {
    "requestUuid": "3f5a0f60-0a4b-4f6a-8f8a-2c2b6b1f9a10",
    "responseUuid": "bb2c3d4e-5f60-4172-9b8c-9d0e1f2a3b4c",
    "timestamp": "2026-07-30T09:24:56.6200110+00:00",
    "errorSources": [{ "desktopAgent": "slowpoke" }],
    "errorDetails": ["ResponseToBridgeTimedOut"]
  }
}
```

**The per-agent verdicts, precisely:**

| What that peer did | Its `errorDetails` entry |
|---|---|
| Held the whole `PeerRequestTimeoutMs` budget and said nothing | `ResponseToBridgeTimedOut` |
| Its outbound queue was full, so the request never left the bridge | `ResponseToBridgeTimedOut` (identical from where you sit) |
| Answered with an `agentErrorResponse` | **that peer's own literal**, sanitised to a union member (a non-member becomes `IntentDeliveryFailed`) |
| Answered with a payload the bridge could not bind | `MalformedMessage` |
| Its socket dropped while the bridge was waiting | `AgentDisconnected` |

The bridge carries a peer's own literal through rather than re-deriving one — the remote agent
knows why its handler failed and the bridge does not — but never relays it unchecked, so a
peer's malformed field cannot make the bridge's response non-conformant.

**What this means for your client:**

- **`errorSources` non-empty ⇒ your result is incomplete.** Say so in your UI, or retry, but
  do not present it as authoritative. The specific case that will bite you: a raise at a
  candidate you never saw because its agent was an `errorSource`.
- **An empty `apps` array with a non-empty `errorSources` is not `NoAppsFound`.** Retry. An
  empty `apps` array with an empty `errorSources` genuinely means nobody has it.
- **The container is a source like any other.** If the container itself contributes nothing,
  `openfin-container` appears in neither array on a `findIntent` (it simply has no candidates);
  on a total failure it appears as the single `errorSource`.

```mermaid
sequenceDiagram
    autonumber
    participant C as Your client
    participant B as Bridge
    participant P1 as Agent "zenith" (answers)
    participant P2 as Agent "slowpoke" (silent)
    participant P3 as Agent "gonzo" (drops)

    C->>B: findIntentRequest meta{requestUuid: R}
    B->>P1: findIntentRequest (bridge uuid Z1)
    B->>P2: findIntentRequest (bridge uuid S1)
    B->>P3: findIntentRequest (bridge uuid G1)
    P1-->>B: findIntentResponse {appIntent}
    P3--xB: socket closes
    Note over B: gonzo fails IMMEDIATELY with AgentDisconnected —<br/>a dropped socket beats the timer
    Note over B: slowpoke burns its full 1500ms
    B-->>C: findIntentResponse (SUCCESS — zenith answered)<br/>sources: [zenith]<br/>errorSources: [slowpoke, gonzo]<br/>errorDetails: ["ResponseToBridgeTimedOut", "AgentDisconnected"]
```

### 5.5 Quotas, and how to back off

Two per-**session** ceilings apply to requests you **initiate**:

| Ceiling | Default | Setting | What it bounds |
|---|---|---|---|
| In-flight socket-origin intent requests | **64** | `Fdc3:MaxInFlightRequestsPerAgent` | How many of your requests may be being answered at once |
| Socket-origin intent requests per second | **200** | `Fdc3:MaxRequestsPerSecondPerAgent` | A **fixed** one-second window, not sliding |

What these do **not** bound: anything you send **in reply** to a bridge-initiated request (a
fan-out answer, a forwarded raise's two phases) — throttling a cooperative peer would convert
it into an `errorSource` for cooperating; the four `PrivateChannel.*` exchanges, which have no
response frame to refuse on; and memory, which the frame ceiling and the outbound queue bound
instead.

**What a refusal looks like.** A `bridgeErrorResponse` whose `type` matches your request and
whose `meta.requestUuid` quotes yours:

```json
{
  "type": "findIntentResponse",
  "payload": { "error": "ResolverUnavailable" },
  "meta": {
    "requestUuid": "3f5a0f60-0a4b-4f6a-8f8a-2c2b6b1f9a10",
    "responseUuid": "cc3d4e5f-6071-4283-9c8d-0e1f2a3b4c5d",
    "timestamp": "2026-07-30T09:26:00.4410090+00:00",
    "errorSources": [{ "desktopAgent": "openfin-container" }],
    "errorDetails": ["ResolverUnavailable"]
  }
}
```

**You cannot tell a quota refusal from an internal error**, and you cannot tell the rate
ceiling from the in-flight ceiling. FDC3's closed union has no member meaning "rate limited",
"too many requests" or "try again"; `ResolverUnavailable` is the only member whose normative
definition fits — *"Returned if the FDC3 desktop agent implementation is not currently able to
handle the request"* (`api/ref/Errors.md`). "Not currently able" is exactly a quota: refused
now, would succeed later. (The near miss, for the record: `ResolverTimeout`'s own text
redirects the non-UI case here — *"Please use `ResolverUnavailable` instead for situations
where a resolver UI or similar fails."*)

**How to back off.** Treat `ResolverUnavailable` as a **retryable refusal**, and retry the
whole request:

1. Cap your own concurrency well below 64. The defaults sit two orders of magnitude above what
   human-paced FDC3 traffic produces — a discovery per gesture, a raise per decision — so if
   you are near them you are looping.
2. On `ResolverUnavailable`, back off **exponentially with jitter** starting around 250 ms,
   with a cap (a few seconds) and a bounded attempt count. The rate window is one second wide,
   so a short first delay is usually enough.
3. **Do not tight-loop a retry.** The window is fixed, so a burst that straddles a boundary can
   momentarily pass twice the ceiling — and then be refused for longer.
4. **Do not reconnect to reset your allowance.** Quotas are per **session**, released when the
   socket dies, so a reconnect *does* give you a fresh allowance — and it also gives you a new
   session, possibly a **derived name**, and it drops every result channel you held. Reconnect
   is not a rate-limit strategy.
5. **Never retry on a fresh `requestUuid` while the original may still be in flight.** See
   [5.9](#59-duplicate-requestuuid-a-hazard-you-own) — but also note the converse: reusing the
   *same* uuid is worse.

**One refusal cause without a response.** If you also omitted `meta.requestUuid`, there is
nothing to answer on, and the request is simply dropped.

**The other bound you can feel: your outbound queue.** The bridge holds at most
`OutboundQueueDepth` (default **256**) frames per session for you. If you stop reading your
socket and that queue fills, the bridge **degrades** your session rather than growing its heap
on your behalf: further frames for you are discarded, and if you stay that way for
`DegradedGraceMs` (**30 s**) your socket is closed as `unresponsive` (`1001`). **Read your
socket continuously**, and do not do slow work on the receive path. Recovery is automatic —
one inbound frame plus a queue below its bound restores you — and while degraded you are still
fully served.

### 5.6 The frame-size ceiling

**1 MiB per frame** (`Fdc3:MaxFrameBytes`, default `1048576`). Enforced in two places:

- while accumulating WebSocket continuation frames — the bridge bails out **mid-message** at
  one byte past the ceiling rather than waiting for your last continuation, because the point
  of the ceiling is to cap what one peer can make it hold;
- again in the frame codec, on the assembled bytes.

**Consequence:** a close, `1009` (`MessageTooBig`), reason `frame too large`. **No error frame**
— there is no correlation to answer on, and you are past a memory bound rather than a protocol
one.

**What to do about it.** The ceiling applies to *your* frames and to the bridge's. Contexts are
where this bites: an `instrumentList` or a large `chart` context can approach it. Keep
contexts to identifiers and let the receiving app fetch the bulk. If you are streaming, send
many small `PrivateChannel.broadcast` frames rather than one batched giant. Fragmenting a
message across WebSocket continuation frames does **not** help: the ceiling is on the assembled
message.

### 5.7 Deadlines that close your socket

| Deadline | Default | Setting | What it means for you |
|---|---|---|---|
| Handshake | **10 s** | `Fdc3:HandshakeTimeoutMs` | Applied to each pre-`Active` stage separately: 10 s from socket accept to a bound `handshake`, then a further 10 s while credentials and your name are judged. Send your `handshake` promptly after `hello`. The standard sets no bound here; this one is local, because an accepted socket that never handshakes is a slot held by anyone who can open a TCP connection. Close: `1002`, reason `handshake timeout`. |
| Silence (TTL) | **60 s** without any inbound frame | `Fdc3:AgentTtlMs` | Moves you to `Degraded` — *not* a close. Bridging defines **no heartbeat message**, so this is a backstop against a half-open socket, not a missed-beat count. |
| Degraded grace | **30 s** in `Degraded` | `Fdc3:DegradedGraceMs` | Then closed as `unresponsive` (`1001`). |

Both time-driven transitions are observed by the sweep, so add up to `SweepIntervalMs`
(**5 s**) to each.

**There is nothing to send as a keepalive.** Bridging has no ping/heartbeat frame, and this
bridge accepts no invented one — an unrecognised `type` is silently dropped, which does at
least refresh your last-seen. If you want to be certain of staying `Active` through a long
idle period, rely on the WebSocket layer's own ping/pong (which your client library and Kestrel
handle) and on the fact that **`Degraded` costs you nothing**: you remain discoverable,
routable, and recover on your next frame. Do not build a synthetic-traffic keepalive.

### 5.8 Name collisions

Governed by `Fdc3:DuplicateNamePolicy`, default **`derive`**.

| Policy | Requested name is taken | You observe |
|---|---|---|
| `derive` (default) | The bridge appends `-2`, `-3`, … up to `-99`, truncating the stem to stay within 64 chars | A **successful** join whose `payload.addAgent` is not what you asked for — e.g. you requested `acme`, you are `acme-2` |
| `reject` | The handshake is refused | `authenticationFailed` with `message: "the requested agent name is unavailable"`, then close `1008` |

"Taken" includes the container's permanently reserved `openfin-container`, and — under
`derive` — the bridge will search `-2` … `-99` and only then refuse.

**Two rules follow.**

1. **Read your name from `addAgent`, always.** Never assume you got what you asked for. Under
   `derive` a client that assumes its requested name will address itself wrongly, mis-detect
   raises aimed at it, and fail to recognise its own entry in `allAgents`.
2. **A reconnect is a new session, not a resumption.** Nothing is inherited: not the name, not
   in-flight requests, not held result channels. The standard permits requesting the old name
   (*"If an agent disconnects from the bridge and later re-connects it MAY request and be
   assigned the same name it connected with before"*), and you usually will get it — but only
   if the bridge has already noticed the old session is gone. Reconnect too fast after an
   ungraceful drop and the dead session may still hold your name, so you get `acme-2`.
   Handling this correctly means: request your preferred name, then **use whatever you are
   given**.

### 5.9 Duplicate `requestUuid`: a hazard you own

**Reuse a `requestUuid` and the outcome depends on timing** — which is why it stays a hazard you
own even though the bridge now defends the case that matters.

- **While the first request is still in flight**, a repeat is **not dispatched again**. You get
  **one answer on that id**: the original's. Nothing extra is sent — FDC3's closed union has no
  member meaning "duplicate request", and none is needed, because the request you duplicated is
  still running under that very id. A second frame would put two responses on one correlation,
  which is the confusion the id exists to prevent.
- **Once the first has resolved**, the same id is an **ordinary new request** and is dispatched.
  The bridge has forgotten it by then, deliberately: the standard ends the obligation exactly
  there — *"a Desktop Agent Bridge implementation MUST retain a record of `requestUuid` fields for
  request message, until the request is fully resolved"* — so a longer memory would be policy the
  standard does not define, and you must not build on one.

**So do not treat this as idempotency.** It is a double-dispatch guard with a window you cannot
observe. Uniqueness remains **your** obligation and the standard says so: *"whenever a request
message is generated by a Desktop Agent it should contain a unique `meta.requestUuid` value"*, a
UUID per RFC 4122. Note also that the standard's only uuid-invalidity rule concerns *omission*, not
repetition — which is precisely why a repeat is absorbed rather than refused.

**What you must do:**

1. **Generate a fresh v4 UUID for every request.** No exceptions, no reuse across retries, no
   deriving a uuid from request content.
2. **Never retry by resending the same `requestUuid`.** If a request appears lost, either wait
   for your own timeout and give up, or retry with a **new** uuid — and be aware that a
   `raiseIntent` retried that way may execute the intent twice, which for a
   side-effect-producing intent (placing an order) is the failure that matters. Prefer
   surfacing the uncertainty to the user over silently retrying a raise.
3. **Defend your own correlation table.** Ignore a second response for a `requestUuid` you have
   already settled. A raise legitimately produces two responses; anything beyond
   `raiseIntentResponse` + one terminal frame is a duplicate.
4. **Do not assume responses on different uuids are ordered.** Frames from the bridge are
   delivered in the order it queued them, but two concurrent requests settle in whatever order
   their work finishes.

### 5.10 Shutdown, half-open sockets, and an absent container

**When the bridge shuts down** it drains every agent concurrently. What you observe, in order:

1. Any frames already queued for you are flushed, within `DrainTimeoutMs` (**2 s**).
2. Your socket is closed with `1000` (normal), reason `bridge shutting down`.

Note what you do **not** get: **no farewell message.** There is no "bridge going away" frame in
bridging, and you do not receive a `connectedAgentsUpdate` announcing your own removal. **A
normal close is the notification.** In-flight requests simply never answer — fail them locally
on socket close rather than waiting out your timeouts. Result channels you hold are closed
first, so you *should* see a `PrivateChannel.onDisconnect` for each before the socket goes, but
do not depend on it arriving inside a 2 s drain budget.

**Do the same in reverse on any close:** treat socket closure as terminal for everything
pending. The bridge does exactly that for you — the moment your socket drops, every fan-out and
forwarded raise awaiting you fails with `AgentDisconnected` rather than stalling out its
deadline, and every result channel you created or held is released.

**When your own socket half-opens** — the TCP connection is dead but neither end has been told,
the case a close never reports — nothing detects it immediately, because bridging has no
heartbeat. What happens:

- *From the bridge's side:* your silence trips `AgentTtlMs` (**60 s**) → `Degraded`, then
  `DegradedGraceMs` (**30 s**) → closed. Meanwhile, the first send that actually fails at the
  transport is itself a liveness verdict and closes you sooner. So expect eviction somewhere
  between "the next frame the bridge tries to send you" and ~95 s.
- *From your side:* you will see nothing at all — no error, no close — until your own transport
  notices. **Apply your own deadline to every request** and do not rely on the socket to tell
  you it is broken. If several requests time out in a row, reconnect rather than continuing to
  send into a dead socket.

There is one honest residual worth knowing: on a real socket the bridge's writer drains into
the OS send buffer whether or not your process ever calls receive. So a client whose bytes the
kernel accepts but whose process never reads them may flap between `Degraded` and `Active`
until sustained load pins its queue full. It costs you delivery, never correctness.

**When the container is absent or has no apps.** The bridge and the container are separate
concerns: `/fdc3` is up and serving as soon as the process is, and the container's own Desktop
Agent may be absent, still starting, or hosting no matching apps. From your side there is **no
distinct signal** for any of that — you get ordinary discovery answers:

| Situation | What you observe |
|---|---|
| Container present, no app registers the intent | `findIntent` → `NoAppsFound` (or a partial success if peers failed) |
| Container's agent not up / no apps at all | Identical to the above. Indistinguishable. |
| Raise at a container app that is not running but *is* launchable | Succeeds; the container launches it, and phase 1 arrives with phase 2 |
| Raise at a container app that is neither running nor launchable | `TargetAppUnavailable` |
| Raise whose `desktopAgent` is `openfin-container` while the container has nothing for that intent | `NoAppsFound` |

**Do not treat an empty discovery result as a fatal condition.** Container apps come and go —
desks open and close all day. Re-query on the user's next gesture rather than caching an empty
result, and use `connectedAgentsUpdate` as your signal that the *agent* population changed
(remember that container app population changes are **not** announced — there is no such
message in bridging).

### 5.11 Client-side error handling and retry

```mermaid
flowchart TD
    A["Frame received on your socket"] --> B{"payload.error is a string?"}
    B -- no --> C{"type"}
    C -- "findIntentResponse<br/>findIntentsByContextResponse" --> D{"meta.errorSources non-empty?"}
    D -- no --> E["Complete result. Settle."]
    D -- yes --> F["PARTIAL result. Use what you have,<br/>mark it incomplete, re-query later.<br/>Do NOT present as authoritative."]
    C -- "raiseIntentResponse" --> G["PHASE 1 — record the IntentResolution.<br/>Keep the pending entry OPEN."]
    C -- "raiseIntentResultResponse" --> H["PHASE 2 — settle on the IntentResult.<br/>Handle all three arms:<br/>context, channel, empty object."]
    C -- "PrivateChannel.broadcast" --> I["Deliver to the listeners on that channelId.<br/>Unknown channelId: ignore."]
    C -- "PrivateChannel.onDisconnect" --> J["Your stream ended. Drop the listeners.<br/>Do NOT send onDisconnect back."]
    C -- "connectedAgentsUpdate" --> K["Update your agent-population view.<br/>addAgent plus your handshake uuid<br/>means your own join."]
    C -- "any request type" --> L["The bridge is asking YOU.<br/>Answer within 1500ms,<br/>quoting ITS requestUuid."]
    C -- "anything else" --> M["Ignore. Never close the socket over it."]

    B -- yes --> N{"Which literal?"}
    N -- "ResolverUnavailable" --> O["RETRYABLE. Exponential backoff<br/>plus jitter from ~250ms, capped,<br/>bounded attempts, NEW requestUuid."]
    N -- "ResponseToBridgeTimedOut<br/>AgentDisconnected" --> P{"Was it a raise<br/>with side effects?"}
    P -- yes --> Q["DO NOT auto-retry.<br/>Surface the uncertainty:<br/>it may already have executed."]
    P -- no --> R["Retryable once, after a short delay,<br/>with a NEW requestUuid."]
    N -- "DesktopAgentNotFound<br/>TargetAppUnavailable<br/>TargetInstanceUnavailable" --> S["STALE TARGET. Re-run findIntent,<br/>then raise at a fresh candidate.<br/>The same target will fail identically."]
    N -- "NoAppsFound" --> T["Nothing offers this.<br/>Do not retry on a timer.<br/>Re-query on the next user gesture."]
    N -- "MalformedContext<br/>MalformedMessage" --> U["YOUR BUG. Never retry — it will fail<br/>identically forever. Log the frame<br/>you sent, and fix it."]
    N -- "IntentHandlerRejected<br/>NoResultReturned" --> V["Delivered; the work failed.<br/>Not retryable without user intent.<br/>Report the failure."]
    N -- "IntentDeliveryFailed" --> W["Could not be delivered. May be a policy<br/>refusal — indistinguishable. At most one<br/>cautious retry, then report."]
    N -- "anything else" --> X["Unknown to you but schema-legal.<br/>Treat as non-retryable and log it."]

    Y["Socket closed"] --> Z["Fail EVERYTHING pending immediately.<br/>Drop every held channel. Reconnect after<br/>a 5s-or-more backoff, handshake again,<br/>and take the name you are GIVEN."]
```

Five rules that the diagram encodes and that are worth stating on their own:

1. **Branch on `payload.error` being a string** — not on `meta.errorSources`, which a
   *successful* partial response also carries.
2. **Malformation is never retryable.** `MalformedMessage` and `MalformedContext` mean you sent
   something wrong; it will fail identically forever. A retry loop on these is a busy-loop that
   burns your quota and produces a second, identical failure.
3. **A stale target is a discovery problem, not a retry problem.** `DesktopAgentNotFound`,
   `TargetAppUnavailable` and `TargetInstanceUnavailable` all mean your candidate list is out
   of date. Re-run `findIntent`.
4. **Never auto-retry a side-effecting raise on an ambiguous failure.** A timeout or a
   disconnect after phase 1 means the intent *may already have executed*. Surface the
   uncertainty; do not place the order twice.
5. **Socket close fails everything.** Do not leave pending entries hoping for a late answer;
   the bridge will not send one.

---

## 6. Every timeout and limit

Every value below is a default and is configurable on the server. **Do not hard-code them.**
The live values are published on `GET /readyz` under `fdc3Limits` — which is the answer to
"which configuration is actually running?", a different question from "what is in the config
file?". Read them at startup if your behaviour depends on them.

| Bound | Default | Setting | What it bounds | Whose deadline |
|---|---|---|---|---|
| Handshake deadline | **10 s** | `Fdc3:HandshakeTimeoutMs` | Each pre-`Active` stage separately: accept → bound `handshake`, then judging credentials and name | **Bridge** (local; the standard sets none) |
| Agent TTL (silence → `Degraded`) | **60 s** | `Fdc3:AgentTtlMs` | Inbound silence before you are treated as possibly-gone | **Bridge** (local; there is no heartbeat in bridging) |
| Degraded grace | **30 s** | `Fdc3:DegradedGraceMs` | How long you may stay `Degraded` before closure | **Bridge** (local) |
| Sweep interval | **5 s** | `Fdc3:SweepIntervalMs` | How late any of the three above may fire | **Bridge** (local) |
| One peer's answer to a bridge request | **1.5 s** | `Fdc3:PeerRequestTimeoutMs` | A single fan-out leg. Past it that peer becomes an `errorSource` | **Bridge**, matching the standard's *"recommended maximum timeout of 1500ms"* for a DA answering the bridge |
| A forwarded raise's total budget | **60 s** | `Fdc3:ForwardRaiseTimeoutMs` | A raise relayed to another agent, end to end | **Bridge** (local; deliberately far longer, because a raise can wait on a human) |
| Drain budget at shutdown | **2 s** | `Fdc3:DrainTimeoutMs` | Flushing queued frames before your socket closes. Also bounds the polite close handshake | **Bridge** (local) |
| Max frame bytes | **1 MiB** | `Fdc3:MaxFrameBytes` | One message, assembled | **Bridge** (local) |
| Outbound queue depth per session | **256 frames** | `Fdc3:OutboundQueueDepth` | What the bridge will hold for a client that is not reading | **Bridge** (local) |
| In-flight socket-origin requests per agent | **64** | `Fdc3:MaxInFlightRequestsPerAgent` | Concurrent requests you may have outstanding | **Bridge** (local) |
| Socket-origin requests/second per agent | **200** | `Fdc3:MaxRequestsPerSecondPerAgent` | Fixed one-second window | **Bridge** (local) |
| Remote-raise chain length | **4 hops** | `Fdc3:MaxRemoteHops` | Loop protection on chained raises. Invisible to you — carried on the bridge's own internal messages, never as a field on an FDC3 frame | **Bridge** (local) |
| **Your** wait for a collated response | **you choose; 3 s recommended** | — | Your own request deadline | **You**, per the standard's *"recommended maximum timeout of 3000ms"* |
| **Your** reconnect backoff | **≥ 5 s** | — | Between connection attempts | **You**, per the standard's *"minimum wait period of 5 seconds"* |

**The two numbers the standard recommends, quoted exactly:**

> "The Bridge SHOULD also implement timeout for waiting on DA responses. Assuming the message
> exchange will be all intra-machine, a recommended maximum timeout of 1500ms SHOULD be used.
> Similarly, Desktop Agents SHOULD apply a timeout to requests made to the bridge that require
> a response (collated or otherwise), to handle situations where the bridge is not responding
> as expected. A recommended maximum timeout of 3000ms SHOULD be used in this case."
> — `agent-bridging/spec.md`

**How ours relate to them.**

- `PeerRequestTimeoutMs` **is** the standard's 1500 ms, adopted as the default. It bounds each
  fan-out leg independently and in parallel, so a `findIntent` across *n* peers still completes
  in ~1500 ms rather than *n* × 1500 ms. That budget sits strictly inside your recommended
  3000 ms wait — deliberately, so that a slow peer produces a *partial answer within your
  deadline* rather than a client-side timeout.
- **Your 3000 ms wait is right for discovery and wrong for a raise.** The standard's number is
  calibrated for collated request/response. A raise is *"Request Multiple Response (single)"*
  and its second phase can legitimately take a minute — the bridge itself allows 60 s for a
  forwarded one. Use a separate, much longer deadline for `raiseIntentRequest`, or you will
  abandon healthy approvals. Consider showing "waiting for approval" once phase 1 arrives.
- **The bridge's local deadlines are all longer than the standard's**, and every one of them
  exists because the standard bounds nothing there: bridging defines no heartbeat, no handshake
  deadline, and no frame ceiling. A connection you can open and then hold idle forever is a
  resource anyone on the desktop can take.

---

## 7. What we do NOT send and do NOT implement

A client built against the standard rather than against *this* bridge will look for these.
Every one of them is a `type` you may safely never handle, or a behaviour you must not wait
for. **Which of the two depends on whether the standard defines a response for the exchange**, and
this bridge follows that line exactly:

- an unimplemented **Request/Response** exchange is **refused** with
  `ResolveError.ResolverUnavailable` on its own response type, so you fail fast;
- an unimplemented **Request only** exchange is **silently dropped** — there is no response frame
  in the standard to send, and none is invented. Do not register a waiter for those.

**Request/Response exchanges we refuse — you get an error frame, not silence:**

| `type` | You receive | Notes |
|---|---|---|
| `openRequest` | `openResponse`, `payload.error: "ResolverUnavailable"` | `fdc3.open`. Out of scope: this bridge serves intent workflows, and launching an app *without* an intent is not one. Raising an intent at a candidate with no `instanceId` already launches it. |
| `findInstancesRequest` | `findInstancesResponse`, same literal | Out of scope. You cannot enumerate instances of an app; `findIntent`'s candidates are the only instance information available — and they carry `instanceId` when the provider is running. |
| `getAppMetadataRequest` | `getAppMetadataResponse`, same literal | Out of scope. `AppMetadata` reaches you only as a `findIntent` candidate — which *is* an `AppMetadata`, so nothing is withheld. |

`ResolverUnavailable` is the closest member of the closed union (*"not currently able to handle the
request"*) and is legal on all three, being a member of both `OpenError` and `ResolveError`. **You
cannot distinguish it from a genuine refusal or from a quota rejection** — the union has no
"unsupported exchange" member and we do not invent one. Treat these three as permanently
unavailable rather than retrying them.

**Request-only types we never send, and silently drop from you:**

| `type` | Notes |
|---|---|
| `broadcastRequest` | Plain `broadcast` on a user or app channel. **Not implemented.** An agent that broadcasts will not reach container apps, and will get no error saying so — the exchange defines no response frame, so there is nothing to say it with. Note the distinction: channel **state** is synchronised at connect (step 5, required to connect at all), and `PrivateChannel.*` messaging **is** implemented — but only for a channel handed back as an intent result. |
| `PrivateChannel.eventListenerAdded` | **Knowing omission.** These tell a bridge which lifecycle handlers a channel's *creator* has registered, so an agent may skip sending events nobody listens for. This bridge always forwards, so the optimisation has nothing to switch off; a message whose only effect is to suppress correct behaviour is better absent than half-honoured. |
| `PrivateChannel.eventListenerRemoved` | Same. |

**Response frames that exist in the standard and that we never emit:**

- **`RaiseIntentNeedsResolutionResponsePayload`** — the "show a resolver UI" arm of
  `raiseIntentResponse`. A bridged raise is pre-targeted by definition, so there is never
  ambiguity for the bridge to hand back. **You will only ever receive
  `{ intentResolution }` or `{ error }` on `raiseIntentResponse`.** Resolution is your job,
  before you raise.
- **Any response to a `PrivateChannel.*` frame.** All four are "Request only". No ack, no
  error, no confirmation, ever.
- **Any frame acknowledging a dropped or unroutable message.** Silence is the answer.

**Error literals we never emit** (still keep your parser permissive — a peer's literal can
reach you through a collated response): `NotConnectedToBridge`, `ResolverTimeout`,
`UserCancelledResolution`, `ApiTimeout`, `InvalidArguments`, `IntentListenerConflict`,
`AccessDenied`, `CreationFailed`, `NoChannelFound`, `AppNotFound`, `AppTimeout`,
`ErrorOnLaunch`.

**Behaviours the standard describes that this bridge does not have:**

| Not implemented | Consequence for you |
|---|---|
| **A standalone bridge** | The standard assumes one; this process is the bridge *and* the front door of the `openfin-container` Desktop Agent. No wire difference — but see [the framing section](#every-agent-is-served-identically-one-agent-is-not-connected) for what you must not infer, chiefly that `openfin-container` never appears in `allAgents`. |
| **Port range 4475–4575 and discovery by scanning** | Configure `ws://localhost:7346/fdc3`. Scanning will not find us. |
| **A bridging `addIntentListener`** — there is no such message in the standard | You cannot declare your apps. You are discovered only by answering fan-out. Remote apps are consequently never registered into the container's own registry, and never appear on its MCP surface. |
| **JWT verification** | The seam exists; no verifier ships. `authRequired: false` admits any local process. |
| **Idempotency on `requestUuid`** | A repeat is not dispatched twice *while the first is in flight*, and after it resolves the same id is a fresh request. See [5.9](#59-duplicate-requestuuid-a-hazard-you-own). Uniqueness is yours. |
| **A `MalformedMessage` response to a *frame-level* malformation** | You get a close instead. See [5.3](#53-malformed-frames-two-different-treatments). |
| **A distinct literal for an unimplemented `type`** | The three Request/Response exchanges answer `ResolverUnavailable`, indistinguishable from a genuine refusal; the Request-only ones stay silent. See §7's two tables above. |
| **Joining an existing bridge as an agent** | This process hosts the bridge; it does not dial into one. Bridging is a star topology with one bridge per desktop. |
| **Two-way result channels** | A result channel is creator → holder. Broadcasting into a container-created channel is dropped. |
| **Any heartbeat or keepalive frame** | None exists in bridging, and none is accepted. Rely on WebSocket ping/pong; `Degraded` is harmless. |
| **A "bridge shutting down" frame** | A normal close (`1000`) is the notification. |

**One more structural fact, stated because it explains several of the rows above.** This single
process plays **two** spec roles at once: the **Bridge** (hosting this socket, assigning names,
broadcasting) and **one connected Desktop Agent** (the OpenFin container, whose apps come from
its own registry). A reader who knows the standard expects those separate. The container's
agent name is `openfin-container`, it is permanently reserved, and it appears in
`sources`/`errorSources` and in `AppMetadata.desktopAgent` exactly like any other agent — which
is the point: you address container apps the same way you address a peer's.

---

## 8. Readiness, and what it tells you

`GET /readyz` is HTTP, unauthenticated, and useful to you at startup:

- `fdc3Agents` — every connected agent's assigned **name**, **state** (`Active`, `Degraded`, …)
  and **lastSeen**. Per-agent rather than a count, because "three connected" and "three
  connected, one degraded" are different situations and only one of them is fine.
- `fdc3Limits` — every bound and timeout in [section 6](#6-every-timeout-and-limit) **as the
  process is actually running it**, plus `enabled`, `authRequired`, `duplicateNamePolicy` and
  `allowedOrigins` as postures. Every one of those is overridable on the command line, which is
  exactly how the numbers and somebody's belief about them come apart. `allowedOrigins` is the
  origin allowlist in force ([1.1](#11-the-endpoint-and-its-binding)); an **empty array is the
  operationally interesting answer**, because it means browser clients are unrestricted.

Two things to know about the verdict:

- **A degraded agent does not make the surface unready.** It is an agent the bridge is still
  serving. Gating readiness on it would flap the process out of rotation every time one peer
  had a slow second.
- **The one FDC3 condition that returns `503`** is `authRequired: true` with no verifier
  composed in — the endpoint accepts sockets, advertises `authRequired`, and refuses every
  handshake. If your handshakes are being refused and you cannot see why, check `/readyz`
  first.

Nothing secret is published here: `authRequired` is a boolean posture, not a credential.

`fdc3Limits.inboundSchemaCheck` is one more posture, and the one that changes what you get back:
`warn` (the default) means every frame you send is evaluated against its vendored schema and a
violation is **logged and counted, never refused**; `refuse` means a schema-invalid request is
answered `MalformedMessage` — see [5.3](#53-malformed-frames-two-different-treatments) for the
exact table; `off` means neither.

### 8.1 `POST /fdc3/validate`: the schema's verdict before you connect

The same catalog the bridge holds your frames to, as an HTTP call you can make from a test, a
script or a terminal while you are still building. It touches no bridge state, needs no socket
and no authentication, and it discloses nothing but the spec.

**Request.** The body is **one bridging frame**, exactly as you would send it on the socket. The
optional `direction` query selects the schema family:

| `direction` | Checks the frame as | Use it for |
|---|---|---|
| `agent-to-bridge` (default) | something **you send** — the `*AgentRequest` / `*AgentResponse` / `handshake` schemas | your client's outbound frames |
| `bridge-to-agent` | something **you receive** — the `*BridgeRequest` / `*BridgeResponse` / connection-step schemas | a captured frame you are writing a parser against |

```bash
curl -s -X POST http://localhost:7346/fdc3/validate \
  -H 'content-type: application/json' \
  -d '{ "type": "raiseIntentRequest",
        "payload": { "intent": "CreateFxOrder", "context": { "type": "demo.fx.order" }, "app": { "appId": "fx-trader" } },
        "meta": { "requestUuid": "r-1", "timestamp": "2026-09-06T10:00:00Z", "source": { "appId": "acme-blotter" } } }'
```

**Response** — always `200` when the request itself was well-formed; the verdict is in the body:

```json
{
  "valid": false,
  "direction": "agent-to-bridge",
  "type": "raiseIntentRequest",
  "schemas": ["bridging/raiseIntentAgentRequest.schema.json"],
  "detail": "`raiseIntentRequest` frame failed bridging/raiseIntentAgentRequest.schema.json: /payload/app: Required properties [\"desktopAgent\"] are not present; /meta: Required properties [\"destination\"] are not present"
}
```

That response is a verbatim capture from a running bridge (2026-09-06), pretty-printed. A stray
member inside an identity node is reported in its own words rather than as a schema path:

```json
{ "valid": false, "direction": "agent-to-bridge", "type": "findIntentRequest",
  "schemas": ["bridging/findIntentAgentRequest.schema.json"],
  "detail": "`findIntentRequest` frame carries undeclared member(s) [type] in `meta.source`, which the schema closes with unevaluatedProperties: false" }
```

`schemas` names the vendored file(s) the frame was held to, under
`spec/fdc3/v2.2.3/packages/fdc3-schema/schemas/` — a response `type` lists its success and error
shapes, and the frame passes if either accepts it. `detail` is `null` on success and otherwise the
first few violations, each as a JSON-pointer path and the rule it broke. A `type` the protocol does
not define for that direction is itself a failure (`hello` sent *to* the bridge, say).

**What is `400`, and what is not.** A body that is not JSON, or not a single object, or a
`direction` other than the two above, is `400` with a one-line reason — those are faults in the
request, not in the frame. A frame that fails its schema is *never* `400`: that is the answer you
came for, and it is `200 { "valid": false, … }`. The body is bounded by the same
[frame ceiling](#56-the-frame-size-ceiling) as the socket.

**Three things this verdict is not.**

- It is not what the bridge will *do* with the frame. The socket refuses on the hand-written
  checks in [5.3](#53-malformed-frames-two-different-treatments), which are narrower than the
  schema; a frame can be `valid: false` here and still be answered, and a scanner-shaped `type`
  is `valid: false` here and silently dropped there. Conformance and behaviour are two lists.
- It is not the standard's own validator. Three constructs in the vendored v2.2.3 schemas are
  normalised so a 2020-12 evaluator honours them as a draft-07 one would (`unevaluatedProperties:
  false` dropped, `oneOf` read as `anyOf`, tuple-form `items` read as every-item) — each documented in
  `Fdc3SchemaDialect` with the schema line it answers to, and each strictly *more* permissive than
  the raw text except on `sources` arrays, where every element is checked rather than only the
  first. The identity objects (`meta.source`, `meta.destination`, `payload.app`) are then
  re-closed by hand, so a stray member inside one is still reported.
- It is not a substitute for the reference client's own validation. `packages/fdc3-agent` rejects
  a malformed frame *it receives* rather than stripping it; this endpoint is the same rule offered
  to a client written in anything.

---

## 9. A working reference client

`packages/fdc3-agent` in this repository is a complete, dependency-free TypeScript client for
this surface, written to be read: it connects, handshakes, takes the name it is given,
discovers, raises, consumes result channels, and — in provider mode — answers the requests the
bridge forwards to it. It validates every frame against a mirror of the vendored schemas, so it
is also the repo's independent check that this wire is genuinely FDC3-shaped.

If you have access to it, its [README](../packages/fdc3-agent/README.md) is the ten-minute
version — connect, discover, raise, stream, provide — and three files answer most "what exactly do
I send?" questions:

| File | What it settles |
|---|---|
| `packages/fdc3-agent/src/wire.ts` | Every payload and `meta` shape as a validating schema, each annotated with the vendored schema path it came from |
| `packages/fdc3-agent/src/agent.ts` | The connection dance, two-phase raise correlation, the holder half of `PrivateChannel`, and provider-mode answering |
| `packages/fdc3-agent/test/e2e.live.test.ts` | A conformance run against a real bridge, end to end |

**This document is written to stand alone without it.** Everything above is stated so that a
client can be built from this page plus the vendored FDC3 schemas; the reference client is
corroboration and a shortcut, not a dependency.

---

## Where to go next

- [docs/FDC3-COVERAGE.md](FDC3-COVERAGE.md) — the feature-by-feature coverage map against the
  standard: what is implemented, what is deliberately out of scope, every knowing deviation
  with its reasoning, and where each claim is proven.
- [docs/FLOWS.md](FLOWS.md) — the same exchanges as internal sequence diagrams, showing what
  happens on the container side of the bridge.
- [docs/CAPABILITIES.md](CAPABILITIES.md) — which component owns which decision, and the
  known gaps.
- [spec/README.md](../spec/README.md) — how the FDC3 standard is vendored here, and how to
  verify the copies.
