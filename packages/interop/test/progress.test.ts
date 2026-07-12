import { describe, expect, it } from 'vitest';
import { ProgressReporter, type InvocationProgress } from '../src/index.js';

describe('ProgressReporter', () => {
  it('emits monotonically increasing progress and passes stage/total through', () => {
    const frames: InvocationProgress[] = [];
    const r = new ProgressReporter((f) => frames.push(f), { minIntervalMs: 0 });

    r.report('launching');
    r.report('raising', 3);

    expect(frames.map((f) => f.progress)).toEqual([1, 2]);
    expect(frames[0]).toMatchObject({ type: 'invocation.progress', message: 'launching' });
    expect(frames[1]).toMatchObject({ message: 'raising', total: 3 });
    // total omitted (not null) when not supplied — matches the wire schema.
    expect('total' in frames[0]!).toBe(false);
  });

  it('throttles frames within minIntervalMs — first always passes, extras are dropped not queued', () => {
    let now = 1_000;
    const frames: InvocationProgress[] = [];
    const r = new ProgressReporter((f) => frames.push(f), { minIntervalMs: 100, now: () => now });

    expect(r.report('first')).toBe(true); // opening frame always lands
    now = 1_050;
    expect(r.report('too soon')).toBe(false); // within 100ms of the last emitted → dropped
    now = 1_150;
    expect(r.report('ok now')).toBe(true);

    expect(frames.map((f) => f.message)).toEqual(['first', 'ok now']);
    // Progress counter only advances for EMITTED frames, so it stays a dense sequence.
    expect(frames.map((f) => f.progress)).toEqual([1, 2]);
  });

  it('bounds the total number of emitted frames', () => {
    const frames: InvocationProgress[] = [];
    const r = new ProgressReporter((f) => frames.push(f), { minIntervalMs: 0, maxUpdates: 2 });

    expect(r.report('1')).toBe(true);
    expect(r.report('2')).toBe(true);
    expect(r.report('3')).toBe(false); // over the bound
    expect(frames).toHaveLength(2);
  });

  it('swallows a throwing sink so advisory progress never fails the call it narrates', () => {
    const r = new ProgressReporter(() => {
      throw new Error('sink is broken');
    }, { minIntervalMs: 0 });

    expect(() => r.report('x')).not.toThrow();
    expect(r.report('y')).toBe(true); // and keeps working
  });
});
