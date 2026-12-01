import { afterEach, describe, expect, it } from 'vitest';
import {
  KernelQueryApiKeyCreateResponseSchema,
  KernelQueryApiKeyListResponseSchema,
  KernelQueryApiKeyVerifyResponseSchema,
  KernelTopics,
  MemoryHub,
  MemoryTransport,
  PlatformBus,
  setLogLevel,
  type AttestedIdentity,
  type Envelope,
  type Transport,
  type TransportSession,
} from '@platform/interop';
import { API_KEYS_STORAGE_KEY, ApiKeyService, sha256Hex, type ApiKeyStore } from '../src/apiKeys.js';
import { KernelControlPlane } from '../src/controlPlane.js';

setLogLevel('error');

/** An in-memory stand-in for `localStorage`, keyed the same way, so a "reload" is a new service over it. */
class MemoryStore implements ApiKeyStore {
  readonly items = new Map<string, string>();
  read(): string | null {
    return this.items.get(API_KEYS_STORAGE_KEY) ?? null;
  }
  write(value: string): void {
    this.items.set(API_KEYS_STORAGE_KEY, value);
  }
}

describe('ApiKeyService', () => {
  it('mints mcpk_ + 32 random bytes in base64url, with an 8-hex id that is not part of the secret', async () => {
    const keys = new ApiKeyService({ store: new MemoryStore() });
    const { keyId, key } = await keys.create('claude desktop', 'read-write');
    expect(key).toMatch(/^mcpk_[A-Za-z0-9_-]{43}$/);
    expect(keyId).toMatch(/^[0-9a-f]{8}$/);
    expect(key).not.toContain(keyId);
    expect((await keys.create('other', 'read')).key).not.toBe(key);
  });

  it('verifies the hash of a live key, with its id, label and scope', async () => {
    const keys = new ApiKeyService({ store: new MemoryStore() });
    const { keyId, key } = await keys.create('claude desktop', 'read');
    expect(keys.verify(await sha256Hex(key))).toEqual({ valid: true, keyId, label: 'claude desktop', scope: 'read' });
    expect(keys.verify(await sha256Hex(`${key}x`))).toEqual({ valid: false });
  });

  it('stores the hash and never the key', async () => {
    const store = new MemoryStore();
    const keys = new ApiKeyService({ store });
    const { key } = await keys.create('cli', 'read-write');
    const raw = store.read() ?? '';
    expect(raw).not.toContain(key);
    expect(raw).not.toContain(key.slice('mcpk_'.length));
    expect(raw).toContain(await sha256Hex(key));
  });

  it('survives a reload of its storage', async () => {
    const store = new MemoryStore();
    const first = new ApiKeyService({ store });
    const { keyId, key } = await first.create('cli', 'read');
    const reloaded = new ApiKeyService({ store });
    expect(reloaded.verify(await sha256Hex(key))).toMatchObject({ valid: true, keyId });
    expect(reloaded.list().map((k) => k.keyId)).toEqual([keyId]);
  });

  it('starts empty, and says so, when what it finds in storage is not a key list', () => {
    const store = new MemoryStore();
    store.write('{not json');
    expect(new ApiKeyService({ store }).list()).toEqual([]);
    store.write(JSON.stringify([{ keyId: 'nope' }]));
    expect(new ApiKeyService({ store }).list()).toEqual([]);
  });

  it('revokes: the key stops verifying, the list loses it, and a second revoke says there was nothing', async () => {
    const store = new MemoryStore();
    const keys = new ApiKeyService({ store });
    const { keyId, key } = await keys.create('cli', 'read');
    const revoked: string[] = [];
    keys.events.on('revoked', ({ keyId: id }) => revoked.push(id));
    expect(keys.revoke(keyId)).toBe(true);
    expect(keys.verify(await sha256Hex(key))).toEqual({ valid: false });
    expect(keys.list()).toEqual([]);
    expect(new ApiKeyService({ store }).verify(await sha256Hex(key))).toEqual({ valid: false });
    expect(keys.revoke(keyId)).toBe(false);
    expect(revoked).toEqual([keyId]);
  });

  it('lists without hashes, in creation order', async () => {
    let clock = 1_000;
    const keys = new ApiKeyService({ store: new MemoryStore(), now: () => clock });
    const a = await keys.create('a', 'read');
    clock = 2_000;
    const b = await keys.create('b', 'read-write');
    expect(keys.list()).toEqual([
      { keyId: a.keyId, label: 'a', scope: 'read', createdAt: 1_000 },
      { keyId: b.keyId, label: 'b', scope: 'read-write', createdAt: 2_000 },
    ]);
  });

  it('records last use at most once a minute per key', async () => {
    let clock = 0;
    const store = new MemoryStore();
    const keys = new ApiKeyService({ store, now: () => clock });
    const { key } = await keys.create('cli', 'read');
    const hash = await sha256Hex(key);
    let writes = 0;
    const write = store.write.bind(store);
    store.write = (value) => {
      writes++;
      write(value);
    };
    clock = 10_000;
    keys.verify(hash);
    expect(keys.list()[0]?.lastUsedAt).toBe(10_000);
    clock = 69_999;
    keys.verify(hash);
    expect(keys.list()[0]?.lastUsedAt).toBe(10_000);
    clock = 70_000;
    keys.verify(hash);
    expect(keys.list()[0]?.lastUsedAt).toBe(70_000);
    expect(writes).toBe(2);
  });

  it('never prints a key list', async () => {
    const keys = new ApiKeyService({ store: new MemoryStore() });
    const { key } = await keys.create('cli', 'read');
    expect(JSON.stringify({ keys })).not.toContain(await sha256Hex(key));
    expect(String(keys)).not.toContain(await sha256Hex(key));
  });
});

/** A memory bus that stamps the identity the container bus hub would, per sender appId. */
class AttestingTransport implements Transport {
  readonly name = 'attesting-memory';
  private readonly inner: MemoryTransport;
  constructor(
    hub: MemoryHub,
    private readonly attestations: ReadonlyMap<string, AttestedIdentity>,
  ) {
    this.inner = new MemoryTransport(hub);
  }
  connect(session: TransportSession): Promise<void> {
    return this.inner.connect({
      onEnvelope: (env) => {
        const attested = this.attestations.get(env.source.appId);
        session.onEnvelope(attested ? { ...env, attested } : env);
      },
      onDown: (reason) => session.onDown(reason),
    });
  }
  subscribe(topic: string): Promise<void> {
    return this.inner.subscribe(topic);
  }
  unsubscribe(topic: string): Promise<void> {
    return this.inner.unsubscribe(topic);
  }
  send(env: Envelope): Promise<void> {
    return this.inner.send(env);
  }
  close(): Promise<void> {
    return this.inner.close();
  }
}

const ROUTER: AttestedIdentity = { uuid: 'interop-router', name: 'interop-router', entityType: 'window', role: 'router' };
const BRIDGE: AttestedIdentity = { uuid: 'mcp-bridge-1', name: 'mcp-bridge-1', entityType: 'external connection', role: 'bridge' };

describe('the API-key queries on platform/kernel/query', () => {
  const cleanups: Array<() => Promise<void> | void> = [];
  afterEach(async () => {
    for (const c of cleanups.splice(0)) await c();
  });

  async function setup(options: { attested?: boolean; withKeys?: boolean } = {}) {
    const hub = new MemoryHub();
    const attestations = new Map<string, AttestedIdentity>(
      options.attested ? [['interop-router', ROUTER], ['mcp-bridge', BRIDGE]] : [],
    );
    const transport = (): Transport => new AttestingTransport(hub, attestations);
    const kernelBus = new PlatformBus({ appId: 'platform-kernel', transport: transport() });
    await kernelBus.start();
    const apiKeys = new ApiKeyService({ store: new MemoryStore() });
    const kernel = new KernelControlPlane(kernelBus, {
      helloIntervalMs: 60_000,
      sweepIntervalMs: 60_000,
      ...(options.withKeys === false ? {} : { apiKeys }),
    });
    kernel.start();
    const router = new PlatformBus({ appId: 'interop-router', transport: transport(), requestTimeoutMs: 500 });
    const bridge = new PlatformBus({ appId: 'mcp-bridge', transport: transport(), requestTimeoutMs: 500 });
    await router.start();
    await bridge.start();
    const pushes: unknown[] = [];
    bridge.subscribe(KernelTopics.kernelBridge, (env) => {
      pushes.push(env.payload);
    });
    cleanups.push(async () => {
      kernel.stop();
      await kernelBus.close();
      await router.close();
      await bridge.close();
    });
    return { router, bridge, apiKeys, pushes };
  }

  const ask = (bus: PlatformBus, payload: unknown) => bus.request(KernelTopics.kernelQuery, payload, { timeoutMs: 500 });

  it('creates, lists, verifies and revokes, and pushes the revocation to the bridge link', async () => {
    const { router, bridge, pushes } = await setup({ attested: true });
    const created = KernelQueryApiKeyCreateResponseSchema.parse(
      await ask(router, { type: 'kernel.query.apiKeyCreate', label: 'claude', scope: 'read' }),
    );
    const listed = KernelQueryApiKeyListResponseSchema.parse(await ask(router, { type: 'kernel.query.apiKeyList' }));
    expect(listed.keys).toEqual([expect.objectContaining({ keyId: created.keyId, label: 'claude', scope: 'read' })]);

    const hash = await sha256Hex(created.key);
    expect(KernelQueryApiKeyVerifyResponseSchema.parse(await ask(bridge, { type: 'kernel.query.apiKeyVerify', sha256: hash }))).toEqual({
      valid: true,
      keyId: created.keyId,
      label: 'claude',
      scope: 'read',
    });

    expect(await ask(router, { type: 'kernel.query.apiKeyRevoke', keyId: created.keyId })).toEqual({ revoked: true });
    await expect.poll(() => pushes).toContainEqual({ type: 'kernel.apiKeyRevoked', keyId: created.keyId });
    expect(await ask(bridge, { type: 'kernel.query.apiKeyVerify', sha256: hash })).toEqual({ valid: false });
    expect(await ask(router, { type: 'kernel.query.apiKeyRevoke', keyId: created.keyId })).toEqual({ revoked: false });
  });

  it('refuses verify from any role but the bridge, and key management from any role but the router', async () => {
    const { router, bridge } = await setup({ attested: true });
    await expect(ask(router, { type: 'kernel.query.apiKeyVerify', sha256: 'a'.repeat(64) })).rejects.toThrow(/bridge/);
    await expect(ask(bridge, { type: 'kernel.query.apiKeyCreate', label: 'x', scope: 'read-write' })).rejects.toThrow(/router/);
    await expect(ask(bridge, { type: 'kernel.query.apiKeyList' })).rejects.toThrow(/router/);
    await expect(ask(bridge, { type: 'kernel.query.apiKeyRevoke', keyId: '0a1b2c3d' })).rejects.toThrow(/router/);
  });

  it('answers unattested askers on the development planes, where no identity is ever judged', async () => {
    const { router, bridge } = await setup({ attested: false });
    const created = KernelQueryApiKeyCreateResponseSchema.parse(
      await ask(router, { type: 'kernel.query.apiKeyCreate', label: 'dev', scope: 'read-write' }),
    );
    expect(await ask(bridge, { type: 'kernel.query.apiKeyVerify', sha256: await sha256Hex(created.key) })).toMatchObject({
      valid: true,
    });
  });

  it('says it has no key service rather than inventing an answer', async () => {
    const { bridge } = await setup({ attested: true, withKeys: false });
    await expect(ask(bridge, { type: 'kernel.query.apiKeyVerify', sha256: 'a'.repeat(64) })).rejects.toThrow(/NO_HANDLER|no API-key service/);
  });
});
