import { useSyncExternalStore } from 'react';
import { broadcastInstrument } from './boot.js';
import { getState, subscribe } from './store.js';

function useSalesState() {
  return useSyncExternalStore(subscribe, getState);
}

function tone(busState: string, registration: string): { bus: string; reg: string } {
  return {
    bus: busState === 'connected' ? 'ok' : busState === 'closed' ? 'bad' : 'warn',
    reg: registration === 'registered' ? 'ok' : registration === 'pending' ? 'warn' : 'bad',
  };
}

export function App(): React.ReactElement {
  const { busState, transportName, registration, rfqs, quoteSubscribers } = useSalesState();
  const tones = tone(busState, registration);

  return (
    <div className="app">
      <header className="masthead">
        <h1>
          FX SALES <span className="accent">▮</span> DESK 4
        </h1>
        <span className="spacer" />
        <span className={`chip ${tones.bus}`}>
          <span className="dot" /> bus {busState} · {transportName}
        </span>
        <span className={`chip ${tones.reg}`}>
          <span className="dot" /> mcp {registration}
        </span>
      </header>
      <main>
        <div className="panel-head">
          <h2>RFQ Log · fx://sales/rfqs</h2>
          <span className="meta">
            {quoteSubscribers > 0 ? <span className="sub-live">● streaming to MCP</span> : 'stream idle'}
            {' · '}click a row to broadcast the instrument to other apps
          </span>
        </div>
        {rfqs.length === 0 ? (
          <div className="empty">
            NO RFQS YET
            <br />
            <span className="hint">
              call create-fx-order with targetAppId "fx-sales" from an MCP client —
              this desk auto-quotes, no approval loop
            </span>
          </div>
        ) : (
          <table>
            <thead>
              <tr>
                <th>Time</th><th>RFQ</th><th>Pair</th><th>Side</th>
                <th className="num">Notional</th><th className="num">Quoted</th><th>Requested By</th>
              </tr>
            </thead>
            <tbody>
              {rfqs.map((r) => (
                <tr key={r.id} onClick={() => broadcastInstrument(r.pair)} title={`Broadcast ${r.pair} to the container`}>
                  <td>{r.time.slice(11, 19)}Z</td>
                  <td>{r.id}</td>
                  <td>{r.pair}</td>
                  <td className={r.side === 'BUY' ? 'side-buy' : 'side-sell'}>{r.side}</td>
                  <td className="num">{r.notional.toLocaleString()}</td>
                  <td className="num rate">{r.quotedRate}</td>
                  <td style={{ color: 'var(--text-dim)' }}>{r.requestedBy}</td>
                </tr>
              ))}
            </tbody>
          </table>
        )}
      </main>
    </div>
  );
}
