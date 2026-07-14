/**
 * The demand-driven counter behind rung 5's `gallery://ticks` resource, factored out so
 * its start/stop lifecycle can be unit-tested without a platform client (see
 * test/tickProducer.test.ts). The whole point of the rung is that this producer does ZERO
 * work while nobody is subscribed: `start` spins the interval, the returned stop clears it,
 * and `producing()` reflects that so the UI (and a test) can observe demand-driven-ness.
 */
export interface Ticker {
  /** The current counter value (survives across start/stop cycles). */
  value(): number;
  /** True while the interval is running (i.e. someone is subscribed). */
  producing(): boolean;
  /**
   * Begin ticking: increments the counter every `intervalMs` and calls `onTick` with the
   * new value. Returns a stop function that halts the interval. Calling start twice without
   * stopping is a no-op on the second call (a single subscriber-group owns one interval).
   */
  start(onTick: (value: number) => void): () => void;
}

export function createTicker(intervalMs = 1000): Ticker {
  let value = 0;
  let timer: ReturnType<typeof setInterval> | undefined;
  return {
    value: () => value,
    producing: () => timer !== undefined,
    start(onTick) {
      if (timer !== undefined) return () => {};
      timer = setInterval(() => {
        value += 1;
        onTick(value);
      }, intervalMs);
      return () => {
        if (timer !== undefined) {
          clearInterval(timer);
          timer = undefined;
        }
      };
    },
  };
}
