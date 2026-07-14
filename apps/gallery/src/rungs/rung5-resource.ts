// RUNG 5 · registerResource (subscribable, demand-driven)
// register: a channel-backed resource with a snapshot + a `start` producer.
// agent gets: a URI it can read once, or subscribe to for a live stream of updates.
// stop here if: the agent needs to MONITOR something over time, not just call once.
import type { PlatformClient } from '@platform/platform';
import { getState, pushActivity, update } from '../store.js';
import { createTicker } from './tickProducer.js';

export function registerRung5(client: PlatformClient): void {
  const ticker = createTicker(1000);

  client.registerResource<{ tick: number }>({
    uri: 'gallery://ticks',
    name: 'Gallery ticks',
    description: 'A counter that only advances while at least one client is subscribed.',
    channelId: 'gallery.ticks',
    // resources/read → the current value on demand (the bridge also caches the last publish).
    snapshot: () => ({ tick: getState().tick }),
    // Called on the 0→1 subscriber transition; the returned stop runs on the →0 transition.
    // The interval — and so all the work — exists only between those two events.
    start: (publish) => {
      pushActivity('resource', 'first subscriber — ticks started');
      update({ tickSubscribers: 1 });
      const stop = ticker.start((tick) => {
        update({ tick });
        publish({ tick });
      });
      return () => {
        stop();
        update({ tickSubscribers: 0 });
        pushActivity('resource', 'last subscriber left — ticks stopped');
      };
    },
  });
}
