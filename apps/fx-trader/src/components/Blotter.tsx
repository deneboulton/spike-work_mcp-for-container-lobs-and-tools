import { useAppState } from '../hooks.js';

export function Blotter(): React.ReactElement {
  const { blotter, blotterSubscribers } = useAppState();

  return (
    <section className="panel" style={{ flex: 1 }} aria-label="Trade blotter">
      <div className="panel-head">
        <h2>Blotter · fx://blotter</h2>
        <span className="meta">
          {blotterSubscribers > 0 ? (
            <span className="sub-indicator">● streaming to {blotterSubscribers} MCP subscriber(s)</span>
          ) : (
            'no MCP subscribers — stream idle'
          )}
          {' · '}
          {blotter.length} rows
        </span>
      </div>
      <div className="panel-body" style={{ padding: '0 0 8px' }}>
        {blotter.length === 0 ? (
          <div className="ticket-empty">
            BLOTTER EMPTY
            <br />
            <span className="hint">approve a ticket, or subscribe to fx://blotter from an MCP client</span>
          </div>
        ) : (
          <table className="blotter-table">
            <thead>
              <tr>
                <th>Time</th>
                <th>Pair</th>
                <th>Side</th>
                <th className="num">Notional</th>
                <th className="num">Rate</th>
                <th>Status</th>
                <th>Source</th>
                <th>Account</th>
              </tr>
            </thead>
            <tbody>
              {blotter.map((row) => (
                <tr key={row.id}>
                  <td>{row.time.slice(11, 19)}Z</td>
                  <td>{row.pair}</td>
                  <td className={row.side === 'BUY' ? 'side-buy' : 'side-sell'}>{row.side}</td>
                  <td className="num">{row.notional.toLocaleString()}</td>
                  <td className="num">{row.rate || '—'}</td>
                  <td className={row.status === 'FILLED' ? 'status-filled' : 'status-rejected'}>{row.status}</td>
                  <td>
                    <span className={`badge ${row.source.toLowerCase()}`}>{row.source}</span>
                  </td>
                  <td style={{ color: 'var(--text-dim)' }}>{row.account}</td>
                </tr>
              ))}
            </tbody>
          </table>
        )}
      </div>
    </section>
  );
}
