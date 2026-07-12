import {
  AppRegistrySchema,
  ErrorCodes,
  PlatformError,
  type AppRegistryEntry,
  type KernelRegistry as KernelRegistryMessage,
} from '@platform/interop';

/**
 * Client for the hosted app registry: the JSON document describing every app the
 * container can host, where to load each from, and which named intents each
 * declares it can handle.
 *
 * The registry is LAUNCH metadata, not capability registration. Tools/resources
 * only ever enter the MCP surface through live registration by a running app —
 * the registry's intent declarations exist so the Interop Router can answer "no
 * live handler, but could I start one?" (launch-on-intent) and so the bridge can
 * annotate targetAppId enums with launchable candidates.
 */
export class AppDirectory {
  constructor(readonly entries: readonly AppRegistryEntry[]) {}

  static async fetch(url: string, fetchImpl: typeof fetch = globalThis.fetch): Promise<AppDirectory> {
    let response: Response;
    try {
      response = await fetchImpl(url);
    } catch (err) {
      throw new PlatformError(ErrorCodes.Internal, `app registry unreachable at ${url}`, {
        retryable: true,
        cause: err,
      });
    }
    if (!response.ok) {
      throw new PlatformError(ErrorCodes.Internal, `app registry at ${url} returned ${response.status}`, {
        retryable: true,
      });
    }
    const parsed = AppRegistrySchema.safeParse(await response.json());
    if (!parsed.success) {
      // A malformed registry is a deploy-time defect, not a runtime blip — fail
      // loudly rather than routing with a half-parsed document.
      throw new PlatformError(ErrorCodes.ValidationFailed, `app registry at ${url} is malformed`, {
        details: { issues: parsed.error.issues.slice(0, 3).map((i) => `${i.path.join('.')}: ${i.message}`) },
      });
    }
    return new AppDirectory(parsed.data.apps);
  }

  lookup(appId: string): AppRegistryEntry | undefined {
    return this.entries.find((e) => e.appId === appId);
  }

  declaringIntent(intent: string): AppRegistryEntry[] {
    return this.entries.filter((e) => e.intents.includes(intent));
  }

  /** The launch-metadata push the kernel sends the bridge (no schemas — by design). */
  toKernelRegistryMessage(): KernelRegistryMessage {
    return {
      type: 'kernel.registry',
      apps: this.entries.map((e) => ({
        appId: e.appId,
        ...(e.title !== undefined ? { title: e.title } : {}),
        intents: [...e.intents],
        ...(e.icons !== undefined ? { icons: e.icons } : {}),
      })),
    };
  }
}
