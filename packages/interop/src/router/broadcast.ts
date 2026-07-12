import type { PlatformBus } from '../bus/bus.js';
import { BroadcastSchema, ContextSchema, type Context } from '../protocol/messages.js';
import { Topics } from '../protocol/envelope.js';
import type { Unsubscribe } from '../events.js';

export type ContextListener = (context: Context, meta: { from: string }) => void;

/**
 * FDC3-like context broadcast: fire-and-forget, fan-out to every listener of the
 * context type. One topic per context type keeps transports' topic filters useful.
 */
export class BroadcastClient {
  constructor(private readonly bus: PlatformBus) {}

  broadcast(context: Context): void {
    const valid = ContextSchema.parse(context);
    this.bus.publish(Topics.broadcast(valid.type), { type: 'broadcast', context: valid });
  }

  addContextListener(contextType: string, listener: ContextListener): Unsubscribe {
    return this.bus.subscribe(Topics.broadcast(contextType), (env) => {
      const parsed = BroadcastSchema.safeParse(env.payload);
      if (!parsed.success || parsed.data.context.type !== contextType) return;
      listener(parsed.data.context, { from: env.source.appId });
    });
  }
}
