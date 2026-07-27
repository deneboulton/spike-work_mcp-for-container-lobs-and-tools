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
 *
 * The three methods overridden here are the broker's intent surface, and their ARGUMENT shapes
 * are taken verbatim from the adapter's own declarations
 * (`node_modules/openfin-adapter/src/api/interop/InteropBroker.d.ts`), all three marked "Must be
 * overridden":
 *
 *   handleFiredIntent(intent: OpenFin.Intent, clientIdentity: OpenFin.ClientIdentity): Promise<unknown>
 *   handleInfoForIntent(options: OpenFin.InfoForIntentOptions, clientIdentity: OpenFin.ClientIdentity): Promise<unknown>
 *   handleInfoForIntentsByContext(context: OpenFin.Context, clientIdentity: OpenFin.ClientIdentity): Promise<unknown>
 *
 * with `InfoForIntentOptions` documented there as `{ name: string; context?: Context }`. What
 * those declarations do NOT pin down is the RETURN shape — all three are `Promise<unknown>`, and
 * the client side (`getInfoForIntent<T = unknown>`) is equally open. Returning an FDC3 `AppIntent`
 * (and an `AppIntent[]` for the by-context variant) is therefore an ASSUMPTION about how
 * OpenFin's FDC3 layer maps broker answers onto `fdc3.findIntent`, and it is one only a live
 * container run can confirm.
 */

import type {
  Fdc3AppIntent,
  Fdc3AppMetadata,
  RemoteFindIntent,
  RemoteFindIntentResponse,
  RemoteFindIntentsByContext,
  RemoteFindIntentsByContextResponse,
  RemoteRaiseIntent,
  RemoteRaiseIntentResponse,
} from '@platform/interop';
import { RemoteIntentMessageTypes } from '@platform/interop';

/** The bridge's default name for the container's own Desktop Agent (`Fdc3:ContainerAgentName`). */
export const DEFAULT_CONTAINER_AGENT_NAME = 'openfin-container';

/**
 * Everything the broker needs from outside itself. Two families:
 *
 * - LOCAL lookups (`resolveIntentTarget`, `localAppsForIntent`, …) are in-process reads of the
 *   kernel's own registry — no wire shape, no round trip.
 * - REMOTE calls are the bridge asking the connected Desktop Agents on the container's behalf.
 *   They are hooks rather than a bus dependency so this file stays free of transport plumbing:
 *   the composition root wires them to `platform/fdc3/remote`, and a container with no bridge
 *   link simply leaves them undefined, which degrades to container-only answers.
 */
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

  /**
   * The container's own Desktop Agent name, as the bridge assigns it. A raise targeting THIS
   * name is local; any other name is remote. Defaults to {@link DEFAULT_CONTAINER_AGENT_NAME},
   * which matches the bridge's own default — a deployment that renames the container agent must
   * set both, and the bridge refuses a self-targeted remote raise anyway, so a mismatch costs a
   * refusal rather than a loop. Having the name in two places at all is demo-grade; the fix (the
   * bridge announcing its assigned name on the kernel link) is in docs/PRODUCTION-READINESS.md.
   */
  containerAgentName?: string;

  /** Container apps that register `intent` (optionally narrowed by context type), from the kernel registry. */
  localAppsForIntent?: (intent: string, contextType?: string) => Fdc3AppMetadata[];

  /** Every intent some container app handles for a context type, one AppIntent per intent name. */
  localIntentsForContext?: (contextType?: string) => Fdc3AppIntent[];

  /** Fan a findIntent out to the Desktop Agents connected to the bridge. */
  findRemoteIntent?: (request: RemoteFindIntent) => Promise<RemoteFindIntentResponse>;

  /** The same, context-first. */
  findRemoteIntentsByContext?: (request: RemoteFindIntentsByContext) => Promise<RemoteFindIntentsByContextResponse>;

  /** Raise at an app fronted by another Desktop Agent, via the bridge. */
  raiseRemoteIntent?: (request: RemoteRaiseIntent) => Promise<RemoteRaiseIntentResponse>;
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
  const containerAgent = hooks?.containerAgentName ?? DEFAULT_CONTAINER_AGENT_NAME;

  /**
   * The appId of the entity that made the call, from the identity the RUNTIME stamped on it.
   *
   * `name` first, not `uuid`: a manifest-launched desk has uuid === name === appId, while a
   * launch-on-intent desk is a child window of the Interop Router (`fin.Window.create({ name:
   * appId })`) and attests `{ uuid: 'interop-router', name: 'fx-trader' }` — its appId is in the
   * name. This is attribution for the bridge's loop guard, not authorisation, so being wrong
   * costs a weaker guard rather than a security hole; the authorisation-grade version of the same
   * question is the kernel's attested-registration check.
   */
  const callerAppId = (clientIdentity: any): string | undefined =>
    (typeof clientIdentity?.name === 'string' ? clientIdentity.name : undefined) ??
    (typeof clientIdentity?.uuid === 'string' ? clientIdentity.uuid : undefined);

  // `interopOverride` is called with the base class and may return a promise; we have no async
  // work of our own, so this resolves immediately with the subclass instance.
  return (InteropBroker: any): Promise<any> => {
    class KernelInteropBroker extends InteropBroker {
      /**
       * `findIntent` for a container app: the container's own apps AND every app the connected
       * Desktop Agents front, as one answer.
       *
       * The merge is why this override exists. A container app calling `fdc3.findIntent` should
       * see one desktop, not "the container's half"; the bridge is the only thing that can see
       * the other agents, and FDC3 bridging gives it exactly one way to ask them — fan-out
       * (there is no `addIntentListener` message, so a remote app is never declared to anyone).
       * Remote candidates carry their own `desktopAgent`, which is what makes them addressable
       * by a follow-up raise.
       *
       * Degradation is deliberate: a bridge that is down, or a container with no bridge link at
       * all, leaves `findRemoteIntent` undefined or rejecting, and the app still gets the
       * container's own apps. Discovery narrowing is never worth failing the call over.
       */
      async handleInfoForIntent(options: any, clientIdentity: any): Promise<Fdc3AppIntent> {
        const intent: string = options?.name;
        const context = options?.context;
        const contextType: string | undefined = typeof context?.type === 'string' ? context.type : undefined;
        const local = hooks?.localAppsForIntent?.(intent, contextType) ?? [];

        let remote: Fdc3AppMetadata[] = [];
        try {
          const answer = await hooks?.findRemoteIntent?.({
            type: RemoteIntentMessageTypes.findIntent,
            intent,
            ...(context ? { context } : {}),
            ...(options?.resultType ? { resultType: options.resultType } : {}),
          });
          remote = answer?.appIntent.apps ?? [];
          if (answer?.errorSources?.length) {
            // Partial-result disclosure, surfaced where a human can see it. The FDC3 API has
            // nowhere to put it: findIntent returns an AppIntent, not a provenance record.
            activity(
              `findIntent '${intent}': ${answer.errorSources.map((s) => s.desktopAgent).join(', ')} did not answer ` +
                `(${answer.errorDetails?.join('; ') ?? 'no detail'})`,
            );
          }
        } catch (err) {
          activity(`findIntent '${intent}': remote fan-out unavailable (${String(err)}) — answering with container apps only`);
        }

        activity(
          `handleInfoForIntent '${intent}' from ${callerAppId(clientIdentity) ?? '?'} → ${local.length} local + ${remote.length} remote`,
        );
        return { intent: { name: intent }, apps: [...local, ...remote] };
      }

      /**
       * `findIntentsByContext` — the same merge, keyed by intent name so one intent offered by
       * both a container app and a remote one comes back as a single AppIntent with both.
       */
      async handleInfoForIntentsByContext(context: any, clientIdentity: any): Promise<Fdc3AppIntent[]> {
        const contextType: string | undefined = typeof context?.type === 'string' ? context.type : undefined;
        const byIntent = new Map<string, Fdc3AppMetadata[]>();
        const merge = (appIntents: Fdc3AppIntent[]): void => {
          for (const ai of appIntents) {
            const apps = byIntent.get(ai.intent.name) ?? [];
            apps.push(...ai.apps);
            byIntent.set(ai.intent.name, apps);
          }
        };

        merge(hooks?.localIntentsForContext?.(contextType) ?? []);
        try {
          const answer = await hooks?.findRemoteIntentsByContext?.({
            type: RemoteIntentMessageTypes.findIntentsByContext,
            context,
          });
          merge(answer?.appIntents ?? []);
        } catch (err) {
          activity(`findIntentsByContext '${contextType ?? '?'}': remote fan-out unavailable (${String(err)})`);
        }

        activity(`handleInfoForIntentsByContext '${contextType ?? '?'}' from ${callerAppId(clientIdentity) ?? '?'} → ${byIntent.size} intent(s)`);
        return [...byIntent.entries()]
          .sort(([a], [b]) => (a < b ? -1 : a > b ? 1 : 0))
          .map(([name, apps]) => ({ intent: { name }, apps }));
      }

      async handleFiredIntent(intent: any, clientIdentity: any): Promise<unknown> {
        // The FDC3 target rides `intent.metadata?.target`; probe `intent.target` too and log
        // the shape the runtime actually sends so live verification can confirm the mapping.
        const target = intent?.metadata?.target ?? intent?.target;
        const explicitAppId = typeof target === 'string' ? target : target?.appId;
        const targetAgent: string | undefined = typeof target === 'string' ? undefined : target?.desktopAgent;
        activity(
          `handleFiredIntent '${intent?.name}' from ${clientIdentity?.name ?? clientIdentity?.uuid ?? '?'} ` +
            `→ target=${JSON.stringify(target ?? null)}`,
        );

        // A target naming ANOTHER Desktop Agent leaves the container entirely: there is no local
        // listener to set, so this branch returns before setIntentTarget is ever reached. Naming
        // our own agent is treated as local, which is what makes the third addressing level
        // (`desktopAgent`) free for container apps to use uniformly.
        if (targetAgent && targetAgent !== containerAgent) {
          return await this.raiseRemote(intent, explicitAppId, targetAgent, clientIdentity);
        }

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

      /**
       * The outbound leg: hand the raise to the bridge, which forwards it down the owning
       * agent's socket and relays the answer back.
       *
       * Both phases arrive together (the bus settles once — see the collapse note in
       * `packages/interop/src/protocol/fdc3Remote.ts`), so the resolution and the result are
       * returned as one object. A failure is thrown with the FDC3 error LITERAL as the message,
       * because that literal is what an FDC3 caller branches on — the ordinary rejection contract
       * of `fdc3.raiseIntent`, preserved across a hop it never sees.
       */
      private async raiseRemote(intent: any, appId: string | undefined, targetAgent: string, clientIdentity: any): Promise<unknown> {
        if (!hooks?.raiseRemoteIntent) {
          throw new Error(`no bridge link — cannot raise '${intent?.name}' at desktop agent '${targetAgent}'`);
        }
        if (!appId) {
          // The bridge never resolves ambiguity (a bridged raiseIntentRequest MUST carry `app`),
          // so an agent-targeted raise with no appId is a caller error, exactly as it is on the
          // socket. Fail fast rather than fan a resolution out.
          throw new Error(`a raise at desktop agent '${targetAgent}' must name an appId`);
        }

        const source = callerAppId(clientIdentity);
        activity(`raising '${intent?.name}' at ${appId}@${targetAgent} for ${source ?? '?'}`);
        const answer = await hooks.raiseRemoteIntent({
          type: RemoteIntentMessageTypes.raiseIntent,
          intent: intent?.name,
          context: intent?.context,
          app: { appId, desktopAgent: targetAgent },
          ...(source ? { source: { appId: source } } : {}),
        });

        if (answer.error) {
          activity(`remote raise of '${intent?.name}' at ${appId}@${targetAgent} failed: ${answer.error} (${answer.errorDetail ?? ''})`);
          throw new Error(answer.error);
        }
        // `source` follows the shape the local branch returns, so a caller that only reads
        // `source.appId` cannot tell the two planes apart — and the live container run confirmed
        // OpenFin builds a correct IntentResolution from it (right appId, instanceId and
        // desktopAgent), with the remote handler reached.
        //
        // `result` is the extra, and it is where this is INCOMPLETE under OpenFin. The runtime
        // settles `IntentResolution.getResult()` from intent-result plumbing keyed on a LOCAL
        // intent listener; this branch returns before `setIntentTarget` is reached, so nothing
        // ever settles it and a desk that awaits `getResult()` hangs. The value below is reachable
        // as `resolution.result`, but that is not where FDC3 says to look. Confirmed live
        // 2026-07-27; the fix is a kernel-owned proxy listener that fronts the remote app for the
        // duration of the raise, so the runtime has something local to settle against — never a
        // private accessor taught to desks. See docs/PRODUCTION-READINESS.md.
        return {
          source: answer.resolution?.source ?? { appId, desktopAgent: targetAgent },
          intent: intent?.name,
          result: answer.result?.context,
        };
      }
    }
    return Promise.resolve(new KernelInteropBroker());
  };
}
