import { stripAttestation, type Envelope } from '../protocol/envelope.js';
import { ErrorCodes, PlatformError } from '../errors.js';
import type { Transport, TransportSession } from './transport.js';

/**
 * In-memory hub + transport. Used by unit tests and available as a no-dependency
 * fallback; several MemoryTransports attached to one MemoryHub see each other's
 * messages exactly like separate apps on the real bus.
 */
export class MemoryHub {
  private readonly members = new Set<MemoryTransportInternal>();

  attach(member: MemoryTransportInternal): void {
    this.members.add(member);
  }

  detach(member: MemoryTransportInternal): void {
    this.members.delete(member);
  }

  route(env: Envelope, from: MemoryTransportInternal): void {
    for (const member of [...this.members]) {
      if (member === from) continue;
      member.deliver(env);
    }
  }
}

interface MemoryTransportInternal {
  deliver(env: Envelope): void;
}

export class MemoryTransport implements Transport, MemoryTransportInternal {
  readonly name = 'memory';
  private session: TransportSession | undefined;
  private readonly topics = new Set<string>();
  private connected = false;
  /** Test hook: when true, connect() rejects (simulates fabric outage). */
  failConnects = false;

  constructor(private readonly hub: MemoryHub) {}

  connect(session: TransportSession): Promise<void> {
    if (this.failConnects) {
      return Promise.reject(
        new PlatformError(ErrorCodes.Disconnected, 'memory hub unavailable', { retryable: true }),
      );
    }
    this.session = session;
    this.connected = true;
    this.hub.attach(this);
    return Promise.resolve();
  }

  subscribe(topic: string): Promise<void> {
    this.assertConnected();
    this.topics.add(topic);
    return Promise.resolve();
  }

  unsubscribe(topic: string): Promise<void> {
    this.topics.delete(topic);
    return Promise.resolve();
  }

  send(env: Envelope): Promise<void> {
    this.assertConnected();
    // Strip attestation here for the same reason the real transports do — and additionally
    // because this hub hands the SAME object to every member, so an attestation left on it
    // would be observed by peers as if the hub had stamped it.
    const wire = stripAttestation(env);
    // Deliver async to mimic real transports (no re-entrant handler surprises).
    queueMicrotask(() => this.hub.route(wire, this));
    return Promise.resolve();
  }

  close(): Promise<void> {
    this.connected = false;
    this.hub.detach(this);
    return Promise.resolve();
  }

  /** Test hook: simulate the connection dropping out from under the bus. */
  simulateDrop(reason = 'simulated drop'): void {
    if (!this.connected) return;
    this.connected = false;
    this.hub.detach(this);
    this.session?.onDown(reason);
  }

  deliver(env: Envelope): void {
    if (!this.connected || !this.session) return;
    if (!this.topics.has(env.topic)) return;
    this.session.onEnvelope(env);
  }

  private assertConnected(): void {
    if (!this.connected) {
      throw new PlatformError(ErrorCodes.Disconnected, 'memory transport is not connected', { retryable: true });
    }
  }
}
