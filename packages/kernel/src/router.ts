import {
  ErrorCodes,
  KernelQueryHandlersResponseSchema,
  KernelTopics,
  PlatformError,
  ProgressReporter,
  RouterRouteSchema,
  TraceAttributes,
  annotateSpan,
  Topics,
  TypedEmitter,
  createLogger,
  newId,
  sleep,
  NATIVE_DEADLINE_MEMBER,
  unwrapNativeResult,
  withTimeout,
  type AppRegistryEntry,
  type Envelope,
  type IntentRaise,
  type Invocation,
  type Logger,
  type NativeFdc3,
  type PlatformBus,
  type Unsubscribe,
} from '@platform/interop';
import type { Context } from '@opentelemetry/api';
import type { AppDirectory } from './appDirectory.js';
import type { AppLauncher } from './launcher.js';

export interface InteropRouterOptions {
  /** Used when an invocation carries no timeoutMs. */
  defaultTimeoutMs?: number;
  /** Subtracted from the caller's budget so inner timeouts surface first. */
  hopMarginMs?: number;
  /** How often to re-ask the kernel for handlers while a launched app boots. */
  launchPollIntervalMs?: number;
  /** Minimum gap between emitted progress frames (advisory narration is throttled). */
  progressThrottleMs?: number;
  /** Hard cap on progress frames emitted per invocation. */
  progressMaxUpdates?: number;
  /**
   * The container's native FDC3 fabric. When present, intent invocations are delivered over a
   * real `fdc3.raiseIntent` (brokered by the kernel) instead of a bus `intent.raise`; the data
   * of the call rides the container's own fabric. Absent (dev/browser, app-direct) → bus path,
   * byte-identical to today.
   */
  native?: NativeFdc3;
  logger?: Logger;
}

export interface RouterActivity {
  at: number;
  kind: 'route' | 'raise' | 'launch' | 'launch-blocked' | 'error';
  text: string;
}

export interface RouterEvents extends Record<string, unknown> {
  activity: RouterActivity;
  /** A launch attempt was blocked (dev-mode popup blocker); UI can offer a manual retry. */
  launchBlocked: { entry: AppRegistryEntry; error: PlatformError };
}

/**
 * The Interop Router: every validated invocation entering the container is
 * delivered by this window — to a live view when one exists, or by LAUNCHING the
 * declaring app first when the hosted app registry says it could handle the
 * intent (launch-on-intent).
 *
 * Two deliberate dependencies shape the design:
 *
 * - Liveness comes from the KERNEL (`kernel.query.handlers`), not from a shadow
 *   registry in the router. Two components each tracking "who is alive" is a
 *   split-brain generator; the router stays stateless and asks the authority.
 *   The cost — one extra bus round-trip per intent — is microseconds on a local
 *   fabric. (A production kernel would likely also offer an "await app ready"
 *   subscription; the poll loop below is the demo-simple version of that.)
 *
 * - Launching is behind AppLauncher because the mechanism is host-specific
 *   (OpenFin window vs browser tab vs test fake) while this routing logic isn't.
 *
 * The registry's intent declarations are treated as routing HINTS, never as
 * contracts: after a launch the router still waits for the app's own live
 * registration to land at the kernel before raising — the app's registered
 * schemas, not the registry document, are what the platform ultimately trusts.
 */
/** How many times a launch-aborted report is tried before the pending expiry is left to it. */
const LAUNCH_ABORT_ATTEMPTS = 3;
const LAUNCH_ABORT_BACKOFF_MS = 100;

export class InteropRouterCore {
  readonly events = new TypedEmitter<RouterEvents>();

  private readonly bus: PlatformBus;
  private readonly directory: AppDirectory | undefined;
  private readonly launcher: AppLauncher;
  private readonly log: Logger;
  private readonly defaultTimeoutMs: number;
  private readonly hopMarginMs: number;
  private readonly launchPollIntervalMs: number;
  private readonly progressThrottleMs: number;
  private readonly progressMaxUpdates: number;
  /**
   * Not readonly: a native handle is bound to one broker installation, so a provider restart
   * replaces it (see `Interop.native`). The router window's composition root drives that through
   * {@link rebindNative}; a router still holding the old handle would raise into a channel
   * nobody serves and every invocation would time out with nothing to read anywhere.
   */
  private native: NativeFdc3 | undefined;
  private subscription: Unsubscribe | undefined;

  constructor(
    bus: PlatformBus,
    launcher: AppLauncher,
    directory?: AppDirectory,
    options?: InteropRouterOptions,
  ) {
    this.bus = bus;
    this.launcher = launcher;
    this.directory = directory;
    this.log = options?.logger ?? createLogger('interop-router');
    this.defaultTimeoutMs = options?.defaultTimeoutMs ?? 10_000;
    this.hopMarginMs = options?.hopMarginMs ?? 250;
    this.launchPollIntervalMs = options?.launchPollIntervalMs ?? 300;
    this.progressThrottleMs = options?.progressThrottleMs ?? 100;
    this.progressMaxUpdates = options?.progressMaxUpdates ?? 20;
    this.native = options?.native;
  }

  start(): void {
    if (this.subscription) throw new PlatformError(ErrorCodes.Internal, 'router already started');
    this.subscription = this.bus.handleRequests(KernelTopics.routerRoute, (payload, env, ctx) =>
      this.handleRoute(payload, env, ctx),
    );
  }

  stop(): void {
    this.subscription?.();
    this.subscription = undefined;
  }

  /**
   * Withdraw a launch report whose window was never created: a recorded name with no window behind
   * it is one any window of the router's application could take. Three attempts with a short
   * backoff; if all fail, the kernel's pending-launch expiry drops the entry (the backstop for a
   * router that cannot reach it, or dies mid-launch).
   */
  private async withdrawLaunch(appId: string, name: string, launchId: string): Promise<void> {
    for (let attempt = 0; attempt < LAUNCH_ABORT_ATTEMPTS; attempt++) {
      try {
        await this.bus.request(KernelTopics.kernelQuery, { type: 'kernel.query.launchAborted', name, launchId }, { timeoutMs: 1_000 });
        return;
      } catch (err) {
        this.log.warn('launch-aborted report failed', { appId, attempt, err: String(err) });
        if (attempt < LAUNCH_ABORT_ATTEMPTS - 1) await sleep(LAUNCH_ABORT_BACKOFF_MS * (attempt + 1));
      }
    }
  }

  /**
   * Adopt a replacement native fabric after the container's interop broker was reinstalled.
   * In-flight raises on the old handle are left to their deadlines rather than cancelled: they
   * are already lost, and a TIMEOUT naming the intent is a better answer than a synthetic one.
   */
  rebindNative(native: NativeFdc3): void {
    this.native = native;
    this.activity('route', 'native fabric rebound — subsequent raises use the new interop broker');
  }

  private async handleRoute(payload: unknown, env: Envelope, ctx: Context): Promise<unknown> {
    const parsed = RouterRouteSchema.safeParse(payload);
    if (!parsed.success) {
      throw new PlatformError(ErrorCodes.ProtocolError, 'malformed router.route payload', {
        details: { issues: parsed.error.issues.slice(0, 3).map((i) => i.message) },
      });
    }
    const invocation = parsed.data.invocation;
    const what = invocation.type === 'intent' ? invocation.intent : invocation.topic;
    this.activity('route', `${invocation.type} ${what}${invocation.target ? ` → ${invocation.target.appId}` : ''} (from ${env.source.appId})`);
    // The bus opened a SERVER span for this route request (parented to the kernel's request
    // span); name the invocation on it so an operator reads the tree without opening payloads.
    // `ctx` is then threaded explicitly through every hop below — the liveness query, the
    // launch wait and the raise — because nothing ambient survives an `await` in a browser.
    annotateSpan(ctx, {
      [TraceAttributes.intent]: what,
      ...(invocation.target ? { [TraceAttributes.targetAppId]: invocation.target.appId } : {}),
    });
    // Narrate the stages back upstream along THIS request's correlation. The reporter
    // bounds/throttles the frames; reportProgress drops them if the bus is mid-blip.
    // Emission is unconditional — cheap and advisory — because the router cannot know
    // whether the far MCP client asked for progress; the bridge relays only if it did.
    const reporter = new ProgressReporter((frame) => this.bus.reportProgress(env, frame), {
      minIntervalMs: this.progressThrottleMs,
      maxUpdates: this.progressMaxUpdates,
    });
    reporter.report(`received ${invocation.type} ${what}`);
    try {
      return await this.route(invocation, reporter, ctx);
    } catch (err) {
      const perr = PlatformError.from(err);
      this.activity('error', `${invocation.type} ${what} failed: ${perr.code} ${perr.message}`);
      throw perr;
    }
  }

  async route(invocation: Invocation, reporter?: ProgressReporter, ctx?: Context): Promise<unknown> {
    // A silent reporter for direct callers that don't care about narration (the
    // ingress path always passes a real one). Progress is advisory: the router's
    // routing logic reads identically whether or not anyone is listening.
    const progress = reporter ?? new ProgressReporter(() => undefined);
    const deadline = Date.now() + (invocation.timeoutMs ?? this.defaultTimeoutMs) - this.hopMarginMs;

    if (invocation.type === 'request') {
      // Request bindings are point-to-point by construction (the registering app
      // owns the topic) — nothing to resolve, just enforce the deadline.
      progress.report(`dispatching request ${invocation.topic}`);
      return this.bus.request(invocation.topic, invocation.payload, {
        timeoutMs: this.remaining(deadline),
        ...(ctx !== undefined ? { context: ctx } : {}),
      });
    }

    const handlers = await this.queryHandlers(invocation.intent, deadline, ctx);

    if (invocation.target) {
      const { appId, instanceId } = invocation.target;
      const live = handlers.find(
        (h) => h.appId === appId && (instanceId === undefined || h.instanceId === instanceId),
      );
      if (live) return this.raise(invocation, live, deadline, progress, ctx);
      return this.launchAndRaise(appId, invocation, deadline, progress, ctx);
    }

    if (handlers.length === 1) return this.raise(invocation, handlers[0]!, deadline, progress, ctx);
    if (handlers.length > 1) {
      throw new PlatformError(
        ErrorCodes.AmbiguousHandler,
        `multiple live apps handle ${invocation.intent}: ${handlers.map((h) => h.appId).join(', ')} — address a target`,
      );
    }

    const launchable = this.directory?.declaringIntent(invocation.intent) ?? [];
    if (launchable.length === 1) return this.launchAndRaise(launchable[0]!.appId, invocation, deadline, progress, ctx);
    if (launchable.length > 1) {
      throw new PlatformError(
        ErrorCodes.AmbiguousHandler,
        `no live handler for ${invocation.intent}, and several apps could be launched for it: ${launchable.map((e) => e.appId).join(', ')} — address a target`,
      );
    }
    throw new PlatformError(
      ErrorCodes.NoHandler,
      `no live handler for ${invocation.intent} and the app registry declares no launchable one`,
    );
  }

  private async launchAndRaise(
    appId: string,
    invocation: Extract<Invocation, { type: 'intent' }>,
    deadline: number,
    progress: ProgressReporter,
    ctx?: Context,
  ): Promise<unknown> {
    const entry = this.directory?.lookup(appId);
    if (!entry || !entry.intents.includes(invocation.intent)) {
      throw new PlatformError(
        ErrorCodes.NoHandler,
        `no live instance of '${appId}' handles ${invocation.intent}, and the app registry does not declare it launchable for that intent`,
      );
    }

    this.activity('launch', `launching ${appId} (${this.launcher.name}) to handle ${invocation.intent}`);
    progress.report(`launching ${appId}…`);
    // A window this launcher creates lives under the router's own application, where the kernel
    // believes a window name only if the launcher reported it (the launch ledger). Reported FIRST,
    // and awaited: a desk that connected to the bus before its report landed would be admitted with
    // no app id and could not register. A failed report fails the launch rather than create a window
    // that could not speak for its app.
    //
    // Each launch carries its own id, so its withdrawal can remove only the entry it created (a
    // failed relaunch must not remove a live window's entry). The kernel refuses the report when a
    // live connection already holds the name — then this launch is not made at all.
    const windowName = this.launcher.windowName?.(entry);
    const launchId = newId();
    if (windowName !== undefined) {
      try {
        await this.bus.request(
          KernelTopics.kernelQuery,
          { type: 'kernel.query.launch', name: windowName, appId, launchId },
          { timeoutMs: Math.max(this.remaining(deadline) - this.hopMarginMs, 100), ...(ctx ? { context: ctx } : {}) },
        );
      } catch (err) {
        const perr = PlatformError.from(err);
        this.activity('error', `launch of ${appId} refused by the kernel (${perr.code}): ${perr.message}`);
        // The report may have been recorded and only its answer lost (a timeout, a dropped reply):
        // withdraw it, or the name would stay vouched for with no window behind it. Harmless when
        // nothing was recorded — the abort removes only an entry this launch id created.
        void this.withdrawLaunch(appId, windowName, launchId);
        throw perr;
      }
    }
    try {
      await this.launcher.launch(entry);
    } catch (err) {
      const perr = PlatformError.from(err);
      if (windowName !== undefined) void this.withdrawLaunch(appId, windowName, launchId);
      if (perr.retryable) this.events.emit('launchBlocked', { entry, error: perr });
      throw perr;
    }

    // The launched app must register with the kernel before the raise: only its
    // live registration — not the registry document — proves it and its schemas
    // are actually there. Poll the authority until it appears or the budget dies.
    //
    // The "waiting" narration is emitted SPARINGLY (once up front, then at most every
    // ~1s) rather than on every poll tick: the poll runs several times a second, and a
    // progress frame per tick would be noise. The reporter's own throttle would also
    // drop most of them, but pacing here keeps the intent explicit — each emitted
    // "waiting" frame is a real ~second of elapsed wait, an honest signal, not filler.
    progress.report(`waiting for ${appId} to register…`);
    let lastWaitingAt = Date.now();
    while (this.remaining(deadline) > this.hopMarginMs) {
      const handlers = await this.queryHandlers(invocation.intent, deadline, ctx);
      const live = handlers.find((h) => h.appId === appId);
      if (live) {
        this.activity('launch', `${appId} registered — delivering ${invocation.intent}`);
        return this.raise(invocation, live, deadline, progress, ctx);
      }
      if (Date.now() - lastWaitingAt >= 1_000) {
        progress.report(`still waiting for ${appId} to register…`);
        lastWaitingAt = Date.now();
      }
      await sleep(Math.min(this.launchPollIntervalMs, this.remaining(deadline)));
    }
    throw new PlatformError(
      ErrorCodes.Timeout,
      `launched '${appId}' but it did not register within the invocation deadline`,
      { retryable: true },
    );
  }

  /**
   * `ctx` is the route request's own SERVER span (see handleRoute), so the raise below becomes
   * its child. It rides the bus raise only: the native plane goes through the container's own
   * FDC3 API, which has no place for a trace context, so a natively delivered intent is the one
   * container leg the trace cannot reach.
   */
  private async raise(
    invocation: Extract<Invocation, { type: 'intent' }>,
    target: { appId: string; instanceId: string },
    deadline: number,
    progress: ProgressReporter,
    ctx?: Context,
  ): Promise<unknown> {
    // Tool arguments become the FDC3-style context, stamped with the registered
    // context type (the router stamps because it is the last hop that knows the
    // binding; apps receive exactly what they would in app-direct mode).
    if (typeof invocation.payload !== 'object' || invocation.payload === null || Array.isArray(invocation.payload)) {
      throw new PlatformError(ErrorCodes.ProtocolError, 'intent invocation payload must be a JSON object');
    }
    const context = { ...(invocation.payload as Record<string, unknown>), type: invocation.contextType };

    // Native plane: deliver over a REAL fdc3.raiseIntent, brokered by the kernel, landing on
    // the app's real intent listener. The bus never carries this call's data — only its
    // control/registration rode the bus. Targeting is by appId only (our manifests set
    // uuid === appId); the invocation's instanceId has no native mapping in this batch.
    //
    // The native context also carries this invocation's absolute deadline as the reserved member
    // `platform.deadline` (see NATIVE_DEADLINE_MEMBER). The runtime cannot cancel a raise: with no
    // ready listener it parks the intent and delivers it whenever the listener registers, possibly
    // long after the TIMEOUT below was answered. The app's native listener compares the stamp with
    // its clock and refuses a late delivery without running the handler, and strips the member
    // either way, so app code receives exactly the context it would on the bus plane.
    if (this.native) {
      this.activity('raise', `${invocation.intent} → ${target.appId} (native fdc3)`);
      progress.report(`raising ${invocation.intent} → ${target.appId} (native)`);
      return this.raiseNative(invocation.intent, { ...context, [NATIVE_DEADLINE_MEMBER]: deadline }, target.appId, deadline);
    }

    const raise: IntentRaise = {
      type: 'intent.raise',
      intent: invocation.intent,
      context,
      target,
    };
    this.activity('raise', `${invocation.intent} → ${target.appId}/${target.instanceId.slice(0, 8)}`);
    progress.report(`raising ${invocation.intent} → ${target.appId}`);
    return this.bus.request(Topics.intent(invocation.intent), raise, {
      timeoutMs: this.remaining(deadline),
      ...(ctx !== undefined ? { context: ctx } : {}),
    });
  }

  /**
   * Deliver an intent over the container's native FDC3 fabric and unwind its result. The raise
   * and `getResult()` are raced against the remaining deadline so a slow app surfaces as a clean
   * TIMEOUT rather than a hang; any thrown fault maps through the platform's error taxonomy
   * (`IntentResolution.getResult()` is thinner than ours, so we normalise at this seam).
   *
   * A handler's failure arrives as the `fault` arm of the `platform.nativeResult` envelope, never
   * as a rejection: the app's listener returns it because a thrown handler reaches `getResult()`
   * only as the bare literal `IntentHandlerRejected`. `unwrapNativeResult` re-throws it as
   * `PlatformError.fromSerialized(fault)`, so the caller sees the handler's own code and message
   * (`HANDLER_ERROR`, `VALIDATION_FAILED`, `TIMEOUT`) exactly as it would on the bus plane.
   */
  private async raiseNative(
    intent: string,
    context: Record<string, unknown>,
    appId: string,
    deadline: number,
  ): Promise<unknown> {
    const native = this.native!;
    try {
      return await withTimeout(
        (async () => {
          const resolution = await native.fdc3.raiseIntent(intent, context, { appId });
          // The app-side native listener wraps results context-shaped (FDC3 drops
          // type-less objects); unwrap so callers see exactly what the handler returned.
          return unwrapNativeResult(await resolution.getResult());
        })(),
        this.remaining(deadline),
        `native raiseIntent ${intent} → ${appId}`,
      );
    } catch (err) {
      throw PlatformError.from(err);
    }
  }

  /**
   * The liveness lookup is work the router does while serving a route, so it sits under the
   * route's own span (`ctx`) — where "the kernel was slow to answer who is alive" becomes
   * visible as its own leg instead of vanishing into the raise's duration.
   */
  private async queryHandlers(
    intent: string,
    deadline: number,
    ctx?: Context,
  ): Promise<Array<{ appId: string; instanceId: string }>> {
    const response = await this.bus.request(
      KernelTopics.kernelQuery,
      { type: 'kernel.query.handlers', intent },
      { timeoutMs: Math.min(2_000, this.remaining(deadline)), ...(ctx !== undefined ? { context: ctx } : {}) },
    );
    return KernelQueryHandlersResponseSchema.parse(response).handlers;
  }

  private remaining(deadline: number): number {
    return Math.max(deadline - Date.now(), 1);
  }

  private activity(kind: RouterActivity['kind'], text: string): void {
    this.log.info(text);
    this.events.emit('activity', { at: Date.now(), kind, text });
  }
}
