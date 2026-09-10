import { connectPlatform, type PlatformClient } from '@platform/platform';
import { enableWebTracingFromEnv } from '@platform/telemetry-web';
import { createLogger, isOpenFin } from '@platform/interop';
import { pushActivity, update } from './store.js';
import { registerAllRungs } from './rungs/index.js';
import { resolveConfirmation } from './rungs/rung8-deferred-result.js';
import { askAgent } from './rungs/rung9-sampling.js';

/**
 * The Capability Gallery: a third demo app that is NOT a full-fat desk. Where fx-trader and
 * fx-sales concentrate every MCP capability into one integrated showcase, the gallery spreads
 * them across nine self-contained rungs — one registration method each — so an app team can
 * see the cost of each capability in isolation and where it is fine to stop. The rung modules
 * under src/rungs/ are the point; this file just connects and wires them.
 */
const APP_ID = 'capability-gallery';
const log = createLogger(APP_ID);

let clientPromise: Promise<PlatformClient> | undefined;

export function bootPlatform(): Promise<PlatformClient> {
  clientPromise ??= boot().catch((err) => {
    clientPromise = undefined;
    throw err;
  });
  return clientPromise;
}

async function boot(): Promise<PlatformClient> {
  // Off unless the environment says otherwise (VITE_CONSOLE_TRACES / VITE_OTLP_TRACES_URL).
  enableWebTracingFromEnv(APP_ID, import.meta.env);
  update({ busState: 'connecting' });
  const client = await connectPlatform({
    appId: APP_ID,
    appTitle: 'Capability Gallery',
    busUrl: (import.meta.env['VITE_BUS_URL'] as string | undefined) ?? 'ws://localhost:7346/bus',
    logger: log,
    // Under the container, the gallery's rung-2 intent handler is ALSO reachable over native
    // FDC3 via the kernel broker — no rung change. Omitted in dev so the option has no effect.
    ...(isOpenFin() ? { nativeBroker: { uuid: 'platform-kernel' } } : {}),
  });

  update({ busState: client.interop.bus.currentState, transportName: client.interop.transportName });
  client.interop.bus.events.on('stateChanged', ({ state }) => {
    update({ busState: state });
    pushActivity('bus', `bus ${state}`);
  });

  registerAllRungs(client);

  client
    .whenRegistered()
    .then((ack) => {
      update({ registration: ack.accepted ? 'registered' : 'error' });
      pushActivity('app', `registered ${ack.tools.length} tool(s), ${ack.resources.length} resource(s)`);
    })
    .catch(() => update({ registration: 'error' }));

  pushActivity('app', `connected via ${client.interop.transportName} transport`);
  return client;
}

// ---- UI actions (called from the React components) --------------------------------------
// Each resolves the booted client, then delegates to the owning rung — the rung keeps the
// logic; boot just supplies the client, mirroring the desks' action helpers.

export function approveConfirmation(): void {
  void bootPlatform().then((client) => resolveConfirmation(client, true));
}

export function denyConfirmation(): void {
  void bootPlatform().then((client) => resolveConfirmation(client, false));
}

export function askAgentAction(): void {
  void bootPlatform().then((client) => askAgent(client));
}
