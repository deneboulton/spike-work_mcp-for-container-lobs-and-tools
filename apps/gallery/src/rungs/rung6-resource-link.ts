// RUNG 6 · toolResult + resource_link
// register: a normal tool whose result *points at* a resource via a resource_link block.
// agent gets: a structured result AND a URI to read/subscribe next — it never had to
//             know the URI a priori; the tool handed it over.
// stop here if: a call's natural next step is "now go watch this stream".
import type { PlatformClient } from '@platform/platform';
import { toolResult } from '@platform/platform';

export function registerRung6(client: PlatformClient): void {
  client.registerRequestTool({
    name: 'watch-ticks',
    title: 'Watch ticks',
    description: 'Start watching the tick counter: returns a resource_link to gallery://ticks.',
    // No `input`: a zero-argument tool omits it and the platform defaults to the empty
    // object schema (so the handler's argument is an empty object, not `any`).
    // Return the `toolResult` wrapper (not a bare value) so a resource_link rides alongside
    // the structured result — links can't live inside an outputSchema-validated result.
    // Point the link at YOUR OWN resource (rung 5's ticks).
    handler: () =>
      toolResult(
        { hint: 'subscribe to the linked resource to see the counter advance' },
        {
          resourceLinks: [
            {
              uri: 'gallery://ticks',
              name: 'Gallery ticks',
              title: 'Gallery tick counter',
              description: 'Subscribe to watch the counter advance while you are subscribed.',
              mimeType: 'application/json',
            },
          ],
        },
      ),
  });
}
