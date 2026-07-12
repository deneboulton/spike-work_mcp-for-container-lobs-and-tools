import { useSyncExternalStore } from 'react';
import { getState, subscribe, type AppState } from './domain/store.js';

export function useAppState(): AppState {
  return useSyncExternalStore(subscribe, getState);
}
