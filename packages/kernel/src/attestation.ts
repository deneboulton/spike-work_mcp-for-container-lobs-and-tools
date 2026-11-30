import type { AttestedIdentity } from '@platform/interop';

/**
 * Container uuids trusted to host OTHER apps' windows.
 *
 * Launch-on-intent is what forces this list to exist. `OpenFinWindowLauncher` opens a desk
 * with `fin.Window.create({ name: entry.appId })` from the Interop Router's OWN application,
 * so a launched fx-trader is a child window of the router and the runtime attests it as
 * `{ uuid: 'interop-router', name: 'fx-trader' }` — its appId shows up in the name, not the
 * uuid. A manifest-launched desk, by contrast, is its own application and attests
 * `{ uuid: 'fx-trader', … }`.
 *
 * A window's name is chosen by whoever created the window, and ANY window of an application may
 * create more under its uuid (see {@link LaunchLedger}) — a desk the router launched included. So
 * being on this list is necessary but not sufficient: a name under a hosting uuid is believed only
 * when the hosting application reported launching it. Widen the list to an app and that app's
 * reports would be believed too. The kernel is deliberately absent — it is a platform provider
 * that creates no windows in this design, so it hosts nothing to vouch for.
 */
export const DEFAULT_HOSTING_UUIDS: readonly string[] = ['interop-router'];

/** One launched window, as its launcher reported it; see {@link LaunchLedger}. */
export interface LaunchEntry {
  readonly appId: string;
  /** The launch that created this entry; only that launch's abort may remove it. */
  readonly launchId: string;
  /** The kind of entity the launcher creates (`window` for `OpenFinWindowLauncher`). */
  readonly entityType: string;
  /** True until a connection with this `(uuid, name)` arrives at the bus hub. */
  pending: boolean;
  readonly recordedAt: number;
}

/**
 * How long an entry may wait for its window's first connection before it is dropped. Generous on
 * purpose: a desk loading a large bundle on a cold machine can take well over 30 s to connect, and
 * dropping its entry first would leave the launched window unable to speak for its app.
 */
export const PENDING_LAUNCH_TTL_MS = 120_000;

/**
 * The windows a hosting application launched for other apps: `(hosting uuid, window name) →
 * { appId, launchId, entityType }`, as the launcher reported each one.
 *
 * **Why a name under a hosting uuid needs a ledger.** The runtime lets any window of an application
 * create more windows and views under that application's uuid with names it chooses: the
 * renderer's `fin.View.create(options)` creates the view with `{ ...options, uuid: <caller's own
 * uuid> }` and only requires `name` to be a string (`renderer-injectables/out/main.js`,
 * `ViewModule.create`), and `fin.Window.create` likewise creates a child of the caller's
 * application. A desk the router launched IS a window of the router's application, so it could mint
 * a view named `fx-trader` under `interop-router` and, if names were believed, become fx-trader.
 * The router knows which windows it launched; nobody else does. So the router reports each launch
 * BEFORE it creates the window (a desk that connected first would otherwise find no entry), the
 * provider records it here, and a hosted name is believed only if it is here.
 *
 * **What makes an entry trustworthy, rule by rule.**
 * - *The entity type.* The entry records the kind of entity the launcher creates, and a name is
 *   believed only for an identity of that kind: a view the desk minted with the reported name is
 *   not the window the router launched. (Windows, views and frames share ONE name namespace per
 *   uuid — `browser-process.js`, `entityExists` checks `windowExists`, `getViewByIdentity` and
 *   `getInfoByUuidFrame`, and creation refuses "name-uuid combination already in use" — so two
 *   live entities cannot hold one name at once; the type check is what keeps a later one, created
 *   after the launched window closed, from inheriting a recorded name.)
 * - *First report wins.* A report for a name already recorded does not replace the entry: a
 *   relaunch racing a live window must not take its identity or its launch id.
 * - *Launch ids.* Each report carries the launch id the router generated, and an abort removes the
 *   entry only if that launch created it, so a failed relaunch cannot remove a live window's entry.
 * - *Pending.* An entry is pending until a connection with its `(uuid, name)` AND its entity type
 *   arrives, from a window or view the runtime vouches for; one still pending after
 *   {@link PENDING_LAUNCH_TTL_MS} (two minutes, enough for a slow desk to load) is dropped. That is
 *   the backstop for an abort that never arrived (the router retries it, but a router can die
 *   mid-launch).
 * - *Gone means gone.* {@link forgetWindow} is for the container's own word that the window ended
 *   (closed, destroyed, crashed). A frozen window evicted after its grace period, or an instance
 *   evicted for silence, may still be there and may recover — forgetting it would leave a live
 *   desk unable to speak for its app for the rest of its life.
 */
export class LaunchLedger {
  private readonly entries = new Map<string, LaunchEntry>();

  /** @param now the clock the pending expiry reads; injectable for tests. */
  constructor(private readonly now: () => number = Date.now) {}

  private static key(hostUuid: string, name: string): string {
    return `${hostUuid}\u0000${name}`;
  }

  /** Record a launch. Returns false, recording nothing, when the name already has an entry. */
  record(hostUuid: string, name: string, launch: { appId: string; launchId: string; entityType: string }): boolean {
    const key = LaunchLedger.key(hostUuid, name);
    if (this.current(key)) return false;
    this.entries.set(key, { ...launch, pending: true, recordedAt: this.now() });
    return true;
  }

  /** The abort of one launch: removes the entry only if that launch created it. */
  forgetLaunch(hostUuid: string, name: string, launchId: string): boolean {
    const key = LaunchLedger.key(hostUuid, name);
    const entry = this.current(key);
    if (!entry || entry.launchId !== launchId) return false;
    this.entries.delete(key);
    return true;
  }

  /**
   * The container says the window is gone. With no name (an application-level event), every
   * window of that host is gone.
   */
  forgetWindow(hostUuid: string, name?: string): void {
    if (name !== undefined) {
      this.entries.delete(LaunchLedger.key(hostUuid, name));
      return;
    }
    const prefix = `${hostUuid}\u0000`;
    for (const k of [...this.entries.keys()]) if (k.startsWith(prefix)) this.entries.delete(k);
  }

  /**
   * A connection with this identity arrived: if it is the KIND of entity the launch created, the
   * launch happened and the entry is no longer pending. The caller must pass only a connection the
   * runtime vouches for (a window or view, not an outside process): an iframe or an outside
   * process can present any name without occupying the namespace, and must not be able to make a
   * launch that never happened look completed.
   */
  markConnected(hostUuid: string, name: string, entityType: string): void {
    const entry = this.current(LaunchLedger.key(hostUuid, name));
    if (entry && entry.entityType === entityType) entry.pending = false;
  }

  /** The entry for a name, whatever entity asks; for inspection and tests. */
  entryOf(hostUuid: string, name: string): Readonly<LaunchEntry> | undefined {
    return this.current(LaunchLedger.key(hostUuid, name));
  }

  /** The app a window of this entity type and name speaks for, or undefined. */
  appIdOf(hostUuid: string, name: string, entityType: string | undefined): string | undefined {
    const entry = this.current(LaunchLedger.key(hostUuid, name));
    if (!entry || entityType === undefined || entry.entityType !== entityType) return undefined;
    return entry.appId;
  }

  /** The live entry for a key, dropping it first if it expired while pending. */
  private current(key: string): LaunchEntry | undefined {
    const entry = this.entries.get(key);
    if (entry?.pending && this.now() - entry.recordedAt > PENDING_LAUNCH_TTL_MS) {
      this.entries.delete(key);
      return undefined;
    }
    return entry;
  }
}

/**
 * The app a container identity speaks for, or `undefined` for none: the uuid; or — when the uuid
 * is a hosting uuid — the app the {@link LaunchLedger} records for that window name AND entity
 * type, and nothing otherwise (so an identity with no entity type gets nothing under a hosting uuid). ONE rule, shared by the two places that turn a runtime identity
 * into an appId: the kernel's attested-registration check (does a claimed appId survive what the
 * container saw?) and the bus hub (which app does this connection belong to, for delivery?). Two
 * copies of this rule would drift, and the drift would be a hole in whichever copy was looser.
 *
 * Single-valued on purpose. A window under a hosting uuid speaks for the app it was launched as and
 * NOT also for the hosting application: a desk the router launched is fx-sales, never the router.
 * The router's own role is decided elsewhere, by uuid AND name (see `busHub.ts`), for the same
 * reason.
 *
 * It says nothing about whether the identity can be believed at all. For an OUTSIDE connection the
 * uuid and name are the process's own choice, and an iframe is named by the page that hosts it;
 * callers that can see the entity type ({@link isOutsideIdentity}, {@link isWindowOrView}) must
 * check it first.
 */
export function attestedAppId(
  identity: AttestedIdentity,
  hostingUuids: ReadonlySet<string>,
  ledger: LaunchLedger,
): string | undefined {
  return hostingUuids.has(identity.uuid) ? ledger.appIdOf(identity.uuid, identity.name, identity.entityType) : identity.uuid;
}

/**
 * Whether the runtime identifies this connection as a window or a view — the only entity types
 * that may speak for an app or hold the router role.
 *
 * Runtime fact (`browser-process.js`, the IPC `onMessage`): every renderer message carries the
 * identity `{ entityType, name, parentFrame, uuid, url, … }`, with `entityType` from the core's
 * record of the sending web contents (`window`, `view` or `iframe`), and `connectToChannel` spreads
 * it into what the provider receives. An iframe registers in the core as `{ name, uuid: <its
 * window's uuid>, parent, entityType: "iframe" }`, so it shares its host window's uuid: believing
 * it would let any page that embeds a frame put a second identity on its own app (or, under the
 * router's uuid, on someone else's). Any other or missing entity type is treated the same way.
 */
export function isWindowOrView(identity: { entityType?: unknown }): boolean {
  return identity.entityType === 'window' || identity.entityType === 'view';
}

/**
 * Whether the runtime marked this connection as an OUTSIDE process (an adapter such as
 * OpenFin.Net.Adapter, not a window or view).
 *
 * Runtime fact (`browser-process.js`, the external-connection `onMessage`): an external
 * connection's identity is `{ uuid, name: uuid, entityType: "external connection" }`, unless its
 * message carries `requestingIdentity`, in which case the core takes that object as given and sets
 * `runtimeUuid` on it. `connectToChannel` spreads the identity into what the provider receives, so
 * one marker or the other always arrives. The `requestingIdentity` path is why BOTH are checked:
 * through it an outside process can present any uuid and name, including a desk's, and only the
 * `runtimeUuid` the core stamped tells it apart.
 */
export function isOutsideIdentity(identity: { entityType?: unknown; runtimeUuid?: unknown }): boolean {
  return identity.entityType === 'external connection' || identity.runtimeUuid !== undefined;
}
