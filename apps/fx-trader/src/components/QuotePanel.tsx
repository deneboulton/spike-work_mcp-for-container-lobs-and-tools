import { useEffect, useState } from 'react';
import { useAppState } from '../hooks.js';
import { indicativeQuote, type Quote } from '../domain/market.js';
import { setPricerOnline } from '../platform/boot.js';

export function QuotePanel(): React.ReactElement {
  const { watchPair, pricerOnline } = useAppState();
  const [quote, setQuote] = useState<Quote | null>(null);

  useEffect(() => {
    const tick = (): void => {
      try {
        setQuote(indicativeQuote(watchPair));
      } catch {
        setQuote(null);
      }
    };
    tick();
    const t = setInterval(tick, 1500);
    return () => clearInterval(t);
  }, [watchPair]);

  return (
    <section className="panel" aria-label="Indicative quote">
      <div className="panel-head">
        <h2>Pricer</h2>
        <span className="meta">
          indicative · 1.5s refresh ·{' '}
          <button
            className="linkish"
            onClick={() => setPricerOnline(!pricerOnline)}
            title="Toggle the get-fx-quote MCP tool registration (ad-hoc deregistration demo)"
          >
            {pricerOnline ? 'mcp: online — take offline' : 'mcp: offline — bring online'}
          </button>
        </span>
      </div>
      <div className="panel-body">
        <div className="quote-row">
          <span className="quote-pair">{watchPair}</span>
          {quote ? (
            <span className="quote-price">
              <span className="bid">{quote.bid}</span>
              <span className="sep">/</span>
              <span className="ask">{quote.ask}</span>
            </span>
          ) : (
            <span className="quote-price" style={{ color: 'var(--text-faint)' }}>
              no market
            </span>
          )}
        </div>
      </div>
    </section>
  );
}
