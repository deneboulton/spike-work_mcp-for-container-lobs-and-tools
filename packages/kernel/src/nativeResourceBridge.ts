import {
  ChannelClient,
  RegisterCapabilitiesSchema,
  RESOURCE_DATA_CONTEXT,
  RESOURCE_REQUEST_CONTEXT,
  Topics,
  TypedEmitter,
  createLogger,
  resourceStreamIntent,
  withTimeout,
  type Envelope,
  type Fdc3Listener,
  type Fdc3PrivateChannel,
  type Logger,
  type NativeFdc3,
  type PlatformBus,
  type Unsubscribe,
} from '@platform/interop';

export interface NativeResourceBridgeOptions {
  /** Deadline for a stream handover (raise + getResult) before it degrades to the bus plane. */
  handoverTimeoutMs?: number;
  logger?: Logger;
}

export interface NativeResourceBridgeActivity {
  at: number;
  text: string;
}

export interface NativeResourceBridgeEvents extends Record<string, unknown> {
  activity: NativeResourceBridgeActivity;
}

interface WatchState {
  /** Latest MCP-side subscriber count for the channel (the bridge is its sole authority). */
  count: number;
  /** True while an engage() handover is in flight, to keep count edges from racing it. */
  engaging: boolean;
  /**
   * A count edge arrived while a handover was in flight. Edges are deferred (not acted on)
   * during `engaging` — acting mid-flight is how a disengage races the awaited
   * addContextListener into a dangling listener — and reconciled ONCE against the level
   * after the flight. Once, not level-triggered forever: a persistently failing handover
   * must wait for the next real edge, never spin.
   */
  dirtyWhileEngaging: boolean;
  listenerSub?: Unsubscribe;
  // Explicit `| undefined` (not `?`) so we can reset them to undefined on disengage under the
  // repo's exactOptionalPropertyTypes.
  pc: Fdc3PrivateChannel | undefined;
  dataListener: Fdc3Listener | undefined;
}

/**
 * The ROUTER-side half of native resource streaming. It translates the bridge's MCP demand into
 * a container-native PrivateChannel per channel. The router is the native consumer, so the
 * kernel's own code never handles a datum — but the kernel WINDOW carries every one: a
 * PrivateChannel is the Desktop Agent's, and the interop broker in the kernel window runs its
 * provider, so each broadcast goes app → kernel window → this listener. Only the handover's
 * result skips the broker: the PC's id arrives as an intent result, which the app publishes on
 * the raise's own IAB result topic.
 *
 * Per channel, watching the SAME bus `channel.listeners` count the app host watches today:
 * - 0→1: raise `platform.GetResourceStream:<channelId>` UNTARGETED — the kernel broker resolves
 *   the owner from its registry — take the PrivateChannel from `getResult()`, and republish each
 *   data context it broadcasts back onto the bus channel, so the bridge's cache +
 *   `notifications/resources/updated` machinery is entirely untouched;
 * - →0: drop the context listener and disconnect the PC (no PC pooling — re-raise next time).
 *
 * Why the count is trustworthy: the bridge authors `channel.listeners` from MCP-side subscribers
 * only. The router subscribing to the bus channel topic (to read that count and to republish
 * data) is a passive bus join, NOT an MCP `resources/subscribe`, so it never inflates the count —
 * the engage edge fires exactly when MCP demand crosses ≥1.
 *
 * A failed handover degrades with a warning and leaves the bus plane working: an app that is not
 * native-attached still reacts to bus counts normally, so mixed containers never break. Crash
 * translation (a dead app whose PC never fires `onDisconnect`) is explicitly 4C's job — see the
 * spike.
 */
export class NativeResourceBridge {
  readonly events = new TypedEmitter<NativeResourceBridgeEvents>();

  private readonly channels: ChannelClient;
  private readonly log: Logger;
  private readonly handoverTimeoutMs: number;

  private readonly watched = new Map<string, WatchState>();
  /** Channels each live instance declared, so a re-registration or unregister reconciles cleanly. */
  private readonly channelsByInstance = new Map<string, Set<string>>();
  /**
   * Instances whose registration this bridge has SEEN (channel-less ones included). Discovery
   * snoops registrations, so a router that (re)starts after an app registered knows nothing about
   * it — and a native-attached app ignores bus counts, so its streams would silently stall. The
   * heal is the platform's own resync pattern: a heartbeat from an unseen instance earns a
   * `bridge.resync`, the app re-registers (bulk + idempotent by design), and discovery catches
   * up. `resyncAskedAt` paces the ask so a lost frame retries on a later heartbeat, not every one.
   */
  private readonly seenInstances = new Set<string>();
  private readonly resyncAskedAt = new Map<string, number>();
  private static readonly RESYNC_REASK_MS = 10_000;
  private controlSub: Unsubscribe | undefined;
  private stopped = false;

  constructor(
    private readonly bus: PlatformBus,
    /**
     * Not readonly: a native handle belongs to one broker installation (see `Interop.native`),
     * and a stale one raises the stream intent into a channel nobody serves — every handover
     * would then fail its timeout and every resource would quietly fall back to the bus plane.
     * {@link rebindNative} is how the router window hands over the replacement.
     */
    private native: NativeFdc3,
    options?: NativeResourceBridgeOptions,
  ) {
    this.log = options?.logger ?? createLogger('native-resource-bridge');
    this.channels = new ChannelClient(bus, this.log.child({ area: 'channels' }));
    this.handoverTimeoutMs = options?.handoverTimeoutMs ?? 3_000;
  }

  /**
   * Begin discovering channels from app registrations and translating demand. Discovery snoops
   * the app-facing `platform/control` plane (the registrations apps already publish) rather than
   * introducing a wire shape: no protocol change, and the router learns channelIds it must watch
   * without a shadow registry. (Eviction/crash-driven teardown of a dead app's stream is 4C.)
   */
  start(): void {
    if (this.controlSub) throw new Error('NativeResourceBridge already started');
    this.stopped = false;
    this.controlSub = this.bus.subscribe(Topics.control, (env) => this.onControl(env));
  }

  stop(): void {
    this.stopped = true;
    this.controlSub?.();
    this.controlSub = undefined;
    for (const channelId of [...this.watched.keys()]) this.unwatch(channelId);
    this.channelsByInstance.clear();
  }

  /**
   * Adopt a replacement native fabric after the container's interop broker was reinstalled.
   *
   * Every engaged PrivateChannel died with the previous provider, so each one is dropped and
   * re-raised on the new fabric where MCP demand still stands. Re-raising is driven from the
   * LEVEL (`state.count`) rather than from an edge, because the edge that engaged the stream
   * happened before the restart and will not repeat — the subscriber never left.
   */
  rebindNative(native: NativeFdc3): void {
    this.native = native;
    if (this.stopped) return;
    for (const [channelId, state] of this.watched) {
      const wasEngaged = state.pc !== undefined;
      this.disengage(state);
      if (wasEngaged && state.count > 0 && !state.engaging) void this.engage(channelId, state);
    }
    this.activity('native fabric rebound — live resource streams re-raised on the new interop broker');
  }

  /** Begin watching a channel's MCP demand (idempotent). Public so tests can drive it directly. */
  watch(channelId: string): void {
    if (this.watched.has(channelId)) return;
    const state: WatchState = { count: 0, engaging: false, dirtyWhileEngaging: false, pc: undefined, dataListener: undefined };
    state.listenerSub = this.channels.onListenerCount(channelId, (count) => this.onCount(channelId, count));
    this.watched.set(channelId, state);
  }

  /** Stop watching a channel and disconnect any live stream. */
  unwatch(channelId: string): void {
    const state = this.watched.get(channelId);
    if (!state) return;
    this.watched.delete(channelId);
    state.listenerSub?.();
    this.disengage(state);
  }

  private onControl(env: Envelope): void {
    const payload = env.payload as { type?: string; instanceId?: string };
    if (payload?.type === 'capabilities.register') {
      const parsed = RegisterCapabilitiesSchema.safeParse(env.payload);
      if (!parsed.success) return;
      const reg = parsed.data.registration;
      this.seenInstances.add(reg.instanceId);
      this.resyncAskedAt.delete(reg.instanceId);
      const next = new Set(
        reg.resources
          .filter((r) => r.binding.type === 'channel')
          .map((r) => r.binding.channelId),
      );
      this.reconcile(reg.instanceId, next);
    } else if (payload?.type === 'capabilities.unregister' && payload.instanceId) {
      this.seenInstances.delete(payload.instanceId);
      this.resyncAskedAt.delete(payload.instanceId);
      this.reconcile(payload.instanceId, new Set());
    } else if (payload?.type === 'heartbeat' && payload.instanceId) {
      this.onHeartbeat(payload.instanceId);
    }
  }

  /** A heartbeat from an instance whose registration we never saw: ask it to re-register. */
  private onHeartbeat(instanceId: string): void {
    if (this.stopped || this.seenInstances.has(instanceId)) return;
    const asked = this.resyncAskedAt.get(instanceId);
    if (asked !== undefined && Date.now() - asked < NativeResourceBridge.RESYNC_REASK_MS) return;
    this.resyncAskedAt.set(instanceId, Date.now());
    this.activity(`resync requested from unseen instance ${instanceId.slice(0, 8)} (router joined after it registered)`);
    this.bus.publish(Topics.control, { type: 'bridge.resync', instanceId });
  }

  private reconcile(instanceId: string, next: Set<string>): void {
    const prev = this.channelsByInstance.get(instanceId) ?? new Set<string>();
    for (const channelId of prev) if (!next.has(channelId)) this.unwatch(channelId);
    for (const channelId of next) this.watch(channelId);
    if (next.size === 0) this.channelsByInstance.delete(instanceId);
    else this.channelsByInstance.set(instanceId, next);
  }

  private onCount(channelId: string, count: number): void {
    const state = this.watched.get(channelId);
    if (!state) return;
    const previous = state.count;
    state.count = count;
    if (state.engaging) {
      // Defer: an in-flight handover owns the state. Acting now is the race — a disengage
      // here would null `pc` under the awaited addContextListener. engage() reconciles once
      // against the final level when the flight lands.
      state.dirtyWhileEngaging = true;
      return;
    }
    if (count > 0 && previous === 0 && !state.pc) {
      void this.engage(channelId, state);
    } else if (count === 0 && state.pc) {
      this.disengage(state);
    }
  }

  private async engage(channelId: string, state: WatchState): Promise<void> {
    state.engaging = true;
    try {
      // Untargeted: the kernel broker resolves the owner from its registry (the intent name
      // carries the channelId). The request context tells the app which stream to open. Bounded
      // so a missing/slow owner degrades to a warning rather than wedging the watch.
      const pc = await withTimeout(
        (async () => {
          const resolution = await this.native.fdc3.raiseIntent(resourceStreamIntent(channelId), {
            type: RESOURCE_REQUEST_CONTEXT,
            channelId,
          });
          return (await resolution.getResult()) as Fdc3PrivateChannel;
        })(),
        this.handoverTimeoutMs,
        `resource stream handover ${channelId}`,
      );

      // Demand may have fallen to 0 (or we stopped) while awaiting the handover; if so, release
      // the freshly-minted channel rather than leaking an idle stream.
      if (state.count === 0 || this.stopped || !this.watched.has(channelId)) {
        pc.disconnect?.();
        return;
      }

      state.pc = pc;
      state.dataListener = await pc.addContextListener(RESOURCE_DATA_CONTEXT, (context) => {
        // Republish onto the bus channel so the bridge caches it and emits
        // notifications/resources/updated exactly as in the bus-only topology.
        this.channels.publish(channelId, (context as { data?: unknown }).data);
      });

      // A demand drop during the async addContextListener would have left pc set but unwanted.
      if (state.count === 0 || this.stopped || !this.watched.has(channelId)) {
        this.disengage(state);
        return;
      }
      this.activity(`stream ${channelId} → native (${state.count} MCP subscriber(s))`);
    } catch (err) {
      // Degrade: the bus plane still serves this channel for any non-native-attached app.
      this.log.warn('native resource handover failed; bus plane still serves this channel', {
        channelId,
        err: String(err),
      });
      state.pc = undefined;
      state.dataListener = undefined;
    } finally {
      state.engaging = false;
      if (state.dirtyWhileEngaging) {
        state.dirtyWhileEngaging = false;
        if (!this.stopped && this.watched.has(channelId)) {
          if (state.count > 0 && !state.pc) void this.engage(channelId, state);
          else if (state.count === 0 && state.pc) this.disengage(state);
        }
      }
    }
  }

  private disengage(state: WatchState): void {
    state.dataListener?.unsubscribe();
    state.dataListener = undefined;
    state.pc?.disconnect?.();
    state.pc = undefined;
  }

  private activity(text: string): void {
    this.log.info(text);
    this.events.emit('activity', { at: Date.now(), text });
  }
}
