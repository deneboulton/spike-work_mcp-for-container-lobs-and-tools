import { describe, expect, it } from 'vitest';
import { readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { Fdc3ResponseErrorDetailSchema } from '../src/index.js';

/**
 * This package's copy of the FDC3 error vocabulary, pinned to the vendored spec rather than to
 * the C# records or to the reference agent's copy.
 *
 * There are three transcriptions of this union in the repo — `Fdc3.Core/Protocol/ResponseErrorDetail.cs`,
 * `packages/fdc3-agent/src/wire.ts`, and this one — and each is checked against
 * `spec/…/api/api.schema.json` by its own suite. Pinning all three to the same vendored file pins
 * them to each other without any one of them becoming the authority, which is what the house wire
 * rule is after: the languages cannot drift, and neither can silently define what "correct" means.
 *
 * The schema is read rather than transcribed for the same reason the C# test reads it: a
 * hand-copied "expected" list is just a fourth transcription, and would agree with a wrong third.
 */
const HERE = dirname(fileURLToPath(import.meta.url));
const API_SCHEMA = join(HERE, '../../../spec/fdc3/v2.2.3/packages/fdc3-schema/schemas/api/api.schema.json');

/** The five arms of `common.schema.json#/$defs/ErrorMessages` — what an `errorDetails` item may be. */
const ERROR_MESSAGE_ARMS = ['ChannelError', 'OpenError', 'ResolveError', 'ResultError', 'BridgingError'] as const;

function membersFromSpec(): string[] {
  const schema = JSON.parse(readFileSync(API_SCHEMA, 'utf8'));
  const members = new Set<string>();
  for (const arm of ERROR_MESSAGE_ARMS) {
    const values = schema.definitions?.[arm]?.enum;
    // Thrown, not skipped: a renamed definition must fail rather than quietly shrink the
    // expected set until it matches whatever happens to be transcribed here.
    if (!Array.isArray(values) || values.length === 0) {
      throw new Error(`api.schema.json has no enum at definitions.${arm} — the spec layout changed`);
    }
    for (const v of values) members.add(v);
  }
  return [...members].sort();
}

describe('FDC3 error literal parity with the vendored spec', () => {
  it('is exactly the spec\'s ErrorMessages union', () => {
    expect([...Fdc3ResponseErrorDetailSchema.options].sort()).toEqual(membersFromSpec());
  });

  it('carries the timeout member\'s wire VALUE, not its TypeScript key', () => {
    // `agent-bridging/spec.md` declares `ResponseTimedOut = 'ResponseToBridgeTimedOut'` and the
    // bridging prose cites the KEY; the normative schema carries only the value, and
    // `api/ref/Errors.md`'s Go binding contradicts both. The wire is judged by the schema.
    expect(Fdc3ResponseErrorDetailSchema.options).toContain('ResponseToBridgeTimedOut');
    expect(Fdc3ResponseErrorDetailSchema.options).not.toContain('ResponseTimedOut');
  });
});
