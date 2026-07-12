import { INVOCATION_PROGRESS_TYPE, type InvocationProgress } from './protocol/kernel.js';

export interface ProgressReporterOptions {
  /**
   * Minimum gap between two emitted updates. Updates arriving sooner are DROPPED
   * (not queued) — progress is advisory, so under a burst the client simply misses
   * the intermediate frames rather than falling behind on a growing backlog.
   */
  minIntervalMs?: number;
  /** Hard cap on emitted updates for one invocation; extras are silently dropped. */
  maxUpdates?: number;
  /** Injectable clock (tests). */
  now?: () => number;
}

/**
 * Turns discrete stage narration into a bounded, throttled, monotonic stream of
 * {@link InvocationProgress} frames handed to a sink. It exists so that progress can
 * never become load-bearing:
 *
 * - **monotonic**: MCP requires the `progress` value to strictly increase, so the
 *   reporter owns the counter — callers describe stages, not numbers;
 * - **throttled**: back-to-back updates within `minIntervalMs` are dropped;
 * - **bounded**: at most `maxUpdates` frames are ever emitted;
 * - **drop, don't queue**: the sink is called synchronously and its own failures are
 *   swallowed, so a slow/faulty upstream never stalls the invocation it narrates.
 *
 * The reporter is deliberately transport-agnostic: the router hands it a sink that
 * publishes onto the bus, tests hand it a sink that pushes into an array.
 */
export class ProgressReporter {
  private count = 0;
  private progress = 0;
  private lastAt = -Infinity;
  private readonly minIntervalMs: number;
  private readonly maxUpdates: number;
  private readonly now: () => number;

  constructor(
    private readonly sink: (progress: InvocationProgress) => void,
    options: ProgressReporterOptions = {},
  ) {
    this.minIntervalMs = options.minIntervalMs ?? 0;
    this.maxUpdates = options.maxUpdates ?? 50;
    this.now = options.now ?? Date.now;
  }

  /**
   * Report a stage. Returns true if the frame was emitted, false if it was dropped by
   * the throttle or the bound — callers never need the return value, but tests do.
   *
   * Note the throttle deliberately does NOT apply to the very first frame (`count`
   * is 0): the opening stage of a narration should always land, so a client that
   * asked for progress sees *something* promptly even if the whole call is brief.
   */
  report(message: string, total?: number): boolean {
    if (this.count >= this.maxUpdates) return false;
    const at = this.now();
    if (this.count > 0 && at - this.lastAt < this.minIntervalMs) return false;
    this.count += 1;
    this.progress += 1;
    this.lastAt = at;
    const frame: InvocationProgress = {
      type: INVOCATION_PROGRESS_TYPE,
      progress: this.progress,
      ...(total !== undefined ? { total } : {}),
      message,
    };
    try {
      this.sink(frame);
    } catch {
      // Advisory: a broken sink must never surface as an invocation failure.
    }
    return true;
  }
}
