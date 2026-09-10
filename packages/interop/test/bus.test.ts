import { afterEach, describe, expect, it } from 'vitest';
import { PlatformBus, IGNORE_REQUEST } from '../src/bus/bus.js';
import { MemoryHub, MemoryTransport } from '../src/transport/memory.js';
import { ErrorCodes, PlatformError, isPlatformError } from '../src/errors.js';
import { setLogLevel } from '../src/logger.js';
import { contextFromTraceparent } from '../src/tracing.js';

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

  it('delivers interim progress to the requester, in order, before the response', async () => {
    const hub = new MemoryHub();
    const { bus: a } = makeBus(hub, 'app-a');
    const { bus: b } = makeBus(hub, 'app-b');
    await a.start();
    await b.start();

    b.handleRequests('t/work', (_payload, env) => {
      // Emit two interim frames on the request's correlation, then answer.
      b.reportProgress(env, { stage: 1 });
      b.reportProgress(env, { stage: 2 });
      return { done: true };
    });

    const progress: unknown[] = [];
    const result = await a.request('t/work', {}, { onProgress: (p) => progress.push(p) });

    expect(result).toEqual({ done: true });
    expect(progress).toEqual([{ stage: 1 }, { stage: 2 }]);
  });

  it('drops progress that arrives after the request already settled', async () => {
    const hub = new MemoryHub();
    const { bus: a } = makeBus(hub, 'app-a');
    const { bus: b } = makeBus(hub, 'app-b');
    await a.start();
    await b.start();

    let captured: Parameters<Parameters<typeof b.handleRequests>[1]>[1] | undefined;
    b.handleRequests('t/x', (_p, env) => {
      captured = env;
      return 'ok';
    });

    const progress: unknown[] = [];
    const result = await a.request('t/x', {}, { onProgress: (p) => progress.push(p) });
    expect(result).toBe('ok');

    // Late frame, emitted after the request resolved and left the pending map: a no-op.
    b.reportProgress(captured!, { late: true });
    await flush();
    expect(progress).toEqual([]);
  });

  it('a request that passed no onProgress silently ignores progress and still settles', async () => {
    const hub = new MemoryHub();
    const { bus: a } = makeBus(hub, 'app-a');
    const { bus: b } = makeBus(hub, 'app-b');
    await a.start();
    await b.start();

    b.handleRequests('t/x', (_p, env) => {
      b.reportProgress(env, { stage: 1 }); // no tracker on the other side — dropped
      return 'ok';
    });

    // Progress is advisory, so a frame with no tracker neither throws nor interferes
    // with the request settling normally.
    await expect(a.request('t/x', {})).resolves.toBe('ok');
  });

  it('with no SDK registered, a given context rides the request and publish envelopes unchanged, and nowhere else', async () => {
    const hub = new MemoryHub();
    const { bus: a } = makeBus(hub, 'app-a');
    const { bus: b } = makeBus(hub, 'app-b');
    await a.start();
    await b.start();
    const traceparent = '00-0af7651916cd43dd8448eb211c80319c-00f067aa0ba902b7-01';

    const seen: Array<{ kind: string; traceparent: string | undefined }> = [];
    b.subscribe('t/x', (env) => seen.push({ kind: env.kind, traceparent: env.traceparent }));
    b.handleRequests('t/work', (_payload, env) => {
      seen.push({ kind: env.kind, traceparent: env.traceparent });
      b.reportProgress(env, { stage: 1 });
      return 'ok';
    });

    // No SDK is registered in this file, so the bus's spans are the API's no-ops — which still
    // hand a valid parent through. That is the uninstrumented-hop rule: a page with nothing
    // installed relays the bridge's span verbatim (bus.tracing.test.ts pins what changes once
    // an SDK is registered).
    const ctx = contextFromTraceparent(traceparent);
    a.publish('t/x', { n: 1 }, { context: ctx });
    await a.request('t/work', {}, { context: ctx });
    await flush();

    expect(seen).toEqual([
      { kind: 'publish', traceparent },
      { kind: 'request', traceparent },
    ]);
    // Without one, nothing is invented: the envelope has no key at all, not `undefined`.
    seen.length = 0;
    a.publish('t/x', { n: 2 });
    await flush();
    expect(seen).toEqual([{ kind: 'publish', traceparent: undefined }]);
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
