import type { AttestedIdentity, CapabilityRegistration } from '@platform/interop';
import { resultTypeMatches, TypedEmitter } from '@platform/interop';

export interface LiveInstance {
  registration: CapabilityRegistration;
  registeredAt: number;
  lastSeenAt: number;
  /**
   * The container entity this instance registered FROM, as the runtime stamped it on the
   * registration envelope. Present only under OpenFin (the dev WebSocket can attest nothing),
   * which is why every consumer treats its absence as "fall back to heartbeat/TTL".
   */
  attested?: AttestedIdentity;
}

export interface KernelRegistryEvents extends Record<string, unknown> {
  changed: { reason: 'register' | 'unregister' | 'evict'; appId: string; instanceId: string };
}

/**
 * The kernel's view of live app instances and their registered capabilities.
 *
 * Deliberately leaner than the bridge's CapabilityRegistry: the kernel validates
 * what it OWNS — envelope identity and wire shape (routing concerns) — and leaves
 * schema sanitization to the bridge, which owns the MCP surface. Validating the
 * same thing twice in two codebases is how the two validators drift apart; each
 * boundary checks its own invariant instead.
 *
 * Keyed by instanceId (same rule as the bridge): two windows of one app are two
 * providers, and re-registration by the same instance is an idempotent upsert.
 */
export class KernelRegistry {
  readonly events = new TypedEmitter<KernelRegistryEvents>();
  private readonly instances = new Map<string, LiveInstance>();

  constructor(private readonly now: () => number = Date.now) {}

  /**
   * Returns false when the instanceId is already held by a DIFFERENT app.
   *
   * Instances are keyed by instanceId, and re-registration by the same instance is an
   * idempotent upsert — but only for the same app. An instanceId is visible to every app in
   * the container (registrations ride the shared control plane), so without this an app could
   * register under its own, honestly-attested appId while quoting a PEER's instanceId and take
   * over its registry slot — including the attestation stored there, after which the peer's
   * real crash event could no longer evict anything. Identity checks upstream cannot catch
   * that: every field the rogue claims about ITSELF is true.
   */
  register(registration: CapabilityRegistration, attested?: AttestedIdentity): boolean {
    const at = this.now();
    const existing = this.instances.get(registration.instanceId);
    if (existing && existing.registration.appId !== registration.appId) return false;
    // Absence never ERASES a previous attestation: attestation is a property of the plane a
    // message arrived on, not of the message, so a re-registration the transport could not
    // stamp must not downgrade a fact the container already gave us about this instance.
    const attestation = attested ?? existing?.attested;
    this.instances.set(registration.instanceId, {
      registration,
      registeredAt: existing?.registeredAt ?? at,
      lastSeenAt: at,
      ...(attestation ? { attested: attestation } : {}),
    });
    this.events.emit('changed', {
      reason: 'register',
      appId: registration.appId,
      instanceId: registration.instanceId,
    });
    return true;
  }

  /** Returns false for unknown instances — the caller should ask them to resync. */
  heartbeat(instanceId: string): boolean {
    const live = this.instances.get(instanceId);
    if (!live) return false;
    live.lastSeenAt = this.now();
    return true;
  }

  unregister(appId: string, instanceId: string): boolean {
    const live = this.instances.get(instanceId);
    if (!live || live.registration.appId !== appId) return false;
    this.instances.delete(instanceId);
    this.events.emit('changed', { reason: 'unregister', appId, instanceId });
    return true;
  }

  /** TTL backstop for instances that died without saying goodbye. */
  sweep(ttlMs: number): LiveInstance[] {
    const cutoff = this.now() - ttlMs;
    const expired: LiveInstance[] = [];
    for (const [instanceId, live] of this.instances) {
      if (live.lastSeenAt < cutoff) {
        this.instances.delete(instanceId);
        expired.push(live);
        this.events.emit('changed', {
          reason: 'evict',
          appId: live.registration.appId,
          instanceId,
        });
      }
    }
    return expired;
  }

  /**
   * Evict every instance bound to a container entity the runtime has declared gone.
   *
   * The complement of {@link sweep}: TTL infers death from silence (slow, and honour-system —
   * a frozen renderer keeps its registration alive as far as heartbeats can tell), whereas this
   * acts on a fact the container observed. The matching rule follows entity SCOPE:
   * a `name` present means a window/view-level event, so both parts must match; a `name`
   * absent means an application-level event, which takes every window of that application
   * with it.
   *
   * An instance with no attestation can never match, and that is the correct answer rather
   * than a gap: we do not know which entity it registered from, so guessing by appId would
   * let one container event evict a WebSocket-connected app it has nothing to do with. Those
   * instances keep the TTL backstop.
   */
  evictByContainerIdentity(identity: { uuid: string; name?: string }): LiveInstance[] {
    const evicted: LiveInstance[] = [];
    for (const [instanceId, live] of this.instances) {
      const attested = live.attested;
      if (!attested || attested.uuid !== identity.uuid) continue;
      if (identity.name !== undefined && attested.name !== identity.name) continue;
      this.instances.delete(instanceId);
      evicted.push(live);
      this.events.emit('changed', {
        reason: 'evict',
        appId: live.registration.appId,
        instanceId,
      });
    }
    return evicted;
  }

  get(instanceId: string): LiveInstance | undefined {
    return this.instances.get(instanceId);
  }

  all(): CapabilityRegistration[] {
    return [...this.instances.values()].map((l) => l.registration);
  }

  /**
   * The live instance whose registration owns a channel-bound resource on `channelId`, if any.
   * The broker uses this (in-process, NOT a wire shape) to resolve the owner of a targetless
   * `platform.GetResourceStream:<channelId>` raise. First match wins — a channelId is owned by a
   * single registering app in this design.
   */
  ownerOfResourceChannel(channelId: string): { appId: string; instanceId: string } | undefined {
    for (const reg of this.all()) {
      if (reg.resources.some((r) => r.binding.type === 'channel' && r.binding.channelId === channelId)) {
        return { appId: reg.appId, instanceId: reg.instanceId };
      }
    }
    return undefined;
  }

  /**
   * Live instances with a registered tool bound to the given named intent, optionally narrowed
   * to those whose binding declares `contextType` and/or returns `resultType`, each carrying the
   * result type its binding declares.
   *
   * The narrowing serves FDC3 discovery, where `findIntent(intent, context, resultType)` means
   * "who handles this intent FOR this kind of thing AND answers with that kind of thing" — a
   * filter the spec makes a MUST (`api/ref/DesktopAgent.md`). It is not a requirement of the
   * query: an unnarrowed call (the router's liveness query) is unaffected. Result-type matching
   * is exact, and an app that declared none is excluded from a result-typed query rather than
   * assumed to match — the same rule and the same reasoning as the bridge's `IntentCatalog`,
   * which answers the other origin of this identical question.
   */
  liveHandlersOf(
    intent: string,
    contextType?: string,
    resultType?: string,
  ): Array<{ appId: string; instanceId: string; title?: string; resultType?: string }> {
    const out: Array<{ appId: string; instanceId: string; title?: string; resultType?: string }> = [];
    for (const reg of this.all()) {
      const tool = reg.tools.find(
        (t) =>
          t.binding.type === 'intent' &&
          t.binding.intent === intent &&
          (contextType === undefined || t.binding.contextType === contextType) &&
          resultTypeMatches(t.binding.type === 'intent' ? t.binding.resultType : undefined, resultType),
      );
      if (!tool || tool.binding.type !== 'intent') continue;
      out.push({
        appId: reg.appId,
        instanceId: reg.instanceId,
        ...(reg.appTitle ? { title: reg.appTitle } : {}),
        ...(tool.binding.resultType ? { resultType: tool.binding.resultType } : {}),
      });
    }
    return out;
  }

  /**
   * Every named intent some live instance handles for `contextType`, with its handlers — the
   * context-first shape of the query above, and the container's own half of
   * `fdc3.findIntentsByContext`.
   *
   * `resultType` narrows per app with exactly {@link liveHandlersOf}'s rule (`resultTypeMatches`:
   * exact or a bare `channel` widening, and an app that declared none is excluded from a
   * result-typed query). `findIntentsByContext` is the context-first form of the same question —
   * *"Find all the available intents for a particular context, and optionally a desired result
   * context type"* (`spec/fdc3/v2.2.3/website/docs/api/ref/DesktopAgent.md`) — so its answer about
   * a desk must not differ from `findIntent`'s. An intent whose every candidate is filtered out is not listed at all,
   * because an `AppIntent` with no apps would advertise an intent nobody can be raised for.
   */
  liveIntentsForContextType(
    contextType?: string,
    resultType?: string,
  ): Array<{ intent: string; apps: Array<{ appId: string; instanceId: string; title?: string; resultType?: string }> }> {
    const byIntent = new Map<string, Array<{ appId: string; instanceId: string; title?: string; resultType?: string }>>();
    for (const reg of this.all()) {
      for (const tool of reg.tools) {
        if (tool.binding.type !== 'intent' || !tool.binding.intent) continue;
        if (contextType !== undefined && tool.binding.contextType !== contextType) continue;
        if (!resultTypeMatches(tool.binding.resultType, resultType)) continue;
        const apps = byIntent.get(tool.binding.intent) ?? [];
        // One app may register several tools on one intent; it is still one candidate.
        if (!apps.some((a) => a.instanceId === reg.instanceId)) {
          apps.push({
            appId: reg.appId,
            instanceId: reg.instanceId,
            ...(reg.appTitle ? { title: reg.appTitle } : {}),
            ...(tool.binding.resultType ? { resultType: tool.binding.resultType } : {}),
          });
        }
        byIntent.set(tool.binding.intent, apps);
      }
    }
    return [...byIntent.entries()]
      .sort(([a], [b]) => (a < b ? -1 : a > b ? 1 : 0))
      .map(([intent, apps]) => ({ intent, apps }));
  }

  get size(): number {
    return this.instances.size;
  }
}
