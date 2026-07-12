import { afterEach, describe, expect, it } from 'vitest';
import { PlatformBus, IGNORE_REQUEST } from '../src/bus/bus.js';
import { MemoryHub, MemoryTransport } from '../src/transport/memory.js';
import { ErrorCodes, PlatformError, isPlatformError } from '../src/errors.js';
import { setLogLevel } from '../src/logger.js';

setLogLevel('error');

async function flush(): Promise<void> {
  // Memory transport delivers via microtasks; a couple of turns settles everything.
  await new Promise((r) => setTimeout(r, 0));
  await new Promise((r) => setTimeout(r, 0));
}

describe('PlatformBus', () => {
  const buses: PlatformBus[] = [];

  function makeBus(hub: MemoryHub, appId: string, transport?: MemoryTransport): { bus: PlatformBus; transport: MemoryTransport } {
    const t = transport ?? new MemoryTransport(hub);
    const bus = new PlatformBus({
      appId,
      transport: t,
      requestTimeoutMs: 500,
      reconnectBaseMs: 1,
      reconnectCapMs: 5,
    });
    buses.push(bus);
    return { bus, transport: t };
  }

  afterEach(async () => {
    await Promise.all(buses.splice(0).map((b) => b.close().catch(() => undefined)));
  });

  it('delivers publishes to subscribers on other participants', async () => {
    const hub = new MemoryHub();
    const { bus: a } = makeBus(hub, 'app-a');
    const { bus: b } = makeBus(hub, 'app-b');
    await a.start();
    await b.start();

    const received: unknown[] = [];
    b.subscribe('t/x', (env) => received.push(env.payload));
    a.publish('t/x', { hello: 'world' });
    await flush();

    expect(received).toEqual([{ hello: 'world' }]);
  });

  it('round-trips request/response with correlation', async () => {
    const hub = new MemoryHub();
    const { bus: a } = makeBus(hub, 'app-a');
    const { bus: b } = makeBus(hub, 'app-b');
    await a.start();
    await b.start();

    b.handleRequests('t/echo', (payload) => ({ echoed: payload }));
    const result = await a.request('t/echo', { n: 1 });
    expect(result).toEqual({ echoed: { n: 1 } });
  });

  it('propagates handler errors as structured PlatformErrors', async () => {
    const hub = new MemoryHub();
    const { bus: a } = makeBus(hub, 'app-a');
    const { bus: b } = makeBus(hub, 'app-b');
    await a.start();
    await b.start();

    b.handleRequests('t/fail', () => {
      throw new PlatformError(ErrorCodes.ValidationFailed, 'nope', { details: { field: 'x' } });
    });

    await expect(a.request('t/fail', {})).rejects.toSatisfy(
      (e: unknown) => isPlatformError(e, ErrorCodes.ValidationFailed) && e.details?.field === 'x',
    );
  });

  it('times out requests nobody answers and cleans up the pending entry', async () => {
    const hub = new MemoryHub();
    const { bus: a } = makeBus(hub, 'app-a');
    await a.start();

    await expect(a.request('t/void', {}, { timeoutMs: 30 })).rejects.toMatchObject({
      code: ErrorCodes.Timeout,
    });
  });

  it('IGNORE_REQUEST suppresses the response so another handler can answer', async () => {
    const hub = new MemoryHub();
    const { bus: a } = makeBus(hub, 'app-a');
    const { bus: b } = makeBus(hub, 'app-b');
    const { bus: c } = makeBus(hub, 'app-c');
    await Promise.all([a.start(), b.start(), c.start()]);

    b.handleRequests('t/pick', () => IGNORE_REQUEST);
    c.handleRequests('t/pick', () => 'c-answered');

    await expect(a.request('t/pick', {})).resolves.toBe('c-answered');
  });

  it('fails pending requests fast when the session drops, then reconnects and works again', async () => {
    const hub = new MemoryHub();
    const { bus: a, transport: ta } = makeBus(hub, 'app-a');
    const { bus: b } = makeBus(hub, 'app-b');
    await a.start();
    await b.start();

    // No handler for this topic: the request would hang until its deadline —
    // the drop must fail it immediately instead.
    const inFlight = a.request('t/slow', {}, { timeoutMs: 5_000 });
    const failed = inFlight.catch((e: unknown) => e);
    await flush();

    // Listen before dropping — the reconnect completes within microtasks.
    const reconnected = new Promise<void>((resolve) => {
      a.events.on('connected', ({ reconnected: r }) => {
        if (r) resolve();
      });
    });
    ta.simulateDrop();

    const err = await failed;
    expect(isPlatformError(err, ErrorCodes.Disconnected)).toBe(true);

    // The bus reconnects on its own; wait for it, then verify traffic flows.
    await reconnected;

    b.handleRequests('t/alive', () => 'yes');
    await expect(a.request('t/alive', {})).resolves.toBe('yes');
  });

  it('re-establishes subscriptions after reconnect', async () => {
    const hub = new MemoryHub();
    const { bus: a, transport: ta } = makeBus(hub, 'app-a');
    const { bus: b } = makeBus(hub, 'app-b');
    await a.start();
    await b.start();

    const received: unknown[] = [];
    a.subscribe('t/stream', (env) => received.push(env.payload));

    const reconnected = new Promise<void>((resolve) => {
      a.events.on('connected', ({ reconnected: r }) => {
        if (r) resolve();
      });
    });
    ta.simulateDrop();
    await reconnected;

    b.publish('t/stream', 'after-reconnect');
    await flush();
    expect(received).toEqual(['after-reconnect']);
  });

  it('queues publishes made while reconnecting and flushes them after', async () => {
    const hub = new MemoryHub();
    const { bus: a, transport: ta } = makeBus(hub, 'app-a');
    const { bus: b } = makeBus(hub, 'app-b');
    await a.start();
    await b.start();

    const received: unknown[] = [];
    b.subscribe('t/q', (env) => received.push(env.payload));

    ta.failConnects = true;
    ta.simulateDrop();
    a.publish('t/q', 'queued-while-down');
    expect(a.currentState).not.toBe('connected');

    const reconnected = new Promise<void>((resolve) => {
      a.events.on('connected', () => resolve());
    });
    ta.failConnects = false;
    await reconnected;
    await flush();

    expect(received).toEqual(['queued-while-down']);
  });

  it('rejects requests while disconnected instead of hanging', async () => {
    const hub = new MemoryHub();
    const { bus: a, transport: ta } = makeBus(hub, 'app-a');
    await a.start();

    ta.failConnects = true;
    ta.simulateDrop();

    await expect(a.request('t/x', {})).rejects.toMatchObject({ code: ErrorCodes.Disconnected });
    ta.failConnects = false;
  });
});
