import { createLogger, type Logger } from '../logger.js';
import { withTimeout } from '../retry.js';
import { getOpenFin, isOpenFin } from './openfin.js';

/**
 * Structural typing for the sliver of OpenFin's Interop/FDC3 surface the native
 * intent binding uses. Same house rule as {@link ./openfin.ts}: we deliberately do
 * NOT depend on @openfin/core types — the surface we touch (connect to a broker, get
 * an FDC3 2.0 handle, add one intent listener, raise one intent) is tiny and stable,
 * and typing it structurally keeps the container SDK out of the dependency graph.
 *
 * OpenFin ships the FDC3 **2.0-level** API (the `on*` function forms; no
 * `addEventListener`); this subset is exactly what the intent leg needs and nothing more.
 */
export interface Fdc3Listener {
  unsubscribe(): void;
}

/** Metadata FDC3 2.0 hands an intent listener alongside the context (its `source` is the raiser). */
export interface Fdc3IntentMetadata {
  source?: { appId: string; name?: string };
}

export interface Fdc3IntentResolution {
  getResult(): Promise<unknown>;
}

/**
 * FDC3 2.0 PrivateChannel — the per-consumer stream primitive the demand-driven resource plane
 * rides (spike: docs/spikes/resource-lifecycle-channels.md). OpenFin ships the 2.0-level `on*`
 * function forms (no 2.2 `addEventListener`); we type exactly the sliver both ends touch. The
 * PROVIDER (an app) observes lifecycle — `onAddContextListener` (a consumer started listening,
 * demand +1), `onUnsubscribe`/`onDisconnect` (stopped / gone, demand −1) — and `broadcast`s
 * data. The CONSUMER (the router) `addContextListener`s for data and, when the last MCP
 * subscriber leaves, `disconnect`s. The lifecycle getters are optional for the same reason
 * `getFDC3Sync?`/`disconnect?` are above: a bare handle may omit them, so the caller probes and
 * degrades rather than assuming the whole surface exists.
 */
export interface Fdc3PrivateChannel {
  /** CONSUMER side: listen for contexts of a type (`null` = any); resolves to a removable listener. */
  addContextListener(
    contextType: string | null,
    handler: (context: Record<string, unknown>) => void,
  ): Promise<Fdc3Listener>;
  /** Push a context to the other end (provider→consumer for data). */
  broadcast(context: Record<string, unknown>): void;
  /** PROVIDER side: a consumer added a context listener — it is now demanding data (+1). */
  onAddContextListener?(handler: (contextType?: string) => void): Fdc3Listener;
  /** PROVIDER side: a consumer removed its listener — demand −1 (may re-listen later). */
  onUnsubscribe?(handler: (contextType?: string) => void): Fdc3Listener;
  /** PROVIDER side: the consumer disconnected entirely (window closed / explicit) — demand −1. */
  onDisconnect?(handler: () => void): Fdc3Listener;
  /** CONSUMER side: release the channel (provider-side this fires `onDisconnect`). */
  disconnect?(): void;
}

/** The FDC3 2.0 subset consumed by the platform client (listeners) and the router (raises). */
export interface Fdc3Subset {
  addIntentListener(
    intent: string,
    handler: (context: Record<string, unknown>, metadata?: Fdc3IntentMetadata) => Promise<unknown> | unknown,
  ): Promise<Fdc3Listener>;
  raiseIntent(
    intent: string,
    context: Record<string, unknown>,
    target?: { appId: string },
  ): Promise<Fdc3IntentResolution>;
  /**
   * PROVIDER side: mint a fresh PrivateChannel to hand back as an intent result (the only
   * handover shape the FDC3 spec gives a PC). Optional — a handle without it leaves an app on
   * the bus plane for resources (probe-and-degrade). Used only by the resource-stream leg.
   */
  createPrivateChannel?(): Promise<Fdc3PrivateChannel>;
}

/**
 * The reserved, per-channel intent that carries a demand-driven resource stream. FDC3 intent
 * names are free-form strings, so suffixing the channelId makes each stream intent unique — the
 * kernel broker resolves its owner from the registry with no new wire shape (ARCHITECTURE:
 * "Native resource streaming (Stage 4B)").
 */
export const RESOURCE_STREAM_INTENT_PREFIX = 'platform.GetResourceStream:';

/** Build the reserved resource-stream intent name for a channel. */
export function resourceStreamIntent(channelId: string): string {
  return `${RESOURCE_STREAM_INTENT_PREFIX}${channelId}`;
}

/** Recover the channelId a resource-stream intent carries, or `undefined` if it is not one. */
export function resourceStreamChannelId(intent: string): string | undefined {
  return intent.startsWith(RESOURCE_STREAM_INTENT_PREFIX)
    ? intent.slice(RESOURCE_STREAM_INTENT_PREFIX.length)
    : undefined;
}

/** contextType of the request context the router raises to open a stream. */
export const RESOURCE_REQUEST_CONTEXT = 'platform.resource.request';

/** contextType of each data context the provider broadcasts on the PrivateChannel. */
export const RESOURCE_DATA_CONTEXT = 'platform.resource.data';

/** An OpenFin InteropClient — the handle a `connectSync` yields. Both handle-getters are probed. */
interface InteropClient {
  getFDC3Sync?(version: string): Fdc3Subset;
  getFDC3?(version: string): Promise<Fdc3Subset>;
  disconnect?(): Promise<void>;
}

interface FinInterop {
  Interop: {
    connectSync(brokerUuid: string, options: Record<string, unknown>): InteropClient;
  };
}

/**
 * The attached native fabric: the FDC3 handle the consumer wires against, plus the
 * broker identity it belongs to. `disconnect` (present only if the runtime exposes it)
 * lets {@link ./interop.ts}'s `close()` release the interop client. The consumer surface
 * is deliberately just `fdc3` + `brokerUuid`; disposal is a hidden concern of the owner.
 */
export interface NativeFdc3 {
  fdc3: Fdc3Subset;
  brokerUuid: string;
  disconnect?: () => Promise<void>;
}

/**
 * Context-shaped envelope for a native intent RESULT. FDC3 2.0 intent results must be a
 * Context (or a Channel) — a plain JSON object without a `type` field is dropped by the
 * container's fabric (`getResult()` → "NoResultReturned"). Handlers return arbitrary
 * JSON, so the app-side native listener wraps every result in this envelope and the
 * router unwraps it at the raise seam; neither side of the app/bridge contract sees it.
 */
export const NATIVE_RESULT_TYPE = 'platform.nativeResult';

export function wrapNativeResult(value: unknown): Record<string, unknown> {
  return value === undefined ? { type: NATIVE_RESULT_TYPE } : { type: NATIVE_RESULT_TYPE, value };
}

export function unwrapNativeResult(result: unknown): unknown {
  if (
    typeof result === 'object' &&
    result !== null &&
    (result as { type?: unknown }).type === NATIVE_RESULT_TYPE
  ) {
    return (result as { value?: unknown }).value;
  }
  return result;
}

/** How long we give the broker to answer before treating it as absent (see below). */
const CONNECT_TIMEOUT_MS = 3_000;

/**
 * OPPORTUNISTIC attach to the container's native FDC3 fabric via a kernel-owned interop
 * broker. Returns `undefined` — never throws — whenever the native fabric isn't there:
 * not under OpenFin, the broker is unreachable, or no FDC3 handle can be obtained. Absence
 * is a NORMAL mode (dev/browser, app-direct topology, a bare platform), not an error, so
 * callers degrade to the bus path on `undefined` rather than handling a rejection.
 *
 * The connect is bounded by a timeout because `fin.Interop.connectSync` to a missing broker
 * can hang OR throw depending on runtime version — both must collapse to `undefined` with a
 * warning, so a container that happens not to run the kernel broker never wedges an app's boot.
 */
export async function attachNativeFdc3(brokerUuid: string, logger?: Logger): Promise<NativeFdc3 | undefined> {
  const log = logger ?? createLogger('native-fdc3');
  if (!isOpenFin()) return undefined;

  const fin = getOpenFin() as unknown as Partial<FinInterop>;
  if (!fin.Interop || typeof fin.Interop.connectSync !== 'function') {
    log.warn('native fdc3 unavailable: fin.Interop.connectSync is missing');
    return undefined;
  }

  try {
    return await withTimeout(probe(fin as FinInterop, brokerUuid), CONNECT_TIMEOUT_MS, 'native fdc3 attach');
  } catch (err) {
    log.warn('native fdc3 attach failed — falling back to the bus plane', { brokerUuid, err: String(err) });
    return undefined;
  }
}

async function probe(fin: FinInterop, brokerUuid: string): Promise<NativeFdc3 | undefined> {
  const client = fin.Interop.connectSync(brokerUuid, {});
  let fdc3: Fdc3Subset | undefined;
  try {
    fdc3 = await getFdc3Handle(client);
  } finally {
    // Half-attached is the leak path: the interop client connected but no FDC3 handle
    // materialised (or the getter threw). Nobody will ever own this client — `interop.close()`
    // only releases what `attachNativeFdc3` RETURNED — so release it here.
    if (!fdc3) await client.disconnect?.().catch(() => undefined);
  }
  if (!fdc3) return undefined;
  return {
    fdc3,
    brokerUuid,
    ...(typeof client.disconnect === 'function' ? { disconnect: () => client.disconnect!() } : {}),
  };
}

/**
 * Probe both handle shapes: newer runtimes expose `getFDC3Sync('2.0')`, older ones only an
 * async `getFDC3('2.0')`. Prefer the sync form; fall back to the async one; give up if neither
 * exists (the caller then degrades to the bus plane).
 */
async function getFdc3Handle(client: InteropClient): Promise<Fdc3Subset | undefined> {
  if (typeof client.getFDC3Sync === 'function') return client.getFDC3Sync('2.0');
  if (typeof client.getFDC3 === 'function') return client.getFDC3('2.0');
  return undefined;
}
