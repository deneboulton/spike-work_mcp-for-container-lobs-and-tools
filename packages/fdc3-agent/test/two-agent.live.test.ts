import { afterAll, beforeAll, describe, expect, it } from 'vitest';
import { Fdc3Agent, Fdc3BridgeError, type Context } from '../src/index.js';

/**
 * Inside → out, proven agent-to-agent: TWO independent FDC3 agents connect to the real C# bridge,
 * and one discovers + raises at an app the OTHER fronts. Nothing here shares code with the bridge,
 * so this is the conformance check for batch 3a's hub machinery — fan-out collation and forwarded
 * two-phase raises — over real sockets rather than in-process fakes.
 *
 * The point to notice: agent B never DECLARES its apps to anyone. FDC3 bridging has no
 * `addIntentListener` message, so B's app is only ever discovered because the bridge fans agent A's
 * findIntent out to B and B answers it. That is the whole reason discovery works this way.
 *
 * Requires a dev bridge on :7346 (npm run bridge). Skipped when none is reachable.
 */
const BRIDGE_HTTP = 'http://localhost:7346';
const FDC3_URL = 'ws://localhost:7346/fdc3';

async function bridgeUp(): Promise<boolean> {
  try {
    return (await fetch(`${BRIDGE_HTTP}/healthz`, { signal: AbortSignal.timeout(1000) })).ok;
  } catch {
    return false;
  }
}

const online = await bridgeUp();
const suite = online ? describe : describe.skip;
if (!online) {
  // eslint-disable-next-line no-console
  console.warn('[fdc3 two-agent] no bridge on :7346 — skipping (npm run bridge to enable)');
}

/** Wait for a predicate, bounded — a live socket test must fail with a message, never hang. */
async function until(what: string, predicate: () => boolean, timeoutMs = 5000): Promise<void> {
  const deadline = Date.now() + timeoutMs;
  while (!predicate()) {
    if (Date.now() > deadline) throw new Error(`timed out waiting for ${what}`);
    await new Promise((r) => setTimeout(r, 25));
  }
}

suite('two agents: one raises at an app the other fronts', () => {
  let consumer: Fdc3Agent;
  let provider: Fdc3Agent;
  const raises: string[] = [];
  /** Demand edges the channel-creating side of the provider saw, in order. */
  const streamDemand: string[] = [];
  let pushQuote: ((context: Context) => void) | undefined;

  beforeAll(async () => {
    // Agent B — the PROVIDER. Fronts a charting app; answers what the bridge forwards.
    provider = new Fdc3Agent({
      url: FDC3_URL,
      requestedName: 'zenith',
      requestTimeoutMs: 15000,
      provides: {
        apps: [
          {
            appId: 'zenith-charts',
            instanceId: 'chart-1',
            title: 'Zenith Charts',
            intents: [
              { intent: 'ViewChart', contextType: 'fdc3.instrument' },
              { intent: 'QuoteStream', contextType: 'fdc3.instrument', resultType: 'channel<demo.fx.quote>' },
            ],
          },
        ],
        onRaiseChannel: ({ intent }) =>
          intent === 'QuoteStream'
            ? {
                channelId: 'zenith-quotes-1',
                onListen: (broadcast) => {
                  streamDemand.push('listen');
                  pushQuote = broadcast;
                },
                onStop: () => {
                  streamDemand.push('stop');
                  pushQuote = undefined;
                },
              }
            : undefined,
        onRaise: ({ intent, context }) => {
          // A spec-valid `fdc3.instrument` carries its identifiers under the REQUIRED `id` map
          // (instrument.schema.json), which is also what the bridge's standard-context gate
          // enforces on every raise — a bare top-level `ticker` never reaches this handler.
          const ticker = String((context.id as Record<string, unknown> | undefined)?.ticker);
          raises.push(`${intent}:${ticker}`);
          if (ticker === 'BOOM') throw new Error('chart engine exploded');
          return { type: 'fdc3.chart', status: 'shown', ticker };
        },
      },
    });
    await provider.connect();

    // Agent A — the CONSUMER. Knows nothing about zenith's apps until it asks.
    consumer = new Fdc3Agent({ url: FDC3_URL, requestedName: 'acme', requestTimeoutMs: 15000 });
    await consumer.connect();
  }, 30000);

  afterAll(() => {
    consumer?.close();
    provider?.close();
  });

  it('discovers the peer agent\'s app by fan-out', async () => {
    const appIntent = await consumer.findIntent('ViewChart', { type: 'fdc3.instrument', id: { ticker: 'AAPL' } });

    expect(appIntent.intent.name).toBe('ViewChart');
    const app = appIntent.apps.find((a) => a.appId === 'zenith-charts');
    expect(app).toBeDefined();
    // The bridge stamped WHICH agent it came from — the third addressing level.
    expect(app!.desktopAgent).toBe('zenith');
    expect(app!.instanceId).toBe('chart-1');
  });

  it('raises at the peer\'s app and gets the two-phase answer back', async () => {
    const resolutions: string[] = [];
    const { resolution, result } = await consumer.raiseIntent(
      'ViewChart',
      { type: 'fdc3.instrument', id: { ticker: 'MSFT' } },
      { appId: 'zenith-charts', desktopAgent: 'zenith' },
      (r) => resolutions.push(r.source.appId),
    );

    // Phase 1 arrived before the result, naming the instance that took it.
    expect(resolutions).toEqual(['zenith-charts']);
    expect(resolution.source.instanceId).toBe('chart-1');
    expect(resolution.source.desktopAgent).toBe('zenith');
    // Phase 2 — the provider's own handler output, relayed back untouched.
    expect(result.context?.type).toBe('fdc3.chart');
    expect(result.context?.ticker).toBe('MSFT');
    // And the provider really ran it.
    expect(raises).toContain('ViewChart:MSFT');
  });

  it('relays a remote handler rejection as IntentHandlerRejected', async () => {
    await expect(
      consumer.raiseIntent('ViewChart', { type: 'fdc3.instrument', id: { ticker: 'BOOM' } }, { appId: 'zenith-charts', desktopAgent: 'zenith' }),
    ).rejects.toMatchObject({ fdc3Error: 'IntentHandlerRejected' });
  });

  it('answers DesktopAgentNotFound for an agent that is not connected', async () => {
    // Assert the LITERAL, not just the error class: this test exists to pin the specific
    // ResolveError mapping for an unknown target agent, and `toThrow(Fdc3BridgeError)` alone
    // would still pass if the bridge regressed to TargetAppUnavailable or any other member.
    const err = await consumer
      .raiseIntent('ViewChart', { type: 'fdc3.instrument', id: { ticker: 'AAPL' } }, { appId: 'zenith-charts', desktopAgent: 'ghost' })
      .then(() => null, (e: unknown) => e);

    expect(err).toBeInstanceOf(Fdc3BridgeError);
    expect((err as Fdc3BridgeError).fdc3Error).toBe('DesktopAgentNotFound');
  });

  it('raises for a STREAM and drives the peer\'s channel end to end', async () => {
    // The Channel arm agent-to-agent, over real sockets: the creator answers with an id and nothing
    // else (`Channel` is `additionalProperties: false`), the bridge holds the mapping, and the
    // holder's three events drive the creator's producer. Nothing streams until the LISTENER, which
    // is the whole demand contract.
    const { result } = await consumer.raiseIntent(
      'QuoteStream',
      { type: 'fdc3.instrument', id: { ticker: 'EURUSD' } },
      { appId: 'zenith-charts', desktopAgent: 'zenith' },
    );

    expect(result.channel?.id).toBe('zenith-quotes-1');
    expect(result.channel?.type).toBe('private');
    expect(result.context).toBeUndefined();
    // Handed over, not listened on: the producer has not started.
    expect(streamDemand).toEqual([]);

    const quotes: Array<Record<string, unknown>> = [];
    const sub = consumer.subscribeResultChannel(result.channel!, 'demo.fx.quote', (q) => quotes.push(q));
    await until('the creator to see the listener', () => streamDemand.includes('listen'));

    pushQuote!({ type: 'demo.fx.quote', pair: 'EURUSD', mid: 1.0842 });
    await until('the broadcast to reach the holder', () => quotes.length > 0);
    expect(quotes[0]!.pair).toBe('EURUSD');

    sub.unsubscribe();
    await until('the creator to see the unsubscribe', () => streamDemand.includes('stop'));
    sub.disconnect();
  }, 20000);

  it('finds the peer\'s intents by context type', async () => {
    const appIntents = await consumer.findIntentsByContext({ type: 'fdc3.instrument', id: { ticker: 'AAPL' } });
    const viewChart = appIntents.find((a) => a.intent.name === 'ViewChart');
    expect(viewChart?.apps.some((a) => a.appId === 'zenith-charts')).toBe(true);
  });

  it('asks one named agent when findIntent carries a destination', async () => {
    // The spec's single-destination branch (agent-bridging/spec.md:887) over real sockets. A THIRD
    // agent fronting an app for the SAME intent is what makes this a test rather than a coincidence:
    // returning zenith's app proves nothing on its own, because a fan-out would return it too. What
    // separates the branches is the app that must be ABSENT.
    const third = new Fdc3Agent({
      url: FDC3_URL,
      requestedName: 'meridian',
      requestTimeoutMs: 15000,
      provides: {
        apps: [{ appId: 'meridian-charts', instanceId: 'm-1', intents: [{ intent: 'ViewChart', contextType: 'fdc3.instrument' }] }],
        onRaise: () => ({ type: 'fdc3.chart' }),
      },
    });
    await third.connect();
    try {
      // Untargeted: both agents answer, so both apps are discoverable at all.
      const all = await consumer.findIntent('ViewChart');
      expect(all.apps.map((a) => a.appId).sort()).toEqual(expect.arrayContaining(['meridian-charts', 'zenith-charts']));

      const targeted = await consumer.findIntent('ViewChart', undefined, undefined, 'zenith');
      expect(targeted.apps.some((a) => a.appId === 'zenith-charts')).toBe(true);
      expect(targeted.apps.some((a) => a.appId === 'meridian-charts')).toBe(false);

      // An agent that is not connected is refused rather than silently widened to everyone — the
      // same literal a pre-targeted raise gets, which is what lets a client branch on one fact once.
      const err = await consumer
        .findIntent('ViewChart', undefined, undefined, 'ghost')
        .then(() => null, (e: unknown) => e);
      expect(err).toBeInstanceOf(Fdc3BridgeError);
      expect((err as Fdc3BridgeError).fdc3Error).toBe('DesktopAgentNotFound');
    } finally {
      third.close();
    }
  }, 20000);
});
