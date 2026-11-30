import { ErrorCodes, PlatformError, isOpenFin, type AppRegistryEntry } from '@platform/interop';

/**
 * How the Interop Router opens an app that is not running. Kept behind an
 * interface for the same reason the bus transports are: the strategy differs by
 * host (OpenFin window vs browser tab vs test fake) while the routing logic that
 * calls it does not.
 */
export interface AppLauncher {
  readonly name: string;
  launch(entry: AppRegistryEntry): Promise<void>;
  /**
   * The name the launched window will have, for a launcher that creates it under the router's OWN
   * application (and so under a hosting uuid). Present only for such a launcher: the router reports
   * that name to the kernel's launch ledger before launching, which is what lets the window speak
   * for `entry.appId` (see `LaunchLedger` in attestation.ts). A launcher whose windows are their own
   * applications, or that runs outside the container, omits it.
   */
  windowName?(entry: AppRegistryEntry): string;
}

/**
 * Dev-mode launcher: opens the app's dev-server URL in a named browser tab.
 * The name (appId) makes relaunching the same app reuse its tab instead of
 * piling up duplicates.
 *
 * Honest limitation: `window.open` outside a user gesture is popup-blocked by
 * default in every modern browser, and a launch triggered by an MCP tool call is
 * exactly that. We throw a retryable error so the router can surface a
 * click-to-launch affordance in its UI (a click IS a user gesture, so the retry
 * succeeds). Under OpenFin this problem doesn't exist — window creation is a
 * platform API, not a popup.
 */
export class BrowserTabLauncher implements AppLauncher {
  readonly name = 'browser-tab';

  async launch(entry: AppRegistryEntry): Promise<void> {
    const opened = window.open(entry.url, entry.appId);
    if (opened === null) {
      throw new PlatformError(
        ErrorCodes.Internal,
        `the browser blocked opening ${entry.appId} (${entry.url}) — allow popups for this origin, or use the launch button in the Interop Router window`,
        { retryable: true },
      );
    }
  }
}

/**
 * Container-mode launcher: creates a real OpenFin window for the app. Structural
 * typing on the `fin` global (same approach as the OpenFin bus transport) keeps
 * @openfin/core out of the dependency graph — the demo only touches a sliver of
 * the API surface.
 */
interface FinWindowFactory {
  Window: {
    create(options: {
      name: string;
      url: string;
      autoShow: boolean;
      defaultWidth?: number;
      defaultHeight?: number;
    }): Promise<unknown>;
  };
}

export class OpenFinWindowLauncher implements AppLauncher {
  readonly name = 'openfin-window';

  windowName(entry: AppRegistryEntry): string {
    return entry.appId;
  }

  async launch(entry: AppRegistryEntry): Promise<void> {
    const fin = (globalThis as { fin?: FinWindowFactory }).fin;
    if (!fin) {
      throw new PlatformError(ErrorCodes.Internal, 'OpenFin runtime not available in this window');
    }
    await fin.Window.create({
      name: this.windowName(entry),
      url: entry.url,
      autoShow: true,
      defaultWidth: 1280,
      defaultHeight: 820,
    });
  }
}

export function createDefaultLauncher(): AppLauncher {
  return isOpenFin() ? new OpenFinWindowLauncher() : new BrowserTabLauncher();
}
