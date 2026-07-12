import { useCallback, useState } from 'react';

export interface FeedEntry {
  at: number;
  kind: string;
  text: string;
}

const MAX_ENTRIES = 200;

/** Bounded newest-first activity feed for the diagnostic UIs. */
export function useActivity(): [FeedEntry[], (entry: FeedEntry) => void] {
  const [entries, setEntries] = useState<FeedEntry[]>([]);
  const push = useCallback((entry: FeedEntry) => {
    setEntries((prev) => [entry, ...prev].slice(0, MAX_ENTRIES));
  }, []);
  return [entries, push];
}

export function formatTs(at: number): string {
  return new Date(at).toLocaleTimeString('en-GB', { hour12: false });
}
