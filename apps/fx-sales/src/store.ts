/** Minimal external store for the sales desk (same pattern as fx-trader, smaller). */
export interface Rfq {
  id: string;
  time: string;
  pair: string;
  side: 'BUY' | 'SELL';
  notional: number;
  quotedRate: number;
  requestedBy: string;
}

export interface SalesState {
  busState: string;
  transportName: string;
  registration: 'pending' | 'registered' | 'error';
  rfqs: Rfq[];
  quoteSubscribers: number;
}

let state: SalesState = {
  busState: 'idle',
  transportName: '—',
  registration: 'pending',
  rfqs: [],
  quoteSubscribers: 0,
};

const listeners = new Set<() => void>();

export const getState = (): SalesState => state;

export function subscribe(listener: () => void): () => void {
  listeners.add(listener);
  return () => listeners.delete(listener);
}

export function update(patch: Partial<SalesState>): void {
  state = { ...state, ...patch };
  for (const l of [...listeners]) l();
}

export function appendRfq(rfq: Rfq): void {
  update({ rfqs: [rfq, ...state.rfqs].slice(0, 100) });
}
