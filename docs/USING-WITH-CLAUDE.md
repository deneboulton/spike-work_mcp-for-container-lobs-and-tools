# Driving the FX Trader desk with Claude

*From the FX Trader desk team.*

Your FX Trader desk can be driven by Claude. Ask in plain language — "what's EURUSD
trading at?", "put in a 5 million euro buy" — and Claude uses the desk's own tools to
pull quotes, populate order tickets, and follow trades into the blotter. The desk stays
exactly where it is; Claude just becomes another way to operate it.

This guide is for **you, the trader** — not an engineer. It is honest about the
mechanics where that matters (especially: **you still approve every order**), but you
don't need to know how the plumbing works.

---

## What you get

The desk exposes a few capabilities to Claude:

- **Get a quote** — an indicative bid/ask for any currency pair, straight from the desk
  pricer. Instant, read-only.
- **Create an order** — Claude populates the order ticket on your desk with an amber
  *agent request* banner. It does **not** trade. The order sits at
  `PENDING_APPROVAL` until *you* click **Approve ▸ Fill**.
- **Watch the blotter** — a live trade blotter Claude can read, so it can tell you when
  your order fills. Claude can also be *told* the moment it changes rather than re-reading
  it, on either kind of client. Nothing for you to configure (see below).
- **Look up one order** — Claude can autocomplete an order id (from the live blotter) and
  read that single order's detail via the `fx://orders/{orderId}` template — handy for "what
  happened to ORD-…?" without scanning the whole blotter.
- **A desk-side assistant button** — the desk's **Summarise blotter ▸** button works the
  other way round: the *desk* asks the connected agent's AI to summarise the blotter for
  you. It needs an older client that supports MCP *sampling* (MCP Inspector does; Claude
  clients don't) — otherwise the desk shows a plain "not supported by the connected
  client" note. See [Not everything reaches every client](#not-everything-reaches-every-client).

The desk is a real window you are looking at. Claude drives it; you supervise it.

### Not everything reaches every client

The bridge speaks two versions of MCP at once, and which one your client uses changes a
few of the extras above. You do not have to configure anything — the client picks — but it
explains why a colleague's setup might show something yours doesn't.

**Claude Code and other current clients** speak the newer version (2026-07-28). The desk
offers them everything in the walkthrough below, but **how much a client takes is up to the
client**, because this version has no standing line back from the desk: anything pushed to
you has to be asked for first (the MCP feature is called `subscriptions/listen`).

Measured against Claude Code 2.1.260 in September 2026, so you know what to expect rather
than what is theoretically available:

- It asks to be told when **the desk's tools and resources change**, and nothing else. So
  it **re-reads the blotter** rather than being told it changed. That works; it is just
  less prompt.
- It does **not** use the **task** path for orders, so an order comes back
  `PENDING_APPROVAL` and the fill is watched for in the blotter, exactly as on an older
  client.
- The **desktop app** answers the pick-a-desk and consent-to-launch questions below without
  showing them to you, because it does not implement that part of MCP yet
  ([known issue](https://github.com/anthropics/claude-code/issues/56243)); the Claude Code
  **CLI** does show them. From the desktop app, name the desk yourself.

None of that is the bridge withholding anything, and a different client on the same
version may well take more. What no current client gets: the behind-the-scenes activity
log, and the desk's **Summarise blotter ▸** button.

**MCP Inspector and older clients** speak the previous version (2025-11-25) and hold a
session, so the same updates arrive without asking, along with the activity log and the
**Summarise blotter ▸** button — but *not* the task path, so an order there comes back as
`PENDING_APPROVAL` and the fill is watched for in the blotter.

**Interactive views (MCP Apps)** reach either version, but only a client that can render
them. The bridge can hand a UI-capable client an HTML view to show in place of a tool's plain
result, with buttons inside it. The extension's own list of supporting clients names Claude on
the web and Claude Desktop, among others, and does not name Claude Code. A client that cannot
render views simply sees ordinary tools. The demo desks don't ship a view yet, so today this
is a capability for app teams rather than something you will see in the walkthrough.

**Both versions are offered the same things by the desk**: quotes, orders, reading the
blotter and being notified when it changes, order lookup, and being asked to pick a desk or
consent to a launch. What actually reaches you depends on your client, as above. And in
every case the human gate is identical: **you** approve on the desk, and nothing fills
until you do.

---

## Connecting Claude to the desk

The desk talks to Claude through a small bridge running on this desktop. Its address in
dev is:

```
http://localhost:7346/mcp
```

(In a deployed setup it's whatever address your rollout exposes — your admin will tell
you; the steps are the same.)

**First, an API key.** Under the container the bridge answers only clients that present a key
you issued. Open the **Interop Router** window, find **API keys**, give the key a label you will
recognise later (say *Claude Code, my laptop*), choose a scope, and press **Create key**. Copy the
key it shows (`mcpk_…`) straight away: it is shown once, and nothing can show it again. Pick
**read** for a Claude that should only look (quotes, the blotter) and **read-write** for one that
may also place orders. A read key hides every tool its app does not mark as read-only, so it is
only as strict as those marks, and any order still waits for you to press **Approve** on the desk.
You can **Revoke** a key in the same panel at any time; the next call with it is refused within a
second, and Claude's open connection under it is closed. (Keys exist only in the container: in a
dev browser the bridge runs without them, and you skip this step.)

**Claude Code** (terminal):

```bash
claude mcp add --transport http fx-desk http://localhost:7346/mcp --header "Authorization: Bearer mcpk_…"
```

**Claude Desktop / claude.ai** (custom connector / integration): add a **custom
connector** pointing at the same URL. The exact menu wording changes as the app
evolves, so rather than pin it here: open Claude's connector/integration settings, add
a connector of the **streamable HTTP** type, paste the URL above, and give it the key as an
`Authorization` header with the value `Bearer mcpk_…` (whatever the settings call a custom
request header). Anthropic's own connector documentation has the current click-path — follow
that for the latest UI.

Native MCP clients (Claude Desktop, Claude Code, an MCP client in Node, MCP Inspector's own
proxy) send no `Origin` header and are always admitted. A client that connects to `/mcp` **from a
browser page** sends that page's `Origin`, and the bridge refuses it with `403` (`origin not
allowed`) unless that exact origin is listed in `Bridge:McpAllowedOrigins` — for example
`--Bridge:McpAllowedOrigins:0=<the page's origin>`. The MCP transport requires this check so that a
page you happen to visit cannot drive your desk through `localhost`; the list is empty by default.
The bridge sends no CORS headers, so a page in an ordinary browser still cannot complete a call when its origin is listed: the browser's preflight fails. A listed origin admits a client that sends an `Origin` without enforcing CORS, such as a proxy forwarding a page's request. So use MCP Inspector through its proxy, not directly from its browser UI.

Once connected, Claude can see the desk's tools. If it can't, jump to
[Troubleshooting](#troubleshooting) — usually the desk window just needs to be open.

---

## Discovering the desk's tools

Ask Claude "what can you do with the FX desk?" and it lists what the desk registered.
You'll see two tools:

- **`get-fx-quote`** — get an indicative quote.
- **`create-fx-order`** — populate an order ticket for your approval.

Each tool carries **hints** that tell Claude how carefully to tread:

- `get-fx-quote` is marked **read-only** and **idempotent** — nothing changes and
  asking twice is harmless, so Claude may just **quote freely** without checking with
  you first.
- `create-fx-order` is marked **not read-only** — it changes desk state and each call
  is a distinct order, so a well-behaved Claude will **confirm with you before placing
  it**. (It's also marked *not destructive* — it only ever adds a ticket, never deletes
  anything.)

These hints are advisory — the real gate is still your **Approve ▸ Fill** click on the
desk. The hints just mean Claude shouldn't spring an order on you unprompted.

---

## A worked conversation

Here's a realistic session. Notice where the human stays in control.

> **You:** What's EURUSD trading at right now?

Claude calls `get-fx-quote` (read-only, so no confirmation needed) and answers:

> **Claude:** EURUSD is showing **1.0841 / 1.0846** (bid / ask), as of a moment ago.

> **You:** OK, buy 5 million euros at market.

Claude confirms the details first (that's the "not read-only" hint doing its job):

> **Claude:** To confirm: **BUY 5,000,000 EURUSD, market order**, on the FX Trader
> desk. Shall I place the ticket for your approval?

> **You:** Yes.

Claude calls `create-fx-order` with `{ pair: "EURUSD", side: "BUY", notional: 5000000 }`.
On your desk, the order ticket populates with an amber **agent request** banner. Claude
reports:

> **Claude:** Ticket **ORD-…** is on Desk 7, status **PENDING_APPROVAL** — it's waiting
> for you to approve it on the desk. I've got a link to the blotter and I'll watch for
> the fill.

**This is the point:** nothing has traded. The order is parked on your ticket. Along
with the status, the desk handed Claude a **link to the blotter** (`fx://blotter`), so
Claude watches it for the outcome — pushed to it as the fill happens, either automatically
(older clients) or down the listen stream a current client opens.

Now **you** look at the desk and click **Approve ▸ Fill** (or **Reject**). The moment
you approve, the trade books into the blotter with an **AGENT** badge, and Claude sees it:

> **Claude:** Done — **ORD-…** filled: BUY 5,000,000 EURUSD @ 1.0846, now showing in
> the blotter with an AGENT badge.

The whole loop: **quote → confirm → ticket → your approval → fill**. Claude never
crossed the approval line; it just did the legwork on either side of it.

### If your client speaks MCP tasks, it gets the outcome directly

The walkthrough above works with any client: the ticket returns `PENDING_APPROVAL` and
Claude watches the blotter for the fill. A client on the **newer MCP version** — Claude
Code among them — can do better. It turns the order into a *task*: the call comes back
immediately with a task handle rather than a status, and after you click **Approve ▸ Fill**
the client asks the task for its result and gets the true `FILLED` (or `REJECTED`) —
no blotter-watching guesswork, the desk hands back the exact terminal outcome. It has to
ask for a task; the bridge never turns an order into one uninvited.

Older clients (MCP Inspector) can't ask, so they keep watching the blotter, exactly as
above. Either way the human gate is unchanged: **you** still approve on the desk, and
nothing fills until you do.

**One wrinkle when both desks are up.** The task path and the **pick dialog** can't be
combined yet — the MCP libraries refuse the pair — so a task-shaped order that *could* go
to either desk comes back as a flat error instead of a question. The fix is to say which
desk you mean ("put it on the trader desk") so Claude names it in the call. It only bites
in the full container setup, where both desks are always candidates; with a single desk
running there is nothing to pick and nothing to say.

---

## The sales desk variant

There's a second desk — **FX Sales (Desk 4)** — that behaves differently, and it shows
off two extra tricks.

- **Same tool, pick a desk.** When both desks are running, `create-fx-order` gains a
  `targetAppId` choice. Say "quote this on the sales desk" and Claude targets
  `fx-sales`. The sales desk **auto-quotes**: instead of `PENDING_APPROVAL` you get
  `QUOTED` immediately (no approval loop — sales just prices it), plus a link to the
  sales desk's own RFQ log (`fx://sales/rfqs`).
  If neither you nor Claude names a desk, what happens depends on the client. A client that
  shows MCP **elicitation** prompts — MCP Inspector does, on either MCP version — pops a
  small **pick dialog**: "fx-trader (running)" / "fx-sales (not running — will be
  launched)", and the call proceeds with your choice. A client that answers the prompt
  without showing it to you places no order and reports that the pick was refused — the
  **Claude Code desktop app** does this, because it does not implement elicitation yet,
  while the Claude Code **CLI** does show it. So from the desktop app, name the desk. A client with no elicitation at
  all gets an error listing the candidate desks and simply retries with `targetAppId` set.
- **Launch-on-intent.** If the sales desk **isn't open**, the platform can *open it for
  you* when Claude targets it. On an elicitation-capable client you're **asked first**
  ("fx-sales isn't running — launch it?"); decline and nothing opens. Elsewhere the
  launch is automatic. In the container the launch itself is fully automatic — the
  window opens, registers, and the call completes in one go. (In a plain dev browser,
  popup blockers can get in the way; the platform shows a one-click **Launch fx-sales**
  card and tells Claude exactly what happened — click it and retry.)

So "the desk isn't running" isn't necessarily a dead end — the platform may just start
it on demand.

- **You can watch it happen.** When Claude's client supports progress (MCP Inspector
  does; Claude Desktop shows a spinner), a launch-on-intent call streams live status as
  it runs — *"launching fx-sales… waiting for it to register… raising the order…"* —
  so a multi-second call isn't a silent wait. It's advisory narration: the result is the
  same with or without it.
- **A behind-the-scenes activity log.** Clients on the previous MCP version (MCP
  Inspector) can turn logging on and see the desk's lifecycle as it happens: apps
  registering, tool calls dispatched and completed with timings, a desk being launched, a
  desk dropping off. It's the same hop story, told as log lines — handy when a call behaves
  unexpectedly and you want to see where it went. Current clients don't get this channel;
  the newer MCP version replaced it, and the bridge hasn't rebuilt it yet.

---

## Troubleshooting

**Claude can't connect: `401 Unauthorized`.**
The bridge wants an API key and did not get a live one. No key at all is a 401 with
`WWW-Authenticate: Bearer`; a key it does not know — mistyped, or revoked in the router window — is
a 401 with `error="invalid_token"`. Create a new key in the router window's **API keys** panel and
give it to Claude as `Authorization: Bearer <key>`.

**`503`, "cannot verify API keys right now".**
Your key may be fine: the bridge could not reach the container to check it (the kernel window is
not running, or the bridge has lost the bus). Wait a few seconds and retry; check `/readyz`. Do not
regenerate the key for this.

**A tool is missing, or a call is refused with `403` and `insufficient_scope`.**
The key is **read**-only, so Claude sees and may call only the desk's read-only tools. Use a
**read-write** key for orders.

**The desk's tools aren't in Claude's list (or a tool is missing).**
The desk window is probably closed. Tools are provided *by the running app* — open the
desk and they appear within a second or two (Claude may need a nudge to re-check). If a
single tool is missing (e.g. the quote pricer), that capability may have been toggled
off on the desk — turn it back on.

**A call "timed out."**
The desk needs to be a live, visible window — not a frozen background tab. Browsers
freeze hidden tabs, which stops the desk answering. Bring the desk window to the front
and try again.

**My order is stuck at PENDING_APPROVAL.**
That's not a bug — that's the human gate. `PENDING_APPROVAL` means the ticket is waiting
for **you** to click **Approve ▸ Fill** (or **Reject**) on the desk. Claude cannot
approve on your behalf, by design. Nobody clicked approve yet — go click it.

**Claude says the sales desk isn't running.**
If you targeted `fx-sales` and it's closed, the platform may offer to launch it (see
above). In a dev browser, look for the **Launch fx-sales** card, click it, and ask
Claude to retry.
