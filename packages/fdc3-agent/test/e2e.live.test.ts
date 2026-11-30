import { afterAll, beforeAll, describe, expect, it } from 'vitest';
import { z } from 'zod';
import { connectPlatform, type PlatformClient } from '@platform/platform';
import { Fdc3Agent, Fdc3BridgeError } from '../src/index.js';

/**
 * Headless end-to-end conformance: an INDEPENDENT FDC3 agent (this package) raises an intent
 * over /fdc3 into a fake container desk that registered over /bus — the real C# bridge in the
 * middle, no browser, no OpenFin. This is the outside → in path proven with two implementations
 * that share no code: if the wire were accidentally C#-shaped, the TS agent's schema-validated
 * parse would fail here rather than in a unit test.
 *
 * Requires a dev bridge on :7346 (npm run bridge). Skipped when none is reachable, so the
 * unit suites still pass in a bare CI — the live run is the orchestrator's step.
 */
const BRIDGE_HTTP = 'http://localhost:7346';
const BUS_URL = 'ws://localhost:7346/bus';
const FDC3_URL = 'ws://localhost:7346/fdc3';
const CONTAINER = 'openfin-container';

/**
 * Reachable AND on the dev ws hub. This test registers its own container desk over `/bus`, so
 * `/healthz` alone is not enough: `npm run up:openfin` runs the bridge on the OpenFin container bus, where
 * `/healthz` answers identically and `/bus` does not exist — the desk would then never join the
 * fabric and every assertion here would fail, reporting a broken feature when the only thing wrong
 * is the topology. (`two-agent.live.test.ts` needs no such check: it lives entirely on `/fdc3`.)
 */
async function busBridgeUp(): Promise<boolean> {
  try {
    const res = await fetch(`${BRIDGE_HTTP}/readyz`, { signal: AbortSignal.timeout(1000) });
    if (!res.ok) return false;
    return ((await res.json()) as { transport?: string }).transport === 'wshub';
  } catch {
    return false;
  }
}

const online = await busBridgeUp();
const suite = online ? describe : describe.skip;
if (!online) {
  // eslint-disable-next-line no-console
  console.warn('[fdc3 e2e] no ws-hub bridge on :7346 — skipping the live conformance run (npm run bridge to enable)');
}

suite('outside → in: an external FDC3 agent raises into a container desk', () => {
  let desk: PlatformClient;
  let agent: Fdc3Agent;

  beforeAll(async () => {
    // A headless "desk": registers create-fx-order exactly as a browser app would, with a
    // handler that returns a typed FDC3 context as its result.
    desk = await connectPlatform({ appId: 'fx-trader', busUrl: BUS_URL });
    desk.registerIntentTool({
      name: 'create-fx-order',
      title: 'Create FX order',
      description: 'Raise an FX order.',
      input: z.object({ symbol: z.string(), side: z.enum(['BUY', 'SELL']), quantity: z.number() }),
      intent: 'CreateFxOrder',
      contextType: 'fdc3.fx.order',
      handler: ({ symbol, side, quantity }) => ({
        type: 'fdc3.fx.orderStatus',
        status: 'FILLED',
        orderId: 'ORD-E2E-1',
        symbol,
        side,
        quantity,
      }),
    });

    // …and the streaming one, whose FDC3 answer is a PrivateChannel rather than a value. The
    // producer below runs only while a holder is listening, which is what the assertions check.
    desk.registerIntentTool({
      name: 'stream-fx-quotes',
      title: 'Stream FX quotes',
      description: 'Stream live quotes on the intent result channel.',
      input: z.object({ pair: z.string() }),
      intent: 'StreamFxQuotes',
      contextType: 'demo.fx.streamRequest',
      resultType: 'channel<demo.fx.quote>',
      resultChannel: {
        channelId: 'fx.quotes.e2e',
        start: (publish) => {
          const timer = setInterval(() => publish({ pair: 'EURUSD', mid: 1.0842 }), 150);
          return () => clearInterval(timer);
        },
      },
      handler: ({ pair }) => ({ pair, streaming: true }),
    });

    // Wait for the registration to reach the bridge WITH its tools — /readyz lists the app the
    // moment it connects and its tool count as the syncs land, and the first findIntent against a
    // cold bridge used to run in that window: app listed, no intents yet, "discovery regression".
    // And FAIL when the wait is exhausted rather than let the first test find out. A freshly
    // started bridge (CI starts one cold) can take seconds here; the budget matches the hook's.
    const deadline = Date.now() + 25_000;
    let ready = false;
    while (Date.now() < deadline && !ready) {
      const readyz = await fetch(`${BRIDGE_HTTP}/readyz`).then((r) => r.json()).catch(() => ({}));
      ready = (readyz.apps ?? []).some((a: { appId?: string; tools?: number; resources?: number }) => a.appId === 'fx-trader' && a.tools === 2 && (a.resources ?? 0) === 0);
      if (!ready) await new Promise((r) => setTimeout(r, 100));
    }
    if (!ready) throw new Error("the headless fx-trader desk never appeared in the bridge's /readyz apps list with both its tools");

    agent = new Fdc3Agent({ url: FDC3_URL, requestedName: 'acme', requestTimeoutMs: 15000 });
    await agent.connect();
  }, 30000);

  afterAll(async () => {
    agent?.close();
    await desk?.close();
  });

  it('discovers the desk via findIntent', async () => {
    const appIntent = await agent.findIntent('CreateFxOrder', { type: 'fdc3.fx.order' });
    expect(appIntent.intent.name).toBe('CreateFxOrder');
    const trader = appIntent.apps.find((a) => a.appId === 'fx-trader');
    expect(trader).toBeDefined();
    expect(trader!.instanceId).toBeTruthy(); // it is running
    expect(trader!.desktopAgent).toBe(CONTAINER);
  });

  it('raises the intent and gets the two-phase resolution then result', async () => {
    const resolutions: string[] = [];
    const { resolution, result } = await agent.raiseIntent(
      'CreateFxOrder',
      { type: 'fdc3.fx.order', symbol: 'EURUSD', side: 'BUY', quantity: 1_000_000 },
      { appId: 'fx-trader', desktopAgent: CONTAINER },
      (r) => resolutions.push(r.source.instanceId ?? ''),
    );

    // Phase 1: who took it — an instance MUST be named.
    expect(resolution.source.appId).toBe('fx-trader');
    expect(resolution.source.instanceId).toBeTruthy();
    expect(resolutions).toHaveLength(1); // the early resolution fired before the result
    // Phase 2: the answer, the handler's typed context.
    expect(result.context?.type).toBe('fdc3.fx.orderStatus');
    expect(result.context?.status).toBe('FILLED');
    expect(result.context?.orderId).toBe('ORD-E2E-1');
  });

  it('maps a raise at an unknown app to TargetAppUnavailable', async () => {
    await expect(
      agent.raiseIntent('CreateFxOrder', { type: 'fdc3.fx.order', symbol: 'EURUSD', side: 'BUY', quantity: 1 }, { appId: 'no-such-desk', desktopAgent: CONTAINER }),
    ).rejects.toThrow(Fdc3BridgeError);
  });

  it('maps an unknown intent to NoAppsFound', async () => {
    await expect(
      agent.raiseIntent('NoSuchIntent', { type: 'fdc3.fx.order' }, { appId: 'fx-trader', desktopAgent: CONTAINER }),
    ).rejects.toMatchObject({ fdc3Error: 'NoAppsFound' });
  });

  // --- the Channel arm, end to end ------------------------------------------

  it('discovers the streaming desk by a widened "channel" result type', async () => {
    // The spec's non-exact rule, exercised against a real registry: the desk declared
    // `channel<demo.fx.quote>` and a caller asking for a bare "channel" must still find it.
    const widened = await agent.findIntent('StreamFxQuotes', { type: 'demo.fx.streamRequest' }, 'channel');
    expect(widened.apps.map((a) => a.appId)).toContain('fx-trader');
    expect(widened.apps.find((a) => a.appId === 'fx-trader')!.resultType).toBe('channel<demo.fx.quote>');

    // …and the reverse does not hold: a value result type never matches a channel declaration.
    //
    // Asserted as "no candidates", not as the literal `NoAppsFound`. The bridge returns that
    // literal only when there were no candidates AND no failed peers; any other agent connected
    // to this bridge that does not answer the fan-out — the reference agent in client mode
    // ignores forwarded requests entirely, so every agent another live test file has open is
    // one — becomes an `errorSource`, and the same query comes back as a SUCCESS with an empty
    // `apps`. Both shapes prove the claim; only one of them encodes an assumption about the rest
    // of the desktop.
    const reverse = await agent
      .findIntent('StreamFxQuotes', { type: 'demo.fx.streamRequest' }, 'demo.fx.quote')
      .then((r) => ({ apps: r.apps }), (e: Fdc3BridgeError) => ({ error: e.fdc3Error }));
    if ('error' in reverse) expect(reverse.error).toBe('NoAppsFound');
    else expect(reverse.apps).toEqual([]);
  });

  it('raises the streaming intent, receives a PrivateChannel, and reads quotes off it', async () => {
    const { result } = await agent.raiseIntent(
      'StreamFxQuotes',
      { type: 'demo.fx.streamRequest', pair: 'EURUSD' },
      { appId: 'fx-trader', desktopAgent: CONTAINER },
    );

    // The Channel arm — and ONLY the Channel arm, because the schema's arms are exclusive.
    expect(result.channel?.type).toBe('private');
    expect(result.channel?.id).toBeTruthy();
    expect(result.context).toBeUndefined();

    // Nothing has streamed yet: demand starts at the context listener, not at the handover.
    const received: Array<Record<string, unknown>> = [];
    const sub = agent.subscribeResultChannel(result.channel!, 'demo.fx.quote', (ctx) => received.push(ctx));
    try {
      for (let i = 0; i < 100 && received.length < 2; i++) await new Promise((r) => setTimeout(r, 100));
      expect(received.length).toBeGreaterThanOrEqual(2);
      // The declared `channel<X>` type is stamped on, which is why the typed listener matched.
      expect(received[0]!['type']).toBe('demo.fx.quote');
      expect(received[0]!['pair']).toBe('EURUSD');
    } finally {
      sub.disconnect();
    }

    // Disconnecting discards the bridge's tracking of this holder, so nothing more arrives.
    const settled = received.length;
    await new Promise((r) => setTimeout(r, 500));
    expect(received.length).toBe(settled);
  }, 30000);
});
