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
  Fdc3Context,
  Fdc3Listener,
  Fdc3Subset,
  RemoteFindIntent,
  RemoteFindIntentResponse,
  RemoteFindIntentsByContext,
  RemoteFindIntentsByContextResponse,
  RemoteRaiseIntent,
  RemoteRaiseIntentResponse,
} from '@platform/interop';
import { attachNativeFdc3, getOpenFin, RemoteIntentMessageTypes } from '@platform/interop';

/** The bridge's default name for the container's own Desktop Agent (`Fdc3:ContainerAgentName`). */
export const DEFAULT_CONTAINER_AGENT_NAME = 'openfin-container';

/**
 * The reserved context field that correlates one remote raise as it passes through the runtime.
 *
 * A raise arrives at `handleFiredIntent` and comes back — moments later, through machinery we do
 * not control — at the proxy intent listener. Nothing the runtime carries between those two points
 * identifies WHICH raise it is: the intent name is shared by every concurrent raise of the same
 * intent, and the listener's `source` metadata names the raiser, not the raise. So the broker
 * stamps its own token onto the context it hands `setIntentTarget`, and the proxy listener reads it
 * back. FDC3's base context schema is explicitly open (`context.schema.json`: `"additionalProperties":
 * true`), and this stamped copy is delivered ONLY to the kernel's own listener — `setIntentTarget`
 * is documented as naming the single recipient ("used to tell the InteropBroker which application
 * should receive the intent when it is ready", `InteropBroker.d.ts`) — so the raiser's context object
 * is never mutated and no app ever sees the field.
 */
const REMOTE_RAISE_TOKEN = 'platform.remoteRaiseToken';

/**
 * FDC3's explicit "lack of context" type, used when a raise carried no context at all
 * (`spec/fdc3/v2.2.3/…/context/nothing.schema.json`: *"Raising an intent without context"*). The
 * token has to ride SOMETHING context-shaped, and a bare `{ token }` object would be an FDC3
 * context with no `type` — invalid, and the container's fabric drops those.
 */
const NOTHING_CONTEXT_TYPE = 'fdc3.nothing';

/**
 * How long a remote answer waits to be claimed by the proxy listener before it is swept.
 *
 * The runtime normally delivers within milliseconds of `setIntentTarget`; this bound exists so a
 * delivery that never happens (the target window died, the runtime dropped it) costs one map entry
 * for a while rather than for the lifetime of the container.
 */
const PROXY_DELIVERY_WINDOW_MS = 30_000;

/** The sliver of `fin` that carries this window's own identity — the target a proxied raise uses. */
interface FinSelf {
  me?: { uuid?: unknown; name?: unknown };
}

/**
 * Read the kernel window's identity from the runtime. Absent off-container (dev browser, vitest),
 * which is the signal to skip the proxy entirely and leave the broker on its degraded path.
 */
function selfIdentity(): { uuid: string; name?: string } | undefined {
  const me = (getOpenFin() as unknown as FinSelf | undefined)?.me;
  if (typeof me?.uuid !== 'string' || me.uuid.length === 0) return undefined;
  return { uuid: me.uuid, ...(typeof me.name === 'string' && me.name.length > 0 ? { name: me.name } : {}) };
}

/** A remote raise that has already answered, parked until the runtime delivers it to the proxy. */
interface ProxiedRaise {
  /** The remote `IntentResult.context`, or `undefined` for the void arm. */
  result: Fdc3Context | undefined;
  sweep: ReturnType<typeof setTimeout>;
}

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

  /**
   * Container apps that register `intent`, from the kernel registry, narrowed by the caller's
   * optional context type AND result type. Both narrowings are the spec's MUST — *"An optional
   * input context object and/or `resultType` argument may be specified, which the resolver MUST
   * use to filter the returned applications such that each supports the specified input and
   * result types"* (`api/ref/DesktopAgent.md`) — so the container's own half of the answer
   * filters on exactly what the remote half does, and a container app cannot tell from the
   * result set which half a candidate came from.
   */
  localAppsForIntent?: (intent: string, contextType?: string, resultType?: string) => Fdc3AppMetadata[];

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
      /** Remote answers awaiting collection by the proxy listener, keyed by {@link REMOTE_RAISE_TOKEN}. */
      private readonly proxiedRaises = new Map<string, ProxiedRaise>();

      /** One proxy intent listener per intent NAME, memoised — see {@link proxyListener}. */
      private readonly proxyListeners = new Map<string, Promise<Fdc3Listener | undefined>>();

      /** The kernel's own FDC3 handle, attached once on the first remote raise. */
      private proxyFdc3: Promise<Fdc3Subset | undefined> | undefined;

      /**
       * Token source. A plain counter is enough because this map has exactly one writer and one
       * reader, both in this process: the token never crosses a wire, so it needs to be unique
       * among live raises, not unguessable.
       */
      private raiseSeq = 0;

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
        const resultType: string | undefined = typeof options?.resultType === 'string' ? options.resultType : undefined;
        const local = hooks?.localAppsForIntent?.(intent, contextType, resultType) ?? [];

        let remote: Fdc3AppMetadata[] = [];
        try {
          const answer = await hooks?.findRemoteIntent?.({
            type: RemoteIntentMessageTypes.findIntent,
            intent,
            ...(context ? { context } : {}),
            ...(resultType ? { resultType } : {}),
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

        // A target naming ANOTHER Desktop Agent leaves the container entirely: the work is done by
        // the bridge, and the only thing still set locally is the kernel's own proxy listener, so
        // the runtime has a handler to settle `getResult()` from. Naming our own agent is treated
        // as local, which is what makes the third addressing level (`desktopAgent`) free for
        // container apps to use uniformly.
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
        // real intent listener.
        await this.targetIntent(intent, { uuid: appId, name: appId });
        return { source: { appId } };
      }

      /**
       * Point the runtime at the entity that will handle this intent. Some runtimes reject the
       * paired `{uuid,name}` shape, so the fallback to `{uuid}` alone is part of the contract for
       * every caller — a container app on the local path and the kernel's own proxy alike.
       */
      private async targetIntent(intent: unknown, identity: { uuid: string; name?: string }): Promise<void> {
        try {
          await super.setIntentTarget(intent, identity);
        } catch (err) {
          activity(`setIntentTarget({uuid,name}) failed for ${identity.uuid} (${String(err)}); retrying {uuid}`);
          await super.setIntentTarget(intent, { uuid: identity.uuid });
        }
      }

      /**
       * The outbound leg: hand the raise to the bridge, which forwards it down the owning
       * agent's socket and relays the answer back.
       *
       * Both phases arrive together (the bus settles once — see the collapse note in
       * `packages/interop/src/protocol/fdc3Remote.ts`), and they then part company again: the
       * resolution is returned, and the result is handed to the proxy listener that settles
       * `getResult()` ({@link proxyRemoteResult}).
       *
       * A failure is thrown with the FDC3 error LITERAL as the message, because that literal is
       * what an FDC3 caller branches on — the ordinary rejection contract of `fdc3.raiseIntent`,
       * preserved across a hop it never sees. It surfaces on the raise even when it happened in the
       * RESULT phase (`errorPhase: 'result'`, which FDC3 would put on `getResult()`): a failed
       * answer carries no `IntentResolution` to hand back, so there is nothing to build a
       * resolution from and rejecting the raise is the only honest reading left.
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
        // The answer is in hand, so the raise now takes the ONE hop that makes it look local to the
        // runtime: it is handed to the kernel's proxy listener, whose return value is what settles
        // the raising desk's `getResult()`.
        await this.proxyRemoteResult(intent, answer.result?.context);

        // `source` follows the shape the local branch returns, so a caller that only reads
        // `source.appId` cannot tell the two planes apart — and the live container run confirmed
        // OpenFin builds a correct IntentResolution from it (right appId, instanceId and
        // desktopAgent), with the remote handler reached. Nothing non-standard is added to it: the
        // result reaches the desk through `getResult()`, the only place FDC3 says to look.
        return {
          source: answer.resolution?.source ?? { appId, desktopAgent: targetAgent },
          intent: intent?.name,
        };
      }

      /**
       * The proxy hop. The remote app has no window in this container, so the runtime has no local
       * intent listener to key its result plumbing on — which is exactly why a remote raise's
       * `getResult()` used to hang (confirmed live 2026-07-27). The kernel therefore fronts the
       * remote app itself: it connects an interop client to its OWN broker, registers an intent
       * listener there, and targets the raise at that listener. The listener returns the remote
       * result as its own, and the runtime settles the desk's `getResult()` from it — so a remote
       * raise is indistinguishable from a local one to the desk, which is the whole promise.
       *
       * The raise is ALREADY answered by the time we get here, deliberately. Doing the remote work
       * first buys two things: the `IntentResolution` we return can carry the remote instance's own
       * `source` (the spec is emphatic that `source.instanceId` MUST be set — a resolution built
       * before the answer exists could not have one), and the proxy handler never has to run async
       * work of its own, so no assumption is needed about when the runtime delivers relative to
       * `setIntentTarget` resolving.
       *
       * Degradation is total and silent: off-container, or on a runtime that gives us no FDC3
       * handle, the raise still succeeds and still returns its resolution — only `getResult()` goes
       * back to hanging, which is strictly what happened before the proxy existed.
       *
       * Three ASSUMPTIONS about the runtime live here, none of them stated in the adapter's own
       * declarations (`setIntentTarget` is `@experimental` and returns `Promise<void>`): that the
       * runtime delivers the intent OBJECT passed to `setIntentTarget` rather than a copy it kept
       * from `handleFiredIntent`, so the stamp survives; that a client connected from the kernel
       * window is addressable by the kernel's own identity; and that an intent handler's return
       * value is what settles the raiser's `getResult()` — the same mechanism a container app's
       * handler already relies on. Only a live container run can confirm them, and each fails
       * safe: a wrong assumption costs an unsettled `getResult()`, never a wrong result.
       */
      private async proxyRemoteResult(intent: any, result: Fdc3Context | undefined): Promise<void> {
        const name: string | undefined = intent?.name;
        const me = selfIdentity();
        if (!name || !me) return;
        const listener = await this.proxyListener(name);
        if (!listener) {
          // On-container (we have an identity) a missing proxy is a degradation an operator needs
          // to see: the raise still resolves, so the only symptom is a `getResult()` that never
          // settles — the least diagnosable failure there is if it happens silently.
          activity(`no proxy listener for '${name}' — the raise resolves but getResult() will not settle`);
          return;
        }

        this.raiseSeq += 1;
        const token = `remote-raise-${this.raiseSeq}`;
        this.proxiedRaises.set(token, {
          result,
          sweep: setTimeout(() => this.proxiedRaises.delete(token), PROXY_DELIVERY_WINDOW_MS),
        });

        // The stamped context is a COPY: the raiser's own object is never touched, and this copy
        // travels only as far as the kernel's own listener.
        const stamped = {
          ...intent,
          context: { ...(intent?.context ?? { type: NOTHING_CONTEXT_TYPE }), [REMOTE_RAISE_TOKEN]: token },
        };
        try {
          await this.targetIntent(stamped, me);
        } catch (err) {
          // Nothing will ever claim the entry, so release it now rather than waiting for the sweep.
          this.claim(token);
          activity(`proxy delivery of '${name}' failed (${String(err)}) — getResult() will not settle for this raise`);
        }
      }

      /**
       * The proxy listener for one intent NAME, registered at most once and reused for the life of
       * the broker. Per-name rather than per-broker because `addIntentListener` is keyed on the
       * name — there is no wildcard form in the FDC3 API — and per-name rather than per-raise
       * because a listener is a resource: registering one per raise would leak one subscription per
       * raise, and concurrent raises of the same intent are separated by the token, not by having a
       * listener each.
       *
       * EVERY failure to register is memo-busted so the next raise retries, and the distinction
       * matters more than it looks: `attachNativeFdc3` never throws — it collapses a missing
       * `fin.Interop`, a `connectSync` that hangs past its 3s timeout, and a handle-less client all
       * into `undefined`. So the busy-runtime case, the one most likely to be transient, is exactly
       * the one that arrives as a quiet `undefined` rather than as an exception. Memoising that
       * would strand every remote raise for the life of the window on a single unlucky moment
       * during boot.
       */
      private proxyListener(intent: string): Promise<Fdc3Listener | undefined> {
        let pending = this.proxyListeners.get(intent);
        if (!pending) {
          pending = this.registerProxyListener(intent);
          this.proxyListeners.set(intent, pending);
        }
        return pending;
      }

      private async registerProxyListener(intent: string): Promise<Fdc3Listener | undefined> {
        // `attachNativeFdc3` never throws and answers `undefined` whenever there is no native
        // fabric, so a kernel outside OpenFin simply never gets a proxy. It is attached lazily
        // rather than in the constructor because the broker is constructed DURING
        // `fin.Platform.init` — connecting a client to a broker that is still being installed is a
        // race we have no need to run, since nothing can raise an intent before init returns.
        const me = selfIdentity();
        if (!me) return undefined;
        this.proxyFdc3 ??= attachNativeFdc3(me.uuid).then((native) => native?.fdc3);
        const fdc3 = await this.proxyFdc3;
        if (!fdc3) {
          // Both memos, not just this listener's: a settled `Promise<undefined>` under `??=` is
          // never re-evaluated, so leaving it would make one failed attach permanent. Retrying is
          // cheap off-container — `attachNativeFdc3` short-circuits on `isOpenFin()` with no
          // timeout — so there is nothing to protect by remembering the failure.
          this.proxyFdc3 = undefined;
          this.proxyListeners.delete(intent);
          return undefined;
        }
        try {
          return await fdc3.addIntentListener(intent, (context) => this.claimProxiedResult(intent, context));
        } catch (err) {
          activity(`proxy intent listener for '${intent}' could not be registered (${String(err)})`);
          this.proxyListeners.delete(intent);
          return undefined;
        }
      }

      /**
       * The proxy listener's handler: hand back the remote result this delivery correlates to.
       * Returning it is the whole point — the runtime settles the raising desk's `getResult()` from
       * an intent handler's return value, and this is the local handler it was missing.
       */
      private claimProxiedResult(intent: string, context: unknown): Fdc3Context | undefined {
        const token = (context as Record<string, unknown> | undefined)?.[REMOTE_RAISE_TOKEN];
        const claimed = typeof token === 'string' ? this.claim(token) : undefined;
        if (!claimed) {
          // Either a delivery arrived after its sweep, or something other than a proxied raise was
          // targeted at the kernel. Throwing is the honest answer: an intent listener that returns
          // nothing would silently look like a void result.
          throw new Error(`no remote answer is waiting for this '${intent}' delivery`);
        }
        return claimed.result;
      }

      /** Take an entry out of the parked set exactly once, cancelling its sweep. */
      private claim(token: string): ProxiedRaise | undefined {
        const entry = this.proxiedRaises.get(token);
        if (!entry) return undefined;
        this.proxiedRaises.delete(token);
        clearTimeout(entry.sweep);
        return entry;
      }
    }
    return Promise.resolve(new KernelInteropBroker());
  };
}
