// RUNG 3 · registerRequestTool + output schema
// register: a request tool that also declares an `output` schema.
// agent gets: a validated structured result — the bridge checks the handler's return
//             against the schema, so the client can trust `structuredContent`.
// stop here if: the agent needs to *reason over* your result, not just read prose.
import { z } from 'zod';
import type { PlatformClient } from '@platform/platform';

const RollInput = z.object({
  sides: z.number().int().min(2).max(100).default(6).describe('Faces per die'),
  count: z.number().int().min(1).max(10).default(1).describe('How many dice to roll'),
});

// The contract the bridge enforces on the way out. A handler return that doesn't match
// this shape is rejected before the client ever sees it.
const RollOutput = z.object({
  rolls: z.array(z.number().int()),
  total: z.number().int(),
});

export function registerRung3(client: PlatformClient): void {
  client.registerRequestTool({
    name: 'roll-dice',
    title: 'Roll dice',
    description: 'Roll `count` dice of `sides` faces. Returns each roll and the total (validated).',
    input: RollInput,
    output: RollOutput,
    handler: ({ sides, count }) => {
      const rolls = Array.from({ length: count }, () => 1 + Math.floor(Math.random() * sides));
      return RollOutput.parse({ rolls, total: rolls.reduce((a, b) => a + b, 0) });
    },
  });
}
