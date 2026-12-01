import { describe, expect, it } from 'vitest';
import {
  API_KEY_REVOKED_TYPE,
  ApiKeyRevokedSchema,
  KernelQueryApiKeyCreateResponseSchema,
  KernelQueryApiKeyListResponseSchema,
  KernelQueryApiKeyVerifyResponseSchema,
  KernelQueryApiKeyVerifySchema,
  KernelQuerySchema,
} from '../src/index.js';

/**
 * The API-key messages on `platform/kernel/query` and `platform/kernel/bridge`. Verify and revoked
 * are the two the .NET bridge is a party to, so their golden samples below are exactly what
 * `Platform.Core.Protocol` serializes (dotnet/tests/Platform.Core.Tests/ApiKeyWireParityTests.cs
 * holds the mirror). Create, list and revoke are router ↔ provider only and stay TypeScript-only,
 * like `kernel.query.busKey`.
 */

const SHA = 'a'.repeat(64);

describe('API-key wire: the bridge-facing pair (golden, both ways)', () => {
  it('parses a verify request as the C# bridge serializes it', () => {
    // Golden sample: KernelQueryApiKeyVerify through PlatformJson.
    const parsed = KernelQuerySchema.parse({ type: 'kernel.query.apiKeyVerify', sha256: SHA });
    expect(parsed).toEqual({ type: 'kernel.query.apiKeyVerify', sha256: SHA });
  });

  it('accepts only a lower-case hex SHA-256 (64 characters)', () => {
    expect(() => KernelQueryApiKeyVerifySchema.parse({ type: 'kernel.query.apiKeyVerify', sha256: SHA.toUpperCase() })).toThrow();
    expect(() => KernelQueryApiKeyVerifySchema.parse({ type: 'kernel.query.apiKeyVerify', sha256: 'a'.repeat(63) })).toThrow();
    expect(() => KernelQueryApiKeyVerifySchema.parse({ type: 'kernel.query.apiKeyVerify', sha256: 'g'.repeat(64) })).toThrow();
  });

  it('answers a valid verdict with the key id, label and scope, and an invalid one with nothing else', () => {
    // The C# side reads exactly these two shapes (KernelQueryApiKeyVerifyResponse).
    expect(
      KernelQueryApiKeyVerifyResponseSchema.parse({ valid: true, keyId: '0a1b2c3d', label: 'claude desktop', scope: 'read' }),
    ).toEqual({ valid: true, keyId: '0a1b2c3d', label: 'claude desktop', scope: 'read' });
    expect(KernelQueryApiKeyVerifyResponseSchema.parse({ valid: false })).toEqual({ valid: false });
  });

  it('refuses a valid verdict missing its identity, and an unknown scope', () => {
    expect(() => KernelQueryApiKeyVerifyResponseSchema.parse({ valid: true, keyId: '0a1b2c3d', label: 'x' })).toThrow();
    expect(() =>
      KernelQueryApiKeyVerifyResponseSchema.parse({ valid: true, keyId: '0a1b2c3d', label: 'x', scope: 'admin' }),
    ).toThrow();
  });

  it('parses the revocation push the C# bridge reads', () => {
    // Golden sample: what the provider publishes and ApiKeyRevokedMessage deserializes.
    expect(ApiKeyRevokedSchema.parse({ type: 'kernel.apiKeyRevoked', keyId: '0a1b2c3d' })).toEqual({
      type: API_KEY_REVOKED_TYPE,
      keyId: '0a1b2c3d',
    });
  });
});

describe('API-key wire: the router-only trio', () => {
  it('parses create, list and revoke requests', () => {
    expect(KernelQuerySchema.parse({ type: 'kernel.query.apiKeyCreate', label: 'cli', scope: 'read-write' }).type).toBe(
      'kernel.query.apiKeyCreate',
    );
    expect(KernelQuerySchema.parse({ type: 'kernel.query.apiKeyList' }).type).toBe('kernel.query.apiKeyList');
    expect(KernelQuerySchema.parse({ type: 'kernel.query.apiKeyRevoke', keyId: '0a1b2c3d' }).type).toBe(
      'kernel.query.apiKeyRevoke',
    );
  });

  it('refuses an empty or over-long label', () => {
    expect(() => KernelQuerySchema.parse({ type: 'kernel.query.apiKeyCreate', label: '', scope: 'read' })).toThrow();
    expect(() => KernelQuerySchema.parse({ type: 'kernel.query.apiKeyCreate', label: 'x'.repeat(65), scope: 'read' })).toThrow();
  });

  it('answers a create with the key exactly once, and a list with no secret material', () => {
    expect(KernelQueryApiKeyCreateResponseSchema.parse({ keyId: '0a1b2c3d', key: `mcpk_${'A'.repeat(43)}` }).keyId).toBe(
      '0a1b2c3d',
    );
    const list = KernelQueryApiKeyListResponseSchema.parse({
      keys: [{ keyId: '0a1b2c3d', label: 'cli', scope: 'read', createdAt: 1, lastUsedAt: 2, sha256: SHA }],
    });
    // A hash a sender put on the wire is dropped, not carried: the list schema does not declare one.
    expect(list.keys[0]).toEqual({ keyId: '0a1b2c3d', label: 'cli', scope: 'read', createdAt: 1, lastUsedAt: 2 });
  });
});
