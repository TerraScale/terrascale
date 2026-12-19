import { createSdkError, type SdkError } from '../result.js';
import { healthy, type Entry, type SessionCore } from './core.js';
import type { OptimisticLayer } from './optimistic.js';
import { wireError } from './options.js';
import { cutPosition, parseFrame, parseWireError, parseWireReason, verifyDigest, type LiveWireFrame } from './wire.js';

export type Outcome =
  | { readonly kind: 'ended'; readonly error: SdkError; readonly retryMs: number | undefined; readonly shutdown: boolean; readonly oversized?: true }
  | { readonly kind: 'resync' }
  | { readonly kind: 'terminal'; readonly status: 'error' | 'closed'; readonly error: SdkError };

const DIGEST_SAMPLE = 16;

const IDLE_DIGEST_MS = 1000;

const NO_RESYNC: readonly string[] = Object.freeze([]);

export class LiveFrames {
  readonly #core: SessionCore;
  readonly #layer: OptimisticLayer;
  readonly #reconnect: () => void;
  #verify: boolean;

  constructor(core: SessionCore, layer: OptimisticLayer, reconnect: () => void) {
    this.#core = core;
    this.#layer = layer;
    this.#reconnect = reconnect;
    this.#verify = core.options.verifyDigests !== false;
  }

  event(event: string, data: string, retryMs: number | undefined): Outcome | null {
    switch (event) {
      case 'live': {
        const entries = this.#core.entries;
        const frame = parseFrame(data);
        const resync = frame === null ? [...entries.keys()] : this.#apply(frame);
        if (resync.length === 0) {
          return null;
        }
        for (const name of resync) {
          const entry = entries.get(name);
          if (entry !== undefined) {
            entry.resume = false;
            entry.store.invalidate();
          }
        }
        return { kind: 'resync' };
      }
      case 'error': {
        const error = parseWireError(data);
        const entry = error.q === undefined ? undefined : this.#core.entries.get(error.q);
        if (entry !== undefined) {
          this.#fail(entry, wireError(error));
          return null;
        }
        if (error.q !== undefined) {
          return null;
        }
        return error.retryable
          ? { kind: 'ended', error: wireError(error), retryMs, shutdown: false }
          : { kind: 'terminal', status: 'error', error: wireError(error) };
      }
      case 'revoked': {
        const { reason } = parseWireReason(data, 'revoked');
        const error = createSdkError('http', reason, `The live stream was revoked (${reason}).`, 401);
        return { kind: 'terminal', status: 'error', error };
      }
      case 'closed': {
        const { reason } = parseWireReason(data, 'closed');
        const error = createSdkError('http', reason, `The live stream was closed (${reason}).`, 404);
        return { kind: 'terminal', status: 'closed', error };
      }
      case 'shutdown': {
        const { reason } = parseWireReason(data, 'shutdown');
        const error = createSdkError('network', 'server_shutting_down', `The server is shutting down (${reason}).`);
        return { kind: 'ended', error, retryMs: retryMs ?? 5000, shutdown: true };
      }
      default:
        return null;
    }
  }

  #fail(entry: Entry, error: SdkError): void {
    entry.failed = error;
    entry.store.setStatus('error', error);
    entry.touched = true;
    this.#settle();
  }

  #apply(frame: LiveWireFrame): readonly string[] {
    const core = this.#core;
    core.framed = true;
    core.watermark = frame.w;
    core.status = 'live';
    core.error = null;
    if (frame.sid !== undefined) {
      core.streamId = frame.sid;
    }
    let resync: string[] | null = null;
    const queries = frame.q;
    for (const name in queries) {
      if (!Object.hasOwn(queries, name)) {
        continue;
      }
      const entry = core.entries.get(name);
      if (entry === undefined || entry.invalid !== null) {
        continue;
      }
      const delta: unknown = queries[name];
      const position = cutPosition(frame, name);
      if (entry.store.applyDelta(delta, position) === 'resync') {
        entry.current = false;
        (resync ??= []).push(name);
        continue;
      }
      entry.resume = true;
      entry.touched = true;
      entry.current = true;
      entry.failed = null;
      entry.position = position;
      entry.store.setStatus('live', null);
      this.#check(name, entry, delta);
    }
    for (const [name, entry] of core.entries) {
      if (!entry.touched && healthy(entry)) {
        entry.position = cutPosition(frame, name);
      }
    }
    this.#settle();
    return resync ?? NO_RESYNC;
  }

  #settle(): void {
    if (this.#layer.size > 0) {
      this.#layer.observe(this.#core.queries());
    }
    for (const entry of this.#core.entries.values()) {
      if (entry.touched) {
        entry.touched = false;
        entry.store.refresh();
      }
    }
  }

  #check(name: string, entry: Entry, delta: unknown): void {
    if (!this.#verify || entry.store.kind === 'aggregate' || typeof delta !== 'object' || delta === null) {
      return;
    }
    const record = delta as Readonly<Record<string, unknown>>;
    const expected = record['d'];
    if (typeof expected !== 'string' || expected === '') {
      return;
    }
    const reset = record['reset'] === true;
    const sampled = ++entry.deltas % DIGEST_SAMPLE === 0;
    if (!reset && !entry.verify && !sampled) {
      entry.idleDigest = expected;
      entry.idleVersion = entry.store.version;
      entry.idleAt = Date.now();
      if (entry.idle === undefined) {
        entry.idle = setTimeout(() => this.#idle(name, entry), IDLE_DIGEST_MS);
        (entry.idle as { unref?: () => void }).unref?.();
      }
      return;
    }
    entry.idleDigest = '';
    entry.verify = false;
    this.#verifyDigest(name, entry, expected, reset);
  }

  #idle(name: string, entry: Entry): void {
    entry.idle = undefined;
    const expected = entry.idleDigest;
    if (expected === '' || this.#core.closed || this.#core.entries.get(name) !== entry) {
      return;
    }
    const wait = entry.idleAt + IDLE_DIGEST_MS - Date.now();
    if (wait > 0) {
      entry.idle = setTimeout(() => this.#idle(name, entry), wait);
      (entry.idle as { unref?: () => void }).unref?.();
      return;
    }
    entry.idleDigest = '';
    if (this.#verify && entry.store.version === entry.idleVersion) {
      this.#verifyDigest(name, entry, expected, false);
    }
  }

  #verifyDigest(name: string, entry: Entry, expected: string, reset: boolean): void {
    const store = entry.store;
    const resetEpoch = store.resetEpoch;
    const state = store.digestState();
    void verifyDigest(state.total, state.order, state.hashes, expected).then((verdict) => {
      if (verdict === null) {
        this.#verify = false;
        return;
      }
      if (verdict || this.#core.closed || store.resetEpoch !== resetEpoch || this.#core.entries.get(name) !== entry) {
        return;
      }
      if (reset) {
        this.#verify = false;
        return;
      }
      if (!store.hasSnapshot) {
        return;
      }
      entry.resume = false;
      store.invalidate();
      this.#reconnect();
    });
  }
}
