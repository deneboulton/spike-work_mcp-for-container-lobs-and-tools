import { connectInterop, createLogger, type Interop } from '@platform/interop';
import { AppDirectory, KernelControlPlane } from '@platform/kernel';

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

async function boot(): Promise<KernelBoot> {
  const interop = await connectInterop({ appId: 'platform-kernel', logger: log });

  let directory: AppDirectory | undefined;
  try {
    directory = await AppDirectory.fetch(new URL('/app-registry.json', window.location.href).toString());
    log.info('app registry loaded', { apps: directory.entries.map((e) => e.appId) });
  } catch (err) {
    log.warn('app registry unavailable — launch-on-intent disabled', { err: String(err) });
  }

  const kernel = new KernelControlPlane(interop.bus, {
    ...(directory ? { directory } : {}),
    logger: log,
  });
  kernel.start();

  return { interop, kernel, directory };
}
