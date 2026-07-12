import type { ChannelClient, Logger, Unsubscribe } from '@platform/interop';
import { createLogger } from '@platform/interop';

export interface ResourceHostHandle<T> {
  /** Push a data update onto the channel (bridge caches it and notifies MCP subscribers). */
  publish(data: T): void;
  /** True while the producer is running (at least one MCP subscriber). */
  readonly producing: boolean;
  dispose(): void;
}

export interface ResourceHostSpec<T> {
  channelId: string;
  /** Answers resources/read: the current state of the resource. */
  snapshot: () => T | Promise<T>;
  /**
   * Producer lifecycle. Called when the MCP subscriber count goes 0→1 with a
   * `publish` function; must return a stop function, called when the count
   * returns to 0. Omit for resources that only publish ad hoc (via the handle).
   */
  start?: (publish: (data: T) => void) => () => void;
  logger?: Logger;
}

/**
 * Hosts a channel-backed MCP resource on the app side:
 * - serves `channel.snapshot` requests (resources/read),
 * - watches `channel.listeners` lifecycle and starts/stops the producer so data
 *   only flows while someone is actually subscribed.
 */
export function hostResource<T>(channels: ChannelClient, spec: ResourceHostSpec<T>): ResourceHostHandle<T> {
  const log = (spec.logger ?? createLogger('resource-host')).child({ channelId: spec.channelId });
  let stop: (() => void) | undefined;
  let lastCount = 0;
  let disposed = false;

  const publish = (data: T): void => {
    if (disposed) return;
    channels.publish(spec.channelId, data);
  };

  const subs: Unsubscribe[] = [
    channels.serveSnapshots(spec.channelId, spec.snapshot),
    channels.onListenerCount(spec.channelId, (count) => {
      if (disposed) return;
      if (count > 0 && lastCount === 0 && spec.start && !stop) {
        log.info('first subscriber; starting producer', { count });
        try {
          stop = spec.start(publish);
        } catch (err) {
          log.error('producer start failed', { err: String(err) });
        }
      } else if (count === 0 && stop) {
        log.info('last subscriber left; stopping producer', {});
        safeStop();
      }
      lastCount = count;
    }),
  ];

  function safeStop(): void {
    const s = stop;
    stop = undefined;
    if (!s) return;
    try {
      s();
    } catch (err) {
      log.error('producer stop failed', { err: String(err) });
    }
  }

  return {
    publish,
    get producing() {
      return stop !== undefined;
    },
    dispose() {
      if (disposed) return;
      disposed = true;
      safeStop();
      for (const off of subs) off();
    },
  };
}
