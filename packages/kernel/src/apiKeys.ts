import {
  ApiKeyIdSchema,
  ApiKeyScopeSchema,
  Sha256HexSchema,
  TypedEmitter,
  createLogger,
  type ApiKeyScope,
  type ApiKeySummary,
  type KernelQueryApiKeyCreateResponse,
  type KernelQueryApiKeyVerifyResponse,
  type Logger,
} from '@platform/interop';
import { z } from 'zod';

/**
 * User-issued API keys for the bridge's `/mcp` endpoint: the provider's half.
 *
 * **What a key is for.** The bridge serves MCP on a loopback HTTP port, and anything on the machine
 * can reach a loopback port. The MCP authorization page makes authorization "**OPTIONAL**", and
 * says that when it is supported, "Implementations using an HTTP-based transport **SHOULD** conform
 * to this specification" (spec/mcp/2026-07-28/docs/specification/2026-07-28/basic/authorization/
 * index.mdx) — which means OAuth 2.1, with an authorization server, protected-resource metadata and
 * audience-bound tokens. A desktop has none of those to offer a client. So the user mints a key here,
 * pastes it into their AI client, and the client sends it as the spec's own header form,
 * `Authorization: Bearer <key>` ("authorization **MUST** be included in every HTTP request from
 * client to server", same page). That is a labelled deviation from the SHOULD, not conformance;
 * the bridge keeps the status codes the page requires (401, and 403 for scope).
 *
 * **Why the provider holds them, not the bridge.** The bridge is an outside process that can be
 * restarted, replaced or misconfigured, and it is the thing the keys protect. The provider is the
 * container's authority on everything else (registration, the bus key), it outlives bridge
 * restarts, and the router window — where a person manages keys — already talks to it. So the
 * bridge only ever asks: it hashes what a client presented and sends `kernel.query.apiKeyVerify`.
 *
 * **Choices, and the edges a reimplementation must keep.**
 * - Format `mcpk_` + 32 random bytes in base64url. The prefix lets a secret scanner or a person
 *   reading a log recognise one; 32 bytes makes it unguessable.
 * - `keyId` is 8 random hex characters, drawn separately from the secret, so the id can be logged,
 *   shown and put on a span without revealing a single character of the key.
 * - Only `SHA-256(key)` is stored, as lower-case hex. No salt and no slow hash: those defend LOW-
 *   entropy secrets (passwords) against an offline guesser, and a 256-bit random secret has nothing
 *   for a guesser to find. Hashing means only that the stored form is not the key, so reading
 *   storage does not let anyone present one. Rejected: storing the key (storage would BE the
 *   credential) and a KDF (cost on every verify for no gain).
 * - The comparison is constant time on the hash, and every stored key is compared on every verify,
 *   so neither the time per comparison nor where a match sits in the list says anything.
 * - Persistence is `localStorage` under {@link API_KEYS_STORAGE_KEY}, so keys survive a container
 *   restart: a key the user pasted into a client must keep working tomorrow. Contrast the bus key,
 *   which is memory-only because only the operator re-enters it. What is persisted is the summary
 *   plus the hash, nothing else.
 * - `lastUsedAt` is written at most once a minute per key, so a busy client does not turn every
 *   tool call into a storage write; "last used" is for a person deciding what to revoke, and minute
 *   resolution answers that.
 * - The full key is returned by {@link create} once and never again: nothing can recover it.
 */
export const API_KEYS_STORAGE_KEY = 'platform.apiKeys';

/** The prefix every key carries, so one is recognisable wherever it leaks. */
export const API_KEY_PREFIX = 'mcpk_';

/** How stale `lastUsedAt` may get before a verify writes it again. */
const LAST_USED_RESOLUTION_MS = 60_000;

/** Where the key list lives. A seam so tests run without a browser and a reload is a new service over the same store. */
export interface ApiKeyStore {
  read(): string | null;
  write(value: string): void;
}

/** The provider window's `localStorage`, under {@link API_KEYS_STORAGE_KEY}. */
export function localStorageApiKeyStore(storage: Storage = globalThis.localStorage): ApiKeyStore {
  return {
    read: () => storage.getItem(API_KEYS_STORAGE_KEY),
    write: (value) => storage.setItem(API_KEYS_STORAGE_KEY, value),
  };
}

/** One stored key: the summary a person sees, plus the hash. Never the key. */
const StoredApiKeySchema = z.object({
  keyId: ApiKeyIdSchema,
  label: z.string(),
  scope: ApiKeyScopeSchema,
  createdAt: z.number(),
  lastUsedAt: z.number().optional(),
  sha256: Sha256HexSchema,
});
type StoredApiKey = z.infer<typeof StoredApiKeySchema>;

export interface ApiKeyServiceEvents extends Record<string, unknown> {
  /** A key was revoked; the control plane pushes this to the bridge. */
  revoked: { keyId: string };
  /** The list changed (created, revoked, or last-used moved). */
  changed: undefined;
}

export interface ApiKeyServiceOptions {
  store: ApiKeyStore;
  /** The random source; injectable so a test can pin bytes, never so production can weaken them. */
  random?: (bytes: Uint8Array<ArrayBuffer>) => Uint8Array;
  now?: () => number;
  logger?: Logger;
}

export class ApiKeyService {
  readonly events = new TypedEmitter<ApiKeyServiceEvents>();
  private readonly store: ApiKeyStore;
  private readonly random: (bytes: Uint8Array<ArrayBuffer>) => Uint8Array;
  private readonly now: () => number;
  private readonly log: Logger;
  private keys: StoredApiKey[];

  constructor(options: ApiKeyServiceOptions) {
    this.store = options.store;
    this.random = options.random ?? ((b) => crypto.getRandomValues(b));
    this.now = options.now ?? Date.now;
    this.log = options.logger ?? createLogger('api-keys');
    this.keys = this.load();
  }

  /**
   * Mint a key. The returned `key` is the only copy that will ever exist outside the client it is
   * pasted into: the service keeps its hash.
   */
  async create(label: string, scope: ApiKeyScope): Promise<KernelQueryApiKeyCreateResponse> {
    const key = API_KEY_PREFIX + toBase64Url(this.random(new Uint8Array(32)));
    const sha256 = await sha256Hex(key);
    let keyId: string;
    do {
      keyId = toHex(this.random(new Uint8Array(4)));
    } while (this.keys.some((k) => k.keyId === keyId));
    this.keys = [...this.keys, { keyId, label, scope, createdAt: this.now(), sha256 }];
    this.save();
    this.log.info('API key created', { keyId, label, scope });
    this.events.emit('changed', undefined);
    return { keyId, key };
  }

  /** Is this the hash of a live key? A refusal carries no reason, so the answer is no oracle. */
  verify(sha256: string): KernelQueryApiKeyVerifyResponse {
    let match: StoredApiKey | undefined;
    for (const candidate of this.keys) {
      // No early exit: every key is compared, so the time taken does not say where a match sits.
      if (constantTimeEquals(candidate.sha256, sha256)) match = candidate;
    }
    if (!match) return { valid: false };
    const at = this.now();
    if (match.lastUsedAt === undefined || at - match.lastUsedAt >= LAST_USED_RESOLUTION_MS) {
      const used = match;
      this.keys = this.keys.map((k) => (k === used ? { ...k, lastUsedAt: at } : k));
      this.save();
      this.events.emit('changed', undefined);
    }
    return { valid: true, keyId: match.keyId, label: match.label, scope: match.scope };
  }

  /** The keys, for a person: no hashes. In creation order. */
  list(): ApiKeySummary[] {
    return this.keys.map(({ keyId, label, scope, createdAt, lastUsedAt }) => ({
      keyId,
      label,
      scope,
      createdAt,
      ...(lastUsedAt !== undefined ? { lastUsedAt } : {}),
    }));
  }

  /** Revoke a key. False when there is no such key (already revoked, or never existed). */
  revoke(keyId: string): boolean {
    const remaining = this.keys.filter((k) => k.keyId !== keyId);
    if (remaining.length === this.keys.length) return false;
    this.keys = remaining;
    this.save();
    this.log.info('API key revoked', { keyId });
    this.events.emit('revoked', { keyId });
    this.events.emit('changed', undefined);
    return true;
  }

  /**
   * Read the stored list. Anything that is not a list of stored keys reads as empty, with a warning:
   * a key that cannot be read cannot be verified anyway, and refusing to start the provider over it
   * would take every app down for the sake of keys the user can simply mint again.
   */
  private load(): StoredApiKey[] {
    const raw = this.store.read();
    if (raw === null) return [];
    try {
      const parsed = z.array(StoredApiKeySchema).safeParse(JSON.parse(raw));
      if (parsed.success) return parsed.data;
    } catch {
      // fall through to the warning
    }
    this.log.warn(`stored API keys under ${API_KEYS_STORAGE_KEY} are unreadable; starting with none`);
    return [];
  }

  private save(): void {
    this.store.write(JSON.stringify(this.keys));
  }

  /** Never print the key list: hashes are not keys, but nothing about them belongs in a log line. */
  toString(): string {
    return `ApiKeyService(${this.keys.length} keys)`;
  }

  toJSON(): string {
    return this.toString();
  }
}

/** SHA-256 of a UTF-8 string, as 64 lower-case hex characters — the wire form of `sha256`. */
export async function sha256Hex(text: string): Promise<string> {
  const digest = await crypto.subtle.digest('SHA-256', new TextEncoder().encode(text));
  return toHex(new Uint8Array(digest));
}

/** Equality whose time does not depend on where the strings first differ. */
function constantTimeEquals(a: string, b: string): boolean {
  const length = Math.max(a.length, b.length);
  let diff = a.length ^ b.length;
  for (let i = 0; i < length; i++) diff |= (a.charCodeAt(i) | 0) ^ (b.charCodeAt(i) | 0);
  return diff === 0;
}

function toHex(bytes: Uint8Array): string {
  let hex = '';
  for (const b of bytes) hex += b.toString(16).padStart(2, '0');
  return hex;
}

function toBase64Url(bytes: Uint8Array): string {
  let binary = '';
  for (const b of bytes) binary += String.fromCharCode(b);
  return btoa(binary).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
}
