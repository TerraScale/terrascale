import type { SdkError } from '../result.js';
import type { QueryState } from './optimistic.js';
import type { LiveSessionOptions } from './options.js';
import type { LiveStatus, LiveStore } from './store.js';
import type { LiveQueryInput, LiveWatermark } from './wire.js';

export type AnyStore = LiveStore<unknown, string>;

export interface Entry {
  readonly store: AnyStore;
  readonly input: LiveQueryInput;
  readonly invalid: SdkError | null;
  resume: boolean;
  touched: boolean;
  current: boolean;
  position: LiveWatermark | null;
  failed: SdkError | null;
  verify: boolean;
  deltas: number;
  idle: ReturnType<typeof setTimeout> | undefined;
  idleDigest: string;
  idleVersion: number;
  idleAt: number;
}

export function createEntry(store: AnyStore, input: LiveQueryInput, invalid: SdkError | null): Entry {
  return { store, input, invalid, resume: false, touched: false, current: false, position: null, failed: null, verify: true, deltas: 0, idle: undefined, idleDigest: '', idleVersion: 0, idleAt: 0 };
}

export function healthy(entry: Entry): boolean {
  return entry.invalid === null && entry.current && entry.failed === null;
}

export class SessionCore {
  readonly entries = new Map<string, Entry>();
  readonly options: LiveSessionOptions;
  status: LiveStatus = 'connecting';
  error: SdkError | null = null;
  watermark: LiveWatermark | null = null;
  closed = false;
  framed = false;
  streamId: string | null = null;

  constructor(options: LiveSessionOptions) {
    this.options = options;
  }

  queries(): QueryState[] {
    const states: QueryState[] = [];
    for (const entry of this.entries.values()) {
      if (entry.invalid === null) {
        states.push({ store: entry.store, position: entry.position, healthy: healthy(entry), waiting: !entry.current && entry.failed === null });
      }
    }
    return states;
  }

  watches(collection: string): boolean {
    for (const entry of this.entries.values()) {
      if (entry.store.collection === collection) {
        return true;
      }
    }
    return false;
  }

  broadcast(status: LiveStatus, error: SdkError | null): void {
    if (this.closed) {
      return;
    }
    this.status = status;
    this.error = error;
    for (const entry of this.entries.values()) {
      if (entry.invalid === null) {
        entry.store.setStatus(status, error);
        entry.store.refresh();
      }
    }
  }

  refresh(collections: ReadonlySet<string>): void {
    for (const entry of this.entries.values()) {
      if (collections.has(entry.store.collection)) {
        entry.store.refresh();
      }
    }
  }
}
