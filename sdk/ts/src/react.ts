import { useSyncExternalStore } from 'react';
import type { LiveReadable } from './live/store.js';
import type { ReadonlySignal } from './signals.js';

export function useLive<S>(handle: LiveReadable<S>): S {
  return useSyncExternalStore(handle.subscribe, handle.get, handle.get);
}

export function useSignal<T>(source: ReadonlySignal<T>): T {
  return useSyncExternalStore(source.subscribe, source.peek, source.peek);
}
