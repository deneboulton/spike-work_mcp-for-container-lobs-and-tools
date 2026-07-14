import type { PlatformClient } from '@platform/platform';
import { registerRung1 } from './rung1-request-tool.js';
import { registerRung2 } from './rung2-intent-tool.js';
import { registerRung3 } from './rung3-output-schema.js';
import { registerRung4 } from './rung4-annotations-icons.js';
import { registerRung5 } from './rung5-resource.js';
import { registerRung6 } from './rung6-resource-link.js';
import { registerRung7 } from './rung7-template-completion.js';
import { registerRung8 } from './rung8-deferred-result.js';

/**
 * Display metadata for the ladder — the number, the registration method, the surface it
 * exposes, a one-line description, and a pointer to the runnable rung file (the file IS the
 * doc). The UI renders this list; the docs mirror it. `widget` names the live element a rung
 * needs, if any — the App renders that element inline for those rungs.
 */
export interface RungMeta {
  n: number;
  method: string;
  surface: string;
  description: string;
  file: string;
  widget?: 'banner' | 'ticks' | 'confirm' | 'sampling';
}

export const RUNGS: RungMeta[] = [
  { n: 1, method: 'registerRequestTool', surface: 'echo-upper', description: 'Headless request tool — input schema + handler, nothing else.', file: 'rungs/rung1-request-tool.ts' },
  { n: 2, method: 'registerIntentTool', surface: 'set-status-banner', description: 'Intent tool whose call drives real UI (the banner below).', file: 'rungs/rung2-intent-tool.ts', widget: 'banner' },
  { n: 3, method: '… + output schema', surface: 'roll-dice', description: 'Request tool with a validated structured output contract.', file: 'rungs/rung3-output-schema.ts' },
  { n: 4, method: '… + annotations & icons', surface: 'desk-clock', description: 'Permission hints (readOnly/idempotent) + a branding icon.', file: 'rungs/rung4-annotations-icons.ts' },
  { n: 5, method: 'registerResource', surface: 'gallery://ticks', description: 'Subscribable stream; the counter runs only while subscribed.', file: 'rungs/rung5-resource.ts', widget: 'ticks' },
  { n: 6, method: 'toolResult + resource_link', surface: 'watch-ticks', description: 'A tool result that hands back a resource URI to subscribe to.', file: 'rungs/rung6-resource-link.ts' },
  { n: 7, method: 'registerResourceTemplate', surface: 'gallery://notes/{noteId}', description: 'Parameterised URI + live id autocompletion over a note store.', file: 'rungs/rung7-template-completion.ts' },
  { n: 8, method: 'deferredResult / resolveDeferred', surface: 'confirm-action', description: 'Task-shaped outcome a human resolves via Approve/Deny below.', file: 'rungs/rung8-deferred-result.ts', widget: 'confirm' },
  { n: 9, method: 'requestSampling', surface: '(app-initiated)', description: 'Ask the connected agent LLM for a completion — the arrow inverts.', file: 'rungs/rung9-sampling.ts', widget: 'sampling' },
];

/**
 * Register every rung's surface with the platform, in ladder order. Rung 9 registers nothing
 * (sampling is app-initiated — the button calls `askAgent`), so it has no entry here.
 */
export function registerAllRungs(client: PlatformClient): void {
  registerRung1(client);
  registerRung2(client);
  registerRung3(client);
  registerRung4(client);
  registerRung5(client);
  registerRung6(client);
  registerRung7(client);
  registerRung8(client);
}
