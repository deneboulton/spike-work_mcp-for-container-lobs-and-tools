import type { Envelope } from '@platform/interop';

export type IngressVerdict = { ok: true } | { ok: false; reason: string };

export interface IngressGate {
  validate(env: Envelope): IngressVerdict;
}

/**
 * STUB — the production kernel validates satellite ingress before anything is
 * raised on platform topics; this demo deliberately does not.
 *
 * What the real check looks like, and why none of it is here:
 *
 * - **What is checked**: the satellite presents an API key the kernel already
 *   knows (from whatever secure store the desk uses — DPAPI blob, vault, config
 *   service; the storage detail is irrelevant to the protocol). The key maps to a
 *   satellite identity, which is what entitlement decisions ("may this satellite
 *   raise CreateFxOrder at all?") key off.
 *
 * - **Where the key travels**: with the transport/session, NOT in message bodies.
 *   The kernel knows which connection an envelope arrived on; the satellite
 *   authenticates the connection once (or per rotation), and every message
 *   inherits that identity. A key repeated in every payload gets logged, cached,
 *   replayed, and eventually pasted somewhere it shouldn't be — which is why the
 *   `kernel.ingress` wire shape has no key field to "fill in later".
 *
 * - **Why a stub**: the dev WS hub has no per-connection identity at all, and the
 *   container bus hub says only that a connection holds the platform's bus key (the
 *   bridge role), not WHICH satellite it is. Inventing a toy secret proves
 *   nothing — the interesting property is WHERE the gate sits (every invocation
 *   passes through exactly one choke point before touching platform topics), and
 *   that is real in this demo. Swap this implementation and nothing else moves.
 *
 * The envelope parameter is unused today but is exactly what a real gate needs:
 * source identity and the transport session it arrived on.
 */
export class AllowAllIngressGate implements IngressGate {
  validate(_env: Envelope): IngressVerdict {
    return { ok: true };
  }
}
