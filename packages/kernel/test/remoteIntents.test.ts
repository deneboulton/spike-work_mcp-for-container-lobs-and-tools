import { RemoteIntentMessageTypes, type RemoteRaiseIntent } from '@platform/interop';
import { describe, expect, it } from 'vitest';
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
  async setIntentTarget(_intent: unknown, target: Record<string, unknown>): Promise<void> {
    this.targets.push(target);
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
        errorDetails: ['no response before the peer deadline'],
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
        context: { type: 'fdc3.instrument', ticker: 'AAPL' },
        metadata: { target: { appId: 'blotter', desktopAgent: 'zenith' } },
      },
      { uuid: 'interop-router', name: 'fx-trader' },
    );

    // Nothing was targeted locally: a remote raise never reaches setIntentTarget.
    expect(broker.targets).toHaveLength(0);
    expect(sent?.app).toEqual({ appId: 'blotter', desktopAgent: 'zenith' });
    // The raiser is attributed from the identity the runtime stamped — `name`, because a
    // launch-on-intent desk is a child window of the router and carries its appId there.
    expect(sent?.source).toEqual({ appId: 'fx-trader' });
    expect(result.source).toEqual(remoteApp('blotter', 'zenith'));
    expect(result.result).toEqual({ type: 'fdc3.chart', status: 'shown' });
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

describe('kernel registry: the container half of FDC3 discovery', () => {
  const registration = (appId: string, instanceId: string, intent: string, contextType: string) => ({
    appId,
    instanceId,
    appTitle: `${appId} desk`,
    tools: [
      {
        name: `${intent}-tool`,
        description: 'x',
        inputSchema: { type: 'object' },
        binding: { type: 'intent' as const, intent, contextType },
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
});
