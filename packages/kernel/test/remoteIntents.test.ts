import {
  RemoteIntentMessageTypes,
  type Fdc3Context,
  type RemoteChannelEventRequest,
  type RemoteFindIntentsByContext,
  type RemoteRaiseIntent,
} from '@platform/interop';
import { afterEach, describe, expect, it } from 'vitest';
import { createKernelInteropOverride, type RemoteChannelLink } from '../src/interopBroker.js';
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

    // The payload exactly as the FDC3 2.0 client in the OpenFin 44 runtime builds it:
    // `findIntent(e,t,n)` → `getInfoForIntent({ name: e, context: t, metadata: { resultType: n } })`.
    const answer = await broker.handleInfoForIntent(
      { name: 'ViewChart', context: { type: 'fdc3.instrument' }, metadata: { resultType: 'fdc3.chart' } },
      { uuid: 'fx-trader', name: 'fx-trader' },
    );

    expect(asked).toEqual(['fdc3.chart']);
    expect(answer.apps.map((a: { appId: string }) => a.appId)).toEqual(['fx-trader', 'blotter']);
  });

  it('reads no result type from a findIntent that passed none (metadata.resultType undefined)', async () => {
    // The runtime always sends the `metadata` member, with `resultType: undefined` when the caller
    // gave none — so "metadata present" must not be read as "result-typed".
    const asked: Array<string | undefined> = [];
    let remoteResultType: string | undefined = 'unset';
    const factory = createKernelInteropOverride({
      localAppsForIntent: (_intent, _contextType, resultType) => {
        asked.push(resultType);
        return [];
      },
      findRemoteIntent: async (request) => {
        remoteResultType = request.resultType;
        return { appIntent: { intent: { name: request.intent }, apps: [] } };
      },
    });
    const broker = await factory(FakeInteropBroker);

    await broker.handleInfoForIntent(
      { name: 'ViewChart', context: { type: 'fdc3.instrument' }, metadata: { resultType: undefined } },
      { uuid: 'fx-trader', name: 'fx-trader' },
    );

    expect(asked).toEqual([undefined]);
    expect(remoteResultType).toBeUndefined();
  });

  /**
   * `findIntentsByContext(context, resultType)` in the OpenFin 44 runtime's FDC3 2.0 client:
   * `const n = t ? { context: e, metadata: { resultType: t } } : e` — the context alone without a
   * result type, a wrapper around it with one. Both shapes arrive at the same broker method.
   */
  it('unwraps the result-typed findIntentsByContext wrapper and filters both halves on it', async () => {
    const localAsked: Array<[string | undefined, string | undefined]> = [];
    let remoteRequest: RemoteFindIntentsByContext | undefined;
    const factory = createKernelInteropOverride({
      localIntentsForContext: (contextType, resultType) => {
        localAsked.push([contextType, resultType]);
        return [{ intent: { name: 'CreateFxOrder' }, apps: [{ appId: 'fx-trader', instanceId: 'local-1' }] }];
      },
      findRemoteIntentsByContext: async (request) => {
        remoteRequest = request;
        return { appIntents: [] };
      },
    });
    const broker = await factory(FakeInteropBroker);

    const context = { type: 'demo.fx.order', pair: 'EURUSD' };
    const answer = await broker.handleInfoForIntentsByContext(
      { context, metadata: { resultType: 'demo.fx.orderAck' } },
      { uuid: 'fx-sales', name: 'fx-sales' },
    );

    expect(localAsked).toEqual([['demo.fx.order', 'demo.fx.orderAck']]);
    // The bridge is sent the REAL context, not the wrapper, and the result type beside it.
    expect(remoteRequest?.context).toEqual(context);
    expect(remoteRequest?.resultType).toBe('demo.fx.orderAck');
    expect(answer.map((a: { intent: { name: string } }) => a.intent.name)).toEqual(['CreateFxOrder']);
  });

  it('takes a bare context to findIntentsByContext as unfiltered by result type', async () => {
    const localAsked: Array<[string | undefined, string | undefined]> = [];
    let remoteRequest: RemoteFindIntentsByContext | undefined;
    const factory = createKernelInteropOverride({
      localIntentsForContext: (contextType, resultType) => {
        localAsked.push([contextType, resultType]);
        return [];
      },
      findRemoteIntentsByContext: async (request) => {
        remoteRequest = request;
        return { appIntents: [] };
      },
    });
    const broker = await factory(FakeInteropBroker);

    const context = { type: 'demo.fx.order', pair: 'EURUSD' };
    await broker.handleInfoForIntentsByContext(context, { uuid: 'fx-sales', name: 'fx-sales' });

    expect(localAsked).toEqual([['demo.fx.order', undefined]]);
    expect(remoteRequest?.context).toEqual(context);
    expect(remoteRequest).not.toHaveProperty('resultType');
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
  /** Every PrivateChannel the kernel minted, in order. */
  channels: FakePrivateChannel[];
}

/**
 * A PrivateChannel the way OpenFin hands one back from `createPrivateChannel`, with the 2.0-level
 * `on*` getters. `fire*` is the test standing in for the runtime: it is what happens when the DESK
 * on the far end adds a listener, unsubscribes, or goes away.
 */
interface FakePrivateChannel {
  broadcasts: Array<Record<string, unknown>>;
  disconnects: number;
  /** How many lifecycle subscriptions are still live — a leak shows up as this never reaching 0. */
  liveListeners: number;
  fireAddContextListener(contextType?: string): void;
  fireUnsubscribe(contextType?: string): void;
  fireDisconnect(): void;
}

function makePrivateChannel(): FakePrivateChannel {
  const handlers: { add?: (t?: string) => void; unsub?: (t?: string) => void; gone?: () => void } = {};
  const pc: FakePrivateChannel & Record<string, unknown> = {
    broadcasts: [],
    disconnects: 0,
    liveListeners: 0,
    fireAddContextListener: (contextType) => handlers.add?.(contextType),
    fireUnsubscribe: (contextType) => handlers.unsub?.(contextType),
    fireDisconnect: () => handlers.gone?.(),
    addContextListener: async () => ({ unsubscribe: () => undefined }),
    broadcast: (context: Record<string, unknown>) => {
      pc.broadcasts.push(context);
    },
    onAddContextListener: (handler: (t?: string) => void) => {
      handlers.add = handler;
      pc.liveListeners += 1;
      return {
        unsubscribe: () => {
          pc.liveListeners -= 1;
        },
      };
    },
    onUnsubscribe: (handler: (t?: string) => void) => {
      handlers.unsub = handler;
      pc.liveListeners += 1;
      return {
        unsubscribe: () => {
          pc.liveListeners -= 1;
        },
      };
    },
    onDisconnect: (handler: () => void) => {
      handlers.gone = handler;
      pc.liveListeners += 1;
      return {
        unsubscribe: () => {
          pc.liveListeners -= 1;
        },
      };
    },
    disconnect: () => {
      pc.disconnects += 1;
    },
  };
  return pc;
}

/**
 * @param handleReadyAfter how many connects answer with NO FDC3 handle before one succeeds. The
 * default (0) is a runtime that is ready immediately; a non-zero value reproduces the
 * still-initialising runtime, which `attachNativeFdc3` reports as a quiet `undefined` rather than
 * an exception.
 * @param privateChannels false for a fabric whose handle cannot mint PrivateChannels — the
 * probe-and-degrade case the Channel arm has to survive.
 */
function installFakeContainer({ handleReadyAfter = 0, privateChannels = true } = {}): FakeContainer {
  const container: FakeContainer = { handlers: new Map(), registrations: [], connects: 0, channels: [] };
  const fdc3 = {
    addIntentListener: async (intent: string, handler: (context: Record<string, unknown>) => unknown) => {
      container.registrations.push(intent);
      container.handlers.set(intent, handler);
      return { unsubscribe: () => undefined };
    },
    raiseIntent: async () => {
      throw new Error('the kernel never raises through its own client');
    },
    ...(privateChannels
      ? {
          createPrivateChannel: async () => {
            const pc = makePrivateChannel();
            container.channels.push(pc);
            return pc;
          },
        }
      : {}),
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

  it('answers a delivery that correlates to nothing with no result, and never throws into the runtime', async () => {
    const container = installFakeContainer();
    const broker = await remoteBroker([chartResult('shown')]);
    await raise(broker, { type: 'fdc3.instrument' });
    const handler = container.handlers.get('ViewChart')!;

    handler(stampedContext(broker));
    // A result is claimed exactly once; a repeat (or anything else targeted at the kernel) has no
    // answer waiting. Throwing would be the more honest word, but in the runtime a listener that
    // throws is marked NOT READY and this proxy listener never re-registers, so one stray delivery
    // would park every later remote raise of the intent. No result is the lesser cost.
    expect(handler(stampedContext(broker))).toBeUndefined();
    expect(handler({ type: 'fdc3.instrument' })).toBeUndefined();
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

/**
 * The fourth direction of a result channel: a REMOTE agent created it and a container desk holds it.
 * The kernel cannot hand the desk the remote channel — it does not exist in this container, and the
 * bridge relays it as `{ id, type }` and nothing else — so it fronts it with a PrivateChannel of its
 * own. What these tests own is the kernel's half of that: which object the desk's `getResult()`
 * settles with, which events go out, which pushes come in, and that every ending releases.
 *
 * The bridge's half (the bookkeeping, the relay to the creating agent, the refusals) is C#'s, in
 * ResultChannelTests. And what NO test here proves is that OpenFin actually delivers a
 * kernel-minted PrivateChannel across the intent-result boundary to a desk — that is an OpenFin
 * claim, and only a live container run settles it.
 */
describe('kernel broker: fronting a remote agent`s result channel', () => {
  afterEach(() => {
    delete (globalThis as { fin?: unknown }).fin;
  });

  interface ChannelHarness {
    broker: any;
    container: FakeContainer;
    /** Every holder event the kernel reported to the bridge, in order. */
    sent: RemoteChannelEventRequest[];
    /** The tap the composition root would wire to the bus. */
    link: RemoteChannelLink;
    activity: string[];
  }

  const buildChannelBroker = async ({
    accepted = true,
    privateChannels = true,
    channelId = 'pc-remote-1',
    creatorAgent = 'zenith',
  } = {}): Promise<ChannelHarness> => {
    const container = installFakeContainer({ privateChannels });
    const sent: RemoteChannelEventRequest[] = [];
    const activity: string[] = [];
    let link: RemoteChannelLink | undefined;
    const factory = createKernelInteropOverride({
      onActivity: (text) => activity.push(text),
      raiseRemoteIntent: async () => ({
        resolution: { intent: 'QuoteStream', source: remoteApp('blotter', creatorAgent) },
        result: { channel: { id: channelId, type: 'private' as const } },
        source: { desktopAgent: creatorAgent },
      }),
      sendRemoteChannelEvent: async (event) => {
        sent.push(event);
        return accepted ? { accepted: true } : { accepted: false, reason: 'no result channel is tracked' };
      },
      onRemoteChannelLink: (l) => {
        link = l;
      },
    });
    const broker = await factory(FakeInteropBroker);
    expect(link).toBeDefined();
    return { broker, container, sent, link: link!, activity };
  };

  const raiseStream = (broker: any) =>
    broker.handleFiredIntent(
      {
        name: 'QuoteStream',
        context: { type: 'fdc3.instrument', id: { ticker: 'AAPL' } },
        metadata: { target: { appId: 'blotter', desktopAgent: 'zenith' } },
      },
      { uuid: 'interop-router', name: 'fx-trader' },
    );

  /** What the runtime would hand the desk: the proxy listener's return value for this raise. */
  const settledResult = (h: ChannelHarness): unknown =>
    h.container.handlers.get('QuoteStream')!(h.broker.targeted[0].intent.context);

  it('settles getResult() with a proxy PrivateChannel rather than a bare channel id', async () => {
    const h = await buildChannelBroker();

    await raiseStream(h.broker);

    // One channel minted, and it is what the proxy intent listener returns — so the desk gets an
    // object with addContextListener/disconnect, not the `{ id, type }` the bridge relayed.
    expect(h.container.channels).toHaveLength(1);
    expect(settledResult(h)).toBe(h.container.channels[0]);
  });

  it('reports the desk`s listener, unsubscribe and disconnect outward, keyed on (agent, channelId)', async () => {
    const h = await buildChannelBroker();
    await raiseStream(h.broker);
    const pc = h.container.channels[0]!;

    pc.fireAddContextListener('demo.fx.quote');
    pc.fireUnsubscribe('demo.fx.quote');
    pc.fireDisconnect();
    await Promise.resolve();
    await Promise.resolve();

    expect(h.sent.map((e) => e.event)).toEqual(['addContextListener', 'unsubscribe', 'disconnect']);
    for (const event of h.sent) {
      expect(event.channelId).toBe('pc-remote-1');
      // The creating agent is half the key: a channel id is unique only within its creator.
      expect(event.desktopAgent).toBe('zenith');
    }
    // Required-and-nullable on the spec's own frame, so an untyped listener sends an explicit null…
    expect(h.sent[0]?.contextType).toBe('demo.fx.quote');
    // …and a disconnect sends none at all, because it ends every listener the holder had.
    expect(h.sent[2]?.contextType).toBeUndefined();
  });

  it('sends an explicit null for an untyped listener', async () => {
    const h = await buildChannelBroker();
    await raiseStream(h.broker);

    h.container.channels[0]!.fireAddContextListener();
    await Promise.resolve();

    expect(h.sent[0]?.contextType).toBeNull();
  });

  it('re-broadcasts an inbound push onto the proxy, so the desk`s own listener fires', async () => {
    const h = await buildChannelBroker();
    await raiseStream(h.broker);
    const quote = { type: 'demo.fx.quote', pair: 'EURUSD' };

    h.link.deliver({
      type: 'fdc3.remote.channel.broadcast',
      channelId: 'pc-remote-1',
      desktopAgent: 'zenith',
      context: quote,
    });

    expect(h.container.channels[0]!.broadcasts).toEqual([quote]);
  });

  it('ignores a push for a channel it does not front, narrating rather than throwing', async () => {
    const h = await buildChannelBroker();
    await raiseStream(h.broker);

    // Right id, WRONG agent — the pair is the key, so this is a different channel entirely. Keying
    // on the id alone would have delivered another agent's stream onto this desk's proxy.
    h.link.deliver({
      type: 'fdc3.remote.channel.broadcast',
      channelId: 'pc-remote-1',
      desktopAgent: 'acme',
      context: { type: 'demo.fx.quote' },
    });

    expect(h.container.channels[0]!.broadcasts).toEqual([]);
    expect(h.activity.some((t) => t.includes('does not front'))).toBe(true);
  });

  it('closes the proxy when the bridge says the creating agent went away', async () => {
    const h = await buildChannelBroker();
    await raiseStream(h.broker);
    const pc = h.container.channels[0]!;

    h.link.deliver({
      type: 'fdc3.remote.channel.closed',
      channelId: 'pc-remote-1',
      desktopAgent: 'zenith',
      reason: 'creating agent disconnected',
    });
    await Promise.resolve();

    // The desk learns from an EVENT: disconnecting the proxy is what fires its disconnect handler.
    expect(pc.disconnects).toBe(1);
    // …and nothing is echoed back out, because the bridge has already forgotten this channel.
    expect(h.sent).toEqual([]);
    // Every lifecycle subscription released — this is the one that fails if the proxy leaks.
    expect(pc.liveListeners).toBe(0);
  });

  it('releases the proxy without disconnecting it when the DESK is the one that let go', async () => {
    const h = await buildChannelBroker();
    await raiseStream(h.broker);
    const pc = h.container.channels[0]!;

    pc.fireDisconnect();
    await Promise.resolve();

    expect(h.sent.map((e) => e.event)).toEqual(['disconnect']);
    // The channel is already down; calling disconnect() on it is the call most likely to fault.
    expect(pc.disconnects).toBe(0);
    expect(pc.liveListeners).toBe(0);
    // A second delivery finds nothing — the entry went with the release.
    h.link.deliver({ type: 'fdc3.remote.channel.broadcast', channelId: 'pc-remote-1', desktopAgent: 'zenith', context: { type: 'x' } });
    expect(pc.broadcasts).toEqual([]);
  });

  it('retires the proxy when the bridge refuses an event for a channel it no longer tracks', async () => {
    // The reason this leg answers at all: a "Request only" socket exchange has nowhere to report an
    // unroutable frame, so a desk would go on listening to a stream with no producer.
    const h = await buildChannelBroker({ accepted: false });
    await raiseStream(h.broker);
    const pc = h.container.channels[0]!;

    pc.fireAddContextListener('demo.fx.quote');
    await Promise.resolve();
    await Promise.resolve();

    expect(pc.disconnects).toBe(1);
    expect(pc.liveListeners).toBe(0);
    expect(h.activity.some((t) => t.includes('no longer tracks'))).toBe(true);
  });

  it('closes every proxy when the bridge link is lost, and keys them apart by agent', async () => {
    const h = await buildChannelBroker();
    await raiseStream(h.broker);
    // A second channel from a DIFFERENT agent under the SAME id — the collision the pair key exists
    // to make impossible.
    h.link.deliver({ type: 'fdc3.remote.channel.closed', channelId: 'pc-remote-1', desktopAgent: 'acme' });
    expect(h.container.channels[0]!.disconnects).toBe(0);

    h.link.linkLost('the bridge link was interrupted');

    expect(h.container.channels[0]!.disconnects).toBe(1);
    expect(h.container.channels[0]!.liveListeners).toBe(0);
  });

  it('degrades to a void result when the fabric cannot mint PrivateChannels', async () => {
    // Probe-and-degrade, the same stance the rest of the native leg takes: the raise still succeeded,
    // so a `getResult()` that settles with nothing is a truer account than a rejection implying the
    // remote handler failed.
    const h = await buildChannelBroker({ privateChannels: false });

    const resolution = await raiseStream(h.broker);

    expect(resolution.source).toEqual(remoteApp('blotter', 'zenith'));
    expect(h.container.channels).toHaveLength(0);
    expect(settledResult(h)).toBeUndefined();
    expect(h.activity.some((t) => t.includes('mints no PrivateChannels'))).toBe(true);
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

  it('narrows the context-first answer by result type with the same rule as liveHandlersOf', () => {
    const registry = new KernelRegistry();
    registry.register(registration('fx-trader', 'i-1', 'CreateFxOrder', 'demo.fx.order', 'demo.fx.orderAck') as never);
    registry.register(registration('fx-sales', 'i-2', 'CreateFxOrder', 'demo.fx.order') as never);
    registry.register(registration('fx-sales', 'i-3', 'ViewChart', 'demo.fx.order') as never);

    const typed = registry.liveIntentsForContextType('demo.fx.order', 'demo.fx.orderAck');
    // Only the declaring desk survives, and an intent left with no candidate is not listed at all.
    expect(typed).toEqual([
      { intent: 'CreateFxOrder', apps: [expect.objectContaining({ appId: 'fx-trader', resultType: 'demo.fx.orderAck' })] },
    ]);
    // Unnarrowed is unchanged.
    expect(registry.liveIntentsForContextType('demo.fx.order').map((e) => e.intent)).toEqual(['CreateFxOrder', 'ViewChart']);
  });
});
