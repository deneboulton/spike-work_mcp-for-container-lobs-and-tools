import { useEffect, useState } from 'react';
import { useAppState } from '../hooks.js';

function busTone(state: string): 'ok' | 'warn' | 'bad' {
  if (state === 'connected') return 'ok';
  if (state === 'reconnecting' || state === 'connecting') return 'warn';
  return 'bad';
}

export function StatusChips(): React.ReactElement {
  const { busState, transportName, registration, bridgeSessionId } = useAppState();
  const regTone = registration === 'registered' ? 'ok' : registration === 'pending' ? 'warn' : 'bad';

  return (
    <>
      <span className={`chip ${busTone(busState)}`}>
        <span className="dot" />
        bus {busState} · {transportName}
      </span>
      <span className={`chip ${regTone}`}>
        <span className="dot" />
        mcp {registration}
        {bridgeSessionId ? ` · ${bridgeSessionId.slice(0, 8)}` : ''}
      </span>
    </>
  );
}

export function Clock(): React.ReactElement {
  const [now, setNow] = useState(() => new Date());
  useEffect(() => {
    const t = setInterval(() => setNow(new Date()), 1000);
    return () => clearInterval(t);
  }, []);
  return <span className="clock">{now.toISOString().slice(11, 19)}Z</span>;
}
