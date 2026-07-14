import { useSyncExternalStore } from 'react';
import { getState, subscribe, type GalleryState } from './store.js';
import { RUNGS, type RungMeta } from './rungs/index.js';
import { approveConfirmation, denyConfirmation, askAgentAction } from './boot.js';

function useGalleryState(): GalleryState {
  return useSyncExternalStore(subscribe, getState);
}

function tone(busState: string, registration: string): { bus: string; reg: string } {
  return {
    bus: busState === 'connected' ? 'ok' : busState === 'closed' ? 'bad' : 'warn',
    reg: registration === 'registered' ? 'ok' : registration === 'pending' ? 'warn' : 'bad',
  };
}

export function App(): React.ReactElement {
  const s = useGalleryState();
  const tones = tone(s.busState, s.registration);

  return (
    <div className="app">
      <header className="masthead">
        <h1>
          CAPABILITY GALLERY <span className="accent">▮</span>
        </h1>
        <span className="tagline">one registration method per rung — climb only when you need the next thing</span>
        <span className="spacer" />
        <span className={`chip ${tones.bus}`}>
          <span className="dot" /> bus {s.busState} · {s.transportName}
        </span>
        <span className={`chip ${tones.reg}`}>
          <span className="dot" /> mcp {s.registration}
        </span>
      </header>

      {s.banner && (
        <div className={`banner banner-${s.banner.tone}`}>
          <span className="banner-label">status banner</span> {s.banner.text}
        </div>
      )}

      <main>
        <section className="rungs">
          <div className="panel-head">
            <h2>The Ladder</h2>
            <span className="meta">rung · method · surface — the file is the runnable example</span>
          </div>
          <div className="ladder">
            {RUNGS.map((r) => (
              <div className="rung" key={r.n}>
                <div className="rung-n">{r.n}</div>
                <div className="rung-body">
                  <div className="rung-top">
                    <span className="rung-method">{r.method}</span>
                    <span className="rung-surface">{r.surface}</span>
                  </div>
                  <div className="rung-desc">{r.description}</div>
                  <div className="rung-file">apps/gallery/src/{r.file}</div>
                  <RungWidget rung={r} state={s} />
                </div>
              </div>
            ))}
          </div>
        </section>

        <section className="activity" aria-label="Gallery activity">
          <div className="panel-head">
            <h2>Activity</h2>
            <span className="meta">intents · resources · tools · bus</span>
          </div>
          <div className="panel-body">
            {s.activity.length === 0 && <div className="quiet">— quiet —</div>}
            {s.activity.map((e) => (
              <div className="activity-entry" key={e.id}>
                <span className="ts">{e.ts.slice(11, 19)}Z</span>
                <span className={`kind kind-${e.kind}`}>{e.kind}</span>
                <span>{e.text}</span>
              </div>
            ))}
          </div>
        </section>
      </main>
    </div>
  );
}

/** The live interaction element a rung needs, if any — rendered inline in its row. */
function RungWidget({ rung, state }: { rung: RungMeta; state: GalleryState }): React.ReactElement | null {
  switch (rung.widget) {
    case 'banner':
      return (
        <div className="widget">
          {state.banner ? (
            <span className="live">● banner showing: "{state.banner.text}"</span>
          ) : (
            <span className="idle">call set-status-banner to change the strip above</span>
          )}
        </div>
      );
    case 'ticks':
      return (
        <div className="widget">
          <span className={state.tickSubscribers > 0 ? 'live' : 'idle'}>
            {state.tickSubscribers > 0 ? '● streaming' : '○ idle'}
          </span>
          <span className="tick-value">tick {state.tick}</span>
          <span className="idle">{state.tickSubscribers} subscriber(s)</span>
        </div>
      );
    case 'confirm':
      return (
        <div className="widget">
          {state.pending ? (
            <>
              <span className="live">● awaiting: {state.pending.action}</span>
              <button className="btn ok" onClick={approveConfirmation}>Approve ▸</button>
              <button className="btn bad" onClick={denyConfirmation}>Deny</button>
            </>
          ) : (
            <span className="idle">call confirm-action to raise an approval here</span>
          )}
        </div>
      );
    case 'sampling':
      return (
        <div className="widget widget-col">
          <button className="btn accent" onClick={askAgentAction} disabled={state.sampling.pending}>
            {state.sampling.pending ? 'asking…' : 'Ask the agent ▸'}
          </button>
          {state.sampling.text && <div className="sampling-out">{state.sampling.text}</div>}
          {state.sampling.error && <div className="sampling-err">{state.sampling.error}</div>}
        </div>
      );
    default:
      return null;
  }
}
