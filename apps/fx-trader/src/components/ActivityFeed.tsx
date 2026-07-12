import { useAppState } from '../hooks.js';

export function ActivityFeed(): React.ReactElement {
  const { activity } = useAppState();

  return (
    <section className="activity" aria-label="Platform activity">
      <div className="panel-head">
        <h2>Platform Activity</h2>
        <span className="meta">intents · resources · tools · bus</span>
      </div>
      <div className="panel-body">
        {activity.length === 0 && <div style={{ color: 'var(--text-faint)' }}>— quiet —</div>}
        {activity.map((e) => (
          <div className="activity-entry" key={e.id}>
            <span className="ts">{e.ts.slice(11, 19)}Z</span>
            <span className={`kind kind-${e.kind}`}>{e.kind}</span>
            <span>{e.text}</span>
          </div>
        ))}
      </div>
    </section>
  );
}
