import { Fdc3RemoteTopics, KernelTopics, TopicPrefixes, Topics, type Envelope } from '@platform/interop';

/**
 * Who may subscribe to, send on and receive each topic of the container bus.
 *
 * The bus hub (`busHub.ts`) is delivery only; every judgement about a topic lives here, behind
 * three questions the hub asks. They are separate because they are answered at different times
 * and fail differently:
 *
 * - **`maySubscribe`** is asked once, when a connection subscribes, and refuses only
 *   CATEGORICALLY — when the answer can never change for this connection (a desk asking for a
 *   role-only topic, an app asking for another app's tools). The refusal is loud: the
 *   subscriber's dispatch rejects with `UNAUTHORIZED`.
 * - **`maySend`** is asked per envelope, before routing, and is equally loud to the sender. It
 *   reads the registry for one family, channels, where only the declaring app (or a role) may send:
 *   asked per envelope, so it too follows registration and unregistration with no extra code.
 * - **`mayDeliver`** is asked per recipient, at delivery time, and answers everything that
 *   depends on the registry. Asking late is the point: an app may subscribe to its intent topic
 *   before its registration lands and starts receiving the moment it does, and an app that
 *   unregisters stops receiving with no code of its own. A withheld delivery is silent to the
 *   would-be recipient (it learns nothing about traffic it may not see) and counted by the hub.
 *
 * Alternatives rejected: deciding delivery at subscribe time against the registry (it races
 * registration, and goes stale on unregistration unless subscriptions are revoked, which is
 * bookkeeping the late check makes unnecessary); and a per-topic ACL table the provider is told
 * about (a second source of truth beside the registry, which already knows which app binds what).
 *
 * The table, by topic family (built from the builders' prefixes in `@platform/interop`, never from
 * hand-written strings, so a renamed builder cannot silently fall out of the policy):
 *
 * | Topic | Subscribe | Send | Delivered to |
 * |---|---|---|---|
 * | `platform/replies/<id>` | anyone (the hub enforces one claimant, bound to its identity) | anyone | the claimant only |
 * | `platform/control`, `platform/broadcast/<type>` | anyone | anyone | every subscriber |
 * | `platform/tools|templates|views/<appId>/…` | that app | platform roles | that app |
 * | `platform/intents/<intent>` | app connections | platform roles | apps whose live registration binds it |
 * | `platform/channels/<id>` | apps and roles | roles, and the app that owns `<id>` | roles, and the app that owns `<id>` |
 * | `platform/sampling` | the provider | app connections | the provider |
 * | kernel/router/FDC3-remote plumbing | platform roles | platform roles | role subscribers |
 * | …of which the API-key questions on `platform/kernel/query` | — | verify: the bridge; create/list/revoke: the router | role subscribers |
 * | anything else | refused | refused | — |
 *
 * "Broadcast stays open" is a decision, not a default: most broadcast traffic is intra-app
 * context sharing, and FDC3 user channels are open by definition.
 */

/** The platform roles. Each is exempt from the app-id rules, never from the inbox rule. */
export type BusRole = 'provider' | 'router' | 'bridge';

/** What the policy knows about a connection: decided once, at connect time, by the hub. */
export interface BusParticipant {
  /** The hub's record of the connection's identity (what receivers see as `sender`). */
  readonly identity: { readonly uuid: string; readonly name: string };
  /** A platform role, or undefined for an app connection or an unroled outsider. */
  readonly role: BusRole | undefined;
  /**
   * The app this connection speaks for (`attestedAppId`), or undefined for a role and for an
   * outside connection, whose uuid and name prove nothing.
   */
  readonly appId: string | undefined;
  /** The reply-inbox ids this connection has claimed. */
  readonly claims: ReadonlySet<string>;
}

export type BusVerdict = { ok: true } | { ok: false; reason: string };

export interface BusPolicy {
  maySubscribe(participant: BusParticipant, topic: string): BusVerdict;
  maySend(participant: BusParticipant, envelope: Envelope): BusVerdict;
  mayDeliver(participant: BusParticipant, envelope: Envelope): boolean;
}

/**
 * The registry questions delivery depends on. A view, not the registry itself, so the policy
 * can be built before the registry exists (the provider window creates the hub first, because
 * apps start connecting the moment it exists) and tested without one.
 */
export interface BusRegistryView {
  appBindsIntent(appId: string, intent: string): boolean;
  /** The ONE app that owns a channel id (see `KernelRegistry.channelOwner`), or undefined. */
  channelOwner(channelId: string): string | undefined;
}

/** The topic families of the table above. */
export type TopicFamily =
  | { kind: 'replies'; instanceId: string }
  | { kind: 'open' }
  | { kind: 'appScoped'; appId: string }
  | { kind: 'intent'; intent: string }
  | { kind: 'channel'; channelId: string }
  | { kind: 'sampling' }
  | { kind: 'roleOnly' }
  | { kind: 'unknown' };

const ROLE_ONLY: ReadonlySet<string> = new Set([
  KernelTopics.kernelBridge,
  KernelTopics.kernelIngress,
  KernelTopics.kernelQuery,
  KernelTopics.routerRoute,
  Fdc3RemoteTopics.remote,
  Fdc3RemoteTopics.remoteChannel,
]);

const APP_SCOPED_PREFIXES = [TopicPrefixes.tools, TopicPrefixes.templates, TopicPrefixes.views] as const;

/**
 * The API-key questions on `platform/kernel/query`, and the ONE role allowed to ask each. The topic
 * is already role-only; these are narrower, because a role is not a single trust level:
 * - verify answers "is this hash a live key, and whose?". Only the bridge has a reason to ask, and
 *   any other asker would be running an oracle over the user's keys.
 * - create, list and revoke manage the keys, and the operator does that in the router window.
 *   The bridge must not mint itself a key or revoke the user's; the provider asks nobody.
 * Judged here, per envelope, so a refusal is loud to the sender (UNAUTHORIZED), like every other
 * send rule. The control plane checks the same rule again on the attested role it is handed, so the
 * rule holds even for a hub built with a different policy. Every other question on the topic is
 * left to every role, as before.
 */
const API_KEY_QUERY_ROLES: Readonly<Record<string, BusRole>> = {
  'kernel.query.apiKeyVerify': 'bridge',
  'kernel.query.apiKeyCreate': 'router',
  'kernel.query.apiKeyList': 'router',
  'kernel.query.apiKeyRevoke': 'router',
};

/** The one role that may send this payload on `platform/kernel/query`, or undefined when any role may. */
export function apiKeyQueryRole(payload: unknown): BusRole | undefined {
  if (typeof payload !== 'object' || payload === null) return undefined;
  const type = (payload as { type?: unknown }).type;
  return typeof type === 'string' && Object.hasOwn(API_KEY_QUERY_ROLES, type) ? API_KEY_QUERY_ROLES[type] : undefined;
}

/**
 * Classify a topic. Exact topics first, then prefixes; a prefix with an empty remainder is not a
 * member of its family (`platform/intents/` names no intent). An app-scoped topic must have an
 * owner segment AND something after it, because the builders always produce both.
 */
export function classifyTopic(topic: string): TopicFamily {
  if (topic === Topics.control) return { kind: 'open' };
  if (topic === Topics.sampling) return { kind: 'sampling' };
  if (ROLE_ONLY.has(topic)) return { kind: 'roleOnly' };

  const rest = (prefix: string): string | undefined =>
    topic.startsWith(prefix) && topic.length > prefix.length ? topic.slice(prefix.length) : undefined;

  const replies = rest(TopicPrefixes.replies);
  if (replies !== undefined) return { kind: 'replies', instanceId: replies };
  if (rest(TopicPrefixes.broadcast) !== undefined) return { kind: 'open' };
  const intent = rest(TopicPrefixes.intent);
  if (intent !== undefined) return { kind: 'intent', intent };
  const channelId = rest(TopicPrefixes.channel);
  if (channelId !== undefined) return { kind: 'channel', channelId };
  for (const prefix of APP_SCOPED_PREFIXES) {
    const scoped = rest(prefix);
    if (scoped === undefined) continue;
    const slash = scoped.indexOf('/');
    if (slash <= 0 || slash === scoped.length - 1) return { kind: 'unknown' };
    return { kind: 'appScoped', appId: scoped.slice(0, slash) };
  }
  return { kind: 'unknown' };
}

const OK: BusVerdict = { ok: true };
const refuse = (reason: string): BusVerdict => ({ ok: false, reason });
const isApp = (p: BusParticipant): boolean => p.appId !== undefined;
const isRole = (p: BusParticipant): boolean => p.role !== undefined;

/** The container's policy: the table above, over a live registry. */
export class PlatformBusPolicy implements BusPolicy {
  constructor(private readonly registry: BusRegistryView) {}

  maySubscribe(p: BusParticipant, topic: string): BusVerdict {
    const family = classifyTopic(topic);
    switch (family.kind) {
      case 'replies':
      case 'open':
        return OK;
      case 'appScoped':
        return p.appId === family.appId ? OK : refuse(`only ${family.appId} may serve ${topic}`);
      case 'intent':
        return isApp(p) ? OK : refuse(`only app connections receive intents (${topic})`);
      case 'channel':
        return isApp(p) || isRole(p) ? OK : refuse(`only app connections and platform roles use ${topic}`);
      case 'sampling':
        return p.role === 'provider' ? OK : refuse(`only the platform provider serves ${topic}`);
      case 'roleOnly':
        return isRole(p) ? OK : refuse(`${topic} is for platform roles only`);
      case 'unknown':
        return refuse(`${topic} is not a platform topic`);
    }
  }

  maySend(p: BusParticipant, envelope: Envelope): BusVerdict {
    const topic = envelope.topic;
    const family = classifyTopic(topic);
    switch (family.kind) {
      case 'replies':
      case 'open':
        return OK;
      case 'roleOnly': {
        if (!isRole(p)) return refuse(`only platform roles send on ${topic}`);
        const only = topic === KernelTopics.kernelQuery ? apiKeyQueryRole(envelope.payload) : undefined;
        if (only !== undefined && p.role !== only) {
          const type = (envelope.payload as { type: string }).type;
          return refuse(`${type} on ${topic} is for the ${only} role only`);
        }
        return OK;
      }
      case 'appScoped':
      case 'intent':
        return isRole(p) ? OK : refuse(`only platform roles send on ${topic}`);
      case 'channel':
        // A channel's traffic is its owner's and the platform's: the owner publishes data and its
        // demand-driven host answers snapshot requests to the requester's inbox; the bridge and the
        // router publish listener counts and ask for snapshots. Any other app sending here could
        // forge data or listener counts the bridge believes, or ask the owner for a snapshot that
        // the owner would answer to the asker's own inbox — reading the stream by request instead
        // of by subscription. So the sender must be the declaring app, judged NOW, like delivery.
        return isRole(p) || (p.appId !== undefined && p.appId === this.registry.channelOwner(family.channelId))
          ? OK
          : refuse(`only platform roles and the app that owns channel ${family.channelId} send on ${topic}`);
      case 'sampling':
        return isApp(p) ? OK : refuse(`only app connections ask for sampling (${topic})`);
      case 'unknown':
        return refuse(`${topic} is not a platform topic`);
    }
  }

  mayDeliver(p: BusParticipant, envelope: Envelope): boolean {
    const family = classifyTopic(envelope.topic);
    switch (family.kind) {
      case 'replies':
        return p.claims.has(family.instanceId);
      case 'open':
        return true;
      case 'appScoped':
        return p.appId === family.appId;
      case 'intent':
        return p.appId !== undefined && this.registry.appBindsIntent(p.appId, family.intent);
      case 'channel':
        return isRole(p) || (p.appId !== undefined && p.appId === this.registry.channelOwner(family.channelId));
      case 'sampling':
        return p.role === 'provider';
      case 'roleOnly':
        return isRole(p);
      case 'unknown':
        return false;
    }
  }
}
