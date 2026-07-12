import type { PlatformBus } from '../bus/bus.js';
import {
  ChannelMessageSchema,
  ChannelSnapshotRequestSchema,
  type ChannelData,
  type ChannelSnapshotResponse,
} from '../protocol/messages.js';
import { Topics } from '../protocol/envelope.js';
import { IGNORE_REQUEST } from '../bus/bus.js';
import { createLogger, type Logger } from '../logger.js';
import type { Unsubscribe } from '../events.js';

export type ChannelDataListener = (data: unknown, meta: { channelId: string; publishedAt: number; from: string }) => void;
export type ListenerCountListener = (count: number) => void;
export type SnapshotProvider = () => Promise<unknown> | unknown;

/**
 * Channel interop over the platform bus. A channel is a named stream:
 * producers `publish`, consumers `onData`. The bridge emits `channel.listeners`
 * lifecycle messages as MCP resource subscribers come and go, and round-trips
 * `channel.snapshot` requests for reads — `serveSnapshots` answers those.
 */
export class ChannelClient {
  private readonly log: Logger;

  constructor(
    private readonly bus: PlatformBus,
    logger?: Logger,
  ) {
    this.log = logger ?? createLogger('channels');
  }

  publish(channelId: string, data: unknown): void {
    const msg: ChannelData = { type: 'channel.data', channelId, data, publishedAt: Date.now() };
    this.bus.publish(Topics.channel(channelId), msg);
  }

  onData(channelId: string, listener: ChannelDataListener): Unsubscribe {
    return this.bus.subscribe(Topics.channel(channelId), (env) => {
      const parsed = ChannelMessageSchema.safeParse(env.payload);
      if (!parsed.success || parsed.data.type !== 'channel.data') return;
      if (parsed.data.channelId !== channelId) return;
      listener(parsed.data.data, {
        channelId,
        publishedAt: parsed.data.publishedAt,
        from: env.source.appId,
      });
    });
  }

  /** Observe MCP-subscriber lifecycle for a channel (0→1: start producing; →0: stop). */
  onListenerCount(channelId: string, listener: ListenerCountListener): Unsubscribe {
    return this.bus.subscribe(Topics.channel(channelId), (env) => {
      const parsed = ChannelMessageSchema.safeParse(env.payload);
      if (!parsed.success || parsed.data.type !== 'channel.listeners') return;
      if (parsed.data.channelId !== channelId) return;
      listener(parsed.data.count);
    });
  }

  /** Answer snapshot (resources/read) requests for a channel this app produces. */
  serveSnapshots(channelId: string, provider: SnapshotProvider): Unsubscribe {
    return this.bus.handleRequests(Topics.channel(channelId), async (payload) => {
      const parsed = ChannelSnapshotRequestSchema.safeParse(payload);
      if (!parsed.success || parsed.data.channelId !== channelId) return IGNORE_REQUEST;
      const data = await provider();
      const response: ChannelSnapshotResponse = { data, asOf: Date.now() };
      return response;
    });
  }
}
