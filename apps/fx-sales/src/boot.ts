import { z } from 'zod';
import { connectPlatform, toolResult, type PlatformClient } from '@platform/platform';
import { enableWebTracingFromEnv } from '@platform/telemetry-web';
import { createLogger, isOpenFin, type Icon } from '@platform/interop';
import { CREATE_FX_ORDER_RESULT_TYPE, CreateFxOrderResult } from '@demo/fx-contracts';
import { appendRfq, getState, subscribe, update, type Rfq } from './store.js';

/**
 * The second app in the container — and the point of the stretch goal:
 * fx-sales registers the SAME tool name (`create-fx-order`) and the SAME intent
 * (`CreateFxOrder`) as fx-trader. When both are live, the bridge exposes one MCP
 * tool whose schema gains a `targetAppId` enum, and the MCP client chooses which
 * desk resolves the intent. Loading this app after the MCP server is already up
 * also exercises dynamic registration: the bridge emits tools/list_changed and the
 * agent sees the new surface without any restart.
 *
 * Behavioural contrast (why targeting matters): fx-trader parks the order on a
 * ticket for human approval (PENDING_APPROVAL); the sales desk auto-quotes and
 * returns QUOTED immediately.
 */
const APP_ID = 'fx-sales';
const log = createLogger(APP_ID);

const SALES_RFQS_URI = 'fx://sales/rfqs';

/**
 * Desk branding (SEP-973): inline data-URI SVG monogram, self-contained like the
 * trader desk's. Desk 4 is teal — so when both desks provide the merged create-fx-order
 * tool, the MCP client shows both monograms, and Desk 4's shows even while it is only
 * launchable (pushed via the app registry).
 */
const DESK_ICON: Icon = {
  src:
    "data:image/svg+xml,<svg xmlns='http://www.w3.org/2000/svg' width='48' height='48'>" +
    "<rect width='48' height='48' rx='10' fill='%230f9488'/>" +
    "<text x='24' y='34' font-family='sans-serif' font-size='26' font-weight='700' fill='white' text-anchor='middle'>4</text></svg>",
  mimeType: 'image/svg+xml',
  sizes: '48x48',
};

// Domain contracts are intentionally local to the app: in this architecture apps
// own their capability schemas; the platform carries them opaquely as JSON Schema.
const CreateFxOrderInput = z.object({
  pair: z
    .string()
    .regex(/^[A-Z]{3}\/?[A-Z]{3}$/, 'currency pair like EURUSD')
    .transform((s) => s.replace('/', '')),
  side: z.enum(['BUY', 'SELL']),
  notional: z.number().positive().max(500_000_000),
  orderType: z.enum(['MARKET', 'LIMIT']).default('MARKET'),
  limitRate: z.number().positive().optional(),
  account: z.string().max(64).default('SALES-DESK-4'),
  note: z.string().max(280).optional(),
});

const BASE_RATES: Record<string, number> = {
  EURUSD: 1.0842, GBPUSD: 1.2691, USDJPY: 157.32, AUDUSD: 0.6588,
  USDCHF: 0.8804, EURGBP: 0.8543, NZDUSD: 0.5992, USDCAD: 1.3719,
};

/** Sales pricing: mid plus a chunky sales margin — the desk always quotes. */
function salesQuote(pair: string, side: 'BUY' | 'SELL'): number {
  const base = BASE_RATES[pair];
  if (base === undefined) throw new Error(`sales desk does not quote ${pair}`);
  const margin = base * 0.0004;
  const dp = pair.endsWith('JPY') ? 3 : 5;
  const raw = side === 'BUY' ? base + margin : base - margin;
  return Math.round(raw * 10 ** dp) / 10 ** dp;
}

let clientPromise: Promise<PlatformClient> | undefined;

export function bootPlatform(): Promise<PlatformClient> {
  clientPromise ??= boot().catch((err) => {
    clientPromise = undefined;
    throw err;
  });
  return clientPromise;
}

async function boot(): Promise<PlatformClient> {
  // Off unless the environment says otherwise (VITE_CONSOLE_TRACES / VITE_OTLP_TRACES_URL).
  enableWebTracingFromEnv(APP_ID, import.meta.env);
  update({ busState: 'connecting' });
  const client = await connectPlatform({
    appId: APP_ID,
    appTitle: 'FX Sales — Desk 4',
    busUrl: (import.meta.env['VITE_BUS_URL'] as string | undefined) ?? 'ws://localhost:7346/bus',
    logger: log,
    // Under the container, this desk's intent handler is ALSO reachable over native FDC3 via
    // the kernel broker — no handler change. Omitted in dev so the option has no effect.
    ...(isOpenFin() ? { nativeBroker: { uuid: 'platform-kernel' } } : {}),
  });

  update({ busState: client.interop.bus.currentState, transportName: client.interop.transportName });
  client.interop.bus.events.on('stateChanged', ({ state }) => update({ busState: state }));

  // Same tool NAME as fx-trader — deliberate. The bridge merges providers and
  // exposes targetAppId so the MCP client picks the resolver. The UI side of the intent
  // (auto-quote, record the RFQ, answer immediately) is the `handler` here: declaring it
  // wires the listener off `intent` below, so the intent name is written once and the
  // platform validates the context against `input` before the handler runs.
  client.registerIntentTool({
    name: 'create-fx-order',
    title: 'Create FX order (sales desk)',
    description:
      'Request an FX order via the sales desk. The desk auto-quotes and books an RFQ immediately — no trader approval loop.',
    input: CreateFxOrderInput,
    // Same shared output contract the trader desk registers. Both desks provide the
    // merged `create-fx-order` tool, and the bridge advertises one outputSchema for it
    // while validating each call against the answering provider — so declaring the same
    // contract here keeps the advertised schema and this desk's QUOTED result in agreement.
    output: CreateFxOrderResult,
    timeoutMs: 10_000,
    // Same hint rationale as the trader desk: booking an RFQ mutates desk state (not
    // read-only), only ever appends (not destructive), and each call is a new RFQ (not
    // idempotent).
    annotations: { readOnlyHint: false, destructiveHint: false, idempotentHint: false },
    icons: [DESK_ICON],
    intent: 'CreateFxOrder',
    contextType: 'demo.fx.order',
    // The same published result type the trader desk declares, for the same reason the output
    // schema is shared: both desks provide the merged `create-fx-order`, so a caller filtering
    // discovery by result type must not find the two halves of one tool disagreeing about what
    // it returns. The desks differ in *when* they answer (QUOTED now vs. an approval later),
    // never in the TYPE of the answer.
    resultType: CREATE_FX_ORDER_RESULT_TYPE,
    handler: (order, meta) => {
      // `order` is already validated against CreateFxOrderInput (including the pair
      // transform) by the platform before this runs.
      const quotedRate = salesQuote(order.pair, order.side);
      const rfq: Rfq = {
        id: `RFQ-${Date.now().toString(36).toUpperCase()}`,
        time: new Date().toISOString(),
        pair: order.pair,
        side: order.side,
        notional: order.notional,
        quotedRate,
        requestedBy: meta.raisedBy,
      };
      appendRfq(rfq);
      // Validate the result against the shared output contract before returning —
      // the same belt-and-braces app-side check the trader desk does. Both desks
      // register CreateFxOrderResult as this tool's output schema, so the QUOTED
      // result must satisfy the same shape the bridge advertises for the merged tool.
      const output = CreateFxOrderResult.parse({
        orderId: rfq.id,
        status: 'QUOTED',
        rate: quotedRate,
        deskMessage: `Sales desk quoted ${order.side} ${order.notional.toLocaleString()} ${order.pair} @ ${quotedRate} (no approval needed).`,
      });
      // Point the caller at this desk's RFQ log (its own resource, distinct from the
      // trader blotter) so it can subscribe for the booked RFQ without knowing the URI.
      return toolResult(output, {
        resourceLinks: [
          {
            uri: SALES_RFQS_URI,
            name: 'Sales desk RFQ log',
            title: 'Desk 4 RFQs',
            description: `Subscribe to see ${rfq.id} and other sales-desk RFQs stream in.`,
            mimeType: 'application/json',
          },
        ],
      });
    },
  });

  // A resource only this app provides: the RFQ log, streamed while subscribed.
  client.registerResource<Rfq[]>({
    uri: SALES_RFQS_URI,
    name: 'Sales desk RFQ log',
    description: 'RFQs quoted by the sales desk, newest first.',
    icons: [DESK_ICON],
    channelId: 'fx.sales.rfqs',
    snapshot: () => getState().rfqs,
    start: (publish) => {
      update({ quoteSubscribers: 1 });
      let last = getState().rfqs;
      const off = subscribe(() => {
        const rows = getState().rfqs;
        if (rows !== last) {
          last = rows;
          publish(rows);
        }
      });
      return () => {
        update({ quoteSubscribers: 0 });
        off();
      };
    },
  });

  client
    .whenRegistered()
    .then((ack) => update({ registration: ack.accepted ? 'registered' : 'error' }))
    .catch(() => update({ registration: 'error' }));

  return client;
}

/** Cross-app broadcast demo: point every listening app at this instrument. */
export function broadcastInstrument(pair: string): void {
  void bootPlatform().then((client) => {
    client.broadcast({ type: 'demo.fx.instrument', pair });
  });
}
