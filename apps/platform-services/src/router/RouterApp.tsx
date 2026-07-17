import { useEffect, useState } from 'react';
import type { AppRegistryEntry } from '@platform/interop';
import { formatTs, useActivity } from '../useActivity.js';
import { bootRouter, type RouterBoot } from './boot.js';

export function RouterApp(): React.JSX.Element {
  const [boot, setBoot] = useState<RouterBoot>();
  const [bootError, setBootError] = useState<string>();
  const [busState, setBusState] = useState('starting');
  const [blocked, setBlocked] = useState<AppRegistryEntry>();
  const [feed, pushFeed] = useActivity();

  useEffect(() => {
    let disposed = false;
    void bootRouter()
      .then((b) => { if (!disposed) setBoot(b); })
      .catch((err: unknown) => { if (!disposed) setBootError(String(err)); });
    return () => { disposed = true; };
  }, []);

  useEffect(() => {
    if (!boot) return;
    const offActivity = boot.router.events.on('activity', (a) => pushFeed(a));
    // Native resource streams share the router's feed: the router is the native CONSUMER,
    // so its engage/disengage lines belong next to the intent deliveries it also performs.
    const offStream = boot.resourceBridge?.events.on('activity', (a) =>
      pushFeed({ at: a.at, kind: 'route', text: a.text }),
    );
    // Dev-mode popup blocker: surface a manual launch button. Clicking it is a
    // user gesture, so the same window.open the blocker refused now succeeds.
    const offBlocked = boot.router.events.on('launchBlocked', ({ entry }) => setBlocked(entry));
    const poll = setInterval(() => setBusState(boot.interop.bus.currentState), 1_000);
    setBusState(boot.interop.bus.currentState);
    return () => { offActivity(); offStream?.(); offBlocked(); clearInterval(poll); };
  }, [boot, pushFeed]);

  const busOk = busState === 'connected';

  return (
    <div className="app">
      <header className="masthead">
        <h1><span className="accent">INTEROP ROUTER</span> · PLATFORM</h1>
        <span className={`chip ${bootError ? 'bad' : busOk ? 'ok' : 'warn'}`}>
          <span className="dot" />
          {bootError ? 'boot failed' : `bus ${busState} · ${boot?.interop.transportName ?? '—'}`}
        </span>
        <span className="chip"><span className="dot" />launcher {boot?.launcher.name ?? '—'}</span>
        <span className="spacer" />
        <span className="note">hidden window in production — visible for the demo</span>
      </header>
      <div className="columns">
        <section className="column">
          <div className="panel-head"><h2>Hostable apps</h2><span className="meta">{boot?.directory?.entries.length ?? 0}</span></div>
          {boot?.directory?.entries.length ? (
            <table>
              <thead><tr><th>app</th><th>intents</th></tr></thead>
              <tbody>
                {boot.directory.entries.map((e) => (
                  <tr key={e.appId}>
                    <td>{e.appId}</td>
                    <td className="dim">{e.intents.join(', ') || '—'}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          ) : (
            <div className="empty">app registry unavailable — launch-on-intent disabled</div>
          )}
          {blocked && boot && (
            <div className="launch-card">
              The browser blocked launching <strong>{blocked.appId}</strong> (popup
              blocker — automatic launches carry no user gesture in dev mode).
              <br />
              <button
                onClick={() => {
                  void boot.launcher.launch(blocked).then(() => setBlocked(undefined)).catch(() => undefined);
                }}
              >
                Launch {blocked.appId} ▸
              </button>
            </div>
          )}
        </section>
        <section className="column">
          <div className="panel-head"><h2>Deliveries</h2><span className="meta">{feed.length}</span></div>
          <div className="feed">
            {feed.length === 0 && <div className="empty">validated invocations arriving from the kernel show up here</div>}
            {feed.map((e, i) => (
              <div key={`${e.at}-${i}`} className={`feed-entry ${e.kind}`}>
                <span className="ts">{formatTs(e.at)}</span>
                <span className="kind">{e.kind}</span>
                <span className="text">{e.text}</span>
              </div>
            ))}
          </div>
        </section>
      </div>
    </div>
  );
}
