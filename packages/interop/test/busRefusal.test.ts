import { describe, expect, it } from 'vitest';
import { PlatformBus } from '../src/bus/bus.js';
import { ErrorCodes, PlatformError } from '../src/errors.js';
import { setLogLevel } from '../src/logger.js';
import type { Envelope } from '../src/protocol/envelope.js';
import type { Transport, TransportSession } from '../src/transport/transport.js';

setLogLevel('error');

/**
 * A transport whose fabric refuses some topics, the way the container's bus hub refuses a
 * subscribe or send its policy forbids. The bus must treat that as a permanent answer about one
 * topic, not as a fabric fault: never fail the session over it, never queue a refused publish for
 * a retry that can only be refused again.
 */
class RefusingTransport implements Transport {
  readonly name = 'refusing';
  readonly sent: Envelope[] = [];
  readonly subscribed: string[] = [];
  connects = 0;

  constructor(private readonly refused: ReadonlySet<string>) {}

  connect(_session: TransportSession): Promise<void> {
    this.connects++;
    return Promise.resolve();
  }

  subscribe(topic: string): Promise<void> {
    if (this.refused.has(topic)) {
      return Promise.reject(new PlatformError(ErrorCodes.Unauthorized, `subscribe to ${topic} refused`));
    }
    this.subscribed.push(topic);
    return Promise.resolve();
  }

  unsubscribe(): Promise<void> {
    return Promise.resolve();
  }

  send(env: Envelope): Promise<void> {
    if (this.refused.has(env.topic)) {
      return Promise.reject(new PlatformError(ErrorCodes.Unauthorized, `send to ${env.topic} refused`));
    }
    this.sent.push(env);
    return Promise.resolve();
  }

  close(): Promise<void> {
    return Promise.resolve();
  }
}

const tick = (): Promise<void> => new Promise((r) => setTimeout(r, 0));

/** Fails some topics with an arbitrary error (not a refusal), and counts connects. */
class FailingTransport extends RefusingTransport {
  constructor(
    refused: ReadonlySet<string>,
    private readonly failing: ReadonlyMap<string, PlatformError>,
  ) {
    super(refused);
  }
  override subscribe(topic: string): Promise<void> {
    const err = this.failing.get(topic);
    return err ? Promise.reject(err) : super.subscribe(topic);
  }
  override send(env: Envelope): Promise<void> {
    const err = this.failing.get(env.topic);
    return err ? Promise.reject(err) : super.send(env);
  }
}

describe('the bus under a fabric that fails a topic for another reason', () => {
  it('a non-inbox subscribe that gets a FINAL answer (INTERNAL) is reported and skipped at session open', async () => {
    const transport = new FailingTransport(
      new Set(),
      new Map([['platform/control', new PlatformError(ErrorCodes.Internal, 'hub fault', { retryable: false })]]),
    );
    const bus = new PlatformBus({ appId: 'fx-trader', transport });
    const refusals: string[] = [];
    bus.events.on('subscribeRefused', (r) => refusals.push(`${r.topic} ${r.error.code}`));
    bus.subscribe('platform/control', () => undefined);
    await bus.start();
    expect(bus.currentState).toBe('connected');
    expect(transport.connects).toBe(1);
    expect(refusals).toEqual(['platform/control INTERNAL']);
    await bus.close();
  });

  it('a RETRYABLE subscribe failure at session open fails the open: the fabric is failing, not answering', async () => {
    let failures = 1;
    const transport = new RefusingTransport(new Set());
    const inner = transport.subscribe.bind(transport);
    transport.subscribe = (topic: string) => {
      if (topic === 'platform/control' && failures-- > 0) {
        return Promise.reject(new PlatformError(ErrorCodes.Disconnected, 'hub gone', { retryable: true }));
      }
      return inner(topic);
    };
    const bus = new PlatformBus({ appId: 'fx-trader', transport, reconnectBaseMs: 1, reconnectCapMs: 2 });
    const refusals: string[] = [];
    bus.events.on('subscribeRefused', (r) => refusals.push(r.topic));
    bus.subscribe('platform/control', () => undefined);
    await bus.start();
    expect(transport.connects).toBe(2);
    expect(refusals).toEqual([]);
    await bus.close();
  });

  it('a session that goes down while opening is not declared connected', async () => {
    let first = true;
    const states: string[] = [];
    const transport = new RefusingTransport(new Set());
    let session: TransportSession | undefined;
    const innerConnect = transport.connect.bind(transport);
    transport.connect = (s: TransportSession) => {
      session = s;
      return innerConnect(s);
    };
    const inner = transport.subscribe.bind(transport);
    transport.subscribe = (topic: string) => {
      if (first && topic === 'platform/control') {
        first = false;
        session!.onDown('hub died mid-open'); // the subscribe itself still "succeeds"
      }
      return inner(topic);
    };
    const bus = new PlatformBus({ appId: 'fx-trader', transport, reconnectBaseMs: 1, reconnectCapMs: 2 });
    bus.events.on('stateChanged', ({ state }) => states.push(state));
    const connectedEvents: boolean[] = [];
    bus.events.on('connected', ({ reconnected }) => connectedEvents.push(reconnected));
    bus.subscribe('platform/control', () => undefined);
    await bus.start();
    await tick();
    expect(transport.connects).toBe(2);
    // Connected exactly once, by the second session — never over the dead first one.
    expect(connectedEvents).toEqual([false]);
    expect(states.filter((s) => s === 'connected')).toHaveLength(1);
    await bus.close();
  });

  it('a subscribe that never settles at session open is bounded: the open fails and the loop tries again', async () => {
    let hang = true;
    const transport = new RefusingTransport(new Set());
    const inner = transport.subscribe.bind(transport);
    transport.subscribe = (topic: string) => {
      if (topic === 'platform/control' && hang) {
        hang = false;
        return new Promise<void>(() => undefined); // the provider died; the dispatch never settles
      }
      return inner(topic);
    };
    const bus = new PlatformBus({ appId: 'fx-trader', transport, reconnectBaseMs: 1, reconnectCapMs: 2, sessionOpenStepTimeoutMs: 30 });
    bus.subscribe('platform/control', () => undefined);
    await bus.start();
    expect(transport.connects).toBe(2);
    expect(bus.currentState).toBe('connected');
    await bus.close();
  });

  it('two down signals for one session start one reconnect loop, not two', async () => {
    const transport = new RefusingTransport(new Set());
    let session: TransportSession | undefined;
    const innerConnect = transport.connect.bind(transport);
    transport.connect = (s: TransportSession) => {
      session = s;
      return innerConnect(s);
    };
    const bus = new PlatformBus({ appId: 'fx-trader', transport, reconnectBaseMs: 1, reconnectCapMs: 2 });
    await bus.start();
    const down = session!;
    down.onDown('first');
    down.onDown('second');
    await new Promise((r) => setTimeout(r, 30));
    expect(transport.connects).toBe(2);
    expect(bus.currentState).toBe('connected');
    await bus.close();
  });

  it('a failed reply inbox fails the session open, so the connect loop tries again', async () => {
    let first = true;
    const transport = new RefusingTransport(new Set());
    const inner = transport.subscribe.bind(transport);
    transport.subscribe = (topic: string) => {
      if (first && topic.startsWith('platform/replies/')) {
        first = false;
        return Promise.reject(new PlatformError(ErrorCodes.Unauthorized, 'inbox held'));
      }
      return inner(topic);
    };
    const bus = new PlatformBus({ appId: 'fx-trader', transport, reconnectBaseMs: 1, reconnectCapMs: 2 });
    await bus.start();
    expect(transport.connects).toBe(2);
    await bus.close();
  });

  it('an INTERNAL from the fabric is not re-queued: the publish is dropped and the request fails as INTERNAL', async () => {
    const internal = new PlatformError(ErrorCodes.Internal, 'hub fault', { retryable: false });
    const transport = new FailingTransport(new Set(), new Map([['platform/kernel/bridge', internal]]));
    const bus = new PlatformBus({ appId: 'fx-trader', transport });
    await bus.start();
    const refused: string[] = [];
    bus.events.on('sendRefused', (r) => refused.push(r.error.code));
    bus.publish('platform/kernel/bridge', {});
    await tick();
    expect(refused).toEqual(['INTERNAL']);
    expect((bus as unknown as { outboundQueue: Envelope[] }).outboundQueue).toHaveLength(0);
    await expect(bus.request('platform/kernel/bridge', {})).rejects.toMatchObject({ code: 'INTERNAL' });
    await bus.close();
  });
});

describe('the bus under a fabric that refuses topics', () => {
  it('a refused live subscribe is reported as subscribeRefused, with the UNAUTHORIZED error', async () => {
    const transport = new RefusingTransport(new Set(['platform/kernel/ingress']));
    const bus = new PlatformBus({ appId: 'fx-trader', transport });
    await bus.start();
    const refusals: Array<{ topic: string; error: PlatformError }> = [];
    bus.events.on('subscribeRefused', (r) => refusals.push(r));

    bus.subscribe('platform/kernel/ingress', () => undefined);
    await tick();

    expect(refusals).toHaveLength(1);
    expect(refusals[0]!.topic).toBe('platform/kernel/ingress');
    expect(refusals[0]!.error.code).toBe('UNAUTHORIZED');
    await bus.close();
  });

  it('a refused topic does not fail the session open, so a reconnect does not loop on it', async () => {
    const transport = new RefusingTransport(new Set(['platform/kernel/ingress']));
    const bus = new PlatformBus({ appId: 'fx-trader', transport });
    const refusals: string[] = [];
    bus.events.on('subscribeRefused', (r) => refusals.push(r.topic));
    // Registered before start: the session open subscribes it and is refused.
    bus.subscribe('platform/kernel/ingress', () => undefined);
    bus.subscribe('platform/control', () => undefined);

    await bus.start();

    expect(bus.currentState).toBe('connected');
    expect(transport.connects).toBe(1);
    expect(transport.subscribed).toContain('platform/control');
    expect(refusals).toEqual(['platform/kernel/ingress']);
    await bus.close();
  });

  it('a refused request rejects with UNAUTHORIZED', async () => {
    const transport = new RefusingTransport(new Set(['platform/kernel/ingress']));
    const bus = new PlatformBus({ appId: 'fx-trader', transport });
    await bus.start();
    await expect(bus.request('platform/kernel/ingress', {})).rejects.toMatchObject({ code: 'UNAUTHORIZED' });
    await bus.close();
  });

  it('a refused publish is dropped, not queued for a retry that can only be refused again', async () => {
    const transport = new RefusingTransport(new Set(['platform/kernel/bridge']));
    const bus = new PlatformBus({ appId: 'fx-trader', transport });
    await bus.start();
    const refusals: string[] = [];
    bus.events.on('sendRefused', (r) => refusals.push(r.topic));

    bus.publish('platform/kernel/bridge', { type: 'x' });
    await tick();

    expect(refusals).toEqual(['platform/kernel/bridge']);
    // The queue a reconnect flushes: a refused publish left in it would be refused again forever.
    expect((bus as unknown as { outboundQueue: Envelope[] }).outboundQueue).toHaveLength(0);
    await bus.close();
  });
});
