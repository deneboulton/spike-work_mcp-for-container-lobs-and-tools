import { PlatformBus, type PlatformBusOptions } from './bus/bus.js';
import { IntentRouter } from './router/intents.js';
import { ChannelClient } from './router/channels.js';
import { BroadcastClient } from './router/broadcast.js';
import { OpenFinTransport, isOpenFin } from './transport/openfin.js';
import { attachNativeFdc3, type NativeFdc3 } from './transport/nativeFdc3.js';
import { WebSocketTransport } from './transport/websocket.js';
import type { Transport } from './transport/transport.js';
import { createLogger, type Logger } from './logger.js';
import { newId } from './ids.js';

export interface InteropOptions {
  appId: string;
  /**
   * Explicit transport override. When omitted, the OpenFin IAB is used if the app
   * is running inside a container (`fin` present), otherwise the dev WebSocket hub.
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
   */
  native?: NativeFdc3;
  close(): Promise<void>;
}

export const DEFAULT_BUS_URL = 'ws://localhost:7346/bus';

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
  const native = options.nativeBroker
    ? await attachNativeFdc3(options.nativeBroker.uuid, log.child({ area: 'native-fdc3' }))
    : undefined;

  return {
    bus,
    intents: new IntentRouter(bus),
    channels: new ChannelClient(bus, log.child({ area: 'channels' })),
    broadcast: new BroadcastClient(bus),
    transportName: transport.name,
    ...(native ? { native } : {}),
    close: async () => {
      // Release the interop client first (if the runtime offers it), then tear down the bus.
      // Both are best-effort — a disconnect fault must not block the bus close.
      if (native?.disconnect) {
        try {
          await native.disconnect();
        } catch (err) {
          log.warn('native fdc3 disconnect failed on close', { err: String(err) });
        }
      }
      await bus.close();
    },
  };
}
