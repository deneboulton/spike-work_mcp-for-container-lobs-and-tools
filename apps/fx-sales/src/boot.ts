import { z } from 'zod';
import { connectPlatform, type PlatformClient } from '@platform/platform';
import { createLogger } from '@platform/interop';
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
  update({ busState: 'connecting' });
  const client = await connectPlatform({
    appId: APP_ID,
    appTitle: 'FX Sales — Desk 4',
    busUrl: (import.meta.env['VITE_BUS_URL'] as string | undefined) ?? 'ws://localhost:7346/bus',
    logger: log,
  });

  update({ busState: client.interop.bus.currentState, transportName: client.interop.transportName });
  client.interop.bus.events.on('stateChanged', ({ state }) => update({ busState: state }));

  // UI side of the intent: auto-quote, record the RFQ, answer immediately.
  client.addIntentListener('CreateFxOrder', (context, meta) => {
    const parsed = CreateFxOrderInput.safeParse(context);
    if (!parsed.success) {
      throw new Error(`invalid demo.fx.order context: ${parsed.error.issues[0]?.message}`);
    }
    const order = parsed.data;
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
    return {
      orderId: rfq.id,
      status: 'QUOTED',
      rate: quotedRate,
      deskMessage: `Sales desk quoted ${order.side} ${order.notional.toLocaleString()} ${order.pair} @ ${quotedRate} (no approval needed).`,
    };
  });

  // Same tool NAME as fx-trader — deliberate. The bridge merges providers and
  // exposes targetAppId so the MCP client picks the resolver.
  client.registerIntentTool({
    name: 'create-fx-order',
    title: 'Create FX order (sales desk)',
    description:
      'Request an FX order via the sales desk. The desk auto-quotes and books an RFQ immediately — no trader approval loop.',
    input: CreateFxOrderInput,
    timeoutMs: 10_000,
    intent: 'CreateFxOrder',
    contextType: 'demo.fx.order',
  });

  // A resource only this app provides: the RFQ log, streamed while subscribed.
  client.registerResource<Rfq[]>({
    uri: 'fx://sales/rfqs',
    name: 'Sales desk RFQ log',
    description: 'RFQs quoted by the sales desk, newest first.',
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
