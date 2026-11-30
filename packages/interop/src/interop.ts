import { PlatformBus, type PlatformBusOptions } from './bus/bus.js';
import { IntentRouter } from './router/intents.js';
import { ChannelClient } from './router/channels.js';
import { BroadcastClient } from './router/broadcast.js';
import { OpenFinTransport, isOpenFin } from './transport/openfin.js';
import { attachNativeFdc3, type NativeFdc3 } from './transport/nativeFdc3.js';
import { watchInteropBroker } from './transport/brokerLifecycle.js';
import { WebSocketTransport } from './transport/websocket.js';
import type { Transport } from './transport/transport.js';
import { createLogger, type Logger } from './logger.js';
import { TypedEmitter, type Unsubscribe } from './events.js';
import { backoffDelay, sleep } from './retry.js';
import { newId } from './ids.js';

export interface InteropOptions {
  appId: string;
  /**
   * Explicit transport override. When omitted, the container's bus hub (`OpenFinTransport`, a
   * client of the provider window's `platform-bus` channel) is used if the app is running inside
   * a container (`fin` present), otherwise the dev WebSocket hub. The provider window itself
   * passes its hub's in-process seat here.
   */
  transport?: Transport;
  /** Dev-mode hub URL (ignored when running under OpenFin). */
  busUrl?: string;
  /**
   * Opportunistically attach to the container's native FDC3 fabric via this kernel-owned
   * interop broker. When set AND running under OpenFin, `connectInterop` connects to the
   * broker and exposes the handle as {@link Interop.native}; anything else (dev browser,
   * broker unreachable) leaves `native` undefined — a NON-FATAL absence, never a boot failure.
   */
  nativeBroker?: { uuid: string };
  logger?: Logger;
  busOptions?: Partial<Omit<PlatformBusOptions, 'appId' | 'transport' | 'instanceId'>>;
}

export interface NativeEvents extends Record<string, unknown> {
  /**
   * A NEW native handle is in place and every listener wired against the previous one is dead.
   * Consumers must re-register whatever they had on the fabric — intent listeners, resource
   * planes, a cached handle of their own — reading {@link Interop.native}, which is already
   * updated when this fires.
   */
  rebound: { native: NativeFdc3 };
}

export interface Interop {
  bus: PlatformBus;
  intents: IntentRouter;
  channels: ChannelClient;
  broadcast: BroadcastClient;
  /** Which transport was selected ('openfin' | 'websocket' | custom). */
  transportName: string;
  /**
   * The container's native FDC3 fabric, when opportunistically attached (OpenFin +
   * `nativeBroker` given + broker reachable). Its presence is what lets an app's intent
   * handlers ALSO be reachable over a real `raiseIntent`, and the router deliver over it —
   * with the bus plane unchanged. Undefined everywhere else, which callers treat as "bus only".
   *
   * MUTABLE, and that is the contract: a handle is bound to the broker installation that
   * existed when it was obtained, so a provider restart replaces this value. Read it at the
   * moment of use (or re-read it on {@link nativeEvents} `rebound`); never cache it past a
   * rebind, because the old one fails by delivering nothing rather than by throwing.
   */
  native?: NativeFdc3;
  /** Fabric lifecycle for consumers that hold native wiring; see {@link NativeEvents}. */
  nativeEvents: TypedEmitter<NativeEvents>;
  close(): Promise<void>;
}

export const DEFAULT_BUS_URL = 'ws://localhost:7346/bus';

/**
 * How hard to try for a handle after the container broker announces a new installation.
 *
 * Bounded, unlike the bus's own infinite reconnect, because this is edge-triggered rather than
 * level-triggered: a provider that comes back later announces itself again and restarts the
 * ladder, so an unbounded loop here would only pile attempts onto an install that is genuinely
 * not accepting clients. The window is wide enough (~20s of full-jittered backoff) to cover a
 * provider window still finishing its own boot when its channel appears.
 */
const REBIND_ATTEMPTS = 8;
const REBIND_BASE_MS = 250;
const REBIND_CAP_MS = 4_000;

/**
 * Entry point for apps: connects to the platform fabric (retrying forever) and
 * returns the interop surface. Resolves once the first session is established.
 */
export async function connectInterop(options: InteropOptions): Promise<Interop> {
  const log = options.logger ?? createLogger('interop', { appId: options.appId });
  const instanceId = newId();

  let transport = options.transport;
  if (!transport) {
    transport = isOpenFin()
      ? new OpenFinTransport(instanceId, log.child({ transport: 'openfin' }))
      : new WebSocketTransport({
          url: options.busUrl ?? DEFAULT_BUS_URL,
          logger: log.child({ transport: 'websocket' }),
        });
  }

  const bus = new PlatformBus({
    appId: options.appId,
    instanceId,
    transport,
    logger: log,
    ...options.busOptions,
  });

  await bus.start();

  // Opportunistic, non-fatal: a container running the kernel broker gets a native FDC3
  // handle; everywhere else this resolves undefined and the app is bus-only. Awaited (not
  // fire-and-forget) so `interop.native` is settled before any registration wires listeners.
  const nativeLog = log.child({ area: 'native-fdc3' });
  const native = options.nativeBroker ? await attachNativeFdc3(options.nativeBroker.uuid, nativeLog) : undefined;

  let unwatchBroker: Unsubscribe | undefined;

  const interop: Interop = {
    bus,
    intents: new IntentRouter(bus),
    channels: new ChannelClient(bus, log.child({ area: 'channels' })),
    broadcast: new BroadcastClient(bus),
    transportName: transport.name,
    nativeEvents: new TypedEmitter<NativeEvents>(),
    close: async () => {
      unwatchBroker?.();
      interop.nativeEvents.removeAll();
      // Release the interop client first (if the runtime offers it), then tear down the bus.
      // Both are best-effort — a disconnect fault must not block the bus close.
      await releaseNative(interop.native, nativeLog);
      await bus.close();
    },
  };
  if (native) interop.native = native;

  // A native handle is bound to ONE broker installation (see `Interop.native`). When the
  // container's broker is reinstalled — the provider window reloaded, or the runtime restarted
  // it — the handle we hold keeps accepting calls and delivering nothing, which is the single
  // least diagnosable failure in this system. Watching the broker's own channel provider turns
  // that into an event, and re-attaching turns the event into a repair: the same shape
  // `connectPlatform` already uses one layer up, where a new bridge session invalidates the
  // registration and the sync loop re-sends it.
  if (options.nativeBroker) {
    const brokerUuid = options.nativeBroker.uuid;
    let rebinding = false;
    const rebind = async (): Promise<void> => {
      if (rebinding) return; // single-flight: a burst of installs is one repair
      rebinding = true;
      try {
        await releaseNative(interop.native, nativeLog);
        for (let attempt = 0; attempt < REBIND_ATTEMPTS; attempt++) {
          const next = await attachNativeFdc3(brokerUuid, nativeLog);
          if (next) {
            interop.native = next;
            nativeLog.warn('native fdc3 re-attached after the container broker restarted', { brokerUuid, attempt });
            interop.nativeEvents.emit('rebound', { native: next });
            return;
          }
          await sleep(backoffDelay(attempt, { baseMs: REBIND_BASE_MS, capMs: REBIND_CAP_MS }));
        }
        nativeLog.error(
          'container broker restarted but no native handle could be obtained — this app is bus-plane only ' +
            'until the broker announces itself again',
          { brokerUuid, attempts: REBIND_ATTEMPTS },
        );
      } finally {
        rebinding = false;
      }
    };
    unwatchBroker = watchInteropBroker(brokerUuid, { onInstalled: () => void rebind() }, nativeLog);
  }

  return interop;
}

/** Best-effort release of an interop client; a handle bound to a dead provider often faults. */
async function releaseNative(native: NativeFdc3 | undefined, log: Logger): Promise<void> {
  if (!native?.disconnect) return;
  try {
    await native.disconnect();
  } catch (err) {
    log.warn('native fdc3 disconnect failed', { err: String(err) });
  }
}
