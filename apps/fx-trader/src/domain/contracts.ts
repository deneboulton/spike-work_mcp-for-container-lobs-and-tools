import { z } from 'zod';

/** Context type carried by the CreateFxOrder intent. */
export const FX_ORDER_CONTEXT_TYPE = 'demo.fx.order';
export const CREATE_FX_ORDER_INTENT = 'CreateFxOrder';
export const INSTRUMENT_CONTEXT_TYPE = 'demo.fx.instrument';

export const BLOTTER_CHANNEL = 'fx.blotter';
export const BLOTTER_URI = 'fx://blotter';

export const CurrencyPair = z
  .string()
  .regex(/^[A-Z]{3}\/?[A-Z]{3}$/, 'currency pair like EURUSD or EUR/USD')
  .transform((s) => s.replace('/', ''));

export const CreateFxOrderInput = z.object({
  pair: CurrencyPair.describe('Currency pair, e.g. EURUSD'),
  side: z.enum(['BUY', 'SELL']).describe('Direction of the base currency'),
  notional: z
    .number()
    .positive()
    .max(500_000_000)
    .describe('Notional amount in the base currency'),
  orderType: z.enum(['MARKET', 'LIMIT']).default('MARKET').describe('Order type'),
  limitRate: z.number().positive().optional().describe('Limit rate (required for LIMIT orders)'),
  account: z.string().max(64).default('DEMO-DESK-7').describe('Booking account'),
  note: z.string().max(280).optional().describe('Free-text note shown to the trader'),
});
export type CreateFxOrderArgs = z.infer<typeof CreateFxOrderInput>;

export const CreateFxOrderOutput = z.object({
  orderId: z.string(),
  status: z.enum(['PENDING_APPROVAL']),
  deskMessage: z.string(),
});
export type CreateFxOrderResult = z.infer<typeof CreateFxOrderOutput>;

export const GetQuoteInput = z.object({
  pair: CurrencyPair.describe('Currency pair, e.g. GBPUSD'),
});

export const GetQuoteOutput = z.object({
  pair: z.string(),
  bid: z.number(),
  ask: z.number(),
  mid: z.number(),
  asOf: z.string(),
});

export interface BlotterRow {
  id: string;
  time: string; // ISO
  pair: string;
  side: 'BUY' | 'SELL';
  notional: number;
  rate: number;
  status: 'FILLED' | 'REJECTED';
  source: 'AGENT' | 'MANUAL' | 'SIM';
  account: string;
}

export interface OrderDraft extends CreateFxOrderArgs {
  orderId: string;
  receivedAt: string; // ISO
  source: 'AGENT' | 'MANUAL';
  raisedBy?: string;
}
