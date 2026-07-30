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

  it('refuses channel traffic from an agent that neither created nor holds the channel', async () => {
    // The privacy property the per-raise channel id exists for, over real sockets: knowing an id is
    // not being given the channel. A THIRD agent is what makes this a test — it learns the id the
    // only way an attacker plausibly would (here, handed to it) and tries to use it.
    //
    // The assertion is on what the CREATOR saw, not on what the stranger was told, and that is
    // forced by the protocol rather than chosen: every `PrivateChannel.*` exchange is "Request
    // only", so a refusal has no frame to travel on and the stranger observes nothing either way.
    // What must not happen is the creator's own handlers being driven by a party with no standing.
    streamDemand.length = 0;
    const { result } = await consumer.raiseIntent(
      'QuoteStream',
      { type: 'fdc3.instrument', id: { ticker: 'GBPUSD' } },
      { appId: 'zenith-charts', desktopAgent: 'zenith' },
    );
    const stolen = result.channel!;

    const stranger = new Fdc3Agent({ url: FDC3_URL, requestedName: 'interloper', requestTimeoutMs: 15000 });
    await stranger.connect();
    try {
      const strangerQuotes: Array<Record<string, unknown>> = [];
      stranger.subscribeResultChannel(stolen, 'demo.fx.quote', (q) => strangerQuotes.push(q));

      // A barrier rather than a sleep: the genuine holder subscribing afterwards must reach the
      // creator, and the bridge handles one agent's frames in order — so the creator seeing THIS
      // listener proves the stranger's frame ahead of it produced nothing, rather than merely being
      // slower than the assertion.
      const holderQuotes: Array<Record<string, unknown>> = [];
      const sub = consumer.subscribeResultChannel(stolen, 'demo.fx.quote', (q) => holderQuotes.push(q));
      await until('the creator to see the genuine listener', () => streamDemand.includes('listen'));

      // Exactly one demand edge reached the producer: the holder's. The stranger's did not.
      expect(streamDemand.filter((d) => d === 'listen')).toHaveLength(1);

      // And the stranger receives no data off a stream it does not hold. The holder's copy is the
      // barrier: once the datum has demonstrably been repeated to everyone entitled to it, an empty
      // stranger list is a fact rather than a race.
      pushQuote!({ type: 'demo.fx.quote', pair: 'GBPUSD', mid: 1.2711 });
      await until('the broadcast to reach the real holder', () => holderQuotes.length > 0);
      expect(strangerQuotes).toEqual([]);

      sub.disconnect();
    } finally {
      stranger.close();
    }
  }, 20000);

  it('keeps two agents\' identically-named channels apart', async () => {
    // FDC3 requires a channel id to be unique only WITHIN the minting agent, so two agents choosing
    // `shared-quotes` is conformant behaviour by both. Keyed on the id alone, the second one's
    // channel silently destroyed the first's in the bridge's table.
    //
    // Four agents, because that is what the scenario actually needs: two creators to collide, and
    // two separate holders — one holder taking both would be the genuinely ambiguous case, which the
    // standard gives it no way to express and the bridge therefore refuses.
    const demandA: string[] = [];
    const demandB: string[] = [];
    let pushA: ((c: Context) => void) | undefined;
    let pushB: ((c: Context) => void) | undefined;
    const makeProvider = (name: string, appId: string, demand: string[], setPush: (f: (c: Context) => void) => void) =>
      new Fdc3Agent({
        url: FDC3_URL,
        requestedName: name,
        requestTimeoutMs: 15000,
        provides: {
          apps: [{ appId, instanceId: `${appId}-1`, intents: [{ intent: 'SharedIdStream', contextType: 'fdc3.instrument', resultType: 'channel<demo.fx.quote>' }] }],
          // The SAME id from both providers. That is the whole point.
          onRaiseChannel: () => ({
            channelId: 'shared-quotes',
            onListen: (broadcast) => { demand.push('listen'); setPush(broadcast); },
            onStop: () => { demand.push('stop'); },
          }),
        },
      });

    const providerA = makeProvider('alpha', 'alpha-quotes', demandA, (f) => { pushA = f; });
    const providerB = makeProvider('beta', 'beta-quotes', demandB, (f) => { pushB = f; });
    const holderA = new Fdc3Agent({ url: FDC3_URL, requestedName: 'holder-a', requestTimeoutMs: 15000 });
    const holderB = new Fdc3Agent({ url: FDC3_URL, requestedName: 'holder-b', requestTimeoutMs: 15000 });
    await Promise.all([providerA.connect(), providerB.connect(), holderA.connect(), holderB.connect()]);

    try {
      const a = await holderA.raiseIntent('SharedIdStream', { type: 'fdc3.instrument', id: { ticker: 'AAA' } }, { appId: 'alpha-quotes', desktopAgent: 'alpha' });
      const b = await holderB.raiseIntent('SharedIdStream', { type: 'fdc3.instrument', id: { ticker: 'BBB' } }, { appId: 'beta-quotes', desktopAgent: 'beta' });

      // Both handed back the same id, and both are still tracked — the second raise did not evict
      // the first, which is exactly what used to happen.
      expect(a.result.channel?.id).toBe('shared-quotes');
      expect(b.result.channel?.id).toBe('shared-quotes');

      const quotesA: Array<Record<string, unknown>> = [];
      const quotesB: Array<Record<string, unknown>> = [];
      holderA.subscribeResultChannel(a.result.channel!, 'demo.fx.quote', (q) => quotesA.push(q));
      holderB.subscribeResultChannel(b.result.channel!, 'demo.fx.quote', (q) => quotesB.push(q));
      await until('both creators to see their own listener', () => demandA.includes('listen') && demandB.includes('listen'));

      // Each holder's demand reached its OWN creator, once. Under the collision, one creator saw
      // both and the other saw none.
      expect(demandA.filter((d) => d === 'listen')).toHaveLength(1);
      expect(demandB.filter((d) => d === 'listen')).toHaveLength(1);

      // And the data does not cross over, which is the consequence a user would actually notice.
      pushA!({ type: 'demo.fx.quote', pair: 'AAA', mid: 1 });
      pushB!({ type: 'demo.fx.quote', pair: 'BBB', mid: 2 });
      await until('each holder to receive its own quote', () => quotesA.length > 0 && quotesB.length > 0);
      expect(quotesA.map((q) => q.pair)).toEqual(['AAA']);
      expect(quotesB.map((q) => q.pair)).toEqual(['BBB']);
    } finally {
      providerA.close();
      providerB.close();
      holderA.close();
      holderB.close();
    }
  }, 30000);

  it('narrows a peer\'s answer by resultType, including the channel widening rule', async () => {
    // The peer's half of the standard's MUST — *"an optional input context object and/or
    // `resultType` argument ... which the resolver MUST use to filter the returned applications"*.
    // The bridge relays what a peer sends and deliberately does not re-filter it, so an unfiltered
    // peer is visible to the caller as candidates that do not match its query.
    //
    // `zenith` fronts one app declaring two intents: ViewChart with NO result type, and QuoteStream
    // declaring `channel<demo.fx.quote>`. That is enough to exercise all three clauses.
    const unfiltered = await consumer.findIntent('QuoteStream', undefined, undefined, 'zenith');
    expect(unfiltered.apps.map((a) => a.appId)).toContain('zenith-charts');

    // Exact match, and the widened `channel` query — both must find it.
    for (const rt of ['channel<demo.fx.quote>', 'channel']) {
      const hit = await consumer.findIntent('QuoteStream', undefined, rt, 'zenith');
      expect(hit.apps.map((a) => a.appId)).toContain('zenith-charts');
    }

    // Widening is ONE-WAY: a narrower query does not match a broader declaration, and a result type
    // the app never declared matches nothing. The last clause is the one with the least obvious
    // source — an app declaring NO result type is excluded from any result-typed query — and the
    // conformance table is what settles it.
    //
    // Note the SHAPE of "no match", which is not what you would first guess: an empty `apps` array
    // on a SUCCESS, not `NoAppsFound`. The peer answers the bridge with its own `NoAppsFound`, which
    // makes it an `errorSource`, and the bridge's rule is that `NoAppsFound` is returned only when
    // there were no candidates AND no failed peers. That holds for a single-destination request too:
    // the one agent asked is still "a peer that failed".
    for (const [intent, rt] of [
      ['QuoteStream', 'channel<something.else>'],
      ['QuoteStream', 'demo.fx.quote'],
      ['ViewChart', 'fdc3.chart'],
    ] as const) {
      const none = await consumer.findIntent(intent, undefined, rt, 'zenith');
      expect(none.apps).toEqual([]);
    }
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
