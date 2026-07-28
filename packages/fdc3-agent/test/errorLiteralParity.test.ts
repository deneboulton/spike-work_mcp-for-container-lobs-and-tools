import { describe, expect, it } from 'vitest';
import { readFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';
import { ResponseErrorDetailSchema } from '../src/wire.js';

/**
 * The TypeScript half of the error-vocabulary parity check.
 *
 * `Fdc3ErrorLiteralParityTests` (xunit) already re-derives the closed union from the vendored
 * `api.schema.json` and fails if the C# transcription drifts. This is the same check on the other
 * side of the wire, and it is not redundant: the reference agent is the repo's INDEPENDENT
 * evidence that the bridge speaks FDC3 rather than C#-shaped FDC3, which it can only be if its own
 * copy is pinned to the spec rather than to ours.
 *
 * Note what this test deliberately does NOT do: import `@platform/interop` to compare the two
 * TypeScript copies directly. That would be the shorter test and it would quietly destroy the
 * property the package exists for — an agent sharing code with the bridge proves nothing about
 * the wire. `packages/interop` pins its own copy to the same vendored file, which pins the two to
 * each other transitively without either becoming the other's authority.
 *
 * The failure this prevents is quiet. These enums now REJECT, so a member missing from `wire.ts`
 * makes the agent throw on a legitimate `bridgeErrorResponse`, and `agent.ts` then falls through
 * to its success branch and leaves the caller's request hanging until its own timeout — a dropped
 * member would look like a bridge that stopped answering. The golden fixtures exercise two of the
 * twenty-four members, so the remaining twenty-two would drift invisibly without this.
 */
const HERE = dirname(fileURLToPath(import.meta.url));
const API_SCHEMA = join(HERE, '../../../spec/fdc3/v2.2.3/packages/fdc3-schema/schemas/api/api.schema.json');

/** The five arms of `common.schema.json#/$defs/ErrorMessages`, which is what `errorDetails` items are. */
const ERROR_MESSAGE_ARMS = ['ChannelError', 'OpenError', 'ResolveError', 'ResultError', 'BridgingError'] as const;

function membersFromSpec(): string[] {
  const schema = JSON.parse(readFileSync(API_SCHEMA, 'utf8'));
  const members = new Set<string>();
  for (const arm of ERROR_MESSAGE_ARMS) {
    const values = schema.definitions?.[arm]?.enum;
    // Thrown, not skipped: a renamed definition must fail this test rather than silently
    // shrink the expected set until it happens to match whatever we transcribed.
    if (!Array.isArray(values) || values.length === 0) {
      throw new Error(`api.schema.json has no enum at definitions.${arm} — the spec layout changed`);
    }
    for (const v of values) members.add(v);
  }
  return [...members].sort();
}

describe('FDC3 error literal parity with the vendored spec', () => {
  it('the reference agent\'s union is exactly the spec\'s ErrorMessages union', () => {
    expect([...ResponseErrorDetailSchema.options].sort()).toEqual(membersFromSpec());
  });

  it('carries the timeout member\'s wire VALUE, not its TypeScript key', () => {
    // The trap this repo has already walked into once. `agent-bridging/spec.md` declares
    // `ResponseTimedOut = 'ResponseToBridgeTimedOut'` and the bridging prose cites the KEY, while
    // the normative schema carries only the value — and `api/ref/Errors.md`'s Go binding
    // contradicts both. The wire is judged by the schema.
    expect(ResponseErrorDetailSchema.options).toContain('ResponseToBridgeTimedOut');
    expect(ResponseErrorDetailSchema.options).not.toContain('ResponseTimedOut');
  });
});
