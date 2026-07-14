/**
 * Minimal external store for the Capability Gallery (same useSyncExternalStore
 * pattern as the desks, smaller). The rung modules mutate it from their handlers;
 * React renders from it. It holds only the bits a rung needs to make visible: the
 * status banner (rung 2), the tick counter + subscriber count (rung 5), the pending
 * confirmation (rung 8), the sampling output (rung 9), and a shared activity feed.
 */
export interface ActivityEntry {
  id: string;
  ts: string;
  kind: 'intent' | 'resource' | 'tool' | 'bus' | 'app';
  text: string;
}

export type BannerTone = 'info' | 'ok' | 'warn';

/** A confirmation awaiting a human's Approve/Deny click (rung 8, deferredResult). */
export interface PendingConfirmation {
  deferralId: string;
  action: string;
}

export interface SamplingState {
  pending: boolean;
  text?: string;
  error?: string;
}

export interface GalleryState {
  busState: string;
  transportName: string;
  registration: 'pending' | 'registered' | 'error';
  banner: { text: string; tone: BannerTone } | null;
  tick: number;
  tickSubscribers: number;
  pending: PendingConfirmation | null;
  sampling: SamplingState;
  activity: ActivityEntry[];
}

const MAX_ACTIVITY = 100;

let state: GalleryState = {
  busState: 'idle',
  transportName: '—',
  registration: 'pending',
  banner: null,
  tick: 0,
  tickSubscribers: 0,
  pending: null,
  sampling: { pending: false },
  activity: [],
};

const listeners = new Set<() => void>();

export const getState = (): GalleryState => state;

export function subscribe(listener: () => void): () => void {
  listeners.add(listener);
  return () => listeners.delete(listener);
}

export function update(patch: Partial<GalleryState>): void {
  state = { ...state, ...patch };
  for (const l of [...listeners]) l();
}

export function pushActivity(kind: ActivityEntry['kind'], text: string): void {
  const entry: ActivityEntry = { id: crypto.randomUUID(), ts: new Date().toISOString(), kind, text };
  update({ activity: [entry, ...state.activity].slice(0, MAX_ACTIVITY) });
}
