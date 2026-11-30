import { z } from 'zod';
import { ErrorCodes, PlatformError } from '../errors.js';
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
 * Context-shaped envelope for a native intent RESULT, with two arms:
 *
 *   { type: 'platform.nativeResult', value?: <the handler's return> }   — success (value absent = void)
 *   { type: 'platform.nativeResult', fault: <SerializedError> }         — the handler failed
 *
 * Why an envelope at all: FDC3 2.0 intent results must be a Context (or a Channel), and a plain
 * JSON object without a `type` is dropped by the container's fabric (`getResult()` →
 * `NoResultReturned`). Handlers return arbitrary JSON, so the app-side native listener wraps every
 * result and the router unwraps it at the raise seam; neither side of the app/bridge contract
 * sees it.
 *
 * Why a FAULT ARM rather than letting the handler throw: the runtime's FDC3 2.0 listener wrapper
 * (OpenFin 44.146.101.5, `renderer-injectables/out/main.js`) turns a thrown handler into
 * `{ error: true }` on the raise's result topic, so the raiser's `getResult()` rejects with the bare
 * literal `IntentHandlerRejected` — the platform code and message are gone — and it re-throws into
 * the broker, whose `setIntentTarget` catches the failed delivery and marks that listener NOT
 * READY, parking every later raise of the intent at that app until the listener registers again.
 * A RETURNED value goes through untouched, so the listener returns its fault instead.
 *
 * Why the member is `fault` and never `error`: that same `getResult()` reads
 * `const { error } = result; if (error) throw new Error('IntentHandlerRejected')` BEFORE it
 * looks at `type`. A result carrying any truthy `error` member is rejected exactly like a thrown
 * handler, so an envelope spelled `error` would lose the code and message all over again. A
 * reimplementation on another Desktop Agent should check its own `getResult()` for reserved
 * members the same way.
 */
export const NATIVE_RESULT_TYPE = 'platform.nativeResult';

/** The wire form of a {@link PlatformError} inside the fault arm — `PlatformError.toJSON()`'s shape. */
const SerializedErrorSchema = z.object({
  code: z.string(),
  message: z.string(),
  details: z.record(z.string(), z.unknown()).optional(),
  retryable: z.boolean().optional(),
});

/** The envelope, both arms. A fault arm is recognised by a well-formed `fault`; anything else is the value arm. */
export const NativeResultEnvelopeSchema = z.union([
  z.object({ type: z.literal(NATIVE_RESULT_TYPE), fault: SerializedErrorSchema }),
  z.object({ type: z.literal(NATIVE_RESULT_TYPE), value: z.unknown().optional() }),
]);
export type NativeResultEnvelope = z.infer<typeof NativeResultEnvelopeSchema>;

export function wrapNativeResult(value: unknown): Record<string, unknown> {
  return value === undefined ? { type: NATIVE_RESULT_TYPE } : { type: NATIVE_RESULT_TYPE, value };
}

/**
 * The fault arm. A non-PlatformError becomes `HANDLER_ERROR` with its message, the same mapping
 * the bus applies to a throwing request handler, so a fault reads identically on both planes.
 */
export function wrapNativeFault(err: unknown): Record<string, unknown> {
  const fault = PlatformError.from(err, ErrorCodes.HandlerError).toJSON();
  // `details: undefined` would not survive a JSON hop anyway; leave it off so the envelope is what the wire carries.
  if (fault.details === undefined) delete fault.details;
  return { type: NATIVE_RESULT_TYPE, fault };
}

/**
 * Unwrap a native result: the value arm returns the value, the fault arm THROWS
 * `PlatformError.fromSerialized(fault)` so the caller gets the handler's own code and message.
 * Anything that is not the envelope passes through untouched (a foreign context, the bus plane).
 */
export function unwrapNativeResult(result: unknown): unknown {
  if (typeof result !== 'object' || result === null || (result as { type?: unknown }).type !== NATIVE_RESULT_TYPE) {
    return result;
  }
  const fault = SerializedErrorSchema.safeParse((result as { fault?: unknown }).fault);
  if (fault.success) throw PlatformError.fromSerialized(fault.data);
  return (result as { value?: unknown }).value;
}

/**
 * The reserved context member carrying a native raise's absolute deadline (epoch ms), stamped by
 * the router and stripped by the app's native listener before validation and the handler.
 *
 * It exists because the runtime cannot cancel a raise. Its `setIntentTarget` looks a target up by
 * window NAME, never rejects, and with no ready listener PARKS the intent; `intentHandlerRegistered`
 * later delivers the last parked one (OpenFin 44.146.101.5, `renderer-injectables/out/main.js`).
 * So a raise at an app whose listener is not ready answers TIMEOUT at the router's deadline and
 * can still run minutes later, after its caller has given up — an order ticket nobody is waiting
 * for. The deadline travels WITH the context, the one thing the runtime delivers verbatim, so the
 * receiving end can refuse a delivery that arrives too late. FDC3 base contexts are open
 * (`additionalProperties: true`), so the extra member is legal on the wire; the strip keeps it
 * out of app code. Clock skew is not a concern here: both ends run on one machine.
 */
export const NATIVE_DEADLINE_MEMBER = 'platform.deadline';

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
