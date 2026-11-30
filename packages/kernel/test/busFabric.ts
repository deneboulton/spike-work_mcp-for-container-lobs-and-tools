import type { OpenFinChannelApi, OpenFinChannelClient } from '@platform/interop';
import type { ChannelProviderLike, ChannelIdentity } from '../src/busHub.js';

/**
 * An in-memory stand-in for the OpenFin Channel API, faithful to the parts the bus hub depends
 * on (`renderer-injectables/out/main.js`, `browser-process.js`):
 *
 * - the identity a provider sees is the FABRIC's record of the client plus a minted
 *   `endpointId`, never anything the client wrote;
 * - a provider handler's rejection reaches the client as a plain `Error` carrying only the
 *   message (the runtime nacks with `reason = error.message`);
 * - `onConnection` throwing refuses the connect;
 * - every hop is asynchronous.
 */
type Handler = (payload: unknown, identity: unknown) => unknown;
type ProviderHandler = (payload: unknown, identity: ChannelIdentity) => unknown;

export class FakeProvider implements ChannelProviderLike {
  connectListener: ((identity: ChannelIdentity, payload: unknown) => unknown) | undefined;
  disconnectListener: ((identity: ChannelIdentity) => void) | undefined;
  readonly handlers = new Map<string, ProviderHandler>();
  readonly clients = new Map<string, FakeClient>();

  onConnection(listener: (identity: ChannelIdentity, payload: unknown) => unknown): void {
    this.connectListener = listener;
  }

  onDisconnection(listener: (identity: ChannelIdentity) => void): void {
    this.disconnectListener = listener;
  }

  register(action: string, handler: ProviderHandler): boolean {
    this.handlers.set(action, handler);
    return true;
  }

  dispatch(identity: ChannelIdentity, action: string, payload: unknown): Promise<unknown> {
    const client = identity.endpointId ? this.clients.get(identity.endpointId) : undefined;
    if (!client) return Promise.reject(new Error(`Client connection with endpointId ${identity.endpointId} no longer connected.`));
    return new Promise((resolve, reject) => {
      queueMicrotask(() => {
        try {
          resolve(client.handlers.get(action)?.(payload, { uuid: 'platform-kernel', name: 'platform-kernel' }));
        } catch (err) {
          reject(new Error(err instanceof Error ? err.message : String(err)));
        }
      });
    });
  }

  /** The runtime's provider-side view of a client leaving. */
  drop(client: FakeClient): void {
    this.clients.delete(client.identity.endpointId!);
    this.disconnectListener?.(client.identity);
  }

  /** The provider window going away: every client's disconnection listener fires. */
  destroy(): void {
    for (const client of [...this.clients.values()]) {
      this.clients.delete(client.identity.endpointId!);
      client.disconnectListener?.({});
    }
  }
}

export class FakeClient implements OpenFinChannelClient {
  readonly handlers = new Map<string, Handler>();
  disconnectListener: ((identity: unknown) => void) | undefined;

  constructor(
    private readonly provider: FakeProvider,
    readonly identity: ChannelIdentity,
  ) {}

  dispatch(action: string, payload?: unknown): Promise<unknown> {
    if (!this.provider.clients.has(this.identity.endpointId!)) {
      return Promise.reject(new Error('The client you are trying to dispatch from is disconnected from the target provider.'));
    }
    return new Promise((resolve, reject) => {
      queueMicrotask(() => {
        const handler = this.provider.handlers.get(action);
        if (!handler) {
          reject(new Error(`No action registered at target for ${action}`));
          return;
        }
        Promise.resolve()
          .then(() => handler(payload, this.identity))
          .then(resolve, (err: unknown) => reject(new Error(err instanceof Error ? err.message : String(err))));
      });
    });
  }

  register(action: string, handler: Handler): boolean {
    this.handlers.set(action, handler);
    return true;
  }

  onDisconnection(listener: (identity: unknown) => void): void {
    this.disconnectListener = listener;
  }

  disconnect(): Promise<void> {
    this.provider.drop(this);
    return Promise.resolve();
  }
}

export class FakeFabric {
  readonly provider = new FakeProvider();
  private nextEndpoint = 0;
  /** True once some participant created the channel; a second create fails as the core's does. */
  channelTaken = false;
  /** Set to make `createChannel` fail with this message instead. */
  createFailure: string | undefined;

  /**
   * `Channel.create` as the core answers it (`browser-process.js`, `createChannel`): one channel
   * per name, and a second create rejects with the core's own words.
   */
  readonly createChannel = (channelName: string): Promise<FakeProvider> => {
    if (this.createFailure !== undefined) return Promise.reject(new Error(this.createFailure));
    if (this.channelTaken) {
      return Promise.reject(
        new Error(
          `Channel creation failed: channelName "${channelName}" is already in use. Please note that only one channel may be registered per channelName.`,
        ),
      );
    }
    this.channelTaken = true;
    return Promise.resolve(this.provider);
  };

  /**
   * The Channel API as seen by one client: `identity` is what the CORE knows about that client
   * (a view's uuid/name, or an outside connection's marked record), and it is the only identity
   * the provider will ever be handed.
   */
  channelFor(identity: Omit<ChannelIdentity, 'endpointId'>): OpenFinChannelApi & { last?: FakeClient } {
    const api: OpenFinChannelApi & { last?: FakeClient } = {
      connect: async (_name, options) => {
        const full: ChannelIdentity = { ...identity, endpointId: `ep-${++this.nextEndpoint}` };
        const client = new FakeClient(this.provider, full);
        this.provider.clients.set(full.endpointId!, client);
        try {
          await this.provider.connectListener?.(full, options.payload);
        } catch (err) {
          this.provider.clients.delete(full.endpointId!);
          throw new Error(err instanceof Error ? err.message : String(err));
        }
        api.last = client;
        return client;
      },
    };
    return api;
  }
}

export const tick = (ms = 0): Promise<void> => new Promise((r) => setTimeout(r, ms));
