import {
  RESOURCE_DATA_CONTEXT,
  resourceStreamIntent,
  type Fdc3Listener,
  type Fdc3PrivateChannel,
  type Logger,
  type NativeFdc3,
} from '@platform/interop';
import type { DemandSource } from './resourceHost.js';

/**
 * The app-side native delivery plane for ONE channel-backed resource. It owns everything the
 * container-native leg needs, so {@link hostResource} stays plane-agnostic:
 *
 * - a {@link DemandSource} the host arbitrates on (PrivateChannel lifecycle → subscriber count),
 * - a {@link broadcast} tap the host calls for every published datum (fan-out to live PCs),
 * - {@link dispose} to unwire the reserved intent and disconnect any live PCs.
 *
 * The reserved intent `platform.GetResourceStream:<channelId>` is wired on the native fabric at
 * construction; each raise (from the router, brokered by the kernel) mints a fresh PrivateChannel
 * handed back as the intent RESULT — the only handover shape the FDC3 spec gives a PC. That PC's
 * own lifecycle then becomes the demand edge: a consumer that connects but never listens adds no
 * demand (the +1 is on `onAddContextListener`, not on handover — need 3 in the spike).
 */
export interface NativeResourcePlane<T> {
  readonly demand: DemandSource;
  /** Mirror one published datum to every live PrivateChannel. */
  broadcast(data: T): void;
  /**
   * Move this plane onto a replacement fabric after the container's broker was reinstalled.
   * The plane's IDENTITY survives — `hostResource` holds this `demand` object and this
   * `broadcast` tap for the life of the resource, so re-creating the plane would mean
   * re-creating the host and losing its producer state.
   */
  rebind(native: NativeFdc3): void;
  dispose(): void;
}

/**
 * Build the native resource plane for `channelId`, or `undefined` when the fabric cannot mint
 * PrivateChannels (a handle without `createPrivateChannel`) — in which case the resource simply
 * stays on the bus plane. Never throws: a failure to wire the intent listener is logged and the
 * bus plane is left untouched.
 */
export function createNativeResourcePlane<T>(
  native: NativeFdc3,
  channelId: string,
  logger: Logger,
): NativeResourcePlane<T> | undefined {
  if (!native.fdc3.createPrivateChannel) {
    logger.warn('native fabric cannot mint PrivateChannels — resource stays on the bus plane', { channelId });
    return undefined;
  }

  const log = logger.child({ channelId, plane: 'native-resource' });
  const intent = resourceStreamIntent(channelId);

  // The fabric is a moving target (see `Interop.native`), so `wire` and `broadcast` read it
  // through this binding rather than closing over the handle they were built with.
  let fabric = native;

  const live = new Set<Fdc3PrivateChannel>();
  // PCs currently contributing a unit of demand (an active context listener). Tracked
  // separately from `live` so unsubscribe-then-disconnect (the router's →0 teardown fires
  // BOTH) decrements at most once, and a re-listen after unsubscribe adds it back.
  const listening = new Set<Fdc3PrivateChannel>();
  let emit: ((count: number) => void) | undefined;
  let disposed = false;

  const recount = (): void => emit?.(listening.size);

  const wire = (): Promise<Fdc3Listener> => {
    const listenerPromise = fabric.fdc3.addIntentListener(intent, async () => {
      // Never throw from a native listener: the runtime marks a listener whose handler throws as
      // NOT READY and parks every later raise at it, so one failed channel would leave the stream
      // unreachable for good. No result reads to the router as a failed handover, which it retries.
      let pc: Fdc3PrivateChannel;
      try {
        pc = await fabric.fdc3.createPrivateChannel!();
      } catch (err) {
        log.warn('PrivateChannel creation failed; answering the handover with no result', { err: String(err) });
        return undefined;
      }
      if (disposed) {
        pc.disconnect?.();
        return pc;
      }
      live.add(pc);
      pc.onAddContextListener?.(() => {
        if (!disposed && !listening.has(pc)) {
          listening.add(pc);
          recount();
        }
      });
      pc.onUnsubscribe?.(() => {
        if (listening.delete(pc)) recount();
      });
      pc.onDisconnect?.(() => {
        live.delete(pc);
        if (listening.delete(pc)) recount();
      });
      // Intent-result handover: the router awaits getResult() to receive this channel.
      return pc;
    });
    listenerPromise.catch((err) =>
      log.warn('native resource intent wiring failed; bus plane unaffected', { err: String(err) }),
    );
    return listenerPromise;
  };

  let listenerPromise = wire();

  /** Drop every PrivateChannel and the intent listener; optionally report the demand collapse. */
  const releaseFabric = (reportDemand: boolean): void => {
    for (const pc of live) {
      try {
        pc.disconnect?.();
      } catch {
        // A PC minted on a fabric that has gone away faults on disconnect; it is already dead.
      }
    }
    live.clear();
    const hadDemand = listening.size > 0;
    listening.clear();
    if (reportDemand && hadDemand) recount();
    void listenerPromise.then((l) => l.unsubscribe()).catch(() => undefined);
  };

  return {
    demand: {
      observe: (onCount) => {
        emit = onCount;
        onCount(listening.size); // seed with the current demand
        return () => {
          if (emit === onCount) emit = undefined;
        };
      },
    },
    broadcast: (data) => {
      if (disposed) return;
      const context = { type: RESOURCE_DATA_CONTEXT, channelId, data };
      for (const pc of live) {
        try {
          pc.broadcast(context);
        } catch (err) {
          log.warn('PrivateChannel broadcast failed', { err: String(err) });
        }
      }
    },
    rebind: (next) => {
      if (disposed) return;
      // Every PrivateChannel minted on the old fabric died with its provider, and so did the
      // demand each one represented. Reporting the collapse is what stops the producer; the
      // router re-raises the stream intent when MCP demand next crosses ≥1, which mints fresh
      // PCs on the new fabric and drives the count back up.
      releaseFabric(true);
      fabric = next;
      listenerPromise = wire();
      log.info('native resource plane rebound onto the replacement fabric');
    },
    dispose: () => {
      if (disposed) return;
      disposed = true;
      // Teardown reports nothing: the host is going away with us, so a demand edge on the way
      // out would only restart a producer nobody is left to consume.
      releaseFabric(false);
    },
  };
}
