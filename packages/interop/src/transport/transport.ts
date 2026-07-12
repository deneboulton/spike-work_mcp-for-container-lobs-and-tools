import type { Envelope } from '../protocol/envelope.js';

/**
 * A Transport is a single connection session to the platform message fabric.
 * Transports are deliberately dumb: no reconnection, no queueing, no retries —
 * PlatformBus owns all of that so the policies are identical across transports.
 *
 * Contract:
 * - `connect` establishes one session and resolves when messages can flow.
 * - After `onDown` fires (or `close` is called) the instance is dead; the bus
 *   calls `connect` again to open a new session and re-issues subscriptions.
 */
export interface TransportSession {
  onEnvelope(env: Envelope): void;
  /** The session is unusable. `reason` is for logs only. Fired at most once. */
  onDown(reason: string): void;
}

export interface Transport {
  readonly name: string;
  connect(session: TransportSession): Promise<void>;
  subscribe(topic: string): Promise<void>;
  unsubscribe(topic: string): Promise<void>;
  send(env: Envelope): Promise<void>;
  close(): Promise<void>;
}
