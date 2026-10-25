# Presenter runbook — the ~15-minute live demo

The act-by-act script for driving this repo live: what to **say**, what to **do**, what the
audience should **see**, and the exact fallback when a step goes sideways. It is written for
the **kernel topology** as the main stage (the production shape — you can watch the kernel
and router orchestrate), with the Capability Gallery running alongside so the spectrum —
floor to full-fat desk — is on screen in one sitting.

You drive the calls one of two ways, and this runbook supports both:

- **MCP Inspector** as the on-screen client (visible JSON, a Sampling tab, an Elicitation
  prompt) — best when the audience should *see the wire*.
- **`npm run present`** — the press-Enter driver in this repo. It fires the same acts,
  prints a talking point per act, and handles the elicitation picks and the scripted
  sampling completion in the terminal. Best when you want to narrate without typing JSON.
  It is the fallback if Inspector misbehaves, and vice-versa.

Total runtime target: **~15 minutes** (7 acts). Per-act timings below sum to ~13; the slack
absorbs questions and the reset if you re-run.

---

## Pre-flight checklist (10 minutes before)

**1. Start the main stage.** Two commands, two terminals:

```bash
npm run demo:kernel      # bridge (kernel mode) + fx-trader + fx-sales + platform-services
npm run dev -w gallery    # the Capability Gallery (dev port 5176), registers as capability-gallery
```

> `demo:kernel` starts fx-sales's **dev server**, but you will **not open its window** — the
> launch-on-intent act (5) needs Desk 4 *closed* so it shows up as *launchable*. Leaving the
> Vite server running is fine; what matters is that no fx-sales browser tab is open.

**2. Open exactly these browser pages** (order matters) — and open kernel + router as
**separate browser windows, not background tabs**. Browsers freeze background tabs
after a few minutes; a frozen kernel stops registrations, and a frozen router stalls
every invocation (the symptom is `TIMEOUT: request platform/router/route`). Keeping
them as their own — even minimized-to-side — windows keeps their timers alive.

| Page | URL | Why |
|---|---|---|
| kernel | http://localhost:5175/kernel.html | Owns `platform/control` — **open first, own window, keep open** |
| router | http://localhost:5175/router.html | Interop Router — routes every call; shows the launch card in act 5. **Own window** |
| Desk 7 | http://localhost:5173 | fx-trader — the order ticket, blotter, Desk Assistant |
| gallery | http://localhost:5176 | the rung list + live activity feed |

**Do NOT open** http://localhost:5174 (fx-sales). Closed is the point of act 5.

**3. Health check.** `GET http://localhost:7346/readyz` should return roughly:

```jsonc
{
  "status": "ready",
  "transport": "wshub",
  "topology": "kernel",
  "apps": [ { "appId": "fx-trader", "tools": 2, "resources": 1 },
            { "appId": "capability-gallery", "tools": … } ],
  "launchable": [ { "appId": "fx-sales", "intents": ["CreateFxOrder"] } ],
  "mcpSessions": 0,
  "limits": { … }, "mcpLimits": { … }, "fdc3Limits": { … }   // the tunables, as actually running
}
```

Confirm: `topology: "kernel"`, `fx-trader` and `capability-gallery` under `apps`, and
`fx-sales` under `launchable` (not `apps`). If fx-sales is under `apps`, its window is open —
close it.

If you get a **503** instead, the body's `status` and `reason` name the cause outright —
`bus disconnected` (the container is not up, or is in another security realm), `draining` (an
earlier bridge is still shutting down), or `surface not ready`. Do not proceed until it is `ready`;
a 503 here is the same fault that will otherwise surface mid-demo as a call that times out.

**4. Connect your on-screen client.**

- **MCP Inspector**: `npx @modelcontextprotocol/inspector`, Transport = *Streamable HTTP*,
  URL `http://localhost:7346/mcp`, Connect. Inspector declares elicitation and sampling, so
  acts 5 and 7 work. Optionally send `logging/setLevel {"level":"info"}` to narrate lifecycle.
- **or the driver**: `npm run present` (in a third terminal). It runs its own pre-flight
  (hits `/readyz`, prints topology + registered/launchable apps, warns but does not exit on
  a missing app), opens TWO client connections — a legacy 2025-11-25 session declaring
  sampling (acts 1/2/3/6/7) and a 2026-07-28 probe declaring elicitation (act 5's MRTR) —
  printing each connection's negotiated protocol version, era, and session id, and turns
  logging to `info` for you. `npm run present -- --act N` jumps to an act; `q` quits cleanly.

**5. "State is clean" check.** On the Desk 7 window there must be **no ticket awaiting
approval** (no amber *agent request* banner). If one is parked from a rehearsal, click
**Reject** — an orphaned `PENDING_APPROVAL` makes the next `create-fx-order` fail with
`HANDLER_ERROR: a ticket is already awaiting trader approval`. The blotter may have rows from
the sim flow; that is fine (and useful for acts 6–7).

---

## The arc, act by act

Each act: **Say** (2–3 honest sentences) · **Do** (the exact call/click) · **See** (what
changes on screen) · **If it goes sideways** (the specific fallback). "Driver" notes call out
what `npm run present` does for that act.

### Act 1 — The floor: eleven lines of app code · ~1 min

- **Say.** "Before the trading desk, here's the floor. This gallery tool is a request
  handler and an input schema — no UI, no output schema, about eleven lines. That's the
  cheapest thing an app team can register and still be useful to an agent."
- **Do.** Call `echo-upper` `{ "text": "hello desk" }` (gallery).
- **See.** Result `{ "result": "HELLO DESK" }`; the gallery *activity feed* logs the call.
- **If it goes sideways.** Gallery not listed → `npm run dev -w gallery`, wait for it to
  register in the feed, retry. (Driver: skips act 1 with a note if the gallery is absent.)

### Act 2 — A call that moves real UI · ~1.5 min

- **Say.** "One rung up: an intent tool. The call raises an FDC3-style intent the gallery
  window is listening for. There's no return value worth reading — the point is the agent is
  moving a window a human is watching."
- **Do.** Call `set-status-banner` `{ "text": "Driven by the presenter", "tone": "ok" }`.
- **See.** The gallery's status banner changes to that text in the green ("ok") tone; the
  feed logs `set-status-banner → …`.
- **If it goes sideways.** Banner didn't move but the call returned → the gallery tab is
  backgrounded/frozen; bring it to front and retry. (Driver: prints the returned object too.)

### Act 3 — The desk order + follow the link · ~2.5 min

- **Say.** "Now the integrated desk. `create-fx-order` populates a ticket for a human and
  returns `PENDING_APPROVAL` — but notice it *also* hands back a resource link to the
  blotter. The agent never knew that URI; the desk told it where the fill will land. We
  follow the link, the trader approves, and the fill streams in."
- **Do.**
  1. Call `create-fx-order` `{ "pair": "EURUSD", "side": "BUY", "notional": 5000000, "targetAppId": "fx-trader" }`.
  2. `resources/subscribe` `fx://blotter`.
  3. On the **Desk 7 window** click **Approve ▸ Fill**.
  4. `resources/read` `fx://blotter` (or watch the `resources/updated` stream).
- **See.** Desk 7 shows the amber *agent request* ticket. The result carries
  `structuredContent { orderId: "ORD-…", status: "PENDING_APPROVAL" }` **and** a
  `resource_link` to `fx://blotter`. After Approve ▸ Fill, the blotter row `ORD-…` flips to
  `FILLED` with an `AGENT` source, and a `notifications/resources/updated` fires.
- **If it goes sideways.**
  - `HANDLER_ERROR: a ticket is already awaiting trader approval` → an orphaned ticket;
    click **Reject** on Desk 7, retry.
  - No fill after you clicked → the Desk 7 tab was backgrounded and froze; bring it to front,
    click again. (Driver: polls `fx://blotter` for the `FILLED` row with a 120s visible
    timeout and a skip; retries the orphaned-ticket case out loud.)

### Act 4 — Durable approval as a task · ~2 min

Staged on `create-fx-order` (not the gallery's `confirm-action`), because the desk's true
`FILLED`/`REJECTED` is the repo's headline and **Approve ▸ Fill** is the exact gesture the
audience just learned — so the *only* new idea on screen is the task, not the domain.

- **Say.** "Same order, but task-augmented. It returns a task id *immediately* —
  `PENDING_APPROVAL` isn't the answer, the task is. The real result only exists after a human
  clicks, maybe minutes later, so a task-aware client polls for it instead of guessing."
- **Needs a 2026-07-28 declaration, per request.** Tasks are the `io.modelcontextprotocol/tasks`
  extension, declared per request in `_meta` — only a request carrying that declaration can
  opt in (Claude Code's v2 runtime, MCP Inspector on SDK 2.x, any client speaking the wire
  directly). A request that omits it gets the plain synchronous `PENDING_APPROVAL` instead,
  by design. **`npm run present` drives this act over the raw wire, not through
  `@modelcontextprotocol/client`'s typed `callTool()`/`request()`**: the 2.x TS SDK
  (`@modelcontextprotocol/client`, verified on 2.0.0 and re-checked in 2.4.0; there is no
  `@modelcontextprotocol/sdk@2.x`) has no runtime support for the tasks extension on either wire era (its own source marks
  `Task`/`TaskCreationParams` "2025-11-25 wire vocabulary with no SDK runtime", and the
  2026-07-28 `tools/call` response schema is a plain union of `CallToolResult` and
  `InputRequiredResult` — no third "task" member); a task-shaped response makes the SDK's
  `callTool()` throw `SdkError(UNSUPPORTED_RESULT_TYPE)` before the caller ever sees the
  `taskId`. See the header comment on `scripts/present.mjs`'s `rawMcpRequest()` for the exact
  verification (source citations + an in-process probe) and the spec citations it hand-rolls
  the request against.
- **Do.**
  1. Make the call task-augmented — Inspector's task toggle, or a hand-built request
     declaring `io.modelcontextprotocol/tasks` in `_meta['io.modelcontextprotocol/clientCapabilities'].extensions` —
     for
     `create-fx-order` `{ "pair": "GBPUSD", "side": "SELL", "notional": 3000000, "targetAppId": "fx-trader" }`.
  2. On **Desk 7** click **Approve ▸ Fill** (or **Reject**).
  3. `tasks/get { taskId }` → watch `working` → `completed`, whose `result` is the real
     `CallToolResult`.
- **See.** The immediate reply is a task — `{ taskId, status: "working", ttlMs,
  pollIntervalMs }`, no tool result. After the click, `tasks/get` shows `completed` and
  carries the real `CallToolResult` `{ orderId, status: "FILLED", rate, … }`.
- **If it goes sideways.**
  - Task never leaves `working` → you didn't click, or the approval window lapsed (it settles
    `failed` with "no decision arrived"). Click, or re-run.
  - Got a plain `PENDING_APPROVAL` result, not a task → the request didn't declare the tasks
    extension (or the bridge chose to answer synchronously anyway). Confirm the `_meta`
    envelope carries `io.modelcontextprotocol/clientCapabilities.extensions['io.modelcontextprotocol/tasks']`
    and the `MCP-Protocol-Version: 2026-07-28` header, then retry.
  - **Note the two clocks:** the task `ttlMs` (= the bridge's retention window) is not the
    approval window (`TaskApprovalTimeoutMs`). Don't dawdle past the approval window even if
    the ttl is long.

### Act 5 — Ask the human mid-call: pick, then launch consent · ~2.5 min

- **Say.** "This time I *don't* say which desk. Two apps provide `create-fx-order`, so instead
  of erroring, the bridge asks me — a pick dialog, right inside the call. And if I pick the
  sales desk, which isn't even running, it asks a second question: consent to launch it. The
  launch is part of the act — watch the router."
- **Do.**
  1. Call `create-fx-order` `{ "pair": "EURUSD", "side": "BUY", "notional": 2000000 }` with
     **no `targetAppId`**.
  2. In the pick dialog choose **fx-sales (not running — will be launched)**.
  3. In the launch-consent dialog choose **accept**.
- **See.** A single-select dialog listing *fx-trader (running)* and *fx-sales (not running —
  will be launched)*. Pick sales → a consent prompt *"'fx-sales' isn't running. Launch it to
  handle 'create-fx-order'?"*. Accept → the **router window** drives the launch, progress
  narrates the hops, and the call returns `QUOTED` with a `resource_link` to `fx://sales/rfqs`.
- **If it goes sideways** (this is the stagecraft-heavy act):
  - **Dev-browser popup block.** A gesture-less `window.open` is eaten by the popup blocker;
    the call returns an actionable error and the **router window shows a "Launch fx-sales ▸"
    card**. Narrate it: "in a real container this is automatic; in a dev browser the launch
    needs a click." Click the card, wait for fx-sales to register through the kernel, re-run
    the call → `QUOTED`.
  - **Router tab hijack.** Some embedded browsers navigate the *router's own tab* to the app
    instead of opening a new one — the router seat dies and invocations time out. Recovery:
    **reopen router.html**.
  - **Pick fx-trader instead** → you've parked a real ticket; either Approve/Reject it or note
    it and move on (it will block the next untargeted trader call).
  - Only one candidate (pick never appears) → fx-sales isn't launchable; you're in app-direct
    topology or its window is open. Confirm `/readyz` lists it under `launchable`. (Driver:
    checks this in pre-flight and skips act 5 with a note if the pick can't fire; renders the
    pick as a numbered list, `d` to decline; renders launch consent as `y/n`; prints progress
    lines; on a declined/failed launch prints the router-card fallback.)

### Act 6 — Live autocompletion from the desk blotter · ~1.5 min

- **Say.** "The desk registers a resource *template*, `fx://orders/{orderId}`. The
  autocompletion for the id isn't cached bridge state — the running desk filters its live
  blotter and answers. Every id it offers is one you can actually read."
- **Do.**
  1. `completion/complete` `{ "ref": { "type": "ref/resource", "uri": "fx://orders/{orderId}" }, "argument": { "name": "orderId", "value": "ORD" } }`.
  2. `resources/read` `fx://orders/ORD-…` (an id from the completion).
- **See.** The completion returns live `ORD-…` ids (those you filled in acts 3–4, plus sim
  rows). The read returns that one order's detail `{ orderId, status, pair, side, notional,
  rate, … }`. Desk 7's feed logs an `order … read` line — the frontend did the work.
- **If it goes sideways.** Empty completion → the blotter has no matching ids; run acts 3/4
  first (or lower the prefix). A bogus id → clean structured error, never a hang — you can
  demo that too. (Driver: warns and asks you to fill an order first if the completion is empty.)

### Act 7 — The arrow inverts: the desk consumes the agent · ~1.5 min

- **Say.** "Everything so far was an agent driving the desk. This is the reverse. The Desk
  Assistant panel asks *my* LLM to summarise the blotter — an MCP sampling request. The desk
  is the one initiating now."
- **Do.** On the **Desk 7 window** click **Summarise blotter ▸**. In Inspector, the *Sampling*
  tab receives `sampling/createMessage` (the blotter rows as text, a system prompt,
  `maxTokens`) — approve/answer it there. With the driver, its sampling handler answers
  automatically with a clearly-labelled **scripted** completion.
- **See.** The summary text appears in the Desk Assistant panel; the *Platform Activity* feed
  logs the round trip.
- **If it goes sideways.**
  - **Empty blotter** → the desk short-circuits with an in-UI note ("book or approve a trade
    first"); give it rows via act 3/4 or subscribe `fx://blotter` for a minute, then retry.
  - **No sampling-capable client** → the panel shows the honest error *"no connected agent
    client supports sampling…"*. That degradation *is* the demo — say so. (Claude clients
    historically don't declare sampling; Inspector and the driver do.)
  - Desk 7 tab frozen → bring it to front and click again. (Driver: arms a 90s waiter for the
    incoming sampling request; if none arrives it prints the bring-to-front fallback.)

---

## Reset procedure (between rehearsals)

What persists and what to restart:

| State | Lives in | Survives a page reload? | Survives a bridge restart? | How to reset |
|---|---|---|---|---|
| Desk 7 blotter + pending ticket | the fx-trader page (in-memory) | no (reload clears it) | yes | reload Desk 7, or **Reject** the ticket to clear just the pending draft |
| fx-sales RFQ log | the fx-sales page | no | yes | reload / relaunch fx-sales |
| Bridge MCP **tasks** | bridge process memory | n/a | **no** — restart loses them (`tasks/get` → "task not found") | restart only if a task is wedged; expect id loss |
| Registered surface (tools/resources) | re-derived from live apps | re-registers automatically | re-forwarded automatically (kernel replays) | usually nothing to do |
| MCP session (Inspector/driver) | the client | — | — | reconnect the client |

**Fast reset for a clean re-run:**

1. On Desk 7, **Reject** any parked ticket (clears the `PENDING_APPROVAL` orphan).
2. Reload Desk 7 if you want an empty blotter (optional — sim rows are harmless).
3. Reconnect your client (Inspector reconnect, or re-run `npm run present`).
4. Re-confirm `/readyz`: `topology: kernel`, fx-sales under `launchable`, no fx-sales window.

You rarely need to restart the bridge. Do it only if a task is wedged or the bus shows
disconnected — and remember it drops in-memory tasks.

---

## Troubleshooting table (the caveats, collected)

| Symptom | Cause | Recovery |
|---|---|---|
| `HANDLER_ERROR: a ticket is already awaiting trader approval` | Orphaned `PENDING_APPROVAL` draft on Desk 7 | Click **Reject** on Desk 7, retry the call |
| Launch call errors; router shows a **Launch fx-sales ▸** card | Dev-browser popup blocker eats gesture-less `window.open` | Click the card (a click is a gesture); re-run the call |
| Launch "works" but invocations then time out; router tab shows the app | Embedded browser navigated the **router's own tab**, killing its seat | **Reopen router.html** |
| Call times out; UI didn't react | Desk/gallery tab backgrounded → browser froze the timer | Bring that app tab to the front, retry |
| `TIMEOUT: request platform/router/route` (or completions suddenly empty while the blotter still reads) | The **router** tab froze — every invocation routes through it; channel reads bypass it, which is why the blotter still works | Bring router.html to the front (or reopen it), wait ~2s, retry the act |
| Pick dialog never appears on an untargeted `create-fx-order` | Only one candidate (app-direct, or fx-sales window open) | Use kernel topology; keep fx-sales **closed** so it's `launchable` |
| Summarise blotter shows an error instead of a summary | No sampling-capable client, or empty blotter | Connect Inspector/driver; give the blotter rows first |
| `tasks/get` → "task not found" | Bridge restarted (tasks are in-memory) | Re-issue the task-augmented call; don't restart mid-demo |
| `/readyz` shows fx-sales under `apps` | Its window is open | Close the fx-sales tab so it returns to `launchable` |
| Driver: "could not reach /readyz" / "could not connect" | Bridge not up | Start `npm run demo:kernel`; the driver never hangs — it reports and exits |

---

See [mcp-bridge-demo.html](mcp-bridge-demo.html) for the shareable visual companion (topology,
the approval-lifecycle player, the spec-coverage matrix). The narrative here matches it act
for act.

---

## Verifying the driver after an SDK change

A scripted procedure for confirming `scripts/present.mjs` still drives every act after a
dependency bump (e.g. a future `@modelcontextprotocol/client` release). Written to be run
verbatim, in order, by an agent with no other context. Each step names what success looks
like; stop and report if a step's outcome doesn't match.

**1. Start the main stage** (two terminals, from the repo root):

```bash
npm run demo:kernel
```
```bash
npm run dev -w gallery
```

Wait for both to settle (the bridge logs `Now listening on: http://localhost:7346`; the
gallery Vite server logs `ready in`).

**2. Open the browser pages**, in this order, each its own window (not a background tab):

- `http://localhost:5175/kernel.html`
- `http://localhost:5175/router.html`
- `http://localhost:5173` (Desk 7 / fx-trader)
- `http://localhost:5176` (gallery)
- Do **not** open `http://localhost:5174` (fx-sales) — act 5 needs it launchable, not live.

**3. Confirm readiness:**

```bash
curl -s http://localhost:7346/readyz
```

Expect `"status": "ready"`, `"topology": "kernel"`, `fx-trader` and `capability-gallery`
under `apps`, `fx-sales` under `launchable`.

**4. On Desk 7, confirm no ticket is awaiting approval** (no amber banner). If one is
parked, click **Reject** before continuing.

**5. Run the driver through every act, unattended where possible:**

```bash
npm run present -- --act 1
```

Expect: pre-flight prints TWO connections — `legacy session: era legacy · protocol
2025-11-25 · session id <some id>` and `modern probe: era modern · protocol 2026-07-28 ·
session id (none — stateless)` (a `modern probe connect failed` warning instead means the
bridge didn't negotiate 2026-07-28 — report this, it blocks act 5's MRTR path). Press Enter
at the act 1 prompt; expect `SEE  result: {"result":"HELLO DESK"}`. Quit with `q`.

```bash
npm run present -- --act 3
```

Press Enter. Expect the immediate `PENDING_APPROVAL` + `resource_link → fx://blotter`. On
the Desk 7 window, click **Approve ▸ Fill**. Expect within a few seconds:
`SEE  blotter now shows ORD-… FILLED @ <rate> (source AGENT).` Quit with `q`.

```bash
npm run present -- --act 4
```

Press Enter. Expect `SEE  task <taskId> status working · ttlMs … · pollIntervalMs …` — if
instead you see `synchronous answer: …` and a warning that the bridge answered directly,
the bridge does not (yet) implement the tasks extension; report this rather than treating it
as a driver bug. On the Desk 7 window, click **Approve ▸ Fill**. Expect within a few
seconds: `SEE  tasks/get → status completed` followed by the real `CallToolResult`. Quit.

```bash
npm run present -- --act 5
```

Press Enter. Expect the `┌─ elicitation from the desk ─...` pick dialog listing `fx-trader`
and `fx-sales`. Type `2` (pick fx-sales) and Enter. Expect a second elicitation block asking
to launch fx-sales; type `y` and Enter. Watch the **router.html** window narrate the launch
progress. Expect `SEE  resolved: QUOTED …`. If a popup-blocked fallback card appears on
router.html instead, click it, then re-run this act. Quit with `q`.

Acts 2 and 6 need no extra setup beyond act 1/3's apps; run them the same way and check
their `SEE` lines match the narrative above (`Act 2` and `Act 6`).

**6. Act 7 (sampling) needs a real connected desk with blotter rows** — run acts 3 or 4
first in the same driver session so the blotter isn't empty, or subscribe for a minute:

```bash
npm run present -- --act 7
```

Press Enter, then on the Desk 7 window click **"Summarise blotter ▸"**. Expect within ~90s:
`┌─ sampling/createMessage from the desk ─...` followed by
`SEE  handled the sampling/createMessage round trip …`, and the summary text appearing in
the Desk Assistant panel on Desk 7 itself (verify visually — the driver's own success line
is necessary but not sufficient).

**7. Act 5 under the kernel topology (launch-on-intent) needs the OpenFin container, not the
dev browser**, if the dev-browser popup-block fallback keeps firing: follow "Live
verification under real OpenFin" (CLAUDE.md) to drive the same act 5 call over CDP against
real windows, then compare against the driver's `SEE` line for the same call.

**8. Non-interactive sanity checks** (no bridge needed, run any time):

```bash
node --check scripts/present.mjs
```
```bash
npm test
```

Both must be clean before treating the driver as verified.
