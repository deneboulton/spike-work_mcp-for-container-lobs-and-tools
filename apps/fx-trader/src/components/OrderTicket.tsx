import { useState } from 'react';
import { useAppState } from '../hooks.js';
import { approveDraft, createManualDraft, rejectDraft } from '../platform/boot.js';
import { KNOWN_PAIRS } from '../domain/market.js';

export function OrderTicket(): React.ReactElement {
  const { draft } = useAppState();

  return (
    <section className="panel" aria-label="Order ticket">
      <div className="panel-head">
        <h2>Order Ticket</h2>
        {draft && <span className="meta">{draft.orderId}</span>}
      </div>
      <div className="panel-body">
        {!draft ? <EmptyTicket /> : <DraftTicket />}
      </div>
    </section>
  );
}

function EmptyTicket(): React.ReactElement {
  const [pair, setPair] = useState('EURUSD');
  const [side, setSide] = useState<'BUY' | 'SELL'>('BUY');
  const [notional, setNotional] = useState('1000000');

  return (
    <>
      <div className="ticket-empty">
        NO ACTIVE TICKET
        <br />
        <span className="hint">
          awaiting CreateFxOrder intent from the MCP bridge
          <br />
          or open a ticket manually below
        </span>
      </div>
      <div className="manual-row">
        <select value={pair} onChange={(e) => setPair(e.target.value)} aria-label="Pair">
          {KNOWN_PAIRS.map((p) => (
            <option key={p}>{p}</option>
          ))}
        </select>
        <select value={side} onChange={(e) => setSide(e.target.value as 'BUY' | 'SELL')} aria-label="Side">
          <option>BUY</option>
          <option>SELL</option>
        </select>
        <input
          value={notional}
          onChange={(e) => setNotional(e.target.value.replace(/[^0-9]/g, ''))}
          aria-label="Notional"
          inputMode="numeric"
        />
        <button
          onClick={() => {
            const n = Number(notional);
            if (n > 0) createManualDraft({ pair, side, notional: n });
          }}
        >
          Open
        </button>
      </div>
    </>
  );
}

function DraftTicket(): React.ReactElement | null {
  const { draft } = useAppState();
  if (!draft) return null;

  return (
    <>
      {draft.source === 'AGENT' && (
        <div className="agent-banner">
          <span>⚡</span> agent request via {draft.raisedBy ?? 'mcp-bridge'} — approval required
        </div>
      )}
      <div className="ticket-grid">
        <div className="field">
          <label>Pair</label>
          <div className="value big">{draft.pair}</div>
        </div>
        <div className="field">
          <label>Side</label>
          <div className={`value big ${draft.side === 'BUY' ? 'side-buy' : 'side-sell'}`}>{draft.side}</div>
        </div>
        <div className="field">
          <label>Notional</label>
          <div className="value">{draft.notional.toLocaleString()}</div>
        </div>
        <div className="field">
          <label>Type</label>
          <div className="value">
            {draft.orderType}
            {draft.orderType === 'LIMIT' && draft.limitRate !== undefined ? ` @ ${draft.limitRate}` : ''}
          </div>
        </div>
        <div className="field">
          <label>Account</label>
          <div className="value">{draft.account}</div>
        </div>
        <div className="field">
          <label>Received</label>
          <div className="value">{draft.receivedAt.slice(11, 19)}Z</div>
        </div>
        {draft.note && (
          <div className="field wide">
            <label>Note</label>
            <div className="value" style={{ fontSize: 12, color: 'var(--text-dim)' }}>
              {draft.note}
            </div>
          </div>
        )}
      </div>
      <div className="ticket-actions">
        <button className="approve" onClick={approveDraft}>
          Approve ▸ Fill
        </button>
        <button className="reject" onClick={rejectDraft}>
          Reject
        </button>
      </div>
    </>
  );
}
