import { useCallback, useEffect, useState } from 'react';
import {
  KernelQueryApiKeyCreateResponseSchema,
  KernelQueryApiKeyListResponseSchema,
  KernelTopics,
  type ApiKeyScope,
  type ApiKeySummary,
  type PlatformBus,
} from '@platform/interop';
/** Date and time: a key outlives the day it was made, so the time alone would mislead. */
const formatWhen = (at: number): string => new Date(at).toLocaleString('en-GB', { hour12: false });

type ListState = { state: 'loading' } | { state: 'ready'; keys: ApiKeySummary[] } | { state: 'none'; reason: string };

const message = (err: unknown): string => (err instanceof Error ? err.message : String(err));

/**
 * The user's API keys for the bridge's `/mcp`: create, list, revoke. Every action is a question to
 * the platform provider on `platform/kernel/query`, which the container's bus hub admits from the
 * router role only, so this window can manage keys and a desk cannot. The provider keeps the keys
 * (hashed); this window keeps nothing, and shows a new key exactly once.
 */
export function ApiKeysPanel({ bus }: { bus: PlatformBus | undefined }): React.JSX.Element {
  const [list, setList] = useState<ListState>({ state: 'loading' });
  const [label, setLabel] = useState('');
  const [scope, setScope] = useState<ApiKeyScope>('read');
  const [fresh, setFresh] = useState<{ label: string; key: string }>();
  const [copied, setCopied] = useState(false);
  const [error, setError] = useState<string>();

  const refresh = useCallback((): void => {
    if (!bus) return;
    void bus
      .request(KernelTopics.kernelQuery, { type: 'kernel.query.apiKeyList' }, { timeoutMs: 3_000 })
      .then((raw) => setList({ state: 'ready', keys: KernelQueryApiKeyListResponseSchema.parse(raw).keys }))
      .catch((err: unknown) => setList({ state: 'none', reason: message(err) }));
  }, [bus]);

  useEffect(() => {
    if (!bus) return;
    refresh();
    // Re-read on reconnect (the provider may have restarted), and every so often so "last used"
    // moves while the window is open.
    const off = bus.events.on('connected', refresh);
    const poll = setInterval(refresh, 30_000);
    return () => { off(); clearInterval(poll); };
  }, [bus, refresh]);

  const create = (): void => {
    if (!bus || label.trim().length === 0) return;
    setError(undefined);
    void bus
      .request(KernelTopics.kernelQuery, { type: 'kernel.query.apiKeyCreate', label: label.trim(), scope }, { timeoutMs: 3_000 })
      .then((raw) => {
        const created = KernelQueryApiKeyCreateResponseSchema.parse(raw);
        setFresh({ label: label.trim(), key: created.key });
        setCopied(false);
        setLabel('');
        refresh();
      })
      .catch((err: unknown) => setError(message(err)));
  };

  const revoke = (keyId: string): void => {
    if (!bus) return;
    setError(undefined);
    void bus
      .request(KernelTopics.kernelQuery, { type: 'kernel.query.apiKeyRevoke', keyId }, { timeoutMs: 3_000 })
      .then(refresh)
      .catch((err: unknown) => setError(message(err)));
  };

  return (
    <>
      <div className="launch-card">
        An AI client sends one of these on every request to the bridge: <code>Authorization: Bearer &lt;key&gt;</code>.
        A <strong>read</strong> key sees and calls only the tools their apps mark read-only, so it is only as strict as
        those marks. Changes still wait for approval in the app either way.
        <br />
        <input
          aria-label="key label"
          placeholder="label, e.g. Claude Desktop"
          value={label}
          maxLength={64}
          onChange={(e) => setLabel(e.currentTarget.value)}
        />
        <select aria-label="key scope" value={scope} onChange={(e) => setScope(e.currentTarget.value as ApiKeyScope)}>
          <option value="read">read</option>
          <option value="read-write">read-write</option>
        </select>
        <button disabled={!bus || label.trim().length === 0} onClick={create}>Create key</button>
        {error && <div className="empty">{error}</div>}
      </div>
      {fresh && (
        <div className="launch-card">
          New key for <strong>{fresh.label}</strong>. Copy it now: you won't see this again.
          <br />
          <input readOnly aria-label="new API key" value={fresh.key} size={50} onFocus={(e) => e.currentTarget.select()} />
          <button
            onClick={() => {
              void navigator.clipboard.writeText(fresh.key).then(() => setCopied(true));
            }}
          >
            {copied ? 'Copied' : 'Copy'}
          </button>
          <button onClick={() => setFresh(undefined)}>Done</button>
        </div>
      )}
      {list.state === 'ready' && list.keys.length > 0 ? (
        <table>
          <thead><tr><th>label</th><th>scope</th><th>created</th><th>last used</th><th /></tr></thead>
          <tbody>
            {list.keys.map((k) => (
              <tr key={k.keyId}>
                <td>{k.label}</td>
                <td className="dim">{k.scope}</td>
                <td className="dim">{formatWhen(k.createdAt)}</td>
                <td className="dim">{k.lastUsedAt !== undefined ? formatWhen(k.lastUsedAt) : 'never'}</td>
                <td><button onClick={() => revoke(k.keyId)}>Revoke</button></td>
              </tr>
            ))}
          </tbody>
        </table>
      ) : (
        <div className="empty">
          {list.state === 'loading' ? 'asking the provider…' : list.state === 'none' ? `no key list — ${list.reason}` : 'no keys yet'}
        </div>
      )}
    </>
  );
}
