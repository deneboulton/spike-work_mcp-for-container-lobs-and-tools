import {
  connectInterop,
  createLogger,
  getOpenFin,
  isOpenFin,
  resourceStreamChannelId,
  type Interop,
  type Logger,
} from '@platform/interop';
import {
  AppDirectory,
  ContainerLifecycleWatcher,
  KernelControlPlane,
  createKernelInteropOverride,
} from '@platform/kernel';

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
}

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
 */
async function installInteropBroker(
  logger: Logger,
  resolveIntentTarget: (intent: string) => { appId: string } | undefined,
): Promise<void> {
  if (!isOpenFin()) return;
  const fin = getOpenFin() as unknown as Partial<FinPlatform>;
  if (!fin.Platform || typeof fin.Platform.init !== 'function') {
    logger.warn('fin.Platform.init unavailable — native intent brokering disabled');
    return;
  }
  try {
    await fin.Platform.init({
      interopOverride: createKernelInteropOverride({
        onActivity: (text) => logger.info(text),
        // Resolve a targetless resource-stream raise (`platform.GetResourceStream:<channelId>`) to
        // the app that registered that channel. The kernel owns the live registry, so ownership is
        // an in-process lookup — no wire shape. Explicit-target intent raises never reach here.
        resolveIntentTarget,
      }),
    });
    logger.info('kernel interop broker installed — native intent ingress active');
  } catch (err) {
    logger.warn('fin.Platform.init failed (window is not a platform provider) — native intent brokering disabled', {
      err: String(err),
    });
  }
}

async function boot(): Promise<KernelBoot> {
  // The broker is installed before the control plane exists (it must be in place before any app
  // raises an intent), yet its resolver must consult the LIVE registry. Bridge the two with a
  // holder the closure reads at raise time — well after boot, so `kernel` is set by then.
  let kernel: KernelControlPlane | undefined;
  const resolveIntentTarget = (intent: string): { appId: string } | undefined => {
    const channelId = resourceStreamChannelId(intent);
    if (!channelId || !kernel) return undefined;
    const owner = kernel.registry.ownerOfResourceChannel(channelId);
    return owner ? { appId: owner.appId } : undefined;
  };

  // Become the interop broker before anything raises an intent. Non-fatal everywhere it can't:
  // a bare platform's handleFiredIntent is unimplemented, so this is the prerequisite for the
  // native path, but its absence just leaves the bus plane in charge.
  await installInteropBroker(log, resolveIntentTarget);

  const interop = await connectInterop({ appId: 'platform-kernel', logger: log });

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

  return { interop, kernel, directory };
}
