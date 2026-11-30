import { useEffect, useState } from 'react';
import type { CapabilityRegistration } from '@platform/interop';
import { formatTs, useActivity } from '../useActivity.js';
import { bootKernel, type KernelBoot } from './boot.js';

interface Status {
  busState: string;
  transport: string;
  sessionId: string;
  bridgeSessionId: string | undefined;
  apps: CapabilityRegistration[];
  registryApps: number | undefined;
}

export function KernelApp(): React.JSX.Element {
  const [boot, setBoot] = useState<KernelBoot>();
  const [bootError, setBootError] = useState<string>();
  const [status, setStatus] = useState<Status>();
  const [feed, pushFeed] = useActivity();

  useEffect(() => {
    let disposed = false;
    void bootKernel()
      .then((b) => { if (!disposed) setBoot(b); })
      .catch((err: unknown) => { if (!disposed) setBootError(String(err)); });
    return () => { disposed = true; };
  }, []);

  useEffect(() => {
    if (!boot) return;
    if (boot.brokerConflict) pushFeed({ at: Date.now(), kind: 'warn', text: boot.brokerConflict });
    // Failed closed: there is no bus seat and no control plane to watch, only the reason.
    if (boot.state === 'compromised') {
      pushFeed(boot.activity);
      return;
    }
    const offActivity = boot.kernel.events.on('activity', (a) => pushFeed(a));
    // The bus hub's lines (a refused connect, a withheld delivery) are provider activity too.
    const offHub = boot.hub?.events.on('activity', (a) => pushFeed(a));
    const refresh = (): void => setStatus({
      busState: boot.interop.bus.currentState,
      transport: boot.interop.transportName,
      sessionId: boot.kernel.sessionId,
      bridgeSessionId: boot.kernel.currentBridgeSessionId,
      apps: boot.kernel.registry.all(),
      registryApps: boot.directory?.entries.length,
    });
    refresh();
    const offChanged = boot.kernel.events.on('changed', refresh);
    const poll = setInterval(refresh, 1_000);
    return () => { offActivity(); offHub?.(); offChanged(); clearInterval(poll); };
  }, [boot, pushFeed]);

  // The feed is where a human watching the demo looks first, so the broker conflict and a
  // compromised bus are stated there as well as on a banner and in the log — one message, three
  // surfaces, because each failure is otherwise silent from the apps' side.
  const compromised = boot?.state === 'compromised' ? boot.activity.text : undefined;
  const busOk = status?.busState === 'connected';
  const bridgeOk = status?.bridgeSessionId !== undefined;

  return (
    <div className="app">
      <header className="masthead">
        <h1><span className="accent">KERNEL</span> · PLATFORM</h1>
        <span className={`chip ${bootError || compromised ? 'bad' : busOk ? 'ok' : 'warn'}`}>
          <span className="dot" />
          {bootError ? 'boot failed' : compromised ? 'bus COMPROMISED' : `bus ${status?.busState ?? 'starting'} · ${status?.transport ?? '—'}`}
        </span>
        <span className={`chip ${bridgeOk ? 'ok' : 'warn'}`}>
          <span className="dot" />
          {bridgeOk ? `bridge ${status?.bridgeSessionId?.slice(0, 8)}` : 'bridge not seen'}
        </span>
        <span className="spacer" />
        <span className="note">hidden window in production — visible for the demo</span>
      </header>
      {compromised && (
        <div className="banner bad" role="alert">
          <strong>Container bus compromised — no hub started</strong>
          <span>{compromised}</span>
        </div>
      )}
      {boot?.brokerConflict && (
        <div className="banner bad" role="alert">
          <strong>Interop broker conflict</strong>
          <span>{boot.brokerConflict}</span>
        </div>
      )}
      <div className="columns">
        <section className="column">
          <div className="panel-head"><h2>Identity</h2></div>
          <div className="kv">
            <div><span className="k">kernel session</span><span className="v accent">{status?.sessionId.slice(0, 8) ?? '—'}</span></div>
            <div><span className="k">app registry</span><span className="v">{status?.registryApps !== undefined ? `${status.registryApps} hostable app(s)` : 'unavailable'}</span></div>
            <div><span className="k">ingress gate</span><span className="v">stub — allow all (see IngressGate)</span></div>
          </div>
          <div className="panel-head"><h2>Live registrations</h2><span className="meta">{status?.apps.length ?? 0}</span></div>
          {status?.apps.length ? (
            <table>
              <thead><tr><th>app</th><th>instance</th><th>tools</th><th>resources</th></tr></thead>
              <tbody>
                {status.apps.map((a) => (
                  <tr key={a.instanceId}>
                    <td>{a.appId}</td>
                    <td className="dim">{a.instanceId.slice(0, 8)}</td>
                    <td>{a.tools.length}</td>
                    <td>{a.resources.length}</td>
                  </tr>
                ))}
              </tbody>
            </table>
          ) : (
            <div className="empty">no live apps — open a desk app and it registers here</div>
          )}
        </section>
        <section className="column">
          <div className="panel-head"><h2>Activity</h2><span className="meta">{feed.length}</span></div>
          <div className="feed">
            {feed.length === 0 && <div className="empty">registrations, heartbeat resyncs, forwards, ingress and container lifecycle events show up here</div>}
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
