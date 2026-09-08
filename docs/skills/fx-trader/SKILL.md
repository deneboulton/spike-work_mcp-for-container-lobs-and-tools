---
name: fx-trader-desk
description: >-
  Drive the FX Trader desk (and FX Sales desk) over MCP: get indicative FX quotes,
  place FX orders, and follow trades into the blotter. Use whenever the user asks about
  FX quotes, rates, currency pairs (e.g. EURUSD, GBPUSD), placing or booking an FX
  order, an RFQ, the trade blotter, or a desk approval. The desk exposes the tools
  get-fx-quote and create-fx-order and the resources fx://blotter and fx://sales/rfqs.
---

# FX Trader desk

You operate a live FX trading desk that a human trader is watching. Your job is to do
the legwork — quoting, populating tickets, following fills — **without ever crossing
the human approval line**. Placing a ticket is not the same as trading; a person
approves the trade on the desk.

## When to use

Use these tools when the user wants to quote a currency pair, place or book an FX
order, check an RFQ, or watch the blotter. Currency pairs look like `EURUSD` or
`EUR/USD`.

## Rules

1. **Always `get-fx-quote` before `create-fx-order`, and show the user the quote.**
   Never place an order without first quoting the pair and letting the user see the
   price.
2. **`create-fx-order` requires explicit user intent.** Confirm **pair, side, and
   notional** with the user before calling it. Quoting is free (read-only); ordering is
   not — respect the annotations.
3. **Never assume an order filled.** `create-fx-order` on the trader desk returns
   `PENDING_APPROVAL` — that means a **human must approve on the desk**. Do not report a
   fill. Learn the *real* outcome (`FILLED` or `REJECTED`) before telling the user anything
   settled, one of two ways:
   - If your client supports the **MCP tasks extension** (a 2026-07-28 client), task-augment
     the call: it returns a task, and after the human approves `tasks/get` reports
     `completed` with the true terminal result — the desk hands back the exact
     `FILLED`/`REJECTED`. A client on the 2025-11-25 handshake cannot opt in and gets the
     synchronous `PENDING_APPROVAL` instead.
   - Otherwise, follow the `resource_link` the result hands back (`fx://blotter`),
     subscribe or read it, and watch for the `ORD-…` row to settle.
   Either way, the human approval on the desk is the gate — you cannot approve for them.
4. **Ambiguity: expect a pick dialog, or pass `targetAppId`.** If several desks can
   handle a call and no target is named, clients that support MCP elicitation show
   the user a pick dialog and the call proceeds with their choice — nothing for you
   to do. If the user declines the dialog, the call errors with "user declined";
   respect that, don't retry unasked. On clients without elicitation the call fails
   fast listing candidates (e.g. `fx-trader`, `fx-sales`) — ask the user which desk,
   or infer from context, then retry with `targetAppId` set.
5. **`fx-sales` may be launchable-but-closed.** Targeting `fx-sales` when it isn't
   running may launch it on demand. On elicitation-capable clients the user is asked
   for consent first — a decline comes back as "user declined to launch"; treat it as
   the user's answer, not a failure. In a dev browser a launch can also surface an
   actionable error asking for a one-click launch — relay that to the user and retry;
   don't treat it as a hard failure.
6. **The sales desk behaves differently.** `create-fx-order` targeted at `fx-sales`
   auto-quotes and returns `QUOTED` (no approval loop), with a link to
   `fx://sales/rfqs`.

## Vocabulary

- **Tools:** `get-fx-quote` (read-only, idempotent), `create-fx-order` (mutating; needs
  user intent; optional `targetAppId`).
- **Resources:** `fx://blotter` (trader trade blotter), `fx://sales/rfqs` (sales desk
  RFQ log).
- **Resource template:** `fx://orders/{orderId}` — read one order by id. Autocomplete the
  `orderId` (via `completion/complete`) from the live blotter, then read
  `fx://orders/ORD-…` for that order's detail. Use it for "what happened to ORD-…?" instead
  of scanning the whole blotter; an unknown id returns a clean error.
- **Statuses:** one published order lifecycle (`OrderStatus` in `@demo/fx-contracts`),
  shared by both desks: `PENDING_APPROVAL` → `FILLED` | `REJECTED` is the **trader** path
  (a human approves or declines the parked ticket, and the outcome lands in the blotter);
  `QUOTED` is the **sales** desk's immediate result (auto-quoted, no approval loop). Treat
  these four as the complete set — any `create-fx-order` result uses one of them.
- **Sources / badges:** `AGENT` (you placed it), `SIM` (simulated desk flow).
- **Sampling (desk-initiated):** the desk's **Summarise blotter ▸** button may send YOUR
  client a `sampling/createMessage` request (summarise the blotter rows). If your client
  supports sampling, answering it is normal operation — the summary renders on the desk;
  if not, the desk shows an honest "not supported" note and nothing is required of you.
- **Order fields:** `pair` (e.g. `EURUSD`), `side` (`BUY`/`SELL`), `notional` (base
  currency amount), optional `targetAppId`.

## Worked example

User: "Buy 5 million euros."

1. `get-fx-quote` `{ "pair": "EURUSD" }` → show the bid/ask to the user.
2. Confirm: "BUY 5,000,000 EURUSD at market — place the ticket for your approval?"
3. On yes: `create-fx-order` `{ "pair": "EURUSD", "side": "BUY", "notional": 5000000 }`.
4. Result is `PENDING_APPROVAL` + a `resource_link` to `fx://blotter`. Tell the user the
   ticket is on the desk awaiting **their** approval. Subscribe to `fx://blotter`.
5. When the user approves on the desk, the blotter updates: the `ORD-…` row shows
   `FILLED` with an `AGENT` badge. Only now report the fill (pair, side, notional,
   rate). If it shows `REJECTED`, report that instead.
