// RUNG 4 · registration + annotations & icons
// register: a tool that also carries MCP annotations (behaviour hints) and an icon.
// agent gets: permission hints (readOnly/idempotent/…) so a client knows how much
//             friction the call deserves, plus branding the client can render.
// stop here if: you want richer metadata on a call, but no streaming/resource yet.
import { z } from 'zod';
import type { PlatformClient } from '@platform/platform';
import { GALLERY_ICON } from '../icon.js';

const ClockOutput = z.object({ iso: z.string(), epochMs: z.number().int() });

export function registerRung4(client: PlatformClient): void {
  client.registerRequestTool({
    name: 'desk-clock',
    title: 'Desk clock',
    description: 'Return the desk clock time. Pure read — a client may run it without prompting.',
    // No `input`: a zero-argument tool omits it and the platform defaults to the empty
    // object schema (so the handler's argument is an empty object, not `any`).
    output: ClockOutput,
    // Annotations are advisory hints only; the bridge never branches on them, so their
    // whole value is honesty. Reading the clock changes nothing (readOnly) and asking
    // twice is harmless (idempotent) — a careful client can auto-run it.
    annotations: { readOnlyHint: true, idempotentHint: true, openWorldHint: false },
    icons: [GALLERY_ICON],
    handler: () => {
      const now = new Date();
      return ClockOutput.parse({ iso: now.toISOString(), epochMs: now.getTime() });
    },
  });
}
