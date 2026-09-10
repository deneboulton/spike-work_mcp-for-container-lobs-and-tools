import { connectPlatform, deferredResult, type PlatformClient } from '@platform/platform';
import { enableWebTracingFromEnv } from '@platform/telemetry-web';
import { createLogger, ErrorCodes, isOpenFin, isPlatformError, setLogLevel, type Icon } from '@platform/interop';
import {
  BLOTTER_CHANNEL,
  BLOTTER_URI,
  CREATE_FX_ORDER_INTENT,
  CREATE_FX_ORDER_RESULT_TYPE,
  CreateFxOrderInput,
  CreateFxOrderResult,
  FX_ORDER_CONTEXT_TYPE,
  FX_STREAM_REQUEST_CONTEXT_TYPE,
  GetQuoteInput,
  GetQuoteOutput,
  INSTRUMENT_CONTEXT_TYPE,
  QUOTE_STREAM_CHANNEL,
  STREAM_FX_QUOTES_INTENT,
  STREAM_FX_QUOTES_RESULT_TYPE,
  StreamFxQuotesInput,
  StreamFxQuotesResult,
  type BlotterRow,
  type OrderDraft,
} from '../domain/contracts.js';
import { indicativeQuote, randomPair, round } from '../domain/market.js';
import { appendBlotterRow, getState, pushActivity, subscribe, update } from '../domain/store.js';

setLogLevel('info');
const log = createLogger('fx-trader');

const APP_ID = 'fx-trader';
const SIM_TRADE_INTERVAL_MS = 6_500;
/** Cadence of the quote stream served as an intent RESULT channel (see registerQuoteStreamTool). */
const QUOTE_STREAM_INTERVAL_MS = 1_000;

/**
 * Desk branding (SEP-973): an inline data-URI SVG monogram so the demo stays
 * self-contained (no asset server). Desk 7 is blue; it rides tool + resource
 * registration and appears next to this desk's capabilities in an MCP client.
 */
const DESK_ICON: Icon = {
  src:
    "data:image/svg+xml,<svg xmlns='http://www.w3.org/2000/svg' width='48' height='48'>" +
    "<rect width='48' height='48' rx='10' fill='%230b5cff'/>" +
    "<text x='24' y='34' font-family='sans-serif' font-size='26' font-weight='700' fill='white' text-anchor='middle'>7</text></svg>",
  mimeType: 'image/svg+xml',
  sizes: '48x48',
};

let clientPromise: Promise<PlatformClient> | undefined;

/** Idempotent app bootstrap: connect, wire handlers, register capabilities. */
export function bootPlatform(): Promise<PlatformClient> {
  clientPromise ??= boot().catch((err) => {
    // connectPlatform retries forever internally; reaching here means something
    // unexpected (e.g. programming error) — surface it and allow a retry.
    clientPromise = undefined;
    throw err;
  });
  return clientPromise;
}

async function boot(): Promise<PlatformClient> {
  // Off unless the environment says otherwise (VITE_CONSOLE_TRACES / VITE_OTLP_TRACES_URL): with
  // nothing on, the bus's spans stay the API's no-ops and merely relay the bridge's context.
  enableWebTracingFromEnv(APP_ID, import.meta.env);
  update({ busState: 'connecting' });
  const client = await connectPlatform({
    appId: APP_ID,
    appTitle: 'FX Trader — Desk 7',
    busUrl: (import.meta.env['VITE_BUS_URL'] as string | undefined) ?? 'ws://localhost:7346/bus',
    logger: log,
    // Under the container, let this desk's intent handlers ALSO be reachable over native FDC3
    // (via the kernel broker) — no handler change. Omitted in dev so the option has no effect.
    ...(isOpenFin() ? { nativeBroker: { uuid: 'platform-kernel' } } : {}),
  });

  update({ busState: client.interop.bus.currentState, transportName: client.interop.transportName });
  client.interop.bus.events.on('stateChanged', ({ state }) => {
    update({ busState: state });
    pushActivity('bus', `bus ${state}`);
  });

  registerCapabilities(client);
  wireBroadcast(client);

  client
    .whenRegistered()
    .then((ack) => {
      update({ registration: ack.accepted ? 'registered' : 'error', bridgeSessionId: ack.bridgeSessionId });
      pushActivity(
        'app',
        `capabilities registered with bridge session ${ack.bridgeSessionId.slice(0, 8)} (${ack.tools.length} tools, ${ack.resources.length} resources)`,
      );
    })
    .catch(() => update({ registration: 'error' }));

  pushActivity('app', `connected via ${client.interop.transportName} transport`);
  return client;
}

function registerCapabilities(client: PlatformClient): void {
  // Tool 1: intent-bound. The bridge raises CreateFxOrder; the handler below is the UI
  // side of it — populate the ticket, ask the human. Declaring `handler` here wires the
  // intent listener (keyed off `intent` below), so the intent name lives in ONE place and
  // the platform validates the context against `input` before this handler runs.
  client.registerIntentTool({
    name: 'create-fx-order',
    title: 'Create FX order ticket',
    description:
      'Populate the FX order ticket on the trading desk for trader approval. ' +
      'Returns the ticket id; the trade appears in the blotter once the trader approves.',
    input: CreateFxOrderInput,
    output: CreateFxOrderResult,
    timeoutMs: 10_000,
    // Annotation hints for client permission UX. Placing an order mutates desk state
    // (a ticket is created and a human is prompted), so it is NOT read-only. It is NOT
    // destructive — it only ever appends a new ticket/order, never deletes or overwrites
    // — and NOT idempotent, because each call creates a distinct order. A cautious client
    // should therefore confirm with the user before invoking it.
    annotations: { readOnlyHint: false, destructiveHint: false, idempotentHint: false },
    icons: [DESK_ICON],
    intent: CREATE_FX_ORDER_INTENT,
    contextType: FX_ORDER_CONTEXT_TYPE,
    // What a raise gets BACK, which is not what it sends in: the desk consumes a
    // `demo.fx.order` and answers with an acknowledgement. Declaring it is what puts this
    // desk in front of an FDC3 caller filtering discovery by result type; an intent tool
    // that declares nothing is excluded from those searches, deliberately.
    resultType: CREATE_FX_ORDER_RESULT_TYPE,
    handler: (input, meta) => {
      // `input` is already validated against CreateFxOrderInput by the platform. The
      // remaining checks are business rules the schema can't express.
      if (input.orderType === 'LIMIT' && input.limitRate === undefined) {
        throw new Error('LIMIT orders require limitRate');
      }
      if (getState().draft) {
        throw new Error('a ticket is already awaiting trader approval — try again shortly');
      }

      const draft: OrderDraft = {
        ...input,
        orderId: `ORD-${Date.now().toString(36).toUpperCase()}`,
        receivedAt: new Date().toISOString(),
        source: 'AGENT',
        raisedBy: meta.raisedBy,
      };
      update({ draft, watchPair: draft.pair });
      pushActivity(
        'intent',
        `${meta.intent} from ${meta.raisedBy}: ${draft.side} ${draft.notional.toLocaleString()} ${draft.pair} → ticket ${draft.orderId}`,
      );
      const output: CreateFxOrderResult = CreateFxOrderResult.parse({
        orderId: draft.orderId,
        status: 'PENDING_APPROVAL',
        deskMessage: `Ticket ${draft.orderId} populated on Desk 7 and awaiting trader approval.`,
      });
      // Return a DEFERRED result: PENDING_APPROVAL is only the *immediate* answer — the
      // real outcome (FILLED/REJECTED) depends on a human clicking Approve/Reject later,
      // and is delivered out-of-band by resolveDeferred(draft.orderId, …) below.
      //
      // The blotter resource_link rides the immediate result so an agent's natural next
      // step (subscribe to fx://blotter, watch for the fill) still works for a
      // non-task-augmented client. A task-augmented client instead gets the true terminal
      // result on the MCP task — but the link costs nothing and keeps both paths good.
      return deferredResult(draft.orderId, output, {
        resourceLinks: [
          {
            uri: BLOTTER_URI,
            name: 'FX trade blotter',
            title: 'Desk 7 blotter',
            description: `Subscribe to watch ${draft.orderId} settle once the trader approves.`,
            mimeType: 'application/json',
          },
        ],
      });
    },
  });

  // Tool 2: request-bound. Served headlessly by the app, no UI involvement.
  registerQuoteTool(client);

  // Tool 3: the intent whose ANSWER IS A STREAM. Same registration call as any intent tool,
  // plus `resultChannel` — and that pair is the whole feature from an app team's side.
  registerQuoteStreamTool(client);

  // Resource template: fx://orders/{orderId}. A parameterised resource whose expansions are
  // read live from THIS desk's blotter, with orderId autocompleted from the current order
  // ids. Reads and completions ride the standard invocation path (they are requests, not
  // control traffic) — so an agent can complete an id and read that one order without the
  // desk publishing every order as its own resource.
  client.registerResourceTemplate({
    uriTemplate: 'fx://orders/{orderId}',
    name: 'FX order',
    title: 'FX order detail',
    description:
      'Detail for a single Desk 7 order by id, e.g. fx://orders/ORD-123. The orderId ' +
      'variable autocompletes from the live blotter; reading returns that order from the desk.',
    mimeType: 'application/json',
    icons: [DESK_ICON],
    read: (variables) => readOrder(variables['orderId'] ?? ''),
    complete: {
      orderId: (value) => completeOrderIds(value),
    },
  });

  // Resource: the blotter, streamed over a channel with subscriber-count lifecycle.
  client.registerResource<BlotterRow[]>({
    uri: BLOTTER_URI,
    name: 'FX trade blotter',
    description: 'Desk 7 trade blotter. Subscribe for live updates as trades are booked.',
    mimeType: 'application/json',
    icons: [DESK_ICON],
    channelId: BLOTTER_CHANNEL,
    snapshot: () => {
      pushActivity('resource', 'blotter snapshot served (resources/read)');
      return getState().blotter;
    },
    start: (publish) => {
      pushActivity('resource', 'first MCP subscriber — blotter stream started');
      update({ blotterSubscribers: 1 });

      // 1) Publish on every real blotter change.
      let lastPublished = getState().blotter;
      const unsubscribeStore = subscribe(() => {
        const rows = getState().blotter;
        if (rows !== lastPublished) {
          lastPublished = rows;
          publish(rows);
        }
      });

      // 2) Simulated desk flow so subscribers see movement without human input.
      const simTimer = setInterval(() => {
        const pair = randomPair();
        const side = Math.random() > 0.5 ? 'BUY' : 'SELL';
        const quote = indicativeQuote(pair);
        appendBlotterRow({
          id: crypto.randomUUID(),
          time: new Date().toISOString(),
          pair,
          side,
          notional: round(500_000 + Math.random() * 9_500_000, 0),
          rate: side === 'BUY' ? quote.ask : quote.bid,
          status: 'FILLED',
          source: 'SIM',
          account: 'SIM-FLOW',
        });
      }, SIM_TRADE_INTERVAL_MS);

      return () => {
        pushActivity('resource', 'last MCP subscriber left — blotter stream stopped');
        update({ blotterSubscribers: 0 });
        clearInterval(simTimer);
        unsubscribeStore();
      };
    },
  });
}

/**
 * Read one order by id from the desk's own state — the blotter is the source of truth,
 * plus the ticket currently awaiting approval (which isn't in the blotter yet). An unknown
 * id throws, which the platform delivers to the caller as a clean structured error rather
 * than a hang. This is the app answering a resource-template expansion read LIVE.
 */
function readOrder(orderId: string): Record<string, unknown> {
  const { blotter, draft } = getState();
  const row = blotter.find((r) => r.id === orderId);
  if (row) {
    pushActivity('resource', `order ${orderId} read (${row.status})`);
    return {
      orderId: row.id,
      status: row.status,
      pair: row.pair,
      side: row.side,
      notional: row.notional,
      rate: row.rate,
      time: row.time,
      source: row.source,
      account: row.account,
    };
  }
  if (draft && draft.orderId === orderId) {
    pushActivity('resource', `order ${orderId} read (PENDING_APPROVAL)`);
    return {
      orderId: draft.orderId,
      status: 'PENDING_APPROVAL',
      pair: draft.pair,
      side: draft.side,
      notional: draft.notional,
      orderType: draft.orderType,
      account: draft.account,
      source: draft.source,
      receivedAt: draft.receivedAt,
    };
  }
  throw new Error(`no order '${orderId}' on Desk 7 — it may have settled off-screen or never existed`);
}

/**
 * Autocomplete order ids from the live blotter (newest first), plus the pending ticket if
 * any, filtered by the client's partial input. Every id offered is one `read` can resolve,
 * so completions never advertise an unreadable order.
 */
function completeOrderIds(value: string): string[] {
  const { blotter, draft } = getState();
  const prefix = value.toUpperCase();
  const ids = [...(draft ? [draft.orderId] : []), ...blotter.map((r) => r.id)];
  const seen = new Set<string>();
  const matches: string[] = [];
  for (const id of ids) {
    if (seen.has(id)) continue;
    seen.add(id);
    if (id.toUpperCase().startsWith(prefix)) matches.push(id);
  }
  return matches;
}

/**
 * `StreamFxQuotes` — the desk intent whose FDC3 result is a **PrivateChannel** rather than a
 * value. An FDC3 caller raises it, receives a channel, subscribes, and quotes arrive until it
 * disconnects; the producer below runs only while somebody is listening.
 *
 * Two things are worth noticing in the code, because they are the design and not the plumbing.
 *
 * The BINDING declares the channel (`resultType: 'channel<demo.fx.quote>'` +
 * `resultChannel.channelId`), so nothing the handler returns can make the channel arm wrong —
 * the platform mints and hands back the channel. That is what lets an FDC3 caller's
 * `findIntent(…, 'channel')` trust this desk.
 *
 * The `handler` still runs and still answers, and its value is what an **MCP** `tools/call` of
 * the same tool receives — MCP has no channel primitive, so the agent gets the acknowledgement
 * and follows the blotter or polls `get-fx-quote`. One registration, two protocols, neither one
 * pretending to be the other.
 *
 * The stream deliberately ignores which pair the caller asked for when a second caller asks for
 * a different one: this is one desk channel, and the demo is about the channel lifecycle rather
 * than about per-subscriber filtering. `watchPair` is what the desk is showing.
 */
function registerQuoteStreamTool(client: PlatformClient): void {
  client.registerIntentTool({
    name: 'stream-fx-quotes',
    title: 'Stream live FX quotes',
    description:
      'Start streaming live indicative quotes for a currency pair. An FDC3 caller receives a ' +
      'PrivateChannel of demo.fx.quote contexts; an MCP caller receives the acknowledgement.',
    input: StreamFxQuotesInput,
    output: StreamFxQuotesResult,
    // Reading prices changes nothing on the desk, and asking twice yields the same stream.
    annotations: { readOnlyHint: true, idempotentHint: true },
    icons: [DESK_ICON],
    intent: STREAM_FX_QUOTES_INTENT,
    contextType: FX_STREAM_REQUEST_CONTEXT_TYPE,
    resultType: STREAM_FX_QUOTES_RESULT_TYPE,
    resultChannel: {
      channelId: QUOTE_STREAM_CHANNEL,
      start: (publish) => {
        pushActivity('resource', 'first quote-stream subscriber — pricer feed started');
        const timer = setInterval(() => {
          const pair = getState().watchPair;
          const quote = indicativeQuote(pair);
          // No `type` here on purpose: the bridge stamps the `demo.fx.quote` it read out of the
          // binding's `channel<…>`, which is what makes a subscriber's typed listener match.
          publish({ pair, bid: quote.bid, ask: quote.ask, mid: quote.mid, asOf: quote.asOf });
        }, QUOTE_STREAM_INTERVAL_MS);
        return () => {
          pushActivity('resource', 'last quote-stream subscriber left — pricer feed stopped');
          clearInterval(timer);
        };
      },
    },
    handler: ({ pair }, meta) => {
      update({ watchPair: pair });
      pushActivity('intent', `${meta.intent} from ${meta.raisedBy}: streaming ${pair} on its result channel`);
      return StreamFxQuotesResult.parse({
        pair,
        streaming: true,
        deskMessage: `Desk 7 is streaming ${pair}; FDC3 callers receive it on the intent's result channel.`,
      });
    },
  });
}

function registerQuoteTool(client: PlatformClient): void {
  client.registerRequestTool({
    name: 'get-fx-quote',
    title: 'Get indicative FX quote',
    description: 'Get an indicative bid/ask quote for a currency pair from the desk pricer.',
    input: GetQuoteInput,
    output: GetQuoteOutput,
    // Pure read: no state changes, and asking twice yields the same shape of answer —
    // a client may safely auto-run it without a confirmation prompt.
    annotations: { readOnlyHint: true, idempotentHint: true },
    icons: [DESK_ICON],
    handler: ({ pair }) => {
      const quote = indicativeQuote(pair);
      pushActivity('tool', `get-fx-quote served: ${pair} ${quote.bid}/${quote.ask}`);
      return GetQuoteOutput.parse(quote);
    },
  });
}

/**
 * Ad-hoc capability lifecycle demo: taking the pricer offline deregisters just the
 * get-fx-quote tool. The bridge shrinks the MCP surface and pushes tools/list_changed
 * to connected clients; bringing it back re-registers the same tool.
 */
export function setPricerOnline(online: boolean): void {
  void bootPlatform().then((client) => {
    if (online) {
      registerQuoteTool(client);
      pushActivity('tool', 'pricer back online — get-fx-quote re-registered');
    } else {
      client.unregisterTool('get-fx-quote');
      pushActivity('tool', 'pricer offline — get-fx-quote deregistered');
    }
    update({ pricerOnline: online });
  });
}

/** Result of {@link summariseBlotter}: either the LLM's summary text or an honest error. */
export interface BlotterSummary {
  text?: string;
  error?: string;
}

/**
 * The inverted arrow in action: instead of an agent driving the desk, the DESK asks the
 * connected agent's LLM to summarise its blotter (MCP sampling). The current blotter rows are
 * sent as context text; the completion is rendered in the desk UI.
 *
 * Capability-gated and honest: if no connected MCP client declared the `sampling` capability,
 * `requestSampling` rejects with NO_HANDLER and we return that as a message the panel shows —
 * never a crash. This is why the button works with MCP Inspector (which supports sampling) and
 * degrades cleanly with clients that don't.
 */
export async function summariseBlotter(): Promise<BlotterSummary> {
  const client = await bootPlatform();
  const { blotter } = getState();
  if (blotter.length === 0) {
    return { error: 'The blotter is empty — book or approve a trade first, then summarise.' };
  }

  const rows = blotter
    .slice(0, 40)
    .map((r) => `${r.time}  ${r.side} ${r.notional.toLocaleString()} ${r.pair} @ ${r.rate}  [${r.status}] (${r.source})`)
    .join('\n');
  const prompt =
    'Summarise this FX trade blotter for the trader in 3–4 short sentences: the busiest ' +
    'currency pairs, the net direction (more buying or selling), and anything notable ' +
    `(large tickets, rejects). Rows, newest first:\n\n${rows}`;

  try {
    pushActivity('tool', 'requesting blotter summary from the connected agent LLM (sampling)');
    const result = await client.requestSampling({
      messages: [{ role: 'user', text: prompt }],
      systemPrompt: 'You are a concise FX trading-desk assistant. Answer in plain prose, no preamble.',
      maxTokens: 400,
    });
    pushActivity('tool', `blotter summary received (${result.model ?? 'model'})`);
    return { text: result.text };
  } catch (err) {
    if (isPlatformError(err, ErrorCodes.NoHandler)) {
      pushActivity('tool', 'blotter summary unavailable: no sampling-capable client connected');
      return { error: err.message };
    }
    const message = err instanceof Error ? err.message : String(err);
    pushActivity('tool', `blotter summary failed: ${message}`);
    return { error: message };
  }
}

function wireBroadcast(client: PlatformClient): void {
  client.interop.broadcast.addContextListener(INSTRUMENT_CONTEXT_TYPE, (context, meta) => {
    const pair = typeof context['pair'] === 'string' ? context['pair'].replace('/', '').toUpperCase() : undefined;
    if (!pair) return;
    update({ watchPair: pair });
    pushActivity('bus', `instrument broadcast from ${meta.from}: watching ${pair}`);
  });
}

// ---- trader actions (called from the UI) -------------------------------------

/**
 * Deliver the terminal outcome of a ticket to whoever deferred on it. Best-effort and
 * keyed by orderId: an AGENT draft settles the awaiting MCP task; a MANUAL draft (no
 * task-augmented caller) resolves into nothing at the bridge. Fire-and-forget — the UI
 * has already updated the blotter; this only completes the task-shaped view of it.
 */
function settleDeferred(orderId: string, result: CreateFxOrderResult): void {
  void bootPlatform().then((client) => client.resolveDeferred(orderId, result));
}

export function approveDraft(): void {
  const draft = getState().draft;
  if (!draft) return;
  const quote = indicativeQuote(draft.pair);
  const rate =
    draft.orderType === 'LIMIT' && draft.limitRate !== undefined
      ? draft.limitRate
      : draft.side === 'BUY'
        ? quote.ask
        : quote.bid;
  appendBlotterRow({
    id: draft.orderId,
    time: new Date().toISOString(),
    pair: draft.pair,
    side: draft.side,
    notional: draft.notional,
    rate,
    status: 'FILLED',
    source: draft.source,
    account: draft.account,
  });
  pushActivity('app', `trader approved ${draft.orderId}: ${draft.side} ${draft.notional.toLocaleString()} ${draft.pair} @ ${rate}`);
  settleDeferred(
    draft.orderId,
    CreateFxOrderResult.parse({
      orderId: draft.orderId,
      status: 'FILLED',
      deskMessage: `Ticket ${draft.orderId} approved on Desk 7 and filled at ${rate}.`,
      rate,
    }),
  );
  update({ draft: null });
}

export function rejectDraft(): void {
  const draft = getState().draft;
  if (!draft) return;
  appendBlotterRow({
    id: draft.orderId,
    time: new Date().toISOString(),
    pair: draft.pair,
    side: draft.side,
    notional: draft.notional,
    rate: 0,
    status: 'REJECTED',
    source: draft.source,
    account: draft.account,
  });
  pushActivity('app', `trader rejected ${draft.orderId}`);
  settleDeferred(
    draft.orderId,
    CreateFxOrderResult.parse({
      orderId: draft.orderId,
      status: 'REJECTED',
      deskMessage: `Ticket ${draft.orderId} was rejected by the trader.`,
    }),
  );
  update({ draft: null });
}

export function createManualDraft(partial: { pair: string; side: 'BUY' | 'SELL'; notional: number }): void {
  if (getState().draft) return;
  const draft: OrderDraft = {
    pair: partial.pair,
    side: partial.side,
    notional: partial.notional,
    orderType: 'MARKET',
    account: 'DEMO-DESK-7',
    orderId: `ORD-${Date.now().toString(36).toUpperCase()}`,
    receivedAt: new Date().toISOString(),
    source: 'MANUAL',
  };
  update({ draft, watchPair: draft.pair });
  pushActivity('app', `manual ticket ${draft.orderId} opened`);
}
