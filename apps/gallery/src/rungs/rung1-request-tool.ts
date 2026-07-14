// RUNG 1 · registerRequestTool
// register: one headless request tool — an input schema and a handler, nothing else.
// agent gets: a tool it can call for a pure computation; no window, no output schema.
// stop here if: your capability is a stateless lookup/transform nothing else depends on.
import { z } from 'zod';
import type { PlatformClient } from '@platform/platform';

const EchoInput = z.object({ text: z.string().min(1).describe('Text to upper-case') });

export function registerRung1(client: PlatformClient): void {
  client.registerRequestTool({
    name: 'echo-upper',
    description: 'Upper-case a string. The minimum viable tool: no UI, no output schema.',
    input: EchoInput,
    handler: ({ text }) => ({ result: text.toUpperCase() }),
  });
}
