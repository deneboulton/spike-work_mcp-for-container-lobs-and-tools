import { createLogger, type Logger } from '../logger.js';
import type { Unsubscribe } from '../events.js';
import { getOpenFin, isOpenFin } from './openfin.js';

/**
 * The container's interop broker, observed as what it actually is: an IAB **channel provider**.
 *
 * `fin.Platform.init` does not install a broker itself — it delegates to
 * `fin.Interop.init(fin.me.uuid, override)`, whose first act is
 * `fin.InterApplicationBus.Channel.create('interop-broker-' + uuid)`
 * (`node_modules/openfin-adapter/src/api/interop/Factory.js`, `InteropModule.init`). Every
 * `fin.Interop.connectSync(brokerUuid)` an app makes is therefore a channel CLIENT of that one
 * provider, and the binding is to the provider *instance*, not to the uuid: when the provider
 * window reloads, the client keeps talking to a channel nobody serves any more. Nothing throws,
 * nothing logs, and a raised intent simply never arrives — the failure mode this module exists
 * to convert into an event.
 *
 * Naming the channel is what makes both halves of that fix possible with the runtime's own
 * facts rather than a guess: the provider's EXISTENCE answers "is a broker already installed",
 * and its (re-)CREATION is the runtime announcing that every client bound to the previous one is
 * now bound to a corpse. Both are read through `fin.InterApplicationBus.Channel`, typed
 * structurally here for the same reason `./openfin.ts` and `./nativeFdc3.ts` do it — the
 * container SDK stays out of the dependency graph.
 */
export function interopBrokerChannelName(brokerUuid: string): string {
  return `interop-broker-${brokerUuid}`;
}

/** A channel lifecycle event; only its `channelName` is load-bearing here. */
interface ChannelEvent {
  channelName?: unknown;
}

type ChannelListener = (event: ChannelEvent) => void;

/**
 * The sliver of `fin.InterApplicationBus.Channel` this module touches. `on`/`removeListener`
 * come from the adapter's `EmitterBase` and both answer a promise; `getAllChannels` answers the
 * live `ProviderIdentity[]`, each carrying the `channelName` matched below
 * (`openfin-adapter/src/api/interappbus/channel/index.d.ts`).
 */
interface FinWithChannel {
  InterApplicationBus?: {
    Channel?: {
      getAllChannels?(): Promise<ChannelEvent[]>;
      on?(eventType: string, listener: ChannelListener): Promise<unknown>;
      removeListener?(eventType: string, listener: ChannelListener): Promise<unknown>;
    };
  };
}

function channelApi(): NonNullable<NonNullable<FinWithChannel['InterApplicationBus']>['Channel']> | undefined {
  if (!isOpenFin()) return undefined;
  return (getOpenFin() as unknown as FinWithChannel).InterApplicationBus?.Channel;
}

/**
 * Whether a broker is already installed for `brokerUuid`.
 *
 * Tri-state on purpose. `'unknown'` (no container, or a runtime whose Channel API we cannot
 * read) is NOT `'absent'`: the one caller is the kernel deciding whether to refuse its own
 * installation, and turning "I could not look" into "nothing is there" would reintroduce the
 * silent failure at the exact spot meant to end it. Never throws — a probe that faults is
 * `'unknown'`.
 */
export async function probeInteropBroker(
  brokerUuid: string,
  logger?: Logger,
): Promise<'installed' | 'absent' | 'unknown'> {
  const log = logger ?? createLogger('broker-lifecycle');
  const channel = channelApi();
  if (typeof channel?.getAllChannels !== 'function') return 'unknown';
  const wanted = interopBrokerChannelName(brokerUuid);
  try {
    const channels = await channel.getAllChannels();
    return channels.some((c) => c?.channelName === wanted) ? 'installed' : 'absent';
  } catch (err) {
    log.warn('could not enumerate IAB channels — broker presence is unknown', { brokerUuid, err: String(err) });
    return 'unknown';
  }
}

export interface BrokerLifecycleHandlers {
  /**
   * A broker provider for this uuid was created. On a fresh boot nothing fires (the provider
   * already existed when we attached); a fire means a NEW installation, so any interop client
   * obtained before it is bound to the previous one and must be replaced.
   */
  onInstalled: () => void;
  /** The provider went away. Advisory — there is nothing to attach to until `onInstalled`. */
  onLost?: () => void;
}

/**
 * Watch one broker's provider lifecycle. Returns an unsubscribe that is safe to call whether or
 * not the watch could be established: off-container, or on a runtime without the Channel event
 * surface, this is inert and reports so once, because a bus-plane-only app is a normal mode
 * rather than an error (the same stance {@link ./nativeFdc3.ts} takes on a failed attach).
 */
export function watchInteropBroker(
  brokerUuid: string,
  handlers: BrokerLifecycleHandlers,
  logger?: Logger,
): Unsubscribe {
  const log = logger ?? createLogger('broker-lifecycle');
  const channel = channelApi();
  if (typeof channel?.on !== 'function') {
    log.info('container broker lifecycle unwatched (no IAB Channel events) — a provider restart will not be noticed');
    return () => undefined;
  }

  const wanted = interopBrokerChannelName(brokerUuid);
  const onConnected: ChannelListener = (event) => {
    if (event?.channelName !== wanted) return;
    log.warn('container interop broker (re)installed — the current native handle is bound to the previous one', {
      brokerUuid,
    });
    handlers.onInstalled();
  };
  const onDisconnected: ChannelListener = (event) => {
    if (event?.channelName !== wanted) return;
    log.warn('container interop broker went away — native delivery is down until it returns', { brokerUuid });
    handlers.onLost?.();
  };

  // Both subscriptions are awaited by the runtime, not by us: a rejection costs this one watch
  // and is reported, never a boot failure for the app that asked for it.
  void channel.on('connected', onConnected).catch((err: unknown) =>
    log.warn('could not watch broker installs', { brokerUuid, err: String(err) }),
  );
  void channel.on('disconnected', onDisconnected).catch((err: unknown) =>
    log.warn('could not watch broker losses', { brokerUuid, err: String(err) }),
  );

  return () => {
    void channel.removeListener?.('connected', onConnected).catch(() => undefined);
    void channel.removeListener?.('disconnected', onDisconnected).catch(() => undefined);
  };
}
