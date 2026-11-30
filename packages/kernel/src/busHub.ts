import {
  BUS_CHANNEL_NAME,
  BusChannelActions,
  BusConnectPayloadSchema,
  BusSendSchema,
  BusTopicsSchema,
  ErrorCodes,
  PlatformError,
  TypedEmitter,
  createLogger,
  encodeBusRefusal,
  getOpenFin,
  stripAttestation,
  type BusSender,
  type Envelope,
  type Logger,
  type Transport,
  type TransportSession,
} from '@platform/interop';
import { DEFAULT_HOSTING_UUIDS, LaunchLedger, attestedAppId, isOutsideIdentity, isWindowOrView } from './attestation.js';
import type { BusKey } from './busKey.js';
import { classifyTopic, type BusParticipant, type BusPolicy, type BusRole } from './busPolicy.js';
import type { KernelActivity } from './controlPlane.js';

/**
 * The identity a Channel provider is handed for a client — built by the runtime core, never by
 * the client (`browser-process.js`, `connectToChannel`: `{ ...<core's record of the sender>,
 * endpointId: generateGUID(), connectionUrl }`). `connectionUrl` is client-supplied and is
 * deliberately not declared here, so nothing can come to depend on it.
 */
export interface ChannelIdentity {
  uuid: string;
  name?: string;
  endpointId?: string;
  /** `"external connection"` marks an outside process; see `isOutsideIdentity`. */
  entityType?: string;
  /** Set by the core on an outside process that presented a `requestingIdentity`. */
  runtimeUuid?: string;
}

/**
 * The provider half of the OpenFin Channel API the hub needs (`renderer-injectables/out/main.js`,
 * `ChannelProvider`):
 * - `onConnection(listener)` — `listener(identity, payload)`; throwing refuses the connect, and
 *   the client's `connect` rejects with the thrown message.
 * - `onDisconnection(listener)` — fires when a client leaves. The identity may lack `endpointId`
 *   (the runtime then drops every connection of that uuid and name), and the hub mirrors that.
 * - `register(action, handler)` — `handler(payload, identity)`; a throw reaches the dispatching
 *   client as a rejection carrying only the error's message.
 * - `dispatch(identity, action, payload)` — to the one endpoint `identity.endpointId` names;
 *   rejects if it is no longer connected.
 */
export interface ChannelProviderLike {
  onConnection(listener: (identity: ChannelIdentity, payload: unknown) => unknown): void;
  onDisconnection(listener: (identity: ChannelIdentity) => void): void;
  register(action: string, handler: (payload: unknown, identity: ChannelIdentity) => unknown): unknown;
  dispatch(identity: ChannelIdentity, action: string, payload: unknown): Promise<unknown>;
}

/**
 * The router window's identity. Its uuid is the router application's (`manifests/
 * interop-router.manifest.json`, `startup_app.uuid`), and its name is the uuid because the core
 * names an application's main window after the application (`browser-process.js`, application
 * creation: `r.name=r.uuid`). BOTH must match for the router role: a desk the router launches is a
 * child window of the router's application, so it shares the uuid and differs only by name.
 */
export const DEFAULT_ROUTER_IDENTITY: Readonly<{ uuid: string; name: string }> = {
  uuid: 'interop-router',
  name: 'interop-router',
};

/** How often one (connection, topic) pair may write a "withheld" activity line. */
const WITHHELD_LOG_INTERVAL_MS = 60_000;

/**
 * How long a reply-inbox binding outlives its last holder. Long enough to cover any reconnect the
 * bus's backoff produces (capped at 15s) many times over, so a participant that drops always finds
 * its inbox waiting; short enough that an instance id abandoned for good stops reserving anything.
 */
const INBOX_BINDING_TTL_MS = 10 * 60_000;

export interface BusHubOptions {
  key: BusKey;
  policy: BusPolicy;
  /** The provider window's own identity: the `sender` its in-process seat's envelopes carry. */
  self: { uuid: string; name: string };
  /** The router window (see {@link DEFAULT_ROUTER_IDENTITY}). */
  router?: { uuid: string; name: string };
  /** Hosting uuids for `attestedAppId` (see `DEFAULT_HOSTING_UUIDS`). */
  hostingUuids?: readonly string[];
  /**
   * The windows the router launched (see `LaunchLedger`). Pass the SAME instance the kernel
   * control plane uses; a window under a hosting uuid whose name is not in it gets no app id.
   * Defaults to an empty ledger, under which no hosted window speaks for any app.
   */
  launchLedger?: LaunchLedger;
  logger?: Logger;
  now?: () => number;
}

export interface BusHubEvents extends Record<string, unknown> {
  activity: KernelActivity;
}

/** A read-only view of one connection, for tests and the provider window's UI. */
export interface BusMemberSnapshot {
  readonly identity: { uuid: string; name: string };
  readonly role: BusRole | undefined;
  readonly appId: string | undefined;
  readonly claims: readonly string[];
  readonly topics: readonly string[];
}

interface Member extends BusParticipant {
  readonly key: string;
  /**
   * Who this connection IS, for reply-inbox bindings: the role for a role connection (a bridge that
   * reconnects is a new endpoint, often a new runtime uuid, but the same bridge), and
   * `<entityType>:<uuid>/<name>` for anything else (a window or view is the same window across
   * reconnects, and the runtime vouches for that pair).
   */
  readonly identityKey: string;
  /** The runtime's entity type for this connection, when it gave one; travels on `sender`. */
  readonly entityType: string | undefined;
  /**
   * Whether the runtime vouches for this connection's `(uuid, name)`: a window or view, not an
   * outside process. Only such a connection occupies the runtime's name namespace, so only it may
   * count as holding a name or complete a pending launch.
   */
  readonly vouched: boolean;
  readonly claims: Set<string>;
  readonly topics: Set<string>;
  deliver(envelope: Envelope, sender: BusSender): void;
  /** Present for a channel client; the provider's own seat has none. */
  readonly channelIdentity?: ChannelIdentity;
}

const refusal = (message: string): PlatformError => new PlatformError(ErrorCodes.Unauthorized, message);

/** One reply-inbox id, bound to the identity of its first claimant; see {@link BusHub.subscribe}. */
interface InboxBinding {
  readonly identityKey: string;
  holder: Member | undefined;
  /** When the last holder released it; meaningful only while `holder` is undefined. */
  releasedAt: number;
  /** The instance unregistered while held: drop the binding at release instead of keeping it. */
  dropOnRelease: boolean;
}

/**
 * The container bus hub: every envelope of the container bus passes through here, and is
 * delivered per recipient.
 *
 * **Why it exists.** The InterApplicationBus delivers by topic: anything in the security realm
 * that subscribes to a topic receives it. So a desk could read another participant's reply inbox
 * (`platform/replies/<instanceId>`: tool arguments, results, progress) or a resource stream
 * (`platform/channels/<id>`), and channel ids are public in every registration. Attestation said
 * who SENT a message; nothing limited who RECEIVED it. The hub limits it.
 *
 * **Why it lives in the platform provider window.** Registration, the router and launch must not
 * depend on the bridge, a separate process that may be down; the provider window lives for the
 * session and is already the container's identity authority (it runs the registry). The bridge
 * becomes one client among others.
 *
 * **What it does and does not do.** It knows connections, their subscriptions, reply-inbox claims
 * and a {@link BusPolicy}, and it never interprets a payload: every judgement about a topic is the
 * policy's. The router is a participant like any other, sending and receiving through the hub.
 *
 * **How a connection is classified** (once, at connect, from the identity the RUNTIME supplied):
 * - an outside connection (either marker, see `isOutsideIdentity`) gets no app id and never the
 *   router role, whatever uuid and name it shows; with the valid bus key it gets the bridge role,
 *   with none it is admitted with no role (open topics and its own inbox only);
 * - a connect that PRESENTS a key that does not match is refused outright, from anyone: a wrong key
 *   is a misconfiguration or a probe, and either way the operator should hear about it;
 * - only a WINDOW or VIEW (`isWindowOrView`) can hold the router role or speak for an app; an
 *   iframe shares its host window's uuid under a name of the page's choosing, and any other or
 *   missing entity type is equally unvouched-for, so they are admitted like an outsider with no key;
 * - a window or view is never the bridge, key or not (the key is for processes the runtime cannot
 *   vouch for; a view it can), and is the router only when uuid AND name match — an identity with
 *   no name never matches;
 * - every other window or view speaks for `attestedAppId(identity)`: its uuid, or under a hosting
 *   uuid the app the launch ledger records for its name, and none for a name not recorded or absent.
 *   Evaluated when asked, not at connect, so a ledger entry recorded or forgotten later counts.
 *
 * **A refused subscribe is not retried until the next reconnect.** `maySubscribe` refuses only
 * categorically, but an app-scoped topic is judged by the connection's app id, and for a window under
 * a hosting uuid that depends on the launch ledger. A launched desk that subscribed to its tool
 * topics before the router's launch report landed would be refused and stay refused for that
 * session. That is acceptable because the router reports BEFORE it creates the window, so the
 * report is always in place by the time the window can connect; the only other route to a refusal
 * is a genuine one.
 *
 * **Reply inboxes are bound, not just claimed.** The first subscriber to `platform/replies/<id>`
 * claims it AND binds `<id>` to its identity key (a role, or a window's `uuid + name`). The claim
 * goes when the connection does; the binding stays, so only the same identity may claim `<id>`
 * again. Instance ids are not secret (every envelope carries one), so without the binding a desk
 * could take the bridge's or the router's inbox during a brief drop and read their replies. A binding
 * is dropped when nobody has held it for ten minutes (checked whenever a claim or a departure
 * happens, so there is no timer), or when the kernel reports the instance unregistered or evicted
 * ({@link BusHub.forgetInstance}).
 *
 * **Sender binding.** An `env` must carry a `source.instanceId` whose inbox this connection holds
 * right now (which, by the rule above, only its bound identity can), and from an app connection a
 * `source.appId` equal to its app. So `source` stops being honour-system on this bus. A
 * connection with neither app nor role may not send at all.
 *
 * **Refusals are loud to the actor and quiet to bystanders.** A refused `sub` or `env` rejects the
 * actor's dispatch with `UNAUTHORIZED` naming the topic. A delivery the policy withholds is silent
 * to the would-be recipient; it is counted, and written as a "withheld" activity line at most once
 * per connection and topic per minute, because one misbehaving subscriber on a busy stream would
 * otherwise bury the feed.
 *
 * **No loopback, structurally.** The hub never delivers to the connection that sent.
 *
 * **Lifecycle.** A departing connection's subscriptions and claims go with it. A provider reload
 * destroys the hub; every client's `onDisconnection` fires, and each bus reconnects (the client
 * connects with `wait: true`) to the new hub. That is the container's reload gotcha — interop
 * clients bound to a dead broker — now applying to the bus as well; a reload also mints a new bus
 * key, so the bridge must be given the new one.
 */
export class BusHub {
  readonly events = new TypedEmitter<BusHubEvents>();

  private readonly key: BusKey;
  private readonly policy: BusPolicy;
  private readonly self: { uuid: string; name: string };
  private readonly router: { uuid: string; name: string };
  private readonly hostingUuids: ReadonlySet<string>;
  private readonly log: Logger;
  private readonly now: () => number;

  private provider: ChannelProviderLike | undefined;
  /** Insertion-ordered, so every recipient sees deliveries in one stable order. */
  private readonly members = new Map<string, Member>();
  private readonly inboxes = new Map<string, InboxBinding>();
  private readonly ledger: LaunchLedger;
  private readonly withheldLoggedAt = new Map<string, number>();
  private withheld = 0;
  private localSeats = 0;

  constructor(options: BusHubOptions) {
    this.key = options.key;
    this.policy = options.policy;
    this.self = options.self;
    this.router = options.router ?? DEFAULT_ROUTER_IDENTITY;
    this.hostingUuids = new Set(options.hostingUuids ?? DEFAULT_HOSTING_UUIDS);
    this.ledger = options.launchLedger ?? new LaunchLedger();
    this.log = options.logger ?? createLogger('bus-hub');
    this.now = options.now ?? Date.now;
  }

  /** Every delivery the policy has withheld since start. */
  get withheldCount(): number {
    return this.withheld;
  }

  member(endpointId: string): BusMemberSnapshot | undefined {
    const m = this.members.get(endpointId);
    return m ? snapshot(m) : undefined;
  }

  /** Every live connection, the provider's own seat included. */
  connections(): BusMemberSnapshot[] {
    return [...this.members.values()].map(snapshot);
  }

  /**
   * Take the channel provider. Call it synchronously after `Channel.create` resolves: the
   * renderer's `ChannelProvider` starts with `connectListener = () => {}`, which ACCEPTS every
   * connection, until `onConnection` replaces it. A connection reaches the provider as a message
   * from the core, handled after the current continuation, so wiring in the same continuation as
   * the `create` keeps any client from being admitted unclassified. A client admitted unclassified
   * anyway would hold no member here, and every action it sent would be refused.
   */
  attach(provider: ChannelProviderLike): void {
    this.provider = provider;
    provider.onConnection((identity, payload) => this.admit(identity, payload));
    provider.onDisconnection((identity) => this.depart(identity));
    provider.register(BusChannelActions.sub, (payload, identity) =>
      this.asChannelHandler(() => {
        const parsed = BusTopicsSchema.safeParse(payload);
        if (!parsed.success) throw new PlatformError(ErrorCodes.ProtocolError, 'malformed sub payload');
        this.subscribe(this.requireMember(identity), parsed.data.topics);
      }),
    );
    provider.register(BusChannelActions.unsub, (payload, identity) =>
      this.asChannelHandler(() => {
        const parsed = BusTopicsSchema.safeParse(payload);
        if (!parsed.success) throw new PlatformError(ErrorCodes.ProtocolError, 'malformed unsub payload');
        this.unsubscribe(this.requireMember(identity), parsed.data.topics);
      }),
    );
    provider.register(BusChannelActions.env, (payload, identity) =>
      this.asChannelHandler(() => {
        // The parse drops any `attested` a sender wrote, and any member the schema does not declare.
        const parsed = BusSendSchema.safeParse(payload);
        if (!parsed.success) throw new PlatformError(ErrorCodes.ProtocolError, 'malformed env payload');
        this.send(this.requireMember(identity), parsed.data.envelope as Envelope);
      }),
    );
  }

  /**
   * The provider window's own seat on the bus: a transport that calls the hub in process. The
   * provider's `PlatformBus` (the kernel's control plane) runs over it exactly as an app's runs
   * over `OpenFinTransport`, holding the `provider` role.
   */
  memberTransport(): Transport {
    return new HubSeat(this, `provider-${++this.localSeats}`);
  }

  // ------------------------------------------------------------------ connections

  private admit(identity: ChannelIdentity, payload: unknown): void {
    const endpointId = identity.endpointId;
    if (typeof identity.uuid !== 'string' || identity.uuid.length === 0 || typeof endpointId !== 'string') {
      throw new Error(encodeBusRefusal(ErrorCodes.ProtocolError, 'the runtime supplied no usable identity for this connection'));
    }
    const parsed = BusConnectPayloadSchema.safeParse(payload ?? {});
    if (!parsed.success) {
      throw new Error(encodeBusRefusal(ErrorCodes.ProtocolError, 'malformed bus connect payload (expected { key?: string })'));
    }
    // A name only when the runtime gave one. The record a receiver sees as `sender` still needs a
    // name, so it shows the uuid there; but no DECISION is taken on that stand-in (see below).
    const givenName = typeof identity.name === 'string' && identity.name.length > 0 ? identity.name : undefined;
    const name = givenName ?? identity.uuid;
    const outside = isOutsideIdentity(identity);
    const presented = parsed.data.key;

    if (presented !== undefined && !this.key.matches(presented)) {
      this.activity('unauthorized', `bus connect from ${identity.uuid}/${name} REFUSED — the bus key presented does not match`);
      throw new Error(encodeBusRefusal(ErrorCodes.Unauthorized, 'the bus key presented does not match the key this platform issued'));
    }

    // Classified once; an app id is evaluated on demand (it depends on the launch ledger).
    let role: BusRole | undefined;
    let speaksForApp = false;
    if (outside) {
      role = presented !== undefined ? 'bridge' : undefined;
    } else if (!isWindowOrView(identity)) {
      // An iframe or an unknown entity type: no role, no app (like an outsider with no key).
    } else if (givenName !== undefined && identity.uuid === this.router.uuid && givenName === this.router.name) {
      role = 'router';
    } else {
      speaksForApp = true;
    }
    const uuid = identity.uuid;
    const hosting = this.hostingUuids.has(uuid);
    const ledger = this.ledger;
    const appIdOf = (): string | undefined => {
      if (!speaksForApp) return undefined;
      // No name: the uuid is still the app outside a hosting uuid; under one, there is no name to
      // look up, and the uuid (the HOST's) must never stand in for it.
      if (givenName === undefined) return hosting ? undefined : uuid;
      return attestedAppId(
        { uuid, name: givenName, ...(typeof identity.entityType === 'string' ? { entityType: identity.entityType } : {}) },
        this.hostingUuids,
        ledger,
      );
    };

    const channelIdentity: ChannelIdentity = { uuid: identity.uuid, name, endpointId };
    const entityType = typeof identity.entityType === 'string' ? identity.entityType : 'unknown';
    const member: Member = {
      key: endpointId,
      identityKey: role !== undefined ? `role:${role}` : `${entityType}:${uuid}/${givenName ?? ''}`,
      entityType: typeof identity.entityType === 'string' ? identity.entityType : undefined,
      vouched: !outside && isWindowOrView(identity),
      identity: { uuid: identity.uuid, name },
      role,
      get appId() {
        return appIdOf();
      },
      claims: new Set(),
      topics: new Set(),
      channelIdentity,
      deliver: (envelope, sender) => {
        void this.provider?.dispatch(channelIdentity, BusChannelActions.env, { envelope, sender }).catch((err: unknown) => {
          // The recipient left between the routing decision and the dispatch; its departure is
          // already on its way to `depart`.
          this.log.debug('delivery to a departed connection dropped', { endpointId, err: String(err) });
        });
      },
    };
    this.members.set(endpointId, member);
    // A launch the router reported is pending until its window shows up; this is that moment — but
    // only for a connection the runtime vouches for, of the kind the launch created (the ledger
    // checks the kind). An outside process presenting the name through `requestingIdentity`, or an
    // iframe, holds no place in the runtime's namespace and must not complete someone's launch.
    if (givenName !== undefined && member.vouched && member.entityType !== undefined) {
      this.ledger.markConnected(uuid, givenName, member.entityType);
    }
    if (role === 'bridge') this.activity('register', `bridge connected to the bus (${identity.uuid})`);
  }

  private depart(identity: ChannelIdentity): void {
    if (typeof identity.endpointId === 'string') {
      const m = this.members.get(identity.endpointId);
      if (m) this.remove(m);
      return;
    }
    // No endpoint named: the runtime itself drops every connection of this uuid and name, so the
    // hub does the same rather than keep claims alive for connections the runtime has closed.
    for (const m of [...this.members.values()]) {
      if (m.channelIdentity && m.identity.uuid === identity.uuid && m.identity.name === (identity.name ?? identity.uuid)) {
        this.remove(m);
      }
    }
  }

  /** @internal the provider seat's half of the lifecycle. */
  attachLocal(key: string, session: TransportSession): Member {
    const member: Member = {
      key,
      identityKey: 'role:provider',
      entityType: undefined,
      vouched: false,
      identity: { ...this.self },
      role: 'provider',
      appId: undefined,
      claims: new Set(),
      topics: new Set(),
      // Asynchronous like every real transport, so a handler never runs re-entrantly inside the
      // sender's call; the copy carries the attestation without touching the shared envelope.
      deliver: (envelope, sender) => queueMicrotask(() => session.onEnvelope({ ...envelope, attested: { ...sender } })),
    };
    this.members.set(key, member);
    return member;
  }

  /** @internal */
  remove(member: Member): void {
    if (this.members.get(member.key) !== member) return;
    this.members.delete(member.key);
    for (const id of [...member.claims]) this.release(member, id);
    this.sweepInboxes();
    for (const k of [...this.withheldLoggedAt.keys()]) {
      if (k.startsWith(`${member.key}\u0000`)) this.withheldLoggedAt.delete(k);
    }
  }

  /**
   * The kernel's word that an instance unregistered or was evicted: its inbox binding is no longer
   * reserved. Dropped now if nobody holds it, or at release if someone still does (the connection
   * may outlive its registration briefly, and taking its claim away mid-reply would lose answers).
   */
  /**
   * The kernel's word that an instance registered (again): if an unregistration had marked its
   * binding to be dropped at release, that no longer applies — the instance is live, and its inbox
   * stays reserved for it.
   */
  rememberInstance(instanceId: string): void {
    const binding = this.inboxes.get(instanceId);
    if (binding) binding.dropOnRelease = false;
  }

  /**
   * Whether a live WINDOW or VIEW the runtime vouches for holds this `(uuid, name)`. The kernel asks
   * before it records a launch: windows and views share one name namespace per uuid, so such a
   * holder means the launch either cannot create its window or would be vouching for something
   * else that already holds the name. Only vouched-for connections count: an outside process can
   * present any `(uuid, name)` through `requestingIdentity` without occupying the namespace, and
   * an iframe's name is its frame's, so letting either count would let it block any launch.
   */
  hasConnection(uuid: string, name: string): boolean {
    for (const m of this.members.values()) {
      if (m.vouched && m.identity.uuid === uuid && m.channelIdentity?.name === name) return true;
    }
    return false;
  }

  forgetInstance(instanceId: string): void {
    const binding = this.inboxes.get(instanceId);
    if (!binding) return;
    if (binding.holder) binding.dropOnRelease = true;
    else this.inboxes.delete(instanceId);
  }

  // ------------------------------------------------------------------ operations

  /** @internal All-or-nothing: every topic is judged before any is applied. */
  subscribe(member: Member, topics: readonly string[]): void {
    this.sweepInboxes();
    for (const topic of topics) {
      const verdict = this.policy.maySubscribe(member, topic);
      if (!verdict.ok) throw refusal(`subscribe to ${topic} refused: ${verdict.reason}`);
      const family = classifyTopic(topic);
      if (family.kind === 'replies') {
        const binding = this.inboxes.get(family.instanceId);
        if (binding && binding.identityKey !== member.identityKey) {
          throw refusal(`subscribe to ${topic} refused: that reply inbox is bound to another participant`);
        }
        if (binding?.holder && binding.holder !== member) {
          throw refusal(`subscribe to ${topic} refused: that reply inbox is held by another live connection`);
        }
      }
    }
    for (const topic of topics) {
      member.topics.add(topic);
      const family = classifyTopic(topic);
      if (family.kind === 'replies') {
        member.claims.add(family.instanceId);
        const binding = this.inboxes.get(family.instanceId);
        if (binding) {
          binding.holder = member;
        } else {
          this.inboxes.set(family.instanceId, {
            identityKey: member.identityKey,
            holder: member,
            releasedAt: 0,
            dropOnRelease: false,
          });
        }
      }
    }
  }

  /** @internal */
  unsubscribe(member: Member, topics: readonly string[]): void {
    for (const topic of topics) {
      member.topics.delete(topic);
      const family = classifyTopic(topic);
      if (family.kind === 'replies') this.release(member, family.instanceId);
    }
  }

  /** Give up `member`'s hold on an inbox; the binding stays (see the class notes). */
  private release(member: Member, instanceId: string): void {
    member.claims.delete(instanceId);
    const binding = this.inboxes.get(instanceId);
    if (!binding || binding.holder !== member) return;
    if (binding.dropOnRelease) {
      this.inboxes.delete(instanceId);
      return;
    }
    binding.holder = undefined;
    binding.releasedAt = this.now();
  }

  /** Drop every binding nobody has held for {@link INBOX_BINDING_TTL_MS}. */
  private sweepInboxes(): void {
    const at = this.now();
    for (const [id, binding] of this.inboxes) {
      if (!binding.holder && at - binding.releasedAt >= INBOX_BINDING_TTL_MS) this.inboxes.delete(id);
    }
  }

  /** @internal */
  send(member: Member, envelope: Envelope): void {
    const topic = envelope.topic;
    if (member.role === undefined && member.appId === undefined) {
      throw refusal(`send to ${topic} refused: this connection has neither a platform role nor an app`);
    }
    if (!member.claims.has(envelope.source.instanceId)) {
      throw refusal(
        `send to ${topic} refused: source.instanceId ${envelope.source.instanceId} is not a reply inbox this connection holds`,
      );
    }
    if (member.role === undefined && envelope.source.appId !== member.appId) {
      throw refusal(`send to ${topic} refused: source.appId ${envelope.source.appId} is not this connection's app (${member.appId})`);
    }
    const verdict = this.policy.maySend(member, envelope);
    if (!verdict.ok) throw refusal(`send to ${topic} refused: ${verdict.reason}`);

    const wire = stripAttestation(envelope);
    // The hub's own classification travels with the identity: the kernel believes a launched name
    // only for the entity type the router created, and takes launch reports only from the router role.
    const sender: BusSender = {
      uuid: member.identity.uuid,
      name: member.identity.name,
      ...(member.entityType !== undefined ? { entityType: member.entityType } : {}),
      ...(member.role !== undefined ? { role: member.role } : {}),
    };
    for (const recipient of [...this.members.values()]) {
      if (recipient === member || !recipient.topics.has(topic)) continue;
      if (this.policy.mayDeliver(recipient, wire)) recipient.deliver(wire, sender);
      else this.noteWithheld(recipient, topic, member);
    }
  }

  private noteWithheld(recipient: Member, topic: string, from: Member): void {
    this.withheld++;
    const key = `${recipient.key}\u0000${topic}`;
    const at = this.now();
    const last = this.withheldLoggedAt.get(key);
    if (last !== undefined && at - last < WITHHELD_LOG_INTERVAL_MS) return;
    this.withheldLoggedAt.set(key, at);
    const who = recipient.appId ?? recipient.role ?? `${recipient.identity.uuid}/${recipient.identity.name}`;
    this.activity('withheld', `${topic} from ${from.appId ?? from.role ?? from.identity.uuid} withheld from ${who} (subscribed, not entitled)`);
  }

  private requireMember(identity: ChannelIdentity): Member {
    const m = identity.endpointId !== undefined ? this.members.get(identity.endpointId) : undefined;
    if (!m) throw refusal('this connection is not admitted to the bus');
    return m;
  }

  /**
   * Run an operation for a channel client and translate a refusal into what the runtime can
   * carry: a message. `encodeBusRefusal` keeps the code inside it, and the client transport
   * recovers it (`decodeBusRefusal`), so the actor sees `UNAUTHORIZED` and not a bare string.
   */
  private asChannelHandler(op: () => void): undefined {
    try {
      op();
      return undefined;
    } catch (err) {
      const perr = PlatformError.from(err);
      throw new Error(encodeBusRefusal(perr.code, perr.message));
    }
  }

  private activity(kind: KernelActivity['kind'], text: string): void {
    this.log.info(text);
    this.events.emit('activity', { at: this.now(), kind, text });
  }
}

function snapshot(m: Member): BusMemberSnapshot {
  return { identity: { ...m.identity }, role: m.role, appId: m.appId, claims: [...m.claims], topics: [...m.topics] };
}

/** The provider window's own seat: a {@link Transport} that calls the hub in process. */
class HubSeat implements Transport {
  readonly name = 'bus-hub';
  private member: Member | undefined;

  constructor(
    private readonly hub: BusHub,
    private readonly key: string,
  ) {}

  connect(session: TransportSession): Promise<void> {
    if (this.member) this.hub.remove(this.member);
    this.member = this.hub.attachLocal(this.key, session);
    return Promise.resolve();
  }

  subscribe(topic: string): Promise<void> {
    return this.run((m) => this.hub.subscribe(m, [topic]));
  }

  unsubscribe(topic: string): Promise<void> {
    return this.run((m) => this.hub.unsubscribe(m, [topic]));
  }

  send(env: Envelope): Promise<void> {
    return this.run((m) => this.hub.send(m, stripAttestation(env)));
  }

  close(): Promise<void> {
    if (this.member) this.hub.remove(this.member);
    this.member = undefined;
    return Promise.resolve();
  }

  private run(op: (member: Member) => void): Promise<void> {
    if (!this.member) {
      return Promise.reject(new PlatformError(ErrorCodes.Disconnected, 'the provider seat is not connected', { retryable: true }));
    }
    try {
      op(this.member);
      return Promise.resolve();
    } catch (err) {
      return Promise.reject(PlatformError.from(err));
    }
  }
}

/**
 * Structural view of `fin.InterApplicationBus.Channel.create`, the one call that makes this
 * window the hub. Same no-@openfin/core stance as the transports.
 */
interface FinChannelCreate {
  InterApplicationBus: { Channel: { create(channelName: string): Promise<ChannelProviderLike> } };
}

export interface StartBusHubOptions extends BusHubOptions {
  /**
   * `Channel.create`. Defaults to `fin.InterApplicationBus.Channel.create`; injectable so the
   * fail-closed path can be driven by a fabric whose name is already taken.
   */
  createChannel?: (channelName: string) => Promise<ChannelProviderLike>;
}

/**
 * The outcome of claiming `platform-bus`. A failure is a RESULT, not a throw, because the caller
 * must act on it in a specific way (fail closed and say so) rather than let a generic boot error
 * handler decide; `activity` is the line to show, built here so every host words it the same.
 */
export type StartBusHubResult =
  | { ok: true; hub: BusHub }
  | { ok: false; squatted: boolean; reason: string; activity: KernelActivity };

/** The core's words for a taken name (`browser-process.js`, `createChannel`). */
const NAME_IN_USE = /is already in use/;

/**
 * Create the `platform-bus` channel in this (provider) window and attach a hub to it.
 *
 * **Call it as early in the provider's boot as possible — before `fin.Platform.init`.** The
 * renderer's `Channel.create` is one `create-channel` action to the core and waits on nothing
 * platform initialisation provides (unlike `connect`, which first awaits the channel API's own
 * readiness), so the provider can claim the name before anything else in its boot awaits.
 *
 * **Why early matters: squatting.** The core allows one channel per name (`createChannel`: "channelName
 * … is already in use"), and clients connect to whoever holds the name. A client cannot reliably
 * tell a squatter from the provider: the provider identity a client is handed is the channel
 * record, built as `{ ...getEntityIdentity(creator), channelName, channelId }`, and for an outside
 * process that presented a `requestingIdentity` naming a window that exists, `getEntityIdentity`
 * returns `{ uuid, name, isExternal: false }` — the outside markers (`runtimeUuid`,
 * `entityType`) are dropped. So an outside process that creates `platform-bus` first, naming the
 * provider window, is indistinguishable from the provider to every client. The defence is
 * therefore on this side: claim the name first, and if it is already taken, FAIL CLOSED — no hub,
 * no seat for the provider, and a loud `unauthorized` entry. Never retry (the squatter holds the
 * name for as long as it likes) and never fall back to another fabric (that would reopen the
 * topic fan-out the hub exists to close). Any other create failure is reported the same way, with
 * its own message: a provider that cannot claim the name cannot know who holds it either.
 *
 * The hub is attached in the same continuation as `create` resolves; see {@link BusHub.attach}.
 */
export async function startBusHub(options: StartBusHubOptions): Promise<StartBusHubResult> {
  const log = options.logger ?? createLogger('bus-hub');
  const now = options.now ?? Date.now;
  let createChannel = options.createChannel;
  if (!createChannel) {
    const fin = getOpenFin() as unknown as FinChannelCreate | undefined;
    if (!fin) throw new PlatformError(ErrorCodes.Disconnected, 'OpenFin runtime (fin) is not available');
    createChannel = (name) => fin.InterApplicationBus.Channel.create(name);
  }

  let provider: ChannelProviderLike;
  try {
    provider = await createChannel(BUS_CHANNEL_NAME);
  } catch (err) {
    const message = err instanceof Error ? err.message : String(err);
    const squatted = NAME_IN_USE.test(message);
    const reason = squatted
      ? `${BUS_CHANNEL_NAME} is already in use by another participant: the container bus is COMPROMISED ` +
        `(something claimed the channel before the platform provider), so no hub was started and the ` +
        `provider has not joined it. Relaunch the container. (${message})`
      : `${BUS_CHANNEL_NAME} could not be created, so no hub was started and the provider has not joined ` +
        `the bus: ${message}`;
    log.error(reason, { channel: BUS_CHANNEL_NAME, squatted });
    return { ok: false, squatted, reason, activity: { at: now(), kind: 'unauthorized', text: reason } };
  }
  const hub = new BusHub(options);
  hub.attach(provider);
  return { ok: true, hub };
}
