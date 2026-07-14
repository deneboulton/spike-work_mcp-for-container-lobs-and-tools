// RUNG 9 · requestSampling (the arrow inverts — the app consumes the agent)
// register: nothing on the surface — this is an app-INITIATED call to the client's LLM.
// agent gets: no new tool; instead YOUR app asks the connected client's LLM to complete
//             messages (e.g. "explain this desk"), and renders the answer.
// stop here if: your window wants an LLM affordance for the human already looking at it.
import type { PlatformClient } from '@platform/platform';
import { ErrorCodes, isPlatformError } from '@platform/interop';
import { pushActivity, update } from '../store.js';

/**
 * Ask the connected agent's LLM for a one-liner about the gallery. Capability-gated and
 * honest: if no connected client declared the `sampling` capability the promise rejects
 * with NO_HANDLER, and we render that message rather than crash — that honest degradation
 * IS the demo as much as the success path. (rung 9 registers nothing; the button calls this.)
 */
export async function askAgent(client: PlatformClient): Promise<void> {
  update({ sampling: { pending: true } });
  pushActivity('tool', 'requesting a completion from the connected agent LLM (sampling)');
  try {
    const result = await client.requestSampling({
      messages: [
        { role: 'user', text: 'In one sentence, what is a "capability gallery" for an MCP app team?' },
      ],
      systemPrompt: 'You are a concise developer-tools assistant. One sentence, no preamble.',
      maxTokens: 120,
    });
    update({ sampling: { pending: false, text: result.text } });
    pushActivity('tool', `completion received (${result.model ?? 'model'})`);
  } catch (err) {
    if (isPlatformError(err, ErrorCodes.NoHandler)) {
      update({ sampling: { pending: false, error: err.message } });
      pushActivity('tool', 'sampling unavailable: no sampling-capable client connected');
      return;
    }
    const message = err instanceof Error ? err.message : String(err);
    update({ sampling: { pending: false, error: message } });
    pushActivity('tool', `sampling failed: ${message}`);
  }
}
