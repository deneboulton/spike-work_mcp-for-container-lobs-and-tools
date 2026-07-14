import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createTicker } from '../src/rungs/tickProducer.js';

// The one piece of the gallery worth locking: rung 5's demand-driven producer must do NO
// work until started, advance while running, and STOP cleanly on the stop() call — the
// 0→1 / →0 lifecycle the whole rung is built to demonstrate.
describe('createTicker (rung 5 demand-driven producer)', () => {
  beforeEach(() => vi.useFakeTimers());
  afterEach(() => vi.useRealTimers());

  it('does not tick before start', () => {
    const ticker = createTicker(1000);
    expect(ticker.producing()).toBe(false);
    vi.advanceTimersByTime(5000);
    expect(ticker.value()).toBe(0);
  });

  it('advances the counter and notifies while producing', () => {
    const ticker = createTicker(1000);
    const seen: number[] = [];
    ticker.start((v) => seen.push(v));
    expect(ticker.producing()).toBe(true);
    vi.advanceTimersByTime(3000);
    expect(seen).toEqual([1, 2, 3]);
    expect(ticker.value()).toBe(3);
  });

  it('stops cleanly and does no further work after stop', () => {
    const ticker = createTicker(1000);
    const seen: number[] = [];
    const stop = ticker.start((v) => seen.push(v));
    vi.advanceTimersByTime(2000);
    stop();
    expect(ticker.producing()).toBe(false);
    vi.advanceTimersByTime(5000);
    expect(seen).toEqual([1, 2]); // no ticks after stop
    expect(ticker.value()).toBe(2);
  });

  it('start is a no-op while already producing (one interval per subscriber group)', () => {
    const ticker = createTicker(1000);
    const seen: number[] = [];
    ticker.start((v) => seen.push(v));
    ticker.start((v) => seen.push(v * 100)); // ignored — already producing
    vi.advanceTimersByTime(2000);
    expect(seen).toEqual([1, 2]);
  });
});
