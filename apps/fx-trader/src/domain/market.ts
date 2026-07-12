/** Deterministic-ish indicative pricing for the demo. Not a real market feed. */
const BASE_RATES: Record<string, number> = {
  EURUSD: 1.0842,
  GBPUSD: 1.2691,
  USDJPY: 157.32,
  AUDUSD: 0.6588,
  USDCHF: 0.8804,
  EURGBP: 0.8543,
  NZDUSD: 0.5992,
  USDCAD: 1.3719,
};

export const KNOWN_PAIRS = Object.keys(BASE_RATES);

export interface Quote {
  pair: string;
  bid: number;
  ask: number;
  mid: number;
  asOf: string;
}

function precision(pair: string): number {
  return pair.endsWith('JPY') ? 3 : 5;
}

export function indicativeQuote(pair: string): Quote {
  const base = BASE_RATES[pair];
  if (base === undefined) {
    throw new Error(`no market for ${pair} — known pairs: ${KNOWN_PAIRS.join(', ')}`);
  }
  const p = precision(pair);
  // Random walk around base ±8bps, ~1.2 pip spread.
  const drift = base * (Math.random() - 0.5) * 0.0016;
  const mid = base + drift;
  const half = base * 0.00006;
  return {
    pair,
    bid: round(mid - half, p),
    ask: round(mid + half, p),
    mid: round(mid, p),
    asOf: new Date().toISOString(),
  };
}

export function round(n: number, dp: number): number {
  const f = 10 ** dp;
  return Math.round(n * f) / f;
}

export function randomPair(): string {
  return KNOWN_PAIRS[Math.floor(Math.random() * KNOWN_PAIRS.length)]!;
}
