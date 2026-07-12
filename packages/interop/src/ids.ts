/** Message / correlation id generation. crypto.randomUUID exists in all evergreen browsers and Node 19+. */
export function newId(): string {
  return globalThis.crypto.randomUUID();
}
