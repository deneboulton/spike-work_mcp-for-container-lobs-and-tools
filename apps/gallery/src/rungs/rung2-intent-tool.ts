// RUNG 2 · registerIntentTool
// register: a tool backed by an FDC3-style intent + a listener that drives the UI.
// agent gets: a tool whose call visibly changes a window a human is watching.
// stop here if: the agent's call needs to *do* something on screen, but you don't yet
//               need to hand structured data back for the agent to reason over.
import { z } from 'zod';
import type { PlatformClient } from '@platform/platform';
import { pushActivity, update, type BannerTone } from '../store.js';

const SetBannerInput = z.object({
  text: z.string().min(1).max(120).describe('Message to show on the gallery banner'),
  tone: z.enum(['info', 'ok', 'warn']).default('info').describe('Visual tone of the banner'),
});

export function registerRung2(client: PlatformClient): void {
  // The `handler` is the UI side of the intent: an agent's tool call lands here and moves
  // the banner. Declaring it on the spec wires the intent listener FOR us, keyed off the
  // `intent` below — the intent name is written once, so a typo can't leave the call
  // unhandled. (`addIntentListener` is still available for a decoupled listener.)
  client.registerIntentTool({
    name: 'set-status-banner',
    title: 'Set gallery status banner',
    description: 'Show a message on the gallery status banner. Drives real UI a human can see.',
    input: SetBannerInput,
    intent: 'SetStatusBanner',
    contextType: 'gallery.banner',
    handler: ({ text, tone }) => {
      // `input` is already validated against SetBannerInput (tone defaulted) by the platform.
      update({ banner: { text, tone: tone as BannerTone } });
      pushActivity('intent', `set-status-banner → "${text}" (${tone})`);
      // Return an OBJECT even on the simplest rung: MCP's structuredContent must be a
      // JSON object, and strict clients enforce it. (Scalars would surface as text only.)
      return { banner: text, tone };
    },
  });
}
