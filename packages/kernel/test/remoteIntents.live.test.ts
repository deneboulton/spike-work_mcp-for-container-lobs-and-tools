import { afterAll, beforeAll, describe, expect, it } from 'vitest';
import {
  connectInterop,
  Fdc3RemoteTopics,
  RemoteFindIntentResponseSchema,
  RemoteFindIntentsByContextResponseSchema,
  RemoteRaiseIntentResponseSchema,
  type Interop,
} from '@platform/interop';
import { Fdc3Agent } from '@demo/fdc3-agent';

/**
 * Inside → out, from the CONTAINER's side: the kernel↔bridge remote-intent link exercised over a
 * real bus against a real bridge, with a real independent FDC3 agent fronting the target app.
 *
 * This is the half of batch 3c that does not need OpenFin. The kernel's own broker override is a
 * thin merge over these three calls (see interopBroker.ts), so proving the calls end to end proves
 * everything except the runtime's `handleInfoForIntent`/`handleFiredIntent` mapping — which only a
 * live container run can answer. A bus client stands in for the kernel here for exactly that
 * reason: the seam is the wire, not the class.
 *
 * The point to notice: agent `zenith` declares nothing to the bridge. Its app is discoverable only
 * because the bridge fans the container's findIntent out to it — FDC3 bridging has no
 * `addIntentListener`, so fan-out IS discovery, in this direction as much as the other.
 *
 * Requires a dev bridge on :7346 (npm run bridge). Skipped when none is reachable.
 */
const BRIDGE_HTTP = 'http://localhost:7346';
const BUS_URL = 'ws://localhost:7346/bus';
const FDC3_URL = 'ws://localhost:7346/fdc3';

/**
 * Reachable AND on the dev ws hub. The transport check is not paranoia: `npm run up:openfin` runs
 * the bridge on the OpenFin container bus, where `/healthz` answers exactly as it does here but `/bus` does
 * not exist — this test's kernel stand-in would then hang on a fabric it can never join. A skip
 * says "wrong topology for this test"; a failure would say "the feature is broken", and only one
 * of those is true.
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
  console.warn('[kernel remote intents] no ws-hub bridge on :7346 — skipping (npm run bridge to enable)');
}

suite('the container asks the bridge about apps it cannot see', () => {
  let provider: Fdc3Agent;
  let interop: Interop;

  const ask = <T>(payload: unknown): Promise<T> =>
    interop.bus.request<T>(Fdc3RemoteTopics.remote, payload, { timeoutMs: 20000 });

  beforeAll(async () => {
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
            intents: [{ intent: 'ViewChart', contextType: 'fdc3.instrument' }],
          },
        ],
        onRaise: ({ context }) => {
          // Identifiers live under the required `id` map of an `fdc3.instrument`
          // (instrument.schema.json) — the shape the bridge's standard-context gate enforces.
          const ticker = String((context.id as Record<string, unknown> | undefined)?.ticker);
          if (ticker === 'BOOM') throw new Error('chart engine exploded');
          return { type: 'fdc3.chart', status: 'shown', ticker };
        },
      },
    });
    await provider.connect();
    // The provider's own app id: the bridge answers remote-intent requests from the provider only
    // (Bridge:KernelAppId), because only its broker originates them.
    interop = await connectInterop({ appId: 'platform-kernel', busUrl: BUS_URL });
  }, 30000);

  afterAll(async () => {
    await interop?.close();
    await provider?.close();
  });

  it('finds a peer agent’s app, stamped with the agent that owns it', async () => {
    const response = RemoteFindIntentResponseSchema.parse(
      await ask({
        type: 'fdc3.remote.findIntent',
        intent: 'ViewChart',
        context: { type: 'fdc3.instrument', id: { ticker: 'AAPL' } },
      }),
    );
    const app = response.appIntent.apps.find((a) => a.appId === 'zenith-charts');
    expect(app).toBeDefined();
    // The third addressing level: without `desktopAgent` the kernel could not route a raise back.
    expect(app?.desktopAgent).toBe(provider.assignedName);
    expect(response.sources?.some((s) => s.desktopAgent === provider.assignedName)).toBe(true);
  });

  it('answers findIntentsByContext across peers', async () => {
    const response = RemoteFindIntentsByContextResponseSchema.parse(
      await ask({
        type: 'fdc3.remote.findIntentsByContext',
        context: { type: 'fdc3.instrument', id: { ticker: 'AAPL' } },
      }),
    );
    expect(response.appIntents.some((ai) => ai.intent.name === 'ViewChart')).toBe(true);
  });

  it('raises at the peer’s app and gets BOTH phases in one bus response', async () => {
    const response = RemoteRaiseIntentResponseSchema.parse(
      await ask({
        type: 'fdc3.remote.raiseIntent',
        intent: 'ViewChart',
        context: { type: 'fdc3.instrument', id: { ticker: 'AAPL' } },
        app: { appId: 'zenith-charts', instanceId: 'chart-1', desktopAgent: provider.assignedName },
        source: { appId: 'fx-trader', instanceId: 'inst-1' },
      }),
    );
    // The collapse the bus forces (see protocol/fdc3Remote.ts): resolution and result together.
    expect(response.resolution?.source.appId).toBe('zenith-charts');
    expect(response.resolution?.source.desktopAgent).toBe(provider.assignedName);
    expect(response.result?.context?.status).toBe('shown');
    expect(response.error).toBeUndefined();
  });

  it('relays a rejecting remote handler as a result-phase FDC3 error literal', async () => {
    const response = RemoteRaiseIntentResponseSchema.parse(
      await ask({
        type: 'fdc3.remote.raiseIntent',
        intent: 'ViewChart',
        context: { type: 'fdc3.instrument', id: { ticker: 'BOOM' } },
        app: { appId: 'zenith-charts', instanceId: 'chart-1', desktopAgent: provider.assignedName },
      }),
    );
    // The literal survives the hop: a container app branches on it exactly as a bridged agent does.
    expect(response.error).toBe('IntentHandlerRejected');
    expect(response.errorPhase).toBe('result');
    expect(response.source?.desktopAgent).toBe(provider.assignedName);
  });

  it('refuses a raise at an agent that is not connected', async () => {
    const response = RemoteRaiseIntentResponseSchema.parse(
      await ask({
        type: 'fdc3.remote.raiseIntent',
        intent: 'ViewChart',
        context: { type: 'fdc3.instrument', id: { ticker: 'AAPL' } },
        app: { appId: 'ghost', desktopAgent: 'nobody-here' },
      }),
    );
    expect(response.error).toBe('DesktopAgentNotFound');
    expect(response.errorPhase).toBe('resolution');
  });

  it('returns an empty app list — not an error — when no peer registers the intent', async () => {
    // "No peer has it" is a normal answer here: the kernel merges this with the container's own
    // hits, and only the merged emptiness is a NoAppsFound.
    const response = RemoteFindIntentResponseSchema.parse(
      await ask({
        type: 'fdc3.remote.findIntent',
        intent: 'NoSuchIntent',
        context: { type: 'fdc3.instrument' },
      }),
    );
    expect(response.appIntent.apps).toHaveLength(0);
  });
});
