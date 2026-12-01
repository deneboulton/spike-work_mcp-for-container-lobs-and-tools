# App-team integration guide

You are writing an app (a view) that runs inside our OpenFin container. We own the
container and the MCP bridge; you own the app. You integrate by calling
`@platform/platform` at startup to **register capabilities** — tools backed by
FDC3-style intents, tools served by a plain request handler, and resources backed by
interop channels. The bridge turns those into an MCP surface that an agentic client
(Claude Code, Claude Desktop, MCP Inspector) drives over streamable HTTP.

This is a task-oriented reference organised as a **capability ladder**: start at rung 1
(the cheapest thing that works) and climb only when you need the next capability. Every
rung has a **minimal runnable example** in the Capability Gallery app
(`apps/gallery/src/rungs/`) — one small self-contained module per registration method,
where the code *is* the doc. The two full-fat desks (`apps/fx-trader`, `apps/fx-sales`)
are the contrast: they show the same primitives combined into one integrated showcase, so
where a section has a richer desk snippet it is the "what it looks like at scale" view.

This is **not** an architecture tour — for the bus, the two topologies, and the wire
protocol read [ARCHITECTURE.md](../ARCHITECTURE.md) and [docs/FLOWS.md](FLOWS.md).
Everything here works identically in both topologies (app-direct and kernel): your app
cannot tell which one it is in, so none of the code below changes between them.

> **Every signature below is the real API.** If you extend it, verify against
> `packages/platform/src/client.ts` and `packages/interop/src/protocol/*` rather than
> guessing — the wire is strict.

---

## Setup: bring your own zod (v4)

You describe every tool input/output and resource shape with a [zod](https://zod.dev)
schema; the platform turns it into the JSON Schema that travels on the wire. `zod` is a
**peer dependency** of `@platform/platform` (and `@demo/fx-contracts`), pinned to `^4`
— install it yourself so **your** zod and the platform's are the *same instance*:

```bash
npm install @platform/platform zod@^4
```

Why it must be one instance: the platform calls `z.toJSONSchema()` on the schema object
*you* constructed. A second, mismatched zod (a duplicate copy, or zod 3) can't introspect
it and registration fails at runtime even though types compile. A peer dependency lets
your package manager resolve one shared `zod@4`.

**The representable subset.** What survives to the wire is what `z.toJSONSchema()` can
express: objects, arrays, primitives, enums, unions, `.optional()`, `.describe()`,
`.min()`/`.max()` and friends. Runtime-only constructs — `.transform()`, `.refine()`,
custom `superRefine` — validate *inside your handler* (you still get parsed, typed input)
but **do not** appear in the schema the agent sees, so don't rely on them to constrain
what the agent may send. Keep the wire-facing schema declarative; put business rules in
the handler. A tool `input` must resolve to an **object** schema (the platform throws at
registration otherwise) — MCP tool inputs are objects.

---

## The capability ladder — start at rung 1, climb only when you need the next thing

| # | Method | What the agent gets | Runnable example |
|---|---|---|---|
| 1 | `registerRequestTool` | A headless tool it can call — pure lookup/compute, no UI, no output schema | [`rungs/rung1-request-tool.ts`](../apps/gallery/src/rungs/rung1-request-tool.ts) |
| 2 | `registerIntentTool` | A tool whose call visibly drives a window a human is watching | [`rungs/rung2-intent-tool.ts`](../apps/gallery/src/rungs/rung2-intent-tool.ts) |
| 3 | `… + output` schema | A **validated** structured result it can trust and reason over | [`rungs/rung3-output-schema.ts`](../apps/gallery/src/rungs/rung3-output-schema.ts) |
| 4 | `… + annotations` & `icons` | Permission hints (readOnly/idempotent/…) and branding the client can render | [`rungs/rung4-annotations-icons.ts`](../apps/gallery/src/rungs/rung4-annotations-icons.ts) |
| 5 | `registerResource` | A URI to read once, or **subscribe** to for a demand-driven live stream | [`rungs/rung5-resource.ts`](../apps/gallery/src/rungs/rung5-resource.ts) |
| 5b | `… + resultChannel` | The same stream as an FDC3 **intent result** (`channel<X>`) — a PrivateChannel, for callers on the FDC3 wire | integrated: `stream-fx-quotes` in `apps/fx-trader` |
| 6 | `toolResult` + `resource_link` | A result that hands back a URI to read/subscribe next | [`rungs/rung6-resource-link.ts`](../apps/gallery/src/rungs/rung6-resource-link.ts) |
| 7 | `registerResourceTemplate` | Read **one** item by id (not a whole stream), with id autocompletion | [`rungs/rung7-template-completion.ts`](../apps/gallery/src/rungs/rung7-template-completion.ts) |
| 8 | `deferredResult` / `resolveDeferred` | A **task-shaped** outcome a human resolves minutes later | [`rungs/rung8-deferred-result.ts`](../apps/gallery/src/rungs/rung8-deferred-result.ts) |
| 9 | `requestSampling` | The arrow inverts — **your app** asks the connected client's LLM for a completion | [`rungs/rung9-sampling.ts`](../apps/gallery/src/rungs/rung9-sampling.ts) |
| 10 | `registerView` + `view` / `visibility` | An interactive **HTML view** a UI-capable host renders in place of the result, and buttons inside it that call app-only tools | none yet (TASKS.md, Brief 2) |

Run the gallery in either topology with `npm run dev -w gallery` (dev port 5176); it
registers as `capability-gallery`. Each rung file opens with a three-line banner: *what
you register · what the agent gets · when it's fine to stop here.*

---

## Quickstart: a minimal complete app

Connect, register one tool, shut down gracefully. This is copy-paste runnable inside a
container view (or a plain browser tab in dev — the platform falls back to the dev
WebSocket hub automatically).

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

  platform.registerIntentTool({
    name: 'say-hello',
    description: 'Greet someone from the Hello Desk.',
    input: GreetInput,
    intent: 'Greet',
    contextType: 'demo.hello.greet',
    // The handler is the app-side logic the bridge's tool call drives. Declaring it here
    // wires the intent listener for you, and `name` arrives already validated.
    handler: ({ name }) => ({ message: `Hello, ${name}, from the Hello Desk.` }),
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
once the bridge is reachable — you do not need to poll or pre-check. (This quickstart uses
an intent tool; if your capability needs no UI at all, rung 1 below is even smaller.)

---

## Rung 1 · Request-backed tools (the headless floor)

> Minimal example: [`apps/gallery/src/rungs/rung1-request-tool.ts`](../apps/gallery/src/rungs/rung1-request-tool.ts)
> · integrated: `fx-trader`'s pricer (`get-fx-quote`)

The cheapest capability. When a tool needs no UI — a pure lookup or computation — register
a **request tool** with a `handler`. The platform serves the handler behind local
validation on a private topic, so a bad payload never reaches your code. The whole gallery
floor is this:

```ts
const EchoInput = z.object({ text: z.string().min(1).describe('Text to upper-case') });

client.registerRequestTool({
  name: 'echo-upper',
  description: 'Upper-case a string. The minimum viable tool: no UI, no output schema.',
  input: EchoInput,
  handler: ({ text }) => ({ result: text.toUpperCase() }),
});
```

The `handler` receives the already-parsed input (typed as `z.infer<typeof input>`) and
returns the result. `input` **must resolve to an object schema** (the platform throws at
registration if not) — MCP tool inputs are objects. **Return an object too**: MCP's
`structuredContent` is typed as a JSON object and strict clients enforce it — a scalar or
array result still reaches the agent, but as text only. **Stop here** if your capability
is a stateless lookup or transform that nothing else depends on. The desk's pricer is the same
method with richer options (`output`, `annotations`, `icons`):

```ts
client.registerRequestTool({
  name: 'get-fx-quote',
  title: 'Get indicative FX quote',
  description: 'Get an indicative bid/ask quote for a currency pair from the desk pricer.',
  input: GetQuoteInput,
  output: GetQuoteOutput,
  annotations: { readOnlyHint: true, idempotentHint: true },
  icons: [DESK_ICON],
  handler: ({ pair }) => GetQuoteOutput.parse(indicativeQuote(pair)),
});
```

---

## Rung 2 · Intent-backed tools (the call drives your UI)

> Minimal example: [`apps/gallery/src/rungs/rung2-intent-tool.ts`](../apps/gallery/src/rungs/rung2-intent-tool.ts)
> · integrated: `fx-trader` / `fx-sales` (`create-fx-order`)

Climb to rung 2 when the agent's call should **do something on screen**. An **intent
tool** raises an FDC3-style intent carrying the (validated) arguments as a context, and
the `handler` on the spec is your app's side of it — usually wired into the UI, which is
the whole point: the agent's tool call drives a real window a human is watching. The
gallery's banner tool is the minimal shape:

```ts
client.registerIntentTool({
  name: 'set-status-banner',
  title: 'Set gallery status banner',
  description: 'Show a message on the gallery status banner. Drives real UI a human can see.',
  input: SetBannerInput,
  intent: 'SetStatusBanner',
  contextType: 'gallery.banner',
  handler: ({ text, tone }) => {
    update({ banner: { text, tone } });   // moves real UI a human sees
    return { banner: text, tone };        // return an object — structuredContent must be one
  },
});
```

- **`intent` + `contextType`**: the bridge raises `intent`, stamping the arguments with
  `contextType` as the FDC3 `type` discriminator. If you name a **standard** FDC3 type
  (`fdc3.instrument`, `fdc3.contact`, …), an inbound FDC3 raise's context is checked against that
  type's schema before it reaches you, so your `input` schema must accommodate the standard shape —
  an `fdc3.instrument` carries its identifiers under `id`, not at the top level. Your own namespaced
  types (`demo.fx.order`, `gallery.banner`) have no standard schema and are checked only for being
  an object with a non-empty `type`; either way extra fields are always allowed, because FDC3's base
  context is `"additionalProperties": true`.
- **`resultType`** (optional): the FDC3 type your handler answers WITH — *"The type of output
  returned for any intent specified during resolution"* (FDC3 `api.schema.json`). It is what
  the platform puts on your app's `AppMetadata` and what a caller's
  `fdc3.findIntent(intent, context, 'your.type')` filters on, so **declaring it is how this
  desk becomes visible to result-typed discovery, and omitting it keeps you out of every such
  search.** Say what comes back, not what goes in: the FX desks take a `demo.fx.order` and
  declare `demo.fx.orderAck`, because an acknowledgement is not an order.
  Two rules worth knowing. It is *not* derived from your `output` schema and never will be:
  `output` describes the SHAPE of an answer, while a result type is a NAME from a shared
  context vocabulary that two apps with different shapes may agree on — nothing in a
  `z.object({ … })` can be read as that name, and inventing one is exactly what result-typed
  discovery must not do. And if several apps answer the same tool name (as both FX desks do),
  declare the SAME value from one published module — two halves of one tool must not disagree
  about what it returns. A CHANNEL result type (`channel`, `channel<fdc3.instrument>`) says the
  answer is a live stream rather than a value, and must be declared together with the channel it
  streams over — see *Rung 5b* below.
- **`handler`**: declaring it on the spec wires the intent listener for you, keyed off
  `intent` — the intent name is written once, so a typo can't leave a call unhandled. The
  platform validates the context against `input` (transforms applied) before the handler
  runs, and `unregisterTool` unwires listener and surface together. `addIntentListener`
  remains available when the listener genuinely lives far from registration.
- **`timeoutMs`** (optional) is the deadline the bridge enforces on the whole round trip.
  If your handler doesn't answer in time the call fails as a structured error — never a
  hang. It must be a positive integer no larger than 120 000 (two minutes); the same bound is
  checked by the SDK's schema and again by the bridge, per item, so a tool with an
  out-of-range value is dropped from the registration rather than half-honoured.
  A handler that returns nothing is fine: the bridge reads the missing reply as JSON `null`.

> **Under the container, the same `handler` is ALSO reachable over native FDC3** — no app
> code change. In kernel topology under OpenFin, the platform wires your intent listener
> onto the container's own FDC3 fabric as well as the bus, and the router delivers the call
> over a real `fdc3.raiseIntent`. Your handler runs behind the identical validation and
> returns the identical result; you can't tell which plane delivered it, and that's the
> point — you write the handler once and the platform picks the best available transport.
>
> Failures behave the same on both planes too. Throw from your handler, or fail
> validation, and the caller gets your error's code and message: `HANDLER_ERROR` (or the
> `PlatformError` code you threw) and `VALIDATION_FAILED`. On the native plane the platform
> catches the error and returns it to the router rather than letting it escape to the
> container. An escaped error would reach the caller as a bare `IntentHandlerRejected` and
> make the container stop delivering that intent to your app until the listener registers
> again. A failed call never costs you the next one.
>
> One native-only rule to know: **a call that arrives after its caller gave up is not run.**
> The container can't cancel a raise. If your listener isn't ready yet, it holds the call and
> delivers it when you register, which may be after the caller has already been answered
> `TIMEOUT`. The router stamps each native call with its deadline, and the platform drops a
> late delivery without calling your handler, so you never act on an order nobody is waiting
> for. The stamp (`platform.deadline` on the context) is removed before validation, so your
> schema and handler never see it, and a strict schema doesn't need to allow it.

> **The same is true outbound: `fdc3.findIntent` and `fdc3.raiseIntent` reach the whole
> desktop, not just this container.** In kernel topology under OpenFin the kernel *is* the
> interop broker, so `findIntent` comes back with the container's apps **and** apps fronted
> by any external Desktop Agent connected to the bridge (each carrying its own
> `desktopAgent`). Raise at one by naming it —
> `fdc3.raiseIntent(intent, context, { appId, desktopAgent })` — and the platform routes it
> out for you. There is no platform API for this and nothing to register: it is plain FDC3,
> and an app written against any Desktop Agent behaves the same here. Three things to know:
> `resolution.getResult()` settles with the remote handler's own answer, so a remote provider
> needs nothing special from you; a rejection carries the ordinary FDC3 error literal
> (`NoAppsFound`, `IntentHandlerRejected`, …); and if the external link is down you still get
> the container's own apps rather than a failed call.

> **In the container, raise intents with native FDC3, not over the platform bus.** On the
> container bus, `platform/intents/<intent>` is for the platform's own delivery: only the Interop
> Router (a platform role) may send there, so `interop.intents.raiseIntent(...)` from an app is
> refused with `UNAUTHORIZED`. Use `fdc3.raiseIntent` (above), which the container's broker routes.
> The bus-plane raise remains for the dev WebSocket hub, where there is no native fabric.

**Stop here** if the agent's call needs to act on screen but you don't yet need to hand
structured data back for it to reason over. The desks' `create-fx-order` is this method at
full scale (it also declares an output schema, returns a deferred result, and attaches a
resource link — rungs 3, 8, 6):

```ts
client.registerIntentTool({
  name: 'create-fx-order',
  title: 'Create FX order ticket',
  description: 'Populate the FX order ticket on the trading desk for trader approval. …',
  input: CreateFxOrderInput,     // zod — app-local, serialized to JSON Schema for the wire
  output: CreateFxOrderResult,   // zod — the PUBLISHED contract from @demo/fx-contracts
  timeoutMs: 10_000,
  annotations: { readOnlyHint: false, destructiveHint: false, idempotentHint: false },
  icons: [DESK_ICON],
  intent: 'CreateFxOrder',
  contextType: 'demo.fx.order',
  resultType: CREATE_FX_ORDER_RESULT_TYPE, // 'demo.fx.orderAck' — also from @demo/fx-contracts,
                                           // because both desks answer this one tool name
  handler: (order, meta) => { /* populate the ticket, return a deferredResult — rung 8 */ },
});
```

---

## Rung 3 · Output schemas (a result the agent can trust)

> Minimal example: [`apps/gallery/src/rungs/rung3-output-schema.ts`](../apps/gallery/src/rungs/rung3-output-schema.ts)
> · integrated: both desks register `CreateFxOrderResult`

Add an `output` zod schema to any tool (request or intent) when the agent needs to
**reason over** your result rather than just read prose. The bridge validates your
handler's structured result against it before the client ever sees it, so clients can
trust `structuredContent` instead of re-parsing text. The gallery's dice roller shows the
contract in isolation:

```ts
const RollOutput = z.object({ rolls: z.array(z.number().int()), total: z.number().int() });

client.registerRequestTool({
  name: 'roll-dice',
  title: 'Roll dice',
  description: 'Roll `count` dice of `sides` faces. Returns each roll and the total (validated).',
  input: RollInput,
  output: RollOutput,                    // ← the bridge enforces this on the way out
  handler: ({ sides, count }) => {
    const rolls = Array.from({ length: count }, () => 1 + Math.floor(Math.random() * sides));
    return RollOutput.parse({ rolls, total: rolls.reduce((a, b) => a + b, 0) });
  },
});
```

`output` is **required in practice for intent tools**: an intent tool that returns
structured content without an output schema ships an unenforced result. (The wire still
*permits* omitting it — rung 2's banner returns a small object with no declared schema —
but the moment the agent should *rely* on your result's shape, declare the schema.) One edge: a links-only
`toolResult` (rung 6) with no `structured` validates as `{}`, so it fails any non-trivial
declared `outputSchema` — declaring an `outputSchema` is a promise to produce structured
content.

---

## Rung 4 · Annotations & icons (metadata on the call)

> Minimal example: [`apps/gallery/src/rungs/rung4-annotations-icons.ts`](../apps/gallery/src/rungs/rung4-annotations-icons.ts)
> · integrated: `get-fx-quote` (read-only) vs `create-fx-order` (mutating)

### Annotations: choose the hints honestly

Annotations (`ToolAnnotations`) are **hints** the client uses to decide how much friction a
call deserves. They ride the registration wire and surface on `Tool.annotations`, and the
bridge branches on exactly one of them: under the container, a user can issue an AI client a
**read** API key, and that key sees and may call a tool name only if every desk providing it
annotates it `readOnlyHint: true` (and no launchable desk could also answer it). So one desk
that registers a same-named tool without the hint hides it from read keys for everyone.
So `readOnlyHint` is also the line between what a read-only client can and cannot do on your
desk, and its value is honesty. The fields:

| Hint | Set it true when… |
|---|---|
| `readOnlyHint` | the tool does not modify anything. A client may auto-run it. |
| `destructiveHint` | (only meaningful when *not* read-only) the tool deletes/overwrites, as opposed to append-only. |
| `idempotentHint` | repeating the call with the same args has no additional effect. |
| `openWorldHint` | the tool reaches an open/unpredictable world (the web, a third party). |

The gallery's `desk-clock` is a pure read (`{ readOnlyHint: true, idempotentHint: true }`)
— a careful client can run it without prompting. Worked examples from the desks:

- `get-fx-quote` → `{ readOnlyHint: true, idempotentHint: true }`. Pure read; asking
  twice is harmless.
- `create-fx-order` → `{ readOnlyHint: false, destructiveHint: false,
  idempotentHint: false }`. It mutates desk state and each call is a *distinct* order (not
  idempotent), but it only ever **appends** — so it is *not* destructive. That "not
  destructive" is itself useful: it tells a client this is lower risk than a delete.

Do not oversell `readOnlyHint` on anything with a side effect a user would care about — a
client that trusts the hint will skip the prompt, and a **read** key will be allowed to call it.
The read scope is only as strict as your annotations.

### Icons (SEP-973) via data-URI

Icons brand your tool/resource in clients that render them (MCP Inspector shows them next
to each entry). Use an inline `data:` URI so the demo stays self-contained — no asset
server. The `Icon` shape is `{ src, mimeType?, sizes? }`:

```ts
const GALLERY_ICON: Icon = {
  src:
    "data:image/svg+xml,<svg xmlns='http://www.w3.org/2000/svg' width='48' height='48'>" +
    "<rect width='48' height='48' rx='10' fill='%237c5cff'/>" +
    "<text x='24' y='34' font-size='26' fill='white' text-anchor='middle'>G</text></svg>",
  mimeType: 'image/svg+xml',
  sizes: '48x48',
};
// then: icons: [GALLERY_ICON] on registerIntentTool / registerRequestTool / registerResource
```

Registration rejects any icon `src` that is not an `https:` URL or a `data:image/*` URI —
`javascript:`, `data:text/html`, plain `http:`, and `file:` fail fast with a tool-named
error instead of reaching a client. This is a scheme allowlist, not sanitization: an SVG
data-URI can still carry active content, and rendering it safely (sandboxing, CSP) is the
MCP client's job.

---

## Rung 5 · Channel resources (demand-driven streaming)

> Minimal example: [`apps/gallery/src/rungs/rung5-resource.ts`](../apps/gallery/src/rungs/rung5-resource.ts)
> · integrated: `fx-trader`'s `fx://blotter`, `fx-sales`'s `fx://sales/rfqs`

Climb to a resource when the agent needs to **monitor** something over time, not just call
once. A resource is a subscribable, readable data source backed by an interop channel. You
give it a `snapshot` (answers `resources/read`) and an optional `start` producer (runs
only while someone is subscribed). The gallery's `gallery://ticks` is a counter that only
advances while subscribed — the demand-driven lifecycle in its purest form:

```ts
const ticker = createTicker(1000);

client.registerResource<{ tick: number }>({
  uri: 'gallery://ticks',
  name: 'Gallery ticks',
  description: 'A counter that only advances while at least one client is subscribed.',
  channelId: 'gallery.ticks',
  snapshot: () => ({ tick: getState().tick }),      // resources/read → current state
  start: (publish) => {                              // called on the 0→1 subscriber transition
    const stop = ticker.start((tick) => { update({ tick }); publish({ tick }); });
    return () => stop();                             // called on the →0 transition
  },
});
```

The lifecycle contract:

- **`snapshot`** must return the *current, correct* state on demand — the bridge falls
  back to it for reads and caches the latest publish.
- **`start(publish)`** is invoked when the subscriber count goes **0→1**. Return a stop
  function; the platform calls it when the count returns to **0**. Producers do zero work
  while nobody is subscribed.
- **Publish on change**: call `publish(data)` whenever the underlying data moves. Each
  publish caches at the bridge and fires `notifications/resources/updated` to subscribers.
> **Under the container, the same `start`/stop contract is driven by the container's own
> PrivateChannel lifecycle** — the demand edge comes from a real FDC3 `PrivateChannel`
> (a consumer listening = 0→1, unsubscribing/disconnecting = →0) instead of the bus
> subscriber count. No app code change: `snapshot`, `start`, and `publish` are identical
> either way, which is the point.

- The returned `ResourceHostHandle<T>` also exposes `publish(data)` (push ad hoc),
  `producing` (bool), and `dispose()`.
- **A channel id has one owner, and only it writes the channel.** The first app whose live
  registration declares a channel id (as a resource, or as a tool's `resultChannel`) owns it; a
  second app declaring the same id has that resource or tool refused in its registration ack
  (`accepted: false`, "channel … is owned by …") while the rest of its registration stands. Pick ids
  unique to your app (prefix them with your appId). In the container,
  `platform/channels/<channelId>` accepts sends only from the platform (the bridge, the router) and
  from the owner. So publish only after your
  registration is accepted (the demand-driven `start` already guarantees that), and do not publish
  to, or ask for snapshots of, another app's channel: it is refused with `UNAUTHORIZED`, and
  subscribing to it delivers nothing.

`registerResource` throws if you register the same `uri` twice.

### Rung 5b · The same stream as an **intent result** (for FDC3 callers)

A channel resource is how an **MCP** client subscribes. FDC3 has its own way to say "the answer to
this intent is a live stream": the intent returns a **PrivateChannel**, spelled on the binding as
the result type `channel<contextType>`. You register the producer exactly as above and add one
field — the two are the same primitive seen through two protocols.

```ts
client.registerIntentTool({
  name: 'stream-fx-quotes',
  description: 'Stream live indicative quotes for a pair.',
  input: z.object({ pair: z.string() }),
  intent: 'StreamFxQuotes',
  contextType: 'demo.fx.streamRequest',

  // FDC3's channel-result syntax: "channel" for an untyped stream, or "channel<X>" to promise
  // the contexts it carries. This is what a caller's findIntent(…, 'channel') matches.
  resultType: 'channel<demo.fx.quote>',

  // …and the channel it streams over. `start` runs on the first subscriber, its returned
  // function on the last leaving — the identical contract registerResource uses.
  resultChannel: {
    channelId: 'fx.quotes',
    start: (publish) => {
      const timer = setInterval(() => publish({ pair: watchPair, mid: price() }), 1000);
      return () => clearInterval(timer);
    },
  },

  // Still yours, still runs. Its value is what an MCP tools/call of this tool returns.
  handler: ({ pair }) => { watchPair = pair; return { pair, streaming: true }; },
});
```

Four things worth knowing before you use it:

- **The two fields are a pair.** A channel result type without `resultChannel`, or `resultChannel`
  without a channel result type, is refused at registration with a per-item ack error. That pairing
  is what makes your declaration checkable: the platform mints and returns the channel, so you
  cannot accidentally advertise a stream and answer with a value.
- **Your handler is for MCP, the channel is for FDC3.** MCP has no channel primitive; an agent
  calling this tool gets your handler's return value. Write it as a useful acknowledgement rather
  than as a placeholder.
- **Give each datum a type, or let the platform.** Broadcasts must be FDC3 contexts. If you publish
  an object with no `type`, the `X` from `channel<X>` is stamped on — which is what makes a
  subscriber's typed `addContextListener(X, …)` match. Publish a typed context and yours is kept.
- **Use a channel id nothing else owns.** It must not collide with a `registerResource`
  `channelId`, or MCP subscribers and FDC3 holders would fight over one producer's demand
  count (both publish an absolute `channel.listeners` count on that channel). The client
  enforces it at the call: `registerIntentTool` with a resource's `channelId`, or
  `registerResource` on a channel a result channel already hosts, throws a `PlatformError`
  with code `VALIDATION_FAILED` (whichever you register second is the one refused), the way a
  bad icon does. The bridge refuses the same tool per item as well.

Nothing streams until a caller actually subscribes: the demand edge is the consumer's context
listener, not the handover. `unregisterTool(name)` (and `close()`) stops the producer.

---

## Rung 6 · Attaching resource links to results

> Minimal example: [`apps/gallery/src/rungs/rung6-resource-link.ts`](../apps/gallery/src/rungs/rung6-resource-link.ts)
> · integrated: `create-fx-order` → `fx://blotter`

When a tool result should point the caller at a resource to read or subscribe to next,
return the `toolResult` wrapper instead of a bare value. This attaches MCP `resource_link`
content blocks alongside your structured result — so an agent can follow the link without
knowing the URI a priori. `toolResult(structured, { resourceLinks })`; a `ResourceLink` is
`{ uri, name, title?, description?, mimeType? }`. The gallery's `watch-ticks` hands back
rung 5's URI:

```ts
client.registerRequestTool({
  name: 'watch-ticks',
  title: 'Watch ticks',
  description: 'Start watching the tick counter: returns a resource_link to gallery://ticks.',
  // no `input`: a zero-argument tool just omits it (the wire schema defaults to {})
  handler: () =>
    toolResult(
      { hint: 'subscribe to the linked resource to see the counter advance' },
      { resourceLinks: [{ uri: 'gallery://ticks', name: 'Gallery ticks', mimeType: 'application/json' }] },
    ),
});
```

Point the link at **your own** resource. Returning a bare value is equally valid — the
wrapper exists only because links cannot ride inside an `outputSchema`-validated result, so
reach for it only when you have a link to attach. The bridge validates only the
`structured` part against your `outputSchema`. From `fx-trader`'s order handler the link
rides the same way (`{ uri: 'fx://blotter', name: 'FX trade blotter', … }`) so the agent
can subscribe to watch the order settle.

---

## Rung 7 · Resource templates + completions (a parameterised resource)

> Minimal example: [`apps/gallery/src/rungs/rung7-template-completion.ts`](../apps/gallery/src/rungs/rung7-template-completion.ts)
> · integrated: `fx://orders/{orderId}`

When callers should read *one* item by id rather than a whole stream, register a resource
**template**: a parameterised URI. Unlike a channel resource there's no subscribe/stream —
you give a `read` callback (answers a concrete expansion) and, optionally, per-variable
`complete` callbacks for autocompletion. Both are served live by your running app over the
standard invocation path, so answer them from your own state. The gallery reads notes from
a tiny in-memory store:

```ts
client.registerResourceTemplate({
  uriTemplate: 'gallery://notes/{noteId}',
  name: 'Gallery note',
  description: 'One note by id, e.g. gallery://notes/welcome. Read live from the note store.',
  mimeType: 'application/json',
  // Read a concrete expansion. `variables` are extracted from the URI — and TYPED from
  // `uriTemplate` itself ({ noteId: string } here), so a misspelt key won't compile.
  read: ({ noteId }) => {
    const note = findNote(noteId);
    if (!note) throw new Error(`no note '${noteId}'`);  // → clean structured error, not a hang
    return note;
  },
  // Optional: autocomplete a variable from live state. The keys are checked against the
  // template's {var} names at compile time. Return the candidate strings; the bridge caps
  // at 100 and reports total/hasMore.
  complete: {
    noteId: (value) => completeNoteIds(value),
  },
});
```

- The template appears in `resources/templates/list`; the bridge answers
  `completion/complete` for each variable you gave a `complete` callback (others offer no
  suggestions). Only ids your `read` can resolve should be completed — don't advertise
  unreadable ones.
- Reads and completions are **invocations**, not control traffic: they fail fast if your
  app is offline (your template simply isn't registered) and work identically under the
  kernel topology. Throw from `read` for an unknown id; the caller gets a structured error.
- `registerResourceTemplate` throws if you register the same `uriTemplate` twice.

The desk's `fx://orders/{orderId}` is the same shape reading from the live blotter (with
`title` and `icons`), so an agent can complete an order id and read that one order without
the desk publishing every order as its own resource.

---

## Rung 8 · Deferred results (an outcome a human decides later)

> Minimal example: [`apps/gallery/src/rungs/rung8-deferred-result.ts`](../apps/gallery/src/rungs/rung8-deferred-result.ts)
> · integrated: `create-fx-order`'s Approve ▸ Fill / Reject

Some tools can't answer synchronously: the real result depends on a person acting —
approving an order, signing off a change — which may be minutes away. Return a
`deferredResult` wrapper to say "here's the *pending* value now; the true result comes
later", and settle it with `client.resolveDeferred` when the human decides. The gallery's
`confirm-action` is the pattern stripped to its essentials:

```ts
// In the tool's intent handler — record the pending action, hand back PENDING:
client.registerIntentTool({
  // …name, input: ConfirmInput, intent, contextType as usual…
  handler: ({ action }) => {
    const deferralId = `CONF-${Date.now().toString(36).toUpperCase()}`;
    update({ pending: { deferralId, action } });
    return deferredResult(deferralId, ConfirmOutput.parse({ status: 'PENDING', action }));
  },
});

// Later, from the Approve/Deny button handler (a DIFFERENT call stack):
client.resolveDeferred(pending.deferralId, ConfirmOutput.parse({ status: 'APPROVED', action }));
```

The `deferralId` is the only link between the two calls — keyed by id, not a closure,
because the handler that created the draft and the button that resolves it are separate
call stacks. What the platform does with it depends entirely on the **caller**, and your
app never sees the difference:

- A **task-aware** MCP client (one that opted the call into MCP tasks) gets a task; your
  `resolveDeferred` completes it with the terminal value.
- A **non-task** client gets the `immediate` value (`PENDING`) **synchronously** — exactly
  as if you'd returned `toolResult(pendingOutput, …)` — and (if you attach one) a resource
  link to watch for the outcome.

So call `resolveDeferred` **unconditionally** whenever the human decides: if nobody is
awaiting that id (a manual, non-agent action; a client that didn't task-augment) the frame
is harmlessly dropped at the bridge. Reuse your ordinary output vocabulary for both the
immediate and terminal values — deferral adds no new shapes, and the terminal is validated
against the same `outputSchema`. The trader desk does exactly this: `PENDING_APPROVAL` now,
`FILLED`/`REJECTED` when the trader clicks, plus an `fx://blotter` link on the immediate
value so a non-task client can watch the fill.

---

## Rung 9 · Asking the agent's LLM for a completion (sampling)

> Minimal example: [`apps/gallery/src/rungs/rung9-sampling.ts`](../apps/gallery/src/rungs/rung9-sampling.ts)
> · integrated: `fx-trader`'s **Summarise blotter ▸**

The top of the ladder inverts the usual arrow. Your app can ask the *connected agent
client's* LLM to complete a set of messages — MCP **sampling** — for "summarise / explain
what's on this desk" affordances where the human is already looking at your window. Note
this registers **nothing** on the surface; it is an app-initiated call:

```ts
try {
  const result = await client.requestSampling({
    messages: [{ role: 'user', text: `Summarise this blotter:\n${rowsAsText}` }],
    systemPrompt: 'You are a concise FX trading-desk assistant.',  // optional
    maxTokens: 400,                          // optional — falls back to Bridge:DefaultSamplingMaxTokens
                                             // (a ceiling the client MAY undershoot, never a quota)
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
  honest message. Treat that as a normal outcome in your UI, not an exception path — the
  gallery's *Ask the agent ▸* button renders exactly that message.
- **Messages are plain text** (`{ role: 'user' | 'assistant', text }`) — the platform
  deliberately doesn't carry SEP-1577 tools-in-sampling (see ARCHITECTURE "Sampling: the
  inverted arrow").
- **Completions are slow.** The bridge allows up to its `SamplingTimeoutMs` (60s default);
  the call is already deadlined for you, so just show a pending state until it settles.

---

## Rung 10 · Presenting a tool through a view (MCP Apps)

> No runnable example yet. The behaviour is pinned by `McpAppsTests` (TASKS.md, Brief 2).

Some results read better as a UI than as JSON. A host that supports **MCP Apps** (the
`io.modelcontextprotocol/ui` extension, SEP-1865) can render a small HTML document of yours in
a sandboxed frame in place of a tool's plain result. You write the document and say which
tools present through it. The platform does the MCP side: the `ui://` address, the metadata a
host reads, and leaving all of it out for clients that cannot render views.

```ts
client.registerView({
  name: 'ticket',                                 // unique per app; becomes ui://mcp-bridge/<appId>/ticket
  title: 'FX order ticket',
  csp: { connectDomains: ['https://api.example.com'] },  // origins the page may reach; omit for none
  permissions: ['clipboardWrite'],                 // camera | microphone | geolocation | clipboardWrite
  prefersBorder: true,
  html: () => renderTicketHtml(),                  // a complete HTML5 document, fetched live on every read
});

client.registerIntentTool({ name: 'create-fx-order', /* … */ view: 'ticket' });

client.registerRequestTool({
  name: 'approve-order',
  description: 'Approve a pending order',
  input: z.object({ orderId: z.string() }),
  visibility: ['app'],                             // a view may call it, the model never may
  handler: ({ orderId }) => approve(orderId),
});
```

What to know:

- **Keep the plain result meaningful.** A client that does not render views gets the tool as an
  ordinary tool, so the value your handler returns is still the whole answer there. Treat the
  view as a better presentation of that result, not a replacement for it.
- **`visibility: ['app']` is for buttons inside a view.** Such a tool needs no view of its own.
  Hosts keep it away from their model, and the bridge hides it entirely from clients that cannot
  render views and refuses it if they call it by name. Its input is still validated against
  your schema like any other call. A call from a view is not trusted more than the model's.
- **"App" means any view on the bridge, not only yours.** The spec scopes `app` visibility to
  "the same server connection", and every desk shares one bridge. So another desk's view may
  call your app-only tool, the host will allow it, and nothing on the call says which view sent
  it. If only your own view's calls should count, check that in the handler, for example
  against an id your view was rendered with.
- **Ask for as little as you can.** With no `csp` the host applies a policy that allows no
  network access at all, which is the safest page there is. Permissions are requests a host
  may refuse, so feature-detect them in the page.
- **The document is read live.** `html()` runs on every read and the bridge caches nothing, so
  it can show current state. Keep it fast: a read has the same deadline as a template read.
- **`view` must name a view you registered.** Otherwise the bridge refuses that tool in the
  registration ack. Registration is batched, so registering the view in the same startup burst
  as its tools is enough. Registering it later leaves those tools refused until it arrives.

## Shared tool names need shared output contracts

Two apps can register the **same tool name** on purpose — `fx-trader` and `fx-sales` both
provide `create-fx-order`. The bridge merges them into one MCP tool and adds a
`targetAppId` enum so the client picks the desk. But a merged tool has **one** advertised
`outputSchema` — `tools/list` advertises the **primary** provider's schema, while each call
is validated against the **answering** provider's schema. If the two desks register
different output shapes, the schema a client reads can disagree with the result it gets
back.

So the rule for a shared tool name is: **every provider registers the same output
contract.** Keep your *input* schema app-local (each desk owns its booking rules — Desk 7
books to `DEMO-DESK-7`, Desk 4 to `SALES-DESK-4`), but publish the shared output shape and
its status vocabulary in one place. This repo does that with the
[`@demo/fx-contracts`](../packages/fx-contracts) package: `OrderStatus` (the full
`PENDING_APPROVAL | QUOTED | FILLED | REJECTED` lifecycle) and `CreateFxOrderResult`, which
both desks import and register. A published domain-vocabulary package is distinct from an
app-local capability schema — reach for one exactly when a tool name, status set, or
context type is a contract *between* apps rather than internal to one. (The gallery's
tools are all single-provider, so it never needs a shared contract — another way its floor
is lower than the desks'.)

### Disambiguation and launch UX is platform-provided — your app does nothing

When several apps provide the same tool name and an MCP call doesn't name a target, or when
a call resolves to your app while it isn't running, the *platform* handles the human
interaction: clients that support MCP elicitation get a pick dialog ("which desk?") or a
launch-consent prompt ("fx-sales isn't running — launch it?"), and clients that don't get a
structured error listing candidates (or an automatic launch). None of this touches your
code — your handler only ever sees an ordinary targeted invocation once the platform has
resolved who should answer. There is no API to call and nothing to register for it.

---

## Deregistration + lifecycle contract

Capabilities leave the surface as deliberately as they join it.

- **Ad hoc**: `unregisterTool(name)` / `unregisterResource(uri)` remove one capability and
  re-sync. Registration is a full-set idempotent upsert, so "deregister one" is just
  "register everything else" — the bridge diffs by replacement and emits `listChanged` only
  if the surface really changed. Request-tool handlers are unwired; a later re-register of
  the same name is allowed. (`fx-trader` demos this with its pricer online/offline toggle.)
- **Automatic on close (browser apps)**: on `pagehide` the platform sends a best-effort
  `capabilities.unregister` (surface updates in ~1s instead of waiting out the TTL) and
  then **suspends** — heartbeats and syncs stop.
- **Resume**: on `pageshow(persisted)` the platform resumes and re-registers deliberately.

**What your app must NOT do:** do not manually re-register from a hidden/back-forward-
cached page. A page parked in the bfcache has its timers merely frozen; if you kick
registration from a stray timer or a `visibilitychange` handler, you resurrect a surface
nobody can see — the exact "zombie" the suspend/resume dance exists to prevent. Let the
platform own suspend-on-pagehide and resume-on-pageshow. If you disable
`autoUnregisterOnPageHide`, you inherit that responsibility (and the TTL becomes your only
backstop).

---

## The contract with the platform

**The platform guarantees:**

- **Input validation at the bridge, before your handler runs.** MCP arguments are checked
  against your registered JSON Schema at the trust boundary; invalid input never reaches
  your app.
- **Output-schema enforcement.** If you declared an `output` schema, your response is
  validated against it before the MCP client sees it.
- **Liveness handled for you.** Under the OpenFin container the platform evicts you from the
  runtime's own window/view lifecycle events the moment your window dies — so a crash never
  leaves your tools advertised — and heartbeats + TTL eviction are the backstop everywhere
  else. Either way a directed `bridge.resync` recovers you if you were evicted while alive.
  Nothing here is yours to implement: you neither send nor observe any of it.
- **Re-registration on reconnect / bridge restart / new session — handled for you.** A new
  bridge session or a transport reconnect re-sends your full capability set automatically.
- **Idempotent bulk sync.** A burst of `register*` calls at startup collapses into one
  message; the full set is re-sent as one unit, so there is no partial-update ordering to
  get wrong.
- **Progress + logging narration — handled for you.** When a call takes several hops
  (kernel topology, especially launch-on-intent), the platform narrates the stages to the
  MCP client as `notifications/progress` (if it sent a `progressToken`) and forwards the
  registration/invocation lifecycle as `notifications/message` (if it enabled logging). You
  emit nothing for either.

**Your app owns:**

- **An `appId` that matches your container identity.** Under the OpenFin container *in kernel
  topology* (the production shape — a kernel window is the registration authority) the runtime
  stamps your app's identity on every message you send, and the platform checks your registered
  `appId` against it — you cannot register as someone else, and there is nothing to configure to
  make that work. App-direct mode exists only on the dev WebSocket hub, which cannot see that
  stamp, so the check is not enforced there; write your app as though it always is. It matches automatically in both normal cases: an app launched from its own
  manifest (whose OpenFin `uuid` is its appId), and an app the platform launched for you via
  launch-on-intent (a window the Interop Router opens *named* your appId). Registration is
  refused with `UNAUTHORIZED` only if the two genuinely disagree — most likely a manifest whose
  `uuid` does not match the `appId` you pass to `connectPlatform`, which is the thing to check
  first if you see that error. Outside the container (dev browser, the WebSocket hub) there is
  no identity to attest, so the check is a no-op and your app behaves identically.
- **Schema truthfulness** — the schemas you register must match what your handler actually
  accepts and returns; the whole validation story hinges on it.
- **Handler timeouts** — set a realistic `timeoutMs`; keep handlers responsive so the
  bridge's deadline is a backstop, not the normal path.
- **Resource snapshot correctness** — `snapshot()` must return current state; `start`/stop
  must be side-effect clean.
- **Approval / consent UX for non-read-only tools** — the human gate lives in your app.
  `create-fx-order` returns `PENDING_APPROVAL` and waits for a trader to click
  **Approve ▸ Fill**; that is a feature, not a delay to engineer away. The gallery's
  `confirm-action` is the same contract at rung 8.

---

## Planned capabilities

Nothing currently planned — the Stage 3 surface is complete, and the Capability Gallery now
gives every rung a minimal runnable example alongside the desks' integrated usage. This
section (and the API above) updates in the same commit as any new item lands.

See [TASKS.md](../TASKS.md) Stage 3 and [docs/SPEC-COVERAGE.md](SPEC-COVERAGE.md) for status
per feature.
