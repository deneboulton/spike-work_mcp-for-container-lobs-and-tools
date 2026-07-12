import type { BlotterRow, OrderDraft } from './contracts.js';

/**
 * Minimal external store (useSyncExternalStore-compatible). The platform layer
 * mutates it from intent/channel handlers; React renders from it.
 */
export interface ActivityEntry {
  id: string;
  ts: string;
  kind: 'intent' | 'resource' | 'tool' | 'bus' | 'app';
  text: string;
}

export interface AppState {
  busState: string;
  transportName: string;
  registration: 'pending' | 'registered' | 'error';
  bridgeSessionId: string | null;
  draft: OrderDraft | null;
  blotter: BlotterRow[];
  activity: ActivityEntry[];
  blotterSubscribers: number;
  watchPair: string;
  /** Whether the get-fx-quote tool is currently registered (ad-hoc dereg demo). */
  pricerOnline: boolean;
}

const MAX_BLOTTER_ROWS = 200;
const MAX_ACTIVITY = 120;

let state: AppState = {
  busState: 'idle',
  transportName: '—',
  registration: 'pending',
  bridgeSessionId: null,
  draft: null,
  blotter: [],
  activity: [],
  blotterSubscribers: 0,
  watchPair: 'EURUSD',
  pricerOnline: true,
};

const listeners = new Set<() => void>();

export function getState(): AppState {
  return state;
}

export function subscribe(listener: () => void): () => void {
  listeners.add(listener);
  return () => listeners.delete(listener);
}

export function update(patch: Partial<AppState>): void {
  state = { ...state, ...patch };
  for (const l of [...listeners]) l();
}

export function pushActivity(kind: ActivityEntry['kind'], text: string): void {
  const entry: ActivityEntry = {
    id: crypto.randomUUID(),
    ts: new Date().toISOString(),
    kind,
    text,
  };
  update({ activity: [entry, ...state.activity].slice(0, MAX_ACTIVITY) });
}

export function appendBlotterRow(row: BlotterRow): void {
  update({ blotter: [row, ...state.blotter].slice(0, MAX_BLOTTER_ROWS) });
}
