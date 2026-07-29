// RUNG 8 · deferredResult / resolveDeferred (a human decides later)
// register: an intent tool that returns a DEFERRED result — the pending value now, the
//           true outcome later, correlated by a deferralId a UI button resolves.
// agent gets: a task-aware client receives an MCP task settled with the terminal result;
//             a non-task client transparently gets the immediate value. Same code.
// stop here if: the real answer depends on a person acting (approve/sign-off) minutes later.
import { z } from 'zod';
import type { PlatformClient } from '@platform/platform';
import { deferredResult } from '@platform/platform';
import { getState, pushActivity, update } from '../store.js';

const ConfirmInput = z.object({
  action: z.string().min(1).max(120).describe('The action to confirm, e.g. "deploy build 42"'),
});

// Both the immediate (PENDING) and the terminal (APPROVED/DENIED) values satisfy this —
// deferral adds no new shapes; the terminal is validated against the same output schema.
const ConfirmOutput = z.object({ status: z.enum(['PENDING', 'APPROVED', 'DENIED']), action: z.string() });

export function registerRung8(client: PlatformClient): void {
  client.registerIntentTool({
    name: 'confirm-action',
    title: 'Confirm an action (human-gated)',
    description: 'Ask a human at the gallery to approve or deny an action. Resolves when they click.',
    input: ConfirmInput,
    output: ConfirmOutput,
    annotations: { readOnlyHint: false, destructiveHint: false, idempotentHint: false },
    intent: 'ConfirmAction',
    contextType: 'gallery.confirm',
    // A deferred answer is still a TYPED answer: the immediate PENDING and the terminal
    // APPROVED/DENIED are the same shape, so one result type describes both and this rung stays
    // discoverable by `findIntent('ConfirmAction', ctx, 'gallery.confirmation')`. Rung 2, which
    // hands back an ad-hoc object it never named, declares none — and is correspondingly
    // invisible to result-typed discovery. That is the field working, not a gap.
    resultType: 'gallery.confirmation',
    // The `handler` is the intent's UI side; declaring it wires the listener off `intent`
    // above. `action` is already validated against ConfirmInput by the platform.
    handler: ({ action }) => {
      const deferralId = `CONF-${Date.now().toString(36).toUpperCase()}`;
      update({ pending: { deferralId, action } });
      pushActivity('intent', `confirm-action "${action}" → awaiting a human (${deferralId})`);
      // Immediate value now; the real APPROVED/DENIED arrives via resolveDeferred below.
      return deferredResult(deferralId, ConfirmOutput.parse({ status: 'PENDING', action }));
    },
  });
}

/**
 * Settle the pending confirmation from the UI's Approve/Deny buttons — a DIFFERENT call
 * stack from the listener that created it, which is exactly why the platform keys the
 * deferral by id, not a closure. Call unconditionally: if no task-augmented caller is
 * awaiting the id, the frame is harmlessly dropped at the bridge.
 */
export function resolveConfirmation(client: PlatformClient, approved: boolean): void {
  const pending = getState().pending;
  if (!pending) return;
  const status = approved ? 'APPROVED' : 'DENIED';
  client.resolveDeferred(pending.deferralId, ConfirmOutput.parse({ status, action: pending.action }));
  pushActivity('app', `confirm-action ${pending.deferralId} → ${status}`);
  update({ pending: null });
}
