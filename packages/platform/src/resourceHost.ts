import type { ChannelClient, Logger, Unsubscribe } from '@platform/interop';
import { createLogger } from '@platform/interop';

export interface ResourceHostHandle<T> {
  /** Push a data update onto the channel (bridge caches it and notifies MCP subscribers). */
  publish(data: T): void;
  /** True while the producer is running (at least one MCP subscriber). */
  readonly producing: boolean;
  dispose(): void;
}

/**
 * The signal that drives the producer's 0→1 / →0 lifecycle. The DEFAULT source is the bridge's
 * bus `channel.listeners` count (today's behaviour, byte-identical). Under the container the
 * platform client injects a native source instead, driven by PrivateChannel lifecycle — so the
 * SAME host logic (`start` on first demand, stop on last) reads its demand from whichever plane
 * is delivering. The two are mutually exclusive on purpose: under the native plane the router is
 * itself a bus subscriber, so reacting to both the bus count AND the PC events would double-count
 * one logical consumer (see ARCHITECTURE "Native resource streaming (Stage 4B)").
 */
export interface DemandSource {
  /**
   * Begin observing demand. `onCount` is invoked with the current subscriber count whenever it
   * changes; the host starts the producer on the 0→1 edge and stops it on →0. Returns an
   * unsubscribe that stops the observation.
   */
  observe(onCount: (count: number) => void): Unsubscribe;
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
  /**
   * Overrides the demand signal. Absent → the bus `channel.listeners` count (the bridge is the
   * only subscriber-count authority the MCP side sees). Present → that source drives the
   * producer instead, and the bus count is observed only to be logged and ignored (the
   * arbitration seam that keeps the native and bus planes from double-counting).
   */
  demand?: DemandSource;
  /**
   * REPLACES the bus publish as the data plane: every published datum goes here (the native
   * plane fans it out to the live PrivateChannels; the router republishes the single bus
   * copy). Absent → data publishes to the bus channel directly. Exactly one bus copy per
   * datum either way — both planes publishing would double every MCP-side notification.
   */
  onPublish?: (data: T) => void;
  logger?: Logger;
}

/** The default demand source: the bridge-authored bus `channel.listeners` count for the channel. */
function busListenerDemand(channels: ChannelClient, channelId: string): DemandSource {
  return { observe: (onCount) => channels.onListenerCount(channelId, onCount) };
}

/**
 * Hosts a channel-backed MCP resource on the app side:
 * - serves `channel.snapshot` requests (resources/read),
 * - watches a {@link DemandSource} and starts/stops the producer so data only flows while
 *   someone is actually subscribed.
 *
 * The demand signal is injectable (default: the bus listener count) so the container's native
 * PrivateChannel lifecycle can drive the exact same producer contract — apps never see which
 * plane is in charge.
 */
export function hostResource<T>(channels: ChannelClient, spec: ResourceHostSpec<T>): ResourceHostHandle<T> {
  const log = (spec.logger ?? createLogger('resource-host')).child({ channelId: spec.channelId });
  let stop: (() => void) | undefined;
  let lastCount = 0;
  let disposed = false;

  const publish = (data: T): void => {
    if (disposed) return;
    // Exactly ONE bus copy per datum, whichever plane is in charge. Bus plane: publish to
    // the bus channel (the bridge caches + notifies on it). Native plane (an injected
    // demand source): the datum rides the PrivateChannels ONLY — the router republishes it
    // onto the bus as the single copy, so publishing here too would double every
    // resources/updated the MCP side sees.
    if (spec.onPublish) spec.onPublish(data);
    else channels.publish(spec.channelId, data);
  };

  const react = (count: number): void => {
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
  };

  const demand = spec.demand ?? busListenerDemand(channels, spec.channelId);
  const subs: Unsubscribe[] = [channels.serveSnapshots(spec.channelId, spec.snapshot), demand.observe(react)];

  // Under an INJECTED (native) demand source the bridge's bus count still arrives — the router
  // joined the bus channel to republish data, but the count itself only ever reflects MCP-side
  // subscribers (the bridge is its sole authority). Observe it purely to log; reacting to it as
  // well would double-count one consumer against the native PC lifecycle.
  if (spec.demand) {
    subs.push(
      channels.onListenerCount(spec.channelId, (count) =>
        log.debug('bus listener count ignored under native plane', { count }),
      ),
    );
  }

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
