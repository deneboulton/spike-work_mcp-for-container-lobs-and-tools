import { connectInterop, createLogger, isOpenFin, type Interop } from '@platform/interop';
import {
  AppDirectory,
  InteropRouterCore,
  NativeResourceBridge,
  createDefaultLauncher,
  type AppLauncher,
} from '@platform/kernel';
import { enableWebTracingFromEnv } from '@platform/telemetry-web';

/** The kernel window's uuid — the interop broker the router raises native intents through. */
const KERNEL_BROKER_UUID = 'platform-kernel';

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
  /** Present only under the container (native fabric attached): the resource-stream native plane. */
  resourceBridge: NativeResourceBridge | undefined;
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
  // Tracing first, before any span could be started: off unless the environment says otherwise
  // (VITE_CONSOLE_TRACES / VITE_OTLP_TRACES_URL).
  enableWebTracingFromEnv('interop-router', import.meta.env);
  // Under the container, attach to the kernel's native FDC3 fabric so the router delivers
  // intents over a real fdc3.raiseIntent. Opportunistic and non-fatal: in dev the option is
  // omitted and `interop.native` stays undefined, so the router uses the bus plane unchanged.
  const interop = await connectInterop({
    appId: 'interop-router',
    logger: log,
    ...(isOpenFin() ? { nativeBroker: { uuid: KERNEL_BROKER_UUID } } : {}),
  });

  let directory: AppDirectory | undefined;
  try {
    directory = await AppDirectory.fetch(new URL('/app-registry.json', window.location.href).toString());
  } catch (err) {
    log.warn('app registry unavailable — launch-on-intent disabled', { err: String(err) });
  }

  const launcher = createDefaultLauncher();
  const router = new InteropRouterCore(interop.bus, launcher, directory, {
    logger: log,
    ...(interop.native ? { native: interop.native } : {}),
  });
  router.start();

  // Native resource streaming (Stage 4B): when the container fabric is attached, the router is
  // also the native CONSUMER for demand-driven resources — it translates the bridge's MCP demand
  // into a PrivateChannel per channel and republishes its data onto the bus channel. Absent
  // (dev/browser), streaming stays on the bus plane, byte-identical to today.
  const startResourceBridge = (native: NonNullable<Interop['native']>): NativeResourceBridge => {
    const bridge = new NativeResourceBridge(interop.bus, native, { logger: log });
    bridge.start();
    return bridge;
  };

  const boot: RouterBoot = {
    interop,
    router,
    resourceBridge: interop.native ? startResourceBridge(interop.native) : undefined,
    launcher,
    directory,
  };

  // The router holds native handles of its own, and they are bound to the broker installation
  // that existed when it connected. When the kernel's broker is reinstalled, a router that kept
  // the old handles raises into a channel nobody serves: every invocation times out and no line
  // is written anywhere explaining why. Adopting the replacement here is the router's half of
  // the repair the platform client performs for desks. A router that booted BEFORE the kernel
  // had no fabric to consume resources on; the same event is when it finally gets one.
  interop.nativeEvents.on('rebound', ({ native }) => {
    router.rebindNative(native);
    if (boot.resourceBridge) boot.resourceBridge.rebindNative(native);
    else boot.resourceBridge = startResourceBridge(native);
  });

  return boot;
}
