# App-team integration guide

You are writing an app (a view) that runs inside our OpenFin container. We own the
container and the MCP bridge; you own the app. You integrate by calling
`@platform/platform` at startup to **register capabilities** — tools backed by
FDC3-style intents, tools served by a plain request handler, and resources backed by
interop channels. The bridge turns those into an MCP surface that an agentic client
(Claude Code, Claude Desktop, MCP Inspector) drives over streamable HTTP.

This is a task-oriented reference: one honest snippet per capability, drawn from the
real desks (`apps/fx-trader`, `apps/fx-sales`). It is **not** an architecture tour —
for the bus, the two topologies, and the wire protocol read
[ARCHITECTURE.md](../ARCHITECTURE.md) and [docs/FLOWS.md](FLOWS.md). Everything here
works identically in both topologies (app-direct and kernel): your app cannot tell
which one it is in, so none of the code below changes between them.

> **Every signature below is the real API.** If you extend it, verify against
> `packages/platform/src/client.ts` and `packages/interop/src/protocol/*` rather than
> guessing — the wire is strict.

---

## Quickstart: a minimal complete app

Connect, register one intent-backed tool, shut down gracefully. This is copy-paste
runnable inside a container view (or a plain browser tab in dev — the platform falls
back to the dev WebSocket hub automatically).

```ts
import { connectPlatform, type PlatformClient } from '@platform/platform';
import { z } from 'zod';

const GreetInput = z.object({
  name: z.string().min(1).describe('Who to greet'),
});

async function main(): Promise<PlatformClient> {
  const platform = await connectPlatform({
    appId: 'hello-desk',
    appTitle: 'Hello Desk',
    // dev fallback; omit under OpenFin (transport is auto-detected from window.fin)
    busUrl: 'ws://localhost:7346/bus',
  });

  // The intent listener is the app-side handler the bridge's tool call drives.
  platform.addIntentListener('Greet', (context) => {
    const { name } = GreetInput.parse(context);
    return { message: `Hello, ${name}, from the Hello Desk.` };
  });

  platform.registerIntentTool({
    name: 'say-hello',
    description: 'Greet someone from the Hello Desk.',
    input: GreetInput,
    intent: 'Greet',
    contextType: 'demo.hello.greet',
  });

  // Wait for the bridge to acknowledge the surface (optional but handy at startup).
  await platform.whenRegistered();
  return platform;
}

const platform = await main();

// Graceful shutdown. In a browser app the platform ALSO unregisters automatically on
// pagehide (see "Deregistration + lifecycle contract"); call close() explicitly when
// you own the teardown (e.g. a test, a worker, or a controlled unmount).
window.addEventListener('beforeunload', () => void platform.close());
```

`connectPlatform` retries the connection forever with jittered backoff, so it resolves
once the bridge is reachable — you do not need to poll or pre-check.

---

## Registering an intent-backed tool

An **intent tool** raises an FDC3-style intent carrying the (validated) arguments as a
context. Your app must have a listener for that intent — usually wired into the UI,
which is the whole point: the agent's tool call drives a real window a human is
watching. From `apps/fx-trader`:

```ts
client.registerIntentTool({
  name: 'create-fx-order',
  title: 'Create FX order ticket',
  description:
    'Populate the FX order ticket on the trading desk for trader approval. ' +
    'Returns the ticket id; the trade appears in the blotter once the trader approves.',
  input: CreateFxOrderInput,     // zod — app-local, serialized to JSON Schema for the wire
  output: CreateFxOrderResult,   // zod — the PUBLISHED contract from @demo/fx-contracts
  timeoutMs: 10_000,             // bridge-enforced invocation deadline
  annotations: { readOnlyHint: false, destructiveHint: false, idempotentHint: false },
  icons: [DESK_ICON],
  intent: 'CreateFxOrder',
  contextType: 'demo.fx.order',
});
```

- **`input` / `output`** are zod schemas. `input` **must resolve to an object schema**
  (the platform throws at registration if not) — MCP tool inputs are objects. `output`
  is **required for intent tools**: declare it, and the bridge validates your handler's
  structured result against it before the client ever sees it, so clients can trust
  `structuredContent` instead of re-parsing prose. (The wire still *permits* omitting it
  for a bare-text tool, but an intent tool that returns structured content without an
  output schema ships an unenforced result — see the shared-output-contract note below
  and the contract checklist.)
- **`intent` + `contextType`**: the bridge raises `intent`, stamping the arguments with
  `contextType` as the FDC3 `type` discriminator. Your listener receives that context.
- **`timeoutMs`** is the deadline the bridge enforces on the whole round trip. If your
  handler doesn't answer in time the call fails as a structured error — never a hang.

### The intent listener

Register the listener **before** (or alongside) the tool. It gets the context and a
`meta` object (`intent`, `raisedBy`). Re-validate — the bridge already checked the
JSON Schema, but your zod schema is the source of truth and may apply transforms:

```ts
client.addIntentListener('CreateFxOrder', (context, meta) => {
  const parsed = CreateFxOrderInput.safeParse(context);
  if (!parsed.success) throw new Error(`invalid ${FX_ORDER_CONTEXT_TYPE}: ${/* ... */}`);
  // populate the ticket, then return the structured result (see toolResult below)
});
```

### Annotations: choose the hints honestly

Annotations (`ToolAnnotations`) are **advisory hints** the client uses to decide how
much friction a call deserves. The bridge never branches on them — they simply ride the
registration wire and surface on `Tool.annotations`. That means their only value is
honesty. The fields:

| Hint | Set it true when… |
|---|---|
| `readOnlyHint` | the tool does not modify anything. A client may auto-run it. |
| `destructiveHint` | (only meaningful when *not* read-only) the tool deletes/overwrites, as opposed to append-only. |
| `idempotentHint` | repeating the call with the same args has no additional effect. |
| `openWorldHint` | the tool reaches an open/unpredictable world (the web, a third party). |

Worked examples from the desks:

- `get-fx-quote` → `{ readOnlyHint: true, idempotentHint: true }`. Pure read; asking
  twice is harmless. A careful client can run it without prompting the user.
- `create-fx-order` → `{ readOnlyHint: false, destructiveHint: false,
  idempotentHint: false }`. It mutates desk state (a ticket, a human prompt), each call
  is a *distinct* order (not idempotent), but it only ever **appends** — so it is *not*
  destructive. That "not destructive" is itself useful: it tells a client this is lower
  risk than a delete, while still deserving a confirmation prompt.

Do not oversell `readOnlyHint` on anything that has a side effect a user would care
about — a client that trusts the hint will skip the prompt.

### Icons (SEP-973) via data-URI

Icons brand your tool in clients that render them (MCP Inspector shows them next to
each tool). Use an inline `data:` URI so the demo stays self-contained — no asset
server. The `Icon` shape is `{ src, mimeType?, sizes? }`. From `fx-trader`:

```ts
const DESK_ICON: Icon = {
  src:
    "data:image/svg+xml,<svg xmlns='http://www.w3.org/2000/svg' width='48' height='48'>" +
    "<rect width='48' height='48' rx='10' fill='%230b5cff'/>" +
    "<text x='24' y='34' font-size='26' fill='white' text-anchor='middle'>7</text></svg>",
  mimeType: 'image/svg+xml',
  sizes: '48x48',
};
// then: icons: [DESK_ICON] on registerIntentTool / registerRequestTool / registerResource
```

---

## Request-backed tools (the pricer pattern)

When a tool needs no UI — a pure lookup or computation — register a **request tool**
with a `handler` instead of an intent. The platform serves the handler behind local
validation on a private topic, so a bad payload never reaches your code. From
`fx-trader`'s pricer:

```ts
client.registerRequestTool({
  name: 'get-fx-quote',
  title: 'Get indicative FX quote',
  description: 'Get an indicative bid/ask quote for a currency pair from the desk pricer.',
  input: GetQuoteInput,
  output: GetQuoteOutput,
  annotations: { readOnlyHint: true, idempotentHint: true },
  icons: [DESK_ICON],
  handler: ({ pair }) => {
    const quote = indicativeQuote(pair);
    return GetQuoteOutput.parse(quote);
  },
});
```

The `handler` receives the already-parsed input (typed as `z.infer<typeof input>`) and
returns the structured result (or a `toolResult` wrapper — see below). Same
annotations/icons/`timeoutMs`/`output` options as intent tools; it just skips the
intent hop.

---

## Channel resources (demand-driven streaming)

A resource is a subscribable, readable data source backed by an interop channel. You
give it a `snapshot` (answers `resources/read`) and an optional `start` producer
(runs only while someone is subscribed). From `fx-trader`'s blotter:

```ts
const handle = client.registerResource<BlotterRow[]>({
  uri: 'fx://blotter',
  name: 'FX trade blotter',
  description: 'Desk 7 trade blotter. Subscribe for live updates as trades are booked.',
  mimeType: 'application/json',
  icons: [DESK_ICON],
  channelId: 'fx.blotter',
  snapshot: () => getState().blotter,          // resources/read → current state
  start: (publish) => {                         // called on the 0→1 subscriber transition
    const off = subscribe(() => publish(getState().blotter));  // publish on change
    return () => off();                          // called on the →0 transition
  },
});
```

The lifecycle contract:

- **`snapshot`** must return the *current, correct* state on demand — the bridge falls
  back to it for reads and caches the latest publish.
- **`start(publish)`** is invoked when the subscriber count goes **0→1**. Return a stop
  function; the platform calls it when the count returns to **0**. Producers do zero
  work while nobody is subscribed.
- **Publish on change**: call `publish(data)` whenever the underlying data moves. Each
  publish caches at the bridge and fires `notifications/resources/updated` to
  subscribers.
- The returned `ResourceHostHandle<T>` also exposes `publish(data)` (push ad hoc),
  `producing` (bool), and `dispose()`.

`registerResource` throws if you register the same `uri` twice.

---

## Resource templates + completions (a parameterised resource)

When callers should read *one* item by id rather than a whole stream, register a resource
**template**: a parameterised URI like `fx://orders/{orderId}`. Unlike a channel resource
there's no subscribe/stream — you give a `read` callback (answers a concrete expansion) and,
optionally, per-variable `complete` callbacks for autocompletion. Both are served live by
your running app over the standard invocation path, so answer them from your own state:

```ts
client.registerResourceTemplate({
  uriTemplate: 'fx://orders/{orderId}',
  name: 'FX order',
  description: 'One order by id, e.g. fx://orders/ORD-123.',
  mimeType: 'application/json',
  // Read a concrete expansion. `variables` are extracted from the URI ({ orderId }).
  read: ({ orderId }) => {
    const order = getState().blotter.find((r) => r.id === orderId);
    if (!order) throw new Error(`no order ${orderId}`);  // → clean structured error, not a hang
    return order;
  },
  // Optional: autocomplete a variable from live state. Return the candidate strings;
  // the bridge caps at 100 and reports total/hasMore.
  complete: {
    orderId: (value) =>
      getState().blotter.map((r) => r.id).filter((id) => id.startsWith(value.toUpperCase())),
  },
});
```

- The template appears in `resources/templates/list`; the bridge answers
  `completion/complete` for each variable you gave a `complete` callback (others offer no
  suggestions). Only ids your `read` can resolve should be completed — don't advertise
  unreadable ones.
- Reads and completions are **invocations**, not control traffic: they fail fast if your app
  is offline (your template simply isn't registered) and work identically under the kernel
  topology. Throw from `read` for an unknown id; the caller gets a structured error.
- `registerResourceTemplate` throws if you register the same `uriTemplate` twice.

---

## Attaching resource links to results

When a tool result should point the caller at a resource to read or subscribe to next,
return the `toolResult` wrapper instead of a bare value. This attaches MCP
`resource_link` content blocks alongside your structured result — so an agent can
follow the link without knowing the URI a priori. `toolResult(structured, {
resourceLinks })`; a `ResourceLink` is `{ uri, name, title?, description?, mimeType? }`.
From `fx-trader`'s order handler:

```ts
return toolResult(output, {                 // output is validated against outputSchema
  resourceLinks: [{
    uri: 'fx://blotter',
    name: 'FX trade blotter',
    title: 'Desk 7 blotter',
    description: `Subscribe to watch ${draft.orderId} settle once the trader approves.`,
    mimeType: 'application/json',
  }],
});
```

Point the link at **your own** resource. Returning a bare value is equally valid — the
wrapper exists only because links cannot ride inside an `outputSchema`-validated result,
so reach for it only when you have a link to attach. The bridge validates only the
`structured` part against your `outputSchema`. One edge to know: a links-only wrapper
(no `structured`) validates as `{}`, so it will fail any non-trivial declared
`outputSchema` — declaring an `outputSchema` is a promise to produce structured
content.

## Deferred results (an outcome a human decides later)

Some tools can't answer synchronously: the real result depends on a person acting —
approving an order, signing off a change — which may be minutes away. Return a
`deferredResult` wrapper to say "here's the *pending* value now; the true result comes
later", and settle it with `client.resolveDeferred` when the human decides.

```ts
// In the intent listener — the ticket is populated, awaiting the trader:
return deferredResult(draft.orderId, pendingOutput, {   // pendingOutput = { status: 'PENDING_APPROVAL', … }
  resourceLinks: [{ uri: 'fx://blotter', name: 'FX trade blotter' }],
});

// Later, from your Approve/Reject button handler (a DIFFERENT call stack):
client.resolveDeferred(draft.orderId, { orderId: draft.orderId, status: 'FILLED', rate, deskMessage });
```

The `deferralId` (here the `orderId`) is the only link between the two calls — keyed by
id, not a closure, because the handler that created the draft and the button that resolves
it are separate call stacks. What the platform does with it depends entirely on the
**caller**, and your app never sees the difference:

- A **task-aware** MCP client (one that opted the call into MCP tasks) gets a task; your
  `resolveDeferred` completes it with the terminal `FILLED`/`REJECTED`.
- A **non-task** client gets the `immediate` value (`PENDING_APPROVAL`) and the resource
  link **synchronously** — exactly as if you'd returned `toolResult(pendingOutput, …)` —
  and watches the resource for the outcome.

So call `resolveDeferred` **unconditionally** whenever the human decides: if nobody is
awaiting that id (a manual, non-agent action; a client that didn't task-augment) the frame
is harmlessly dropped at the bridge. Reuse your ordinary output vocabulary for both the
immediate and terminal values — deferral adds no new shapes, and the terminal is validated
against the same `outputSchema`. Use `deferredResult` only when a later human decision is
the real answer; a tool that can answer now should just return its value (or `toolResult`).

## Asking the agent's LLM for a completion (sampling)

Your app can ask the *connected agent client's* LLM to complete a set of messages — MCP
**sampling**, with the usual arrow inverted: the app consumes the agent. Use it for
"summarise / explain what's on this desk" affordances where the human is already looking
at your window. From `fx-trader`'s **Summarise blotter ▸** button:

```ts
try {
  const result = await client.requestSampling({
    messages: [{ role: 'user', text: `Summarise this blotter:\n${rowsAsText}` }],
    systemPrompt: 'You are a concise FX trading-desk assistant.',  // optional
    maxTokens: 400,                                                // optional (bridge defaults it)
  });
  render(result.text);                       // also: result.model?, result.stopReason?
} catch (err) {
  if (isPlatformError(err, ErrorCodes.NoHandler)) {
    // THE expected failure: no connected MCP client declared the sampling capability
    // (MCP Inspector does; Claude clients historically don't). Render it, don't crash.
    render(err.message);
  } else throw err;
}
```

Three things to know:

- **It is capability-gated, and the error is yours to render.** When no connected client
  supports sampling, the promise rejects with a `NO_HANDLER` `PlatformError` carrying an
  honest message. Treat that as a normal outcome in your UI, not an exception path.
- **Messages are plain text** (`{ role: 'user' | 'assistant', text }`) — the platform
  deliberately doesn't carry SEP-1577 tools-in-sampling (see ARCHITECTURE "Sampling: the
  inverted arrow").
- **Completions are slow.** The bridge allows up to its `SamplingTimeoutMs` (60s default);
  the call is already deadlined for you, so just show a pending state until it settles.

### Shared tool names need shared output contracts

Two apps can register the **same tool name** on purpose — `fx-trader` and `fx-sales`
both provide `create-fx-order`. The bridge merges them into one MCP tool and adds a
`targetAppId` enum so the client picks the desk. But a merged tool has **one**
advertised `outputSchema` — `tools/list` advertises the **primary** provider's schema,
while each call is validated against the **answering** provider's schema. If the two
desks register different output shapes, the schema a client reads can disagree with the
result it gets back.

So the rule for a shared tool name is: **every provider registers the same output
contract.** Keep your *input* schema app-local (each desk owns its booking rules — Desk 7
books to `DEMO-DESK-7`, Desk 4 to `SALES-DESK-4`), but publish the shared output shape
and its status vocabulary in one place. This repo does that with the
[`@demo/fx-contracts`](../packages/fx-contracts) package: `OrderStatus` (the full
`PENDING_APPROVAL | QUOTED | FILLED | REJECTED` lifecycle) and `CreateFxOrderResult`,
which both desks import and register. A published domain-vocabulary package is distinct
from an app-local capability schema — reach for one exactly when a tool name, status
set, or context type is a contract *between* apps rather than internal to one.

### Disambiguation and launch UX is platform-provided — your app does nothing

When several apps provide the same tool name and an MCP call doesn't name a target,
or when a call resolves to your app while it isn't running, the *platform* handles
the human interaction: clients that support MCP elicitation get a pick dialog
("which desk?") or a launch-consent prompt ("fx-sales isn't running — launch it?"),
and clients that don't get a structured error listing candidates (or an automatic
launch). None of this touches your code — your handler only ever sees an ordinary
targeted invocation once the platform has resolved who should answer. There is no
API to call and nothing to register for it.

---

## Deregistration + lifecycle contract

Capabilities leave the surface as deliberately as they join it.

- **Ad hoc**: `unregisterTool(name)` / `unregisterResource(uri)` remove one capability
  and re-sync. Registration is a full-set idempotent upsert, so "deregister one" is
  just "register everything else" — the bridge diffs by replacement and emits
  `listChanged` only if the surface really changed. Request-tool handlers are unwired;
  a later re-register of the same name is allowed. (`fx-trader` demos this with its
  pricer online/offline toggle.)
- **Automatic on close (browser apps)**: on `pagehide` the platform sends a best-effort
  `capabilities.unregister` (surface updates in ~1s instead of waiting out the TTL) and
  then **suspends** — heartbeats and syncs stop.
- **Resume**: on `pageshow(persisted)` the platform resumes and re-registers
  deliberately.

**What your app must NOT do:** do not manually re-register from a hidden/back-forward-
cached page. A page parked in the bfcache has its timers merely frozen; if you kick
registration from a stray timer or a `visibilitychange` handler, you resurrect a
surface nobody can see — the exact "zombie" the suspend/resume dance exists to prevent.
Let the platform own suspend-on-pagehide and resume-on-pageshow. If you disable
`autoUnregisterOnPageHide`, you inherit that responsibility (and the TTL becomes your
only backstop).

---

## The contract with the platform

**The platform guarantees:**

- **Input validation at the bridge, before your handler runs.** MCP arguments are
  checked against your registered JSON Schema at the trust boundary; invalid input
  never reaches your app.
- **Output-schema enforcement.** If you declared an `output` schema, your response is
  validated against it before the MCP client sees it.
- **Liveness handled for you.** Heartbeats and TTL eviction keep the MCP surface
  honest; a directed `bridge.resync` recovers you if you were evicted while alive.
- **Re-registration on reconnect / bridge restart / new session — handled for you.** A
  new bridge session or a transport reconnect re-sends your full capability set
  automatically.
- **Idempotent bulk sync.** A burst of `register*` calls at startup collapses into one
  message; the full set is re-sent as one unit, so there is no partial-update ordering
  to get wrong.
- **Progress + logging narration — handled for you.** When a call takes several hops
  (kernel topology, especially launch-on-intent), the platform narrates the stages to
  the MCP client as `notifications/progress` (if it sent a `progressToken`) and forwards
  the registration/invocation lifecycle as `notifications/message` (if it enabled
  logging). You emit nothing for either — no progress API to call, no log lines to
  produce; the bridge and router generate them from the hops your call already takes.

**Your app owns:**

- **Schema truthfulness** — the schemas you register must match what your handler
  actually accepts and returns; the whole validation story hinges on it.
- **Handler timeouts** — set a realistic `timeoutMs`; keep handlers responsive so the
  bridge's deadline is a backstop, not the normal path.
- **Resource snapshot correctness** — `snapshot()` must return current state; `start`/
  stop must be side-effect clean.
- **Approval / consent UX for non-read-only tools** — the human gate lives in your app.
  `create-fx-order` returns `PENDING_APPROVAL` and waits for a trader to click
  **Approve ▸ Fill**; that is a feature, not a delay to engineer away.

---

## Planned capabilities

Nothing currently planned — the Stage 3 surface is complete. This section (and the API
above) updates in the same commit as any new item lands.

Already shipped (see the sections above): **elicitation** (platform-provided
disambiguation / launch consent — your app does nothing), **task-shaped deferred
results** (`deferredResult` / `resolveDeferred`), **resource templates + completions**
(`registerResourceTemplate` — `fx://orders/{orderId}` with live autocompletion served
from the app), and **sampling** (`requestSampling` — ask the connected agent's LLM for a
completion, gated on client support).

See [TASKS.md](../TASKS.md) Stage 3 and [docs/SPEC-COVERAGE.md](SPEC-COVERAGE.md) for
status per feature.
