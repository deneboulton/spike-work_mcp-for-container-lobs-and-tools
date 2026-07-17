/**
 * The kernel's OpenFin interop-broker override — the container-native ingress choke point
 * (ARCHITECTURE "Design feedback #1: the kernel as interop-broker override"). Under OpenFin
 * the kernel window is a platform provider, and `fin.Platform.init({ interopOverride })`
 * installs THIS broker: every native `fdc3.raiseIntent` in the container is fired at it.
 *
 * Why it must exist at all: a bare OpenFin platform's `InteropBroker.handleFiredIntent` is
 * UNIMPLEMENTED — without an override, every raiseIntent rejects (spike finding,
 * docs/spikes/resource-lifecycle-channels.md). So this override is a PREREQUISITE for the
 * native intent path, not polish.
 *
 * The OpenFin classes are typed `any` on purpose: we take the same "structural, no
 * @openfin/core dependency" stance as the bus transport, but the runtime hands us the
 * `InteropBroker` base class to subclass, which no structural interface can express. That
 * `any` is confined to this file (the sanctioned exception); the exported factory signature
 * is fully typed.
 */

/** Observability hook: the broker reports the intent target shape and each routing decision. */
export interface KernelBrokerHooks {
  onActivity?: (text: string) => void;
  /**
   * Optional registry-backed resolver for an UNADDRESSED raise. A native raise the router fires
   * without a target (the resource-stream leg is the sole case — `platform.GetResourceStream:
   * <channelId>` deliberately carries no target so it resolves from the registry) is handed here;
   * returning the owning app targets it, returning `undefined` falls through to the no-target
   * error. An explicit target on the raise always wins over this — same fail-fast-not-resolve
   * stance as before, extended with a programmatic lookup, never a user dialog.
   */
  resolveIntentTarget?: (intent: string) => { appId: string } | undefined;
}

/**
 * Build the `interopOverride` function `fin.Platform.init` expects. The runtime calls it with
 * the base `InteropBroker` class; we return a subclass that routes intents PROGRAMMATICALLY —
 * straight at the addressed app, never a resolver dialog (an MCP-originated raise is headless;
 * a dialog popping would be a regression from fail-fast-with-candidates).
 */
export function createKernelInteropOverride(hooks?: KernelBrokerHooks): (InteropBroker: any) => Promise<any> {
  const activity = (text: string): void => hooks?.onActivity?.(text);
  const resolveIntentTarget = hooks?.resolveIntentTarget;

  // `interopOverride` is called with the base class and may return a promise; we have no async
  // work of our own, so this resolves immediately with the subclass instance.
  return (InteropBroker: any): Promise<any> => {
    class KernelInteropBroker extends InteropBroker {
      async handleFiredIntent(intent: any, clientIdentity: any): Promise<{ source: { appId: string } }> {
        // The FDC3 target rides `intent.metadata?.target`; probe `intent.target` too and log
        // the shape the runtime actually sends so live verification can confirm the mapping.
        const target = intent?.metadata?.target ?? intent?.target;
        const explicitAppId = typeof target === 'string' ? target : target?.appId;
        activity(
          `handleFiredIntent '${intent?.name}' from ${clientIdentity?.name ?? clientIdentity?.uuid ?? '?'} ` +
            `→ target=${JSON.stringify(target ?? null)}`,
        );

        // Precedence: an explicit target on the raise wins (4A behaviour); else a registry-backed
        // resolver may name the owner (4B resource streams — a suffixed, targetless intent); else
        // it is a caller error. Still never a resolver dialog — the fallback is a lookup, not UI.
        const appId = explicitAppId ?? (intent?.name ? resolveIntentTarget?.(intent.name)?.appId : undefined);

        if (!appId) {
          // No target and no resolver hit → the kernel routes programmatically only; there is no
          // dialog. A targetless, unresolvable raise is a caller error, not a prompt-the-user
          // moment. Never show UI.
          throw new Error('no target on intent raise — kernel routes programmatically only, no resolver');
        }

        // Our OpenFin manifests set uuid === appId, and a classic-app connection's primary
        // identity `name` equals its uuid — so { uuid: appId, name: appId } addresses the app's
        // real intent listener. Some runtimes reject the paired shape; fall back to { uuid }.
        try {
          await super.setIntentTarget(intent, { uuid: appId, name: appId });
        } catch (err) {
          activity(`setIntentTarget({uuid,name}) failed for ${appId} (${String(err)}); retrying {uuid}`);
          await super.setIntentTarget(intent, { uuid: appId });
        }
        return { source: { appId } };
      }
    }
    return Promise.resolve(new KernelInteropBroker());
  };
}
