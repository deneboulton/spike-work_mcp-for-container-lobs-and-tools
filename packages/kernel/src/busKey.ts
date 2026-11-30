/**
 * The platform-issued bus key: the credential an OUTSIDE process presents to the provider's bus
 * hub to be given the bridge role.
 *
 * **Why a key at all.** A window or view proves who it is through the runtime: the identity a
 * Channel provider receives is the core's record of the connecting entity, so a view cannot claim
 * another view's uuid or name. An outside process cannot be proved that way. The .NET adapter
 * connects with a uuid the process chose itself (`RuntimeOptions.UUID`), and the core's record of
 * an external connection is `{ uuid, name: uuid, entityType: "external connection" }`, or — when
 * the message carries `requestingIdentity` — whatever that says, with `runtimeUuid` set
 * (`browser-process.js`, the external-connection `onMessage`). Either way the record carries a
 * marker that says "outside", and nothing in it says WHICH outside process. So the platform issues
 * a secret, the operator hands it to the bridge, and the hub checks it. This is the container's
 * API-key idea: the platform issues and verifies, and an operator checks the key out of the
 * platform's own UI (the router window).
 *
 * **Choices.**
 * - 32 bytes from `crypto.getRandomValues`, so the key is unguessable rather than merely unlikely
 *   (a uuid would do, but says "identifier", and a reader treats identifiers as non-secret).
 * - base64url without padding: it survives a command line, a JSON config and a URL unescaped.
 * - Memory only. A provider reload mints a new key, so a bridge configured with the old one is
 *   refused until it is given the new one. That is acceptable because a provider reload is already
 *   an unsupported state (every app's interop client is bound to the old broker), and persisting
 *   the key would put a long-lived secret on disk to support a state nothing else supports.
 * - Compared in constant time over the longer length, so the time a mismatch takes says nothing
 *   about how many leading characters were right. The comparison runs in the provider window, a
 *   local process reached over the runtime's own IPC, so the exposure is small; the cost of doing
 *   it properly is smaller.
 */
export class BusKey {
  constructor(readonly value: string) {}

  /**
   * @param fill the random source; defaults to `crypto.getRandomValues`. Injectable so a test can
   *        pin the bytes, never so production can weaken them.
   */
  static generate(
    fill: (bytes: Uint8Array<ArrayBuffer>) => Uint8Array = (b) => crypto.getRandomValues(b),
  ): BusKey {
    return new BusKey(toBase64Url(fill(new Uint8Array(32))));
  }

  /** Constant-time equality with a presented key. An empty candidate never matches. */
  matches(candidate: string): boolean {
    if (candidate.length === 0) return false;
    const length = Math.max(candidate.length, this.value.length);
    let diff = candidate.length ^ this.value.length;
    for (let i = 0; i < length; i++) {
      diff |= (candidate.charCodeAt(i) | 0) ^ (this.value.charCodeAt(i) | 0);
    }
    return diff === 0;
  }

  /** Never print the secret by accident: a key in a log line is a key handed to whoever reads logs. */
  toString(): string {
    return 'BusKey(redacted)';
  }

  toJSON(): string {
    return 'BusKey(redacted)';
  }
}

function toBase64Url(bytes: Uint8Array): string {
  let binary = '';
  for (const b of bytes) binary += String.fromCharCode(b);
  return btoa(binary).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
}
