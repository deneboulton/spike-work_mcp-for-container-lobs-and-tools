import {
  Fdc3RemoteTopics,
  RemoteChannelEventAckSchema,
  RemoteChannelInboundSchema,
  RemoteFindIntentResponseSchema,
  RemoteFindIntentsByContextResponseSchema,
  RemoteRaiseIntentResponseSchema,
  connectInterop,
  createLogger,
  getOpenFin,
  interopBrokerChannelName,
  isOpenFin,
  probeInteropBroker,
  resourceStreamChannelId,
  type Fdc3AppIntent,
  type Fdc3AppMetadata,
  type Interop,
  type Logger,
  type PlatformBus,
} from '@platform/interop';
import {
  AppDirectory,
  ContainerLifecycleWatcher,
  DEFAULT_CONTAINER_AGENT_NAME,
  KernelControlPlane,
  createKernelInteropOverride,
  type RemoteChannelLink,
} from '@platform/kernel';
import { enableWebTracingFromEnv } from '@platform/telemetry-web';

/**
 * Boots the kernel window: one bus seat (`platform-kernel`), one control plane.
 *
 * The hosted app registry is fetched once at boot. Losing it is deliberately
 * non-fatal — the kernel's core job (registration authority, ingress, liveness)
 * doesn't depend on it; only launch-on-intent metadata does. A production kernel
 * would refresh the registry periodically / on a push; a boot-time fetch keeps
 * the demo honest without pretending to be a config service.
 */
const log = createLogger('platform-kernel');

export interface KernelBoot {
  interop: Interop;
  kernel: KernelControlPlane;
  directory: AppDirectory | undefined;
  /**
   * Set when this window found a broker already installed and refused to install a second one.
   * The kernel's bus duties are running, but native intent delivery in this container belongs
   * to a provider that no longer exists, so the message names the only fix: relaunch.
   */
  brokerConflict: string | undefined;
}

/**
 * What the kernel window says — everywhere it can say it — when it finds the container's interop
 * broker already installed. One string, so the log line, the activity feed and the banner cannot
 * drift into three different accounts of the same event.
 */
const BROKER_CONFLICT_MESSAGE =
  'This kernel window was reloaded: the container already has an interop broker installed by the ' +
  'previous document, and a second one cannot replace it. Native intent delivery is therefore ' +
  'owned by a provider that no longer exists — RELAUNCH THE CONTAINER; reloading again will not fix it.';

let bootPromise: Promise<KernelBoot> | undefined;

export function bootKernel(): Promise<KernelBoot> {
  bootPromise ??= boot().catch((err) => {
    bootPromise = undefined;
    throw err;
  });
  return bootPromise;
}

/**
 * Structural view of `fin.Platform.init` — same "no @openfin/core dependency" stance as the
 * bus transport. The `interopOverride` shape is exactly what {@link createKernelInteropOverride}
 * returns, so the sanctioned broker `any` stays confined to that factory, not this boot code.
 */
interface FinPlatform {
  Platform: {
    init(options: { interopOverride: ReturnType<typeof createKernelInteropOverride> }): Promise<unknown>;
  };
}

/**
 * Install the kernel as the container's interop broker. Under OpenFin this window is the
 * platform provider, so it owns `handleFiredIntent` — the native intent ingress. Guarded on
 * two levels: only under OpenFin at all, and `fin.Platform.init` THROWS when the window is not
 * a platform provider (dev browser, a classic-app manifest), which we catch and log — the
 * kernel's bus-plane duties are unaffected, and apps simply stay on the bus delivery path.
 *
 * The refusal below is the interesting one. `fin.Platform.init` delegates to `fin.Interop.init`,
 * which creates the IAB channel provider `interop-broker-<uuid>` that IS the broker; apps bind
 * their interop clients to that provider instance. A second document in this window (a reload,
 * or a runtime-restarted provider) therefore inherits a container whose apps are all bound to a
 * provider it no longer owns — and every symptom of that is an absence: no handler runs, nothing
 * is logged, `getResult()` hangs. So the presence of the channel is checked BEFORE init and the
 * conflict is stated loudly in three places, because the whole defect being fixed is that the
 * failure said nothing at all.
 *
 * Returns the conflict message, or `undefined` when the broker was installed (or when there was
 * legitimately nothing to install).
 */
async function installInteropBroker(logger: Logger, hooks: BrokerWiring): Promise<string | undefined> {
  if (!isOpenFin()) return undefined;
  const fin = getOpenFin() as unknown as Partial<FinPlatform>;
  if (!fin.Platform || typeof fin.Platform.init !== 'function') {
    logger.warn('fin.Platform.init unavailable — native intent brokering disabled');
    return undefined;
  }

  const brokerUuid = selfUuid();
  // `unknown` (a runtime whose channel list we cannot read) deliberately proceeds: refusing on
  // "I could not look" would take a working container down, and the init below still fails
  // audibly if a provider is in fact there.
  if (brokerUuid && (await probeInteropBroker(brokerUuid, logger)) === 'installed') {
    logger.error(BROKER_CONFLICT_MESSAGE, { brokerUuid, channel: interopBrokerChannelName(brokerUuid) });
    return BROKER_CONFLICT_MESSAGE;
  }

  try {
    await fin.Platform.init({
      interopOverride: createKernelInteropOverride({
        onActivity: (text) => logger.info(text),
        ...hooks,
      }),
    });
    logger.info('kernel interop broker installed — native intent ingress active');
    return undefined;
  } catch (err) {
    logger.warn('fin.Platform.init failed (window is not a platform provider) — native intent brokering disabled', {
      err: String(err),
    });
    return undefined;
  }
}

/** This window's own uuid — the name the container's interop broker is installed under. */
function selfUuid(): string | undefined {
  const me = (getOpenFin() as unknown as { me?: { uuid?: unknown } } | undefined)?.me;
  return typeof me?.uuid === 'string' && me.uuid.length > 0 ? me.uuid : undefined;
}

/** The broker hooks this composition root supplies (everything but `onActivity`). */
type BrokerWiring = Omit<Parameters<typeof createKernelInteropOverride>[0] & object, 'onActivity'>;

/**
 * How long the kernel waits for the bridge to collate a fan-out.
 *
 * Strictly OUTSIDE the bridge's own per-peer budget (`Fdc3:PeerRequestTimeoutMs`, 1500ms) and
 * matching the spec's recommended maximum for an agent awaiting a bridge response, so the
 * bridge's partial-result answer — which names the slow peer — surfaces instead of this
 * timeout, which names nobody.
 */
const REMOTE_DISCOVERY_TIMEOUT_MS = 3_000;

/**
 * The outer bound on a remote raise. Generous for the same reason sampling's is: a raise's
 * result can wait on a human at the far end. The bridge's `Fdc3:ForwardRaiseTimeoutMs` (60s) is
 * the authoritative deadline, so its more specific error should always surface first.
 */
const REMOTE_RAISE_TIMEOUT_MS = 65_000;

/**
 * How long a holder-side channel event waits for the bridge's ack. Short on purpose: the bridge's
 * side of this is bookkeeping plus one enqueue on the creating agent's socket, with nothing to wait
 * on, so a slow answer means the link is unwell rather than the work being hard. A timeout is
 * narrated and the proxy channel is left alone — the authoritative end of a channel is a `closed`
 * push or a refused ack, never a missing reply.
 */
const REMOTE_CHANNEL_EVENT_TIMEOUT_MS = 3_000;

/**
 * FDC3 AppMetadata for a container app, stamped with the container's own agent name and the
 * result type its intent binding declares. `resultType` stays absent when the app declared none:
 * the field is nullable in `api.schema.json` so an agent that does not know what an app returns
 * can say nothing, and inventing a value is what would make result-typed discovery lie.
 */
const containerApp = (app: {
  appId: string;
  instanceId: string;
  title?: string;
  resultType?: string;
}): Fdc3AppMetadata => ({
  appId: app.appId,
  instanceId: app.instanceId,
  desktopAgent: DEFAULT_CONTAINER_AGENT_NAME,
  ...(app.title ? { title: app.title } : {}),
  ...(app.resultType ? { resultType: app.resultType } : {}),
});

async function boot(): Promise<KernelBoot> {
  // Tracing first, before any span could be started: off unless the environment says otherwise
  // (VITE_CONSOLE_TRACES / VITE_OTLP_TRACES_URL), in which case the kernel's ingress and router
  // legs of every invocation are recorded under the bridge's dispatch span.
  enableWebTracingFromEnv('platform-kernel', import.meta.env);
  // The broker is installed before the control plane and the bus seat exist (it must be in place
  // before any app raises an intent), yet its lookups need the LIVE registry and its remote calls
  // need the bus. Bridge the two with holders the closures read at call time — well after boot,
  // so both are set by then.
  let kernel: KernelControlPlane | undefined;
  let bus: PlatformBus | undefined;
  // The broker hands this over during `fin.Platform.init`, long before the bus seat exists; the
  // subscription that feeds it is wired once `bus` is up.
  let remoteChannels: RemoteChannelLink | undefined;

  const resolveIntentTarget = (intent: string): { appId: string } | undefined => {
    const channelId = resourceStreamChannelId(intent);
    if (!channelId || !kernel) return undefined;
    const owner = kernel.registry.ownerOfResourceChannel(channelId);
    return owner ? { appId: owner.appId } : undefined;
  };

  /**
   * One remote call to the bridge's FDC3 surface. The response is schema-checked before it is
   * handed back: this is the one leg of the container's FDC3 answer that comes from OUTSIDE the
   * container, and a malformed one should fail as a validation error rather than as an undefined
   * property three frames later.
   */
  const askBridge = async <T>(payload: object, schema: { parse: (v: unknown) => T }, timeoutMs: number): Promise<T> => {
    if (!bus) throw new Error('the kernel bus seat is not up yet');
    return schema.parse(await bus.request(Fdc3RemoteTopics.remote, payload, { timeoutMs }));
  };

  const brokerWiring: BrokerWiring = {
    // Resolve a targetless resource-stream raise (`platform.GetResourceStream:<channelId>`) to
    // the app that registered that channel. The kernel owns the live registry, so ownership is
    // an in-process lookup — no wire shape. Explicit-target intent raises never reach here.
    resolveIntentTarget,
    // The container's own half of FDC3 discovery: an in-process registry read, merged by the
    // broker with the bridge's fan-out so an app sees one desktop rather than two halves.
    localAppsForIntent: (intent, contextType, resultType) =>
      (kernel?.registry.liveHandlersOf(intent, contextType, resultType) ?? []).map(containerApp),
    localIntentsForContext: (contextType, resultType): Fdc3AppIntent[] =>
      (kernel?.registry.liveIntentsForContextType(contextType, resultType) ?? []).map((entry) => ({
        intent: { name: entry.intent },
        apps: entry.apps.map(containerApp),
      })),
    findRemoteIntent: (request) => askBridge(request, RemoteFindIntentResponseSchema, REMOTE_DISCOVERY_TIMEOUT_MS),
    findRemoteIntentsByContext: (request) =>
      askBridge(request, RemoteFindIntentsByContextResponseSchema, REMOTE_DISCOVERY_TIMEOUT_MS),
    raiseRemoteIntent: (request) => askBridge(request, RemoteRaiseIntentResponseSchema, REMOTE_RAISE_TIMEOUT_MS),
    sendRemoteChannelEvent: (event) => askBridge(event, RemoteChannelEventAckSchema, REMOTE_CHANNEL_EVENT_TIMEOUT_MS),
    onRemoteChannelLink: (link) => {
      remoteChannels = link;
    },
  };

  // Become the interop broker before anything raises an intent. Non-fatal everywhere it can't:
  // a bare platform's handleFiredIntent is unimplemented, so this is the prerequisite for the
  // native path, but its absence just leaves the bus plane in charge.
  const brokerConflict = await installInteropBroker(log, brokerWiring);

  const interop = await connectInterop({ appId: 'platform-kernel', logger: log });
  bus = interop.bus;

  // The inbound half of a remote result channel. A malformed push is dropped rather than thrown on:
  // this topic is fed by the bridge and the broker's own narration is a better place for the
  // complaint than an unhandled rejection inside a bus delivery.
  bus.subscribe(Fdc3RemoteTopics.remoteChannel, (env) => {
    const parsed = RemoteChannelInboundSchema.safeParse(env.payload);
    if (!parsed.success) {
      log.warn('unreadable remote result-channel push — dropped', { issues: parsed.error.issues.length });
      return;
    }
    remoteChannels?.deliver(parsed.data);
  });

  // A RECONNECT is the moment the kernel learns there was an outage, and it is the only honest
  // moment to act: while the link is down nothing arrives anyway, and a bridge that came back may be
  // a different process with no memory of these channels — a proxy fed by such a bridge would leave
  // a desk listening to a stream nobody produces. So every remote result channel is retired here and
  // the desks are told. A graceful bridge shutdown is the other half of this and does not rely on it:
  // `ResultChannelRegistry.Dispose` publishes a `closed` for each container-held channel first.
  interop.bus.events.on('connected', ({ reconnected }) => {
    if (reconnected) remoteChannels?.linkLost('the bridge link was interrupted');
  });

  let directory: AppDirectory | undefined;
  try {
    directory = await AppDirectory.fetch(new URL('/app-registry.json', window.location.href).toString());
    log.info('app registry loaded', { apps: directory.entries.map((e) => e.appId) });
  } catch (err) {
    log.warn('app registry unavailable — launch-on-intent disabled', { err: String(err) });
  }

  // Lifecycle liveness is container-only. Outside OpenFin there is no `fin.System` to listen
  // to, so the dev-browser and app-direct paths stay byte-identical on heartbeat/TTL — the same
  // opportunistic-attach stance the native FDC3 wiring takes. The watcher is constructed HERE,
  // at the composition root, and handed to the control plane as a seam: `@platform/kernel`'s
  // eviction logic stays a plain method call in tests, with no OpenFin dependency.
  const lifecycle = isOpenFin() ? new ContainerLifecycleWatcher({ logger: log }) : undefined;

  kernel = new KernelControlPlane(interop.bus, {
    ...(directory ? { directory } : {}),
    ...(lifecycle ? { lifecycle } : {}),
    logger: log,
  });
  kernel.start();

  return { interop, kernel, directory, brokerConflict };
}
