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
  const createPrivateChannel = native.fdc3.createPrivateChannel?.bind(native.fdc3);
  if (!createPrivateChannel) {
    logger.warn('native fabric cannot mint PrivateChannels — resource stays on the bus plane', { channelId });
    return undefined;
  }

  const log = logger.child({ channelId, plane: 'native-resource' });
  const intent = resourceStreamIntent(channelId);

  const live = new Set<Fdc3PrivateChannel>();
  // PCs currently contributing a unit of demand (an active context listener). Tracked
  // separately from `live` so unsubscribe-then-disconnect (the router's →0 teardown fires
  // BOTH) decrements at most once, and a re-listen after unsubscribe adds it back.
  const listening = new Set<Fdc3PrivateChannel>();
  let emit: ((count: number) => void) | undefined;
  let disposed = false;

  const recount = (): void => emit?.(listening.size);

  const wire = (): Promise<Fdc3Listener> => {
    const listenerPromise = native.fdc3.addIntentListener(intent, async () => {
      const pc = await createPrivateChannel();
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

  const listenerPromise = wire();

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
    dispose: () => {
      if (disposed) return;
      disposed = true;
      for (const pc of live) pc.disconnect?.();
      live.clear();
      listening.clear();
      // Await the held listener promise, then unsubscribe — swallow errors: teardown must not
      // throw, and a wire that never resolved has nothing to unsubscribe.
      void listenerPromise.then((l) => l.unsubscribe()).catch(() => undefined);
    },
  };
}
