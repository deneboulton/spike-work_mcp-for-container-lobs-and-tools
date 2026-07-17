import type { CapabilityRegistration } from '@platform/interop';
import { TypedEmitter } from '@platform/interop';

export interface LiveInstance {
  registration: CapabilityRegistration;
  registeredAt: number;
  lastSeenAt: number;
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

  register(registration: CapabilityRegistration): void {
    const at = this.now();
    const existing = this.instances.get(registration.instanceId);
    this.instances.set(registration.instanceId, {
      registration,
      registeredAt: existing?.registeredAt ?? at,
      lastSeenAt: at,
    });
    this.events.emit('changed', {
      reason: 'register',
      appId: registration.appId,
      instanceId: registration.instanceId,
    });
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

  /** Live instances with a registered tool bound to the given named intent. */
  liveHandlersOf(intent: string): Array<{ appId: string; instanceId: string }> {
    return this.all()
      .filter((reg) =>
        reg.tools.some((tool) => tool.binding.type === 'intent' && tool.binding.intent === intent),
      )
      .map((reg) => ({ appId: reg.appId, instanceId: reg.instanceId }));
  }

  get size(): number {
    return this.instances.size;
  }
}
