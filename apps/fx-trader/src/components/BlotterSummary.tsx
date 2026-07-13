import { useState } from 'react';
import { summariseBlotter, type BlotterSummary as Summary } from '../platform/boot.js';

/**
 * The inverted arrow, made visible: a button that asks the connected agent's LLM to
 * summarise this desk's blotter (MCP sampling). Every other panel here is driven BY an agent;
 * this one drives the agent. Capability-gated — a client without sampling gets an honest note,
 * not a crash.
 */
export function BlotterSummary(): React.ReactElement {
  const [loading, setLoading] = useState(false);
  const [result, setResult] = useState<Summary | null>(null);

  const run = async (): Promise<void> => {
    setLoading(true);
    setResult(null);
    try {
      setResult(await summariseBlotter());
    } finally {
      setLoading(false);
    }
  };

  return (
    <section className="panel" aria-label="Blotter summary (agent LLM)">
      <div className="panel-head">
        <h2>Desk Assistant</h2>
        <span className="meta">MCP sampling · the arrow inverts</span>
      </div>
      <div className="panel-body">
        <button className="summarise" onClick={() => void run()} disabled={loading}>
          {loading ? 'Summarising…' : 'Summarise blotter ▸'}
        </button>
        {result?.text && <p className="summary-output">{result.text}</p>}
        {result?.error && <p className="summary-output summary-error">{result.error}</p>}
        {!result && !loading && (
          <p className="summary-hint">
            Ask the connected agent’s LLM to summarise the live blotter. Needs an MCP client that
            declares the sampling capability (e.g. MCP Inspector); others get an honest
            “not supported” note.
          </p>
        )}
      </div>
    </section>
  );
}
