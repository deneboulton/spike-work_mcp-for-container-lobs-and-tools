import { ErrorCodes, PlatformError, TypedEmitter, createLogger, type Logger } from '@platform/interop';

/**
 * Container lifecycle as the liveness authority.
 *
 * Heartbeats infer death from silence: an app must keep saying "still here" and the kernel
 * evicts it after `appTtlMs` of quiet. That is honour-system (the app decides what to
 * report) and slow (a whole TTL window). The runtime, meanwhile, KNOWS — the 4B spike timed
 * `fin.System`'s `view-crashed` at ~12ms after a task-manager kill of a renderer, while both
 * FDC3 PrivateChannels and OpenFin Channels stayed blind to it for the whole ~60s observation
 * window, because their disconnect semantics key off entity lifecycle, not process liveness
 * (docs/spikes/resource-lifecycle-channels.md). This watcher is the join between the two:
 * runtime lifecycle events in, registry evictions out.
 *
 * Structural typing over `fin.System` only, matching the "no @openfin/core dependency" stance
 * of the bus transport and the launcher; the sanctioned `any` confinement of interopBroker.ts
 * applies to the destroy hook — it stays inside this file behind a fully typed surface.
 */

/** A container entity as the runtime names it. `name` absent = the whole application. */
export interface ContainerEntityIdentity {
  uuid: string;
  name?: string;
}

/** What the watcher decided about one observed event. */
export type LifecycleDisposition =
  /** Mapped to an immediate eviction signal. */
  | 'evict'
  /** A grace timer was armed (the entity may still recover). */
  | 'grace-armed'
  /** A recovery event cancelled an armed grace timer. */
  | 'grace-cancelled'
  /** Observed, deliberately not acted on. */
  | 'observed';

export interface LifecycleObservation {
  at: number;
  /** The `fin.System` event name, verbatim. */
  event: string;
  uuid: string | undefined;
  name: string | undefined;
  disposition: LifecycleDisposition;
  text: string;
}

export interface ContainerLifecycleEvents extends Record<string, unknown> {
  /** An entity the container reports as gone. The kernel evicts every instance bound to it. */
  evict: {
    identity: ContainerEntityIdentity;
    reason: string;
    /**
     * True when the runtime reported the entity ENDED (crashed, closed, destroyed); false for an
     * eviction this watcher decided on its own (a frozen window whose grace period ran out), where
     * the entity may still exist and recover. Consumers that forget an entity's identity — the
     * kernel's launch ledger — must act only on `gone`.
     */
    gone: boolean;
  };
  /**
   * EVERY event this watcher saw, mapped or not. Observability is a deliverable here, not a
   * nicety: which `fin.System` events a given entity mix actually emits (classic apps vs
   * platform windows vs views) is an open question this design cannot settle from the
   * documentation, so the watcher narrates what it sees even when it does nothing with it —
   * the kernel window's activity feed is where a live run answers that question.
   */
  activity: LifecycleObservation;
}

/**
 * The seam `KernelControlPlane` accepts. An interface rather than the concrete watcher so the
 * control plane stays testable with a plain fake and free of any OpenFin dependency.
 */
export interface LifecycleSource {
  readonly events: TypedEmitter<ContainerLifecycleEvents>;
  start(): void;
  stop(): void;
}

/** The crashed entity handed to the destroy hook; `event` tells it which runtime API applies. */
export interface CrashedEntity extends ContainerEntityIdentity {
  event: string;
}

export type DestroyEntity = (entity: CrashedEntity) => Promise<void>;

/**
 * The `fin.System` surface we touch, and nothing else — one pair of methods, structurally
 * typed. Both are async in the real runtime; the watcher tolerates either.
 */
export interface SystemEventSource {
  on(event: string, listener: (payload: unknown) => void): Promise<void> | void;
  removeListener(event: string, listener: (payload: unknown) => void): Promise<void> | void;
}

export interface ContainerLifecycleWatcherOptions {
  /**
   * How long a non-responding window may stay frozen before it is evicted anyway. Defaults to
   * 15s — the control plane's own `appTtlMs` default — so the one case lifecycle events cannot
   * decide immediately is never SLOWER than the TTL backstop it stands in front of.
   */
  notRespondingGraceMs?: number;
  /** Injectable for tests; defaults to the ambient `fin.System`, absent outside the container. */
  system?: SystemEventSource;
  /** Injectable for tests; defaults to the OpenFin destroy/close/quit call for the entity kind. */
  destroyEntity?: DestroyEntity;
  logger?: Logger;
}

/** Ungraceful death: the runtime saw the entity die. Immediate eviction, plus a destroy attempt. */
const CRASH_EVENTS = ['view-crashed', 'window-crashed', 'application-crashed'] as const;
/** Graceful death: the entity is gone deliberately. Immediate eviction, nothing left to destroy. */
const CLOSE_EVENTS = ['view-destroyed', 'window-closed', 'application-closed'] as const;
/** A frozen window — recoverable, so it earns a grace timer rather than an eviction. */
const NOT_RESPONDING_EVENT = 'window-not-responding';
/** The recovery signal that disarms the grace timer. */
const RESPONDING_EVENT = 'window-responding';

const WATCHED_EVENTS: readonly string[] = [
  ...CRASH_EVENTS,
  ...CLOSE_EVENTS,
  NOT_RESPONDING_EVENT,
  RESPONDING_EVENT,
];

/**
 * Application-scoped events name an application, not a window. Some runtimes still put a
 * `name` on the payload; we drop it deliberately so the eviction matches EVERY window of the
 * dead application rather than one arbitrarily-named part of it.
 */
const APPLICATION_SCOPED: ReadonlySet<string> = new Set(['application-crashed', 'application-closed']);

export class ContainerLifecycleWatcher implements LifecycleSource {
  readonly events = new TypedEmitter<ContainerLifecycleEvents>();

  private readonly log: Logger;
  private readonly system: SystemEventSource | undefined;
  private readonly destroyEntity: DestroyEntity;
  private readonly notRespondingGraceMs: number;

  /** Named listeners retained so stop() can remove exactly what start() attached. */
  private readonly listeners = new Map<string, (payload: unknown) => void>();
  /**
   * Armed not-responding timers, keyed uuid → (window name → timer), with `''` standing for
   * "the application as a whole". Nested rather than a composite string key on purpose: the
   * cancel paths need "every timer for this uuid" (an application-scoped event drops the name
   * by design), and a flat key would have to encode a separator that no uuid or window name
   * could ever contain — a rule the container, not us, gets to decide.
   */
  private readonly graceTimers = new Map<string, Map<string, ReturnType<typeof setTimeout>>>();
  private started = false;

  constructor(options?: ContainerLifecycleWatcherOptions) {
    this.log = options?.logger ?? createLogger('lifecycle-watcher');
    this.system = options?.system ?? ambientSystem();
    this.destroyEntity = options?.destroyEntity ?? destroyViaOpenFin;
    this.notRespondingGraceMs = options?.notRespondingGraceMs ?? 15_000;
  }

  /** True when a runtime surface was found; false means every event path is inert. */
  get attached(): boolean {
    return this.system !== undefined;
  }

  start(): void {
    if (this.started) {
      throw new PlatformError(ErrorCodes.Internal, 'ContainerLifecycleWatcher already started');
    }
    this.started = true;
    const system = this.system;
    if (!system) {
      // Absence is a normal mode (dev browser, a host without fin.System) — the same
      // opportunistic-attach stance the native FDC3 wiring takes. Liveness falls back to
      // heartbeat/TTL and nothing else changes.
      this.log.info('no fin.System surface — container lifecycle liveness inactive (heartbeat/TTL only)');
      return;
    }

    // Each subscription is wrapped on its own: this candidate list spans view, window and
    // application events across runtime versions, and an event a given runtime does not emit
    // must cost us that ONE event, never the rest of the set.
    for (const event of WATCHED_EVENTS) {
      const listener = (payload: unknown): void => this.onSystemEvent(event, payload);
      try {
        const result = system.on(event, listener);
        this.listeners.set(event, listener);
        void Promise.resolve(result).catch((err: unknown) => {
          this.log.warn('fin.System subscription rejected', { event, err: String(err) });
        });
      } catch (err) {
        this.log.warn('fin.System subscription threw', { event, err: String(err) });
      }
    }
    this.log.info('container lifecycle watcher attached', { events: [...this.listeners.keys()] });
  }

  stop(): void {
    const system = this.system;
    for (const [event, listener] of this.listeners) {
      try {
        void Promise.resolve(system?.removeListener(event, listener)).catch(() => undefined);
      } catch {
        /* a runtime that refuses to detach cannot be made to; the listener dies with the window */
      }
    }
    this.listeners.clear();
    for (const byName of this.graceTimers.values()) {
      for (const timer of byName.values()) clearTimeout(timer);
    }
    this.graceTimers.clear();
    this.started = false;
  }

  private onSystemEvent(event: string, payload: unknown): void {
    const raw = payload as { uuid?: unknown; name?: unknown } | null | undefined;
    const uuid = typeof raw?.uuid === 'string' ? raw.uuid : undefined;
    const rawName = typeof raw?.name === 'string' ? raw.name : undefined;
    const name = APPLICATION_SCOPED.has(event) ? undefined : rawName;

    if (!uuid) {
      // Narrated, not acted on: an identity-less event is exactly the kind of shape surprise
      // the activity feed exists to surface during the live run.
      this.observe(event, undefined, rawName, 'observed', `${event} carried no uuid — ignored`);
      return;
    }

    if (event === RESPONDING_EVENT) {
      const cancelled = this.clearGrace(uuid, name);
      this.observe(
        event,
        uuid,
        name,
        cancelled ? 'grace-cancelled' : 'observed',
        cancelled
          ? `${entityLabel(uuid, name)} responding again — eviction cancelled`
          : `${entityLabel(uuid, name)} responding (no grace timer armed)`,
      );
      return;
    }

    if (event === NOT_RESPONDING_EVENT) {
      // NOT an eviction. A frozen window recovers often enough that killing its capabilities
      // on the first stall would make the MCP surface flap; the runtime tells us when it comes
      // back (`window-responding`), so the honest treatment is a bounded wait — the same
      // judgement the TTL backstop encodes, on a signal that at least names the entity.
      this.armGrace(uuid, name);
      this.observe(
        event,
        uuid,
        name,
        'grace-armed',
        `${entityLabel(uuid, name)} not responding — evicting in ${this.notRespondingGraceMs}ms unless it recovers`,
      );
      return;
    }

    const crashed = (CRASH_EVENTS as readonly string[]).includes(event);
    if (crashed || (CLOSE_EVENTS as readonly string[]).includes(event)) {
      // A pending grace timer for this entity is moot now — it is being evicted regardless.
      this.clearGrace(uuid, name);
      // "signal", not "evicted": one death produces a CASCADE of events (live-verified: a killed
      // classic app fires window-crashed, then application-crashed, application-closed and
      // window-closed within ~60ms), and only the first finds anything to evict. The
      // authoritative "<app> evicted (<reason>)" line comes from the control plane, which knows
      // whether this signal actually took a registration.
      this.observe(event, uuid, name, 'evict', `${event}: evict signal for ${entityLabel(uuid, name)}`);
      this.emitEvict(uuid, name, event, true);
      if (crashed) this.destroyCrashed(event, uuid, name);
      return;
    }

    this.observe(event, uuid, name, 'observed', `${event} for ${entityLabel(uuid, name)} — no rule`);
  }

  /**
   * The spike's third finding, applied: a crashed entity keeps its FDC3 PrivateChannel and
   * OpenFin Channel connections registered until the ENTITY is destroyed — after which both
   * released within ~15ms. Evicting from our registry fixes the MCP surface; destroying the
   * corpse is what frees the container's own primitives. Best effort by definition: the entity
   * may already be gone, or we may lack the rights to destroy it, and neither is our failure.
   */
  private destroyCrashed(event: string, uuid: string, name: string | undefined): void {
    // Called through a resolved promise, not directly: `.then(ok, fail)` catches a REJECTED
    // promise but not a hook that throws before returning one, and this runs inside the
    // runtime's event dispatch — an escaping exception would take the rest of that event's
    // listener chain with it, silently. `destroyEntity` is injectable public API, so "best
    // effort" has to be enforced here rather than assumed of every implementation.
    void Promise.resolve()
      .then(() => this.destroyEntity({ event, uuid, ...(name !== undefined ? { name } : {}) }))
      .then(
        () => this.log.debug('destroyed crashed entity', { event, uuid, name }),
        (err: unknown) => this.log.warn('could not destroy crashed entity', { event, uuid, name, err: String(err) }),
      );
  }

  private armGrace(uuid: string, name: string | undefined): void {
    const key = name ?? '';
    let byName = this.graceTimers.get(uuid);
    if (!byName) {
      byName = new Map();
      this.graceTimers.set(uuid, byName);
    }
    // Repeated not-responding events for one entity extend nothing: the first stall starts the
    // clock, so a window that never recovers is evicted on schedule rather than never.
    if (byName.has(key)) return;
    const timer = setTimeout(() => {
      byName.delete(key);
      if (byName.size === 0) this.graceTimers.delete(uuid);
      this.observe(
        NOT_RESPONDING_EVENT,
        uuid,
        name,
        'evict',
        `${entityLabel(uuid, name)} never recovered — evict signal after ${this.notRespondingGraceMs}ms`,
      );
      this.emitEvict(uuid, name, `${NOT_RESPONDING_EVENT} (grace elapsed)`, false);
    }, this.notRespondingGraceMs);
    byName.set(key, timer);
  }

  /**
   * Cancel armed timers for an entity. Deliberately uuid-TOLERANT rather than key-exact,
   * because the name is not stable across the events that should cancel a timer: an
   * application-scoped event drops the name by design (see {@link APPLICATION_SCOPED}), and
   * nothing guarantees `window-not-responding` and `window-responding` carry the same payload
   * shape — the one shape assumption this file already had to correct came from a live run.
   * An exact-key miss would strand a timer that later fires against a RELAUNCHED instance of
   * the same app (identical container identity, freshly registered) and evict it — the exact
   * flap the grace period exists to prevent. Clearing wide costs at most a redundant wait.
   */
  private clearGrace(uuid: string, name: string | undefined): boolean {
    const byName = this.graceTimers.get(uuid);
    if (!byName) return false;

    if (name !== undefined) {
      const timer = byName.get(name);
      if (timer) {
        clearTimeout(timer);
        byName.delete(name);
        if (byName.size === 0) this.graceTimers.delete(uuid);
        return true;
      }
    }

    // No name, or no timer under that name: clear every timer for this application.
    for (const timer of byName.values()) clearTimeout(timer);
    this.graceTimers.delete(uuid);
    return byName.size > 0;
  }

  private emitEvict(uuid: string, name: string | undefined, reason: string, gone: boolean): void {
    this.events.emit('evict', {
      gone,
      identity: { uuid, ...(name !== undefined ? { name } : {}) },
      reason,
    });
  }

  private observe(
    event: string,
    uuid: string | undefined,
    name: string | undefined,
    disposition: LifecycleDisposition,
    text: string,
  ): void {
    this.log.info(text, { event, uuid, name });
    this.events.emit('activity', { at: Date.now(), event, uuid, name, disposition, text });
  }
}

function entityLabel(uuid: string, name: string | undefined): string {
  return name === undefined || name === uuid ? uuid : `${uuid}/${name}`;
}

function ambientSystem(): SystemEventSource | undefined {
  return (globalThis as { fin?: { System?: SystemEventSource } }).fin?.System;
}

/**
 * Default destroy: the runtime API differs per entity kind, and the event name is what tells
 * us which kind we have. The `any` is the sanctioned confinement (see the file header) — the
 * exported {@link DestroyEntity} signature is fully typed, and a runtime missing any of these
 * surfaces simply resolves without destroying.
 */
function destroyViaOpenFin(entity: CrashedEntity): Promise<void> {
  const fin = (globalThis as { fin?: any }).fin;
  if (!fin) return Promise.resolve();
  const { event, uuid, name } = entity;
  if (event === 'view-crashed' && name && fin.View?.wrapSync) {
    return Promise.resolve(fin.View.wrapSync({ uuid, name }).destroy());
  }
  if (event === 'window-crashed' && name && fin.Window?.wrapSync) {
    // Windows have no destroy(); a forced close is the equivalent teardown.
    return Promise.resolve(fin.Window.wrapSync({ uuid, name }).close(true));
  }
  if (event === 'application-crashed' && fin.Application?.wrapSync) {
    return Promise.resolve(fin.Application.wrapSync({ uuid }).quit(true));
  }
  return Promise.resolve();
}
