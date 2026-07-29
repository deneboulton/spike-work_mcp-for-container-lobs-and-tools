import { RemoteIntentMessageTypes, type Fdc3Context, type RemoteRaiseIntent } from '@platform/interop';
import { afterEach, describe, expect, it } from 'vitest';
import { createKernelInteropOverride } from '../src/interopBroker.js';
import { KernelRegistry } from '../src/registry.js';

/**
 * The container app as the asker (Stage 5 batch 3c): the kernel's interop broker merging the
 * bridge's fan-out into the container's own answer, and routing a raise at another Desktop
 * Agent out through the bridge instead of at a local window.
 *
 * The bridge is a stub here — what these tests own is the KERNEL's half: what gets merged, what
 * counts as remote, and what happens when the link is down. The bridge's half (who gets asked,
 * how the answer is collated, which raises are refused) is covered in C# by RemoteIntentTests.
 */

/** Minimal stand-in for the runtime's InteropBroker base class. */
class FakeInteropBroker {
  readonly targets: Array<Record<string, unknown>> = [];
  /** The intents as targeted — the proxy leg cares about the context, not just the identity. */
  readonly targeted: Array<{ intent: any; target: Record<string, unknown> }> = [];
  async setIntentTarget(intent: unknown, target: Record<string, unknown>): Promise<void> {
    this.targets.push(target);
    this.targeted.push({ intent, target });
  }
}

const remoteApp = (appId: string, agent: string) => ({ appId, instanceId: 'i-1', desktopAgent: agent });

describe('kernel broker: FDC3 discovery merges the container and the bridge', () => {
  it('answers findIntent with container apps AND the peers the bridge found', async () => {
    const factory = createKernelInteropOverride({
      localAppsForIntent: (intent) =>
        intent === 'ViewChart' ? [{ appId: 'fx-trader', instanceId: 'local-1', desktopAgent: 'openfin-container' }] : [],
      findRemoteIntent: async (request) => {
        expect(request.type).toBe(RemoteIntentMessageTypes.findIntent);
        expect(request.context?.type).toBe('fdc3.instrument');
        return {
          appIntent: { intent: { name: request.intent }, apps: [remoteApp('blotter', 'zenith')] },
          sources: [{ desktopAgent: 'zenith' }],
        };
      },
    });
    const broker = await factory(FakeInteropBroker);

    const answer = await broker.handleInfoForIntent(
      { name: 'ViewChart', context: { type: 'fdc3.instrument' } },
      { uuid: 'fx-trader', name: 'fx-trader' },
    );

    // One desktop, not two halves — and the remote candidate carries the `desktopAgent` that
    // makes it addressable by a follow-up raise.
    expect(answer.apps.map((a: { appId: string }) => a.appId)).toEqual(['fx-trader', 'blotter']);
    expect(answer.apps[1].desktopAgent).toBe('zenith');
  });

  it('passes the caller`s resultType to BOTH halves of the merge', async () => {
    // The spec's filter is a MUST and it applies to the whole answer, so the container's own
    // half must narrow on the same argument the fan-out carries. Passing it to only one half
    // would make a container app's result-typed findIntent return candidates the identical
    // query from an external agent had already excluded.
    const asked: Array<string | undefined> = [];
    const factory = createKernelInteropOverride({
      localAppsForIntent: (intent, _contextType, resultType) => {
        asked.push(resultType);
        return resultType === 'fdc3.chart' ? [{ appId: 'fx-trader', instanceId: 'local-1' }] : [];
      },
      findRemoteIntent: async (request) => {
        expect(request.resultType).toBe('fdc3.chart');
        return { appIntent: { intent: { name: request.intent }, apps: [remoteApp('blotter', 'zenith')] } };
      },
    });
    const broker = await factory(FakeInteropBroker);

    const answer = await broker.handleInfoForIntent(
      { name: 'ViewChart', context: { type: 'fdc3.instrument' }, resultType: 'fdc3.chart' },
      { uuid: 'fx-trader', name: 'fx-trader' },
    );

    expect(asked).toEqual(['fdc3.chart']);
    expect(answer.apps.map((a: { appId: string }) => a.appId)).toEqual(['fx-trader', 'blotter']);
  });

  it('still answers with container apps when the bridge link is down', async () => {
    const activity: string[] = [];
    const factory = createKernelInteropOverride({
      onActivity: (text) => activity.push(text),
      localAppsForIntent: () => [{ appId: 'fx-trader', instanceId: 'local-1' }],
      findRemoteIntent: async () => {
        throw new Error('bus timeout');
      },
    });
    const broker = await factory(FakeInteropBroker);

    // Narrowing discovery is never worth failing the call over: a bridge that is down costs the
    // caller the remote half, not the answer.
    const answer = await broker.handleInfoForIntent({ name: 'ViewChart' }, {});
    expect(answer.apps).toHaveLength(1);
    expect(activity.some((t) => t.includes('remote fan-out unavailable'))).toBe(true);
  });

  it('narrates a peer that did not answer, because findIntent has nowhere to put it', async () => {
    const activity: string[] = [];
    const factory = createKernelInteropOverride({
      onActivity: (text) => activity.push(text),
      findRemoteIntent: async (request) => ({
        appIntent: { intent: { name: request.intent }, apps: [] },
        errorSources: [{ desktopAgent: 'zenith' }],
        errorDetails: ['ResponseToBridgeTimedOut'],
      }),
    });
    const broker = await factory(FakeInteropBroker);

    await broker.handleInfoForIntent({ name: 'ViewChart' }, {});
    expect(activity.some((t) => t.includes('zenith') && t.includes('did not answer'))).toBe(true);
  });

  it('merges findIntentsByContext by intent name, container and peers together', async () => {
    const factory = createKernelInteropOverride({
      localIntentsForContext: () => [
        { intent: { name: 'ViewChart' }, apps: [{ appId: 'fx-trader', instanceId: 'local-1' }] },
        { intent: { name: 'CreateFxOrder' }, apps: [{ appId: 'fx-trader', instanceId: 'local-1' }] },
      ],
      findRemoteIntentsByContext: async () => ({
        appIntents: [{ intent: { name: 'ViewChart' }, apps: [remoteApp('blotter', 'zenith')] }],
      }),
    });
    const broker = await factory(FakeInteropBroker);

    const answer = await broker.handleInfoForIntentsByContext({ type: 'fdc3.instrument' }, {});
    expect(answer.map((a: { intent: { name: string } }) => a.intent.name)).toEqual(['CreateFxOrder', 'ViewChart']);
    // The one intent both sides offer comes back ONCE, with both candidates.
    expect(answer[1].apps.map((a: { appId: string }) => a.appId)).toEqual(['fx-trader', 'blotter']);
  });
});

describe('kernel broker: raising at another Desktop Agent', () => {
  it('routes a raise whose target names another agent out through the bridge', async () => {
    let sent: RemoteRaiseIntent | undefined;
    const factory = createKernelInteropOverride({
      raiseRemoteIntent: async (request) => {
        sent = request;
        return {
          resolution: { intent: 'ViewChart', source: remoteApp('blotter', 'zenith') },
          result: { context: { type: 'fdc3.chart', status: 'shown' } },
          source: { desktopAgent: 'zenith' },
        };
      },
    });
    const broker = await factory(FakeInteropBroker);

    const result: any = await broker.handleFiredIntent(
      {
        name: 'ViewChart',
        context: { type: 'fdc3.instrument', id: { ticker: 'AAPL' } },
        metadata: { target: { appId: 'blotter', desktopAgent: 'zenith' } },
      },
      { uuid: 'interop-router', name: 'fx-trader' },
    );

    // Off-container there is no proxy to target, and the raise still answers — the degradation
    // the broker keeps for the dev browser and for these headless tests.
    expect(broker.targets).toHaveLength(0);
    expect(sent?.app).toEqual({ appId: 'blotter', desktopAgent: 'zenith' });
    // The raiser is attributed from the identity the runtime stamped — `name`, because a
    // launch-on-intent desk is a child window of the router and carries its appId there.
    expect(sent?.source).toEqual({ appId: 'fx-trader' });
    // The resolution names the remote instance and nothing else: the result is not smuggled onto
    // it, because FDC3 says to look on `getResult()`.
    expect(result.source).toEqual(remoteApp('blotter', 'zenith'));
    expect(result.intent).toBe('ViewChart');
    expect(result.result).toBeUndefined();
  });

  it('treats the container’s own agent name as local', async () => {
    let remoteCalled = false;
    const factory = createKernelInteropOverride({
      raiseRemoteIntent: async () => {
        remoteCalled = true;
        return {};
      },
    });
    const broker = await factory(FakeInteropBroker);

    await broker.handleFiredIntent(
      { name: 'ViewChart', metadata: { target: { appId: 'fx-trader', desktopAgent: 'openfin-container' } } },
      {},
    );
    expect(remoteCalled).toBe(false);
    expect(broker.targets).toContainEqual({ uuid: 'fx-trader', name: 'fx-trader' });
  });

  it('rejects with the FDC3 error literal when the remote raise fails', async () => {
    const factory = createKernelInteropOverride({
      raiseRemoteIntent: async () => ({
        error: 'IntentHandlerRejected',
        errorDetail: 'the handler threw',
        errorPhase: 'result' as const,
      }),
    });
    const broker = await factory(FakeInteropBroker);

    // The ordinary rejection contract of fdc3.raiseIntent, preserved across a hop the app
    // never sees.
    await expect(
      broker.handleFiredIntent({ name: 'ViewChart', metadata: { target: { appId: 'blotter', desktopAgent: 'zenith' } } }, {}),
    ).rejects.toThrow('IntentHandlerRejected');
  });

  it('fails fast when a remote target names no app, and when there is no bridge link', async () => {
    const withLink = await createKernelInteropOverride({ raiseRemoteIntent: async () => ({}) })(FakeInteropBroker);
    // The bridge never resolves ambiguity (a bridged raiseIntentRequest MUST carry `app`), so an
    // agent-targeted raise with no appId is a caller error, exactly as it is on the socket.
    await expect(
      withLink.handleFiredIntent({ name: 'ViewChart', metadata: { target: { desktopAgent: 'zenith' } } }, {}),
    ).rejects.toThrow(/must name an appId/);

    const noLink = await createKernelInteropOverride({})(FakeInteropBroker);
    await expect(
      noLink.handleFiredIntent({ name: 'ViewChart', metadata: { target: { appId: 'blotter', desktopAgent: 'zenith' } } }, {}),
    ).rejects.toThrow(/no bridge link/);
  });
});

/**
 * The proxy leg (Stage 5 batch 3d). Under OpenFin the runtime settles a raiser's `getResult()`
 * from what a LOCAL intent listener returns, so a raise that leaves the container has nothing to
 * settle it. The kernel fronts the remote app with a listener of its own; these tests own the two
 * things that can go wrong with that — the wrong result reaching a raise, and a listener leaking
 * per raise.
 *
 * The container is faked at `globalThis.fin`, which is the same seam `attachNativeFdc3` probes, so
 * the real attach/probe path runs rather than a stubbed one.
 */
const KERNEL_IDENTITY = { uuid: 'platform-kernel', name: 'platform-kernel' };

interface FakeContainer {
  /** The proxy handlers the kernel registered, by intent name. */
  handlers: Map<string, (context: Record<string, unknown>) => unknown>;
  /** Every `addIntentListener` call, so a per-raise leak would show up as duplicates. */
  registrations: string[];
  /** How many interop clients the kernel has connected — one per attach ATTEMPT. */
  connects: number;
}

/**
 * @param handleReadyAfter how many connects answer with NO FDC3 handle before one succeeds. The
 * default (0) is a runtime that is ready immediately; a non-zero value reproduces the
 * still-initialising runtime, which `attachNativeFdc3` reports as a quiet `undefined` rather than
 * an exception.
 */
function installFakeContainer({ handleReadyAfter = 0 } = {}): FakeContainer {
  const container: FakeContainer = { handlers: new Map(), registrations: [], connects: 0 };
  const fdc3 = {
    addIntentListener: async (intent: string, handler: (context: Record<string, unknown>) => unknown) => {
      container.registrations.push(intent);
      container.handlers.set(intent, handler);
      return { unsubscribe: () => undefined };
    },
    raiseIntent: async () => {
      throw new Error('the kernel never raises through its own client');
    },
  };
  (globalThis as { fin?: unknown }).fin = {
    me: KERNEL_IDENTITY,
    Interop: {
      connectSync: () => {
        container.connects += 1;
        const ready = container.connects > handleReadyAfter;
        return { ...(ready ? { getFDC3Sync: () => fdc3 } : {}), disconnect: async () => undefined };
      },
    },
  };
  return container;
}

/** The context the kernel handed `setIntentTarget` for the nth proxied raise. */
const stampedContext = (broker: any, nth = 0): Record<string, unknown> => broker.targeted[nth].intent.context;

describe('kernel broker: the proxy listener that settles a remote getResult()', () => {
  afterEach(() => {
    delete (globalThis as { fin?: unknown }).fin;
  });

  const chartResult = (status: string): Fdc3Context => ({ type: 'fdc3.chart', status });

  const remoteBroker = async (results: Fdc3Context[]) => {
    let call = 0;
    const factory = createKernelInteropOverride({
      raiseRemoteIntent: async () => ({
        resolution: { intent: 'ViewChart', source: remoteApp('blotter', 'zenith') },
        result: { context: results[Math.min(call++, results.length - 1)] },
        source: { desktopAgent: 'zenith' },
      }),
    });
    return await factory(FakeInteropBroker);
  };

  const raise = (broker: any, context: Record<string, unknown>) =>
    broker.handleFiredIntent(
      { name: 'ViewChart', context, metadata: { target: { appId: 'blotter', desktopAgent: 'zenith' } } },
      { uuid: 'interop-router', name: 'fx-trader' },
    );

  it('targets the kernel itself, and its listener returns the remote result', async () => {
    const container = installFakeContainer();
    const broker = await remoteBroker([chartResult('shown')]);

    const context = { type: 'fdc3.instrument', id: { ticker: 'AAPL' } };
    const resolution = await raise(broker, context);

    // The raise IS targeted now — at the kernel window, whose listener stands in for the remote app.
    expect(broker.targets).toEqual([KERNEL_IDENTITY]);
    expect(container.registrations).toEqual(['ViewChart']);
    // The desk's own context reaches the listener intact; the token rides a COPY, so the object
    // the desk still holds never grows a field it did not write.
    expect(stampedContext(broker)).toMatchObject(context);
    expect(Object.keys(context)).toEqual(['type', 'id']);
    expect(resolution.source).toEqual(remoteApp('blotter', 'zenith'));

    // What the runtime does next: deliver to the local listener and settle getResult() from what
    // that listener returns.
    expect(container.handlers.get('ViewChart')!(stampedContext(broker))).toEqual(chartResult('shown'));
  });

  it('gives each concurrent raise of the SAME intent its own result', async () => {
    const container = installFakeContainer();
    const broker = await remoteBroker([chartResult('first'), chartResult('second')]);

    await raise(broker, { type: 'fdc3.instrument', id: { ticker: 'AAPL' } });
    await raise(broker, { type: 'fdc3.instrument', id: { ticker: 'MSFT' } });

    // Two raises, ONE listener: the listener is a resource keyed on the intent name, and the two
    // deliveries are told apart by the token stamped on each context — never by the intent name,
    // which they share, nor by arrival order, which the runtime does not promise.
    expect(container.registrations).toEqual(['ViewChart']);
    const handler = container.handlers.get('ViewChart')!;
    expect(handler(stampedContext(broker, 1))).toEqual(chartResult('second'));
    expect(handler(stampedContext(broker, 0))).toEqual(chartResult('first'));
  });

  it('answers a delivery that correlates to nothing with a rejection, not a silent void result', async () => {
    const container = installFakeContainer();
    const broker = await remoteBroker([chartResult('shown')]);
    await raise(broker, { type: 'fdc3.instrument' });
    const handler = container.handlers.get('ViewChart')!;

    handler(stampedContext(broker));
    // A result is claimed exactly once; a repeat (or anything else targeted at the kernel) has no
    // answer waiting, and a listener that returned nothing would look like a legitimate void.
    expect(() => handler(stampedContext(broker))).toThrow(/no remote answer is waiting/);
    expect(() => handler({ type: 'fdc3.instrument' })).toThrow(/no remote answer is waiting/);
  });

  it('never targets the proxy when the remote raise failed', async () => {
    installFakeContainer();
    const factory = createKernelInteropOverride({
      raiseRemoteIntent: async () => ({ error: 'IntentHandlerRejected', errorPhase: 'result' as const }),
    });
    const broker = await factory(FakeInteropBroker);

    await expect(raise(broker, { type: 'fdc3.instrument' })).rejects.toThrow('IntentHandlerRejected');
    expect(broker.targets).toHaveLength(0);
  });

  it('retries the attach after a runtime that answered without an FDC3 handle', async () => {
    // The expensive failure mode, and the one easiest to write a test that MISSES: `attachNativeFdc3`
    // never throws — a runtime that is merely busy comes back as a quiet `undefined` — so the memo
    // has to be busted on the no-handle path, not just in the catch. The container here is present
    // from the start (so the proxy is genuinely attempted) but yields no handle until the second
    // raise, which is what a still-initialising `fin.Platform.init` looks like.
    const container = installFakeContainer({ handleReadyAfter: 1 });
    const broker = await remoteBroker([chartResult('shown')]);

    await raise(broker, { type: 'fdc3.instrument', id: { ticker: 'AAPL' } });
    expect(broker.targets).toHaveLength(0); // degraded: the raise still resolved, getResult() cannot
    expect(container.connects).toBe(1);

    await raise(broker, { type: 'fdc3.instrument', id: { ticker: 'MSFT' } });

    // The retry happened — a memoised failure would have left this at one connect and no target.
    expect(container.connects).toBe(2);
    expect(broker.targets).toEqual([KERNEL_IDENTITY]);
    expect(container.handlers.get('ViewChart')!(stampedContext(broker))).toEqual(chartResult('shown'));
  });
});

describe('kernel registry: the container half of FDC3 discovery', () => {
  const registration = (appId: string, instanceId: string, intent: string, contextType: string, resultType?: string) => ({
    appId,
    instanceId,
    appTitle: `${appId} desk`,
    tools: [
      {
        name: `${intent}-tool`,
        description: 'x',
        inputSchema: { type: 'object' },
        binding: { type: 'intent' as const, intent, contextType, ...(resultType ? { resultType } : {}) },
      },
    ],
    resources: [],
    resourceTemplates: [],
  });

  it('narrows handlers by context type, and lists intents for a context', () => {
    const registry = new KernelRegistry();
    registry.register(registration('fx-trader', 'i-1', 'ViewChart', 'fdc3.instrument') as never);
    registry.register(registration('fx-sales', 'i-2', 'CreateFxOrder', 'demo.fx.order') as never);

    expect(registry.liveHandlersOf('ViewChart').map((h) => h.appId)).toEqual(['fx-trader']);
    expect(registry.liveHandlersOf('ViewChart', 'demo.fx.order')).toEqual([]);
    expect(registry.liveHandlersOf('ViewChart', 'fdc3.instrument')[0]?.title).toBe('fx-trader desk');

    expect(registry.liveIntentsForContextType().map((e) => e.intent)).toEqual(['CreateFxOrder', 'ViewChart']);
    expect(registry.liveIntentsForContextType('demo.fx.order').map((e) => e.intent)).toEqual(['CreateFxOrder']);
  });

  /**
   * The container's own half of a result-typed `findIntent`. It must filter on exactly what the
   * bridge's `IntentCatalog` filters on for the socket origin, or a container app and an external
   * agent would get different answers to the same question about the same desks.
   */
  it('narrows handlers by declared result type, excluding apps that declared none', () => {
    const registry = new KernelRegistry();
    registry.register(registration('fx-trader', 'i-1', 'CreateFxOrder', 'demo.fx.order', 'demo.fx.orderAck') as never);
    registry.register(registration('fx-sales', 'i-2', 'CreateFxOrder', 'demo.fx.order') as never);

    // No result type asked for → both, exactly as before the field existed.
    expect(registry.liveHandlersOf('CreateFxOrder').map((h) => h.appId).sort()).toEqual(['fx-sales', 'fx-trader']);

    // Asked for → only the desk that declared that exact type. The undeclared one is excluded:
    // "we do not know what this returns" cannot be read as "matches".
    const matched = registry.liveHandlersOf('CreateFxOrder', 'demo.fx.order', 'demo.fx.orderAck');
    expect(matched.map((h) => h.appId)).toEqual(['fx-trader']);
    expect(matched[0]?.resultType).toBe('demo.fx.orderAck');

    // A different type, and a channel request (which no binding can declare), match nothing.
    expect(registry.liveHandlersOf('CreateFxOrder', undefined, 'demo.fx.order')).toEqual([]);
    expect(registry.liveHandlersOf('CreateFxOrder', undefined, 'channel')).toEqual([]);
  });

  it('stamps a declared result type onto the context-first answer too', () => {
    const registry = new KernelRegistry();
    registry.register(registration('fx-trader', 'i-1', 'CreateFxOrder', 'demo.fx.order', 'demo.fx.orderAck') as never);
    registry.register(registration('fx-sales', 'i-2', 'CreateFxOrder', 'demo.fx.order') as never);

    const apps = registry.liveIntentsForContextType('demo.fx.order')[0]!.apps;

    expect(apps.find((a) => a.appId === 'fx-trader')?.resultType).toBe('demo.fx.orderAck');
    // Absent, not empty-string: the FDC3 field is nullable so an agent that does not know says
    // nothing, and `AppMetadata` must not carry an invented value.
    expect(apps.find((a) => a.appId === 'fx-sales')).not.toHaveProperty('resultType');
  });
});
