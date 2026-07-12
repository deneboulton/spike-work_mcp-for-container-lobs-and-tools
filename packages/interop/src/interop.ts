import { PlatformBus, type PlatformBusOptions } from './bus/bus.js';
import { IntentRouter } from './router/intents.js';
import { ChannelClient } from './router/channels.js';
import { BroadcastClient } from './router/broadcast.js';
import { OpenFinTransport, isOpenFin } from './transport/openfin.js';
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

  return {
    bus,
    intents: new IntentRouter(bus),
    channels: new ChannelClient(bus, log.child({ area: 'channels' })),
    broadcast: new BroadcastClient(bus),
    transportName: transport.name,
    close: () => bus.close(),
  };
}
