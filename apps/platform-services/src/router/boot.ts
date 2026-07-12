import { connectInterop, createLogger, type Interop } from '@platform/interop';
import { AppDirectory, InteropRouterCore, createDefaultLauncher, type AppLauncher } from '@platform/kernel';

/**
 * Boots the Interop Router window: one bus seat (`interop-router`), one routing
 * core. The launcher is host-detected — OpenFin window creation inside the
 * container, a named browser tab in dev mode (where the popup blocker may force
 * the manual launch card in the UI; see BrowserTabLauncher).
 */
const log = createLogger('interop-router');

export interface RouterBoot {
  interop: Interop;
  router: InteropRouterCore;
  launcher: AppLauncher;
  directory: AppDirectory | undefined;
}

let bootPromise: Promise<RouterBoot> | undefined;

export function bootRouter(): Promise<RouterBoot> {
  bootPromise ??= boot().catch((err) => {
    bootPromise = undefined;
    throw err;
  });
  return bootPromise;
}

async function boot(): Promise<RouterBoot> {
  const interop = await connectInterop({ appId: 'interop-router', logger: log });

  let directory: AppDirectory | undefined;
  try {
    directory = await AppDirectory.fetch(new URL('/app-registry.json', window.location.href).toString());
  } catch (err) {
    log.warn('app registry unavailable — launch-on-intent disabled', { err: String(err) });
  }

  const launcher = createDefaultLauncher();
  const router = new InteropRouterCore(interop.bus, launcher, directory, { logger: log });
  router.start();

  return { interop, router, launcher, directory };
}
