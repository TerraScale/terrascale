import {
  DEFAULT_RECONNECT_DELAY_MS,
  MAX_RECONNECT_DELAY_MS,
  readEventStream,
  reconnectDelay,
  reconnects,
  resolveEventLimit,
  resolveIdle,
} from '../event-stream.js';
import type { OpenResponse, RequestPath, Transport } from '../http.js';
import type { SdkError } from '../result.js';
import { pause } from '../retry.js';
import type { SessionCore } from './core.js';
import type { LiveFrames, Outcome } from './frames.js';
import { DEFAULT_DEBOUNCE_MS, nonNegative } from './options.js';
import { nullRecord, type LiveQueryInput, type LiveRequest, type LiveResumeEntry } from './wire.js';

const RELEASE_CLEANUP_MS = 30_000;

interface Sent {
  readonly body: LiveRequest;
  readonly resumed: ReadonlySet<string>;
}

export class LiveConnection {
  readonly #transport: Transport;
  readonly #path: (...rest: readonly string[]) => RequestPath;
  readonly #core: SessionCore;
  readonly #frames: LiveFrames;
  #scheduled = false;
  #scheduleToken = 0;
  #timer: ReturnType<typeof setTimeout> | undefined;
  #cleanup: ReturnType<typeof setTimeout> | undefined;
  #controller: AbortController | null = null;
  #activeAt = 0;

  constructor(transport: Transport, path: (...rest: readonly string[]) => RequestPath, core: SessionCore, frames: LiveFrames) {
    this.#transport = transport;
    this.#path = path;
    this.#core = core;
    this.#frames = frames;
  }

  get activeAt(): number {
    return this.#activeAt;
  }

  schedule(): void {
    if (this.#core.closed || this.#scheduled) {
      return;
    }
    this.#scheduled = true;
    const token = ++this.#scheduleToken;
    queueMicrotask(() => {
      if (this.#core.closed || !this.#scheduled || token !== this.#scheduleToken) {
        return;
      }
      const delay = nonNegative(this.#core.options.debounceMs, DEFAULT_DEBOUNCE_MS);
      if (delay === 0) {
        this.#scheduled = false;
        this.connect();
        return;
      }
      if (this.#timer !== undefined) {
        clearTimeout(this.#timer);
      }
      this.#timer = setTimeout(() => {
        this.#timer = undefined;
        this.#scheduled = false;
        this.connect();
      }, delay);
    });
  }

  released(remaining: number, valid: boolean): void {
    if (remaining === 0) {
      this.#cancelCleanup();
      this.schedule();
    } else if (valid && this.#controller !== null) {
      this.#cancelCleanup();
      this.#cleanup = setTimeout(() => {
        this.#cleanup = undefined;
        if (this.#core.status === 'live') {
          this.connect();
        }
      }, RELEASE_CLEANUP_MS);
    }
  }

  close(): void {
    this.#cancelSchedule();
    this.#cancelCleanup();
    this.#controller?.abort();
    this.#controller = null;
  }

  connect(): void {
    this.#cancelSchedule();
    this.#controller?.abort();
    this.#controller = null;
    if (this.#core.closed || !this.#hasQueries()) {
      return;
    }
    const controller = new AbortController();
    this.#controller = controller;
    void this.#loop(controller.signal);
  }

  #cancelCleanup(): void {
    clearTimeout(this.#cleanup);
    this.#cleanup = undefined;
  }

  #cancelSchedule(): void {
    this.#scheduled = false;
    this.#scheduleToken++;
    if (this.#timer !== undefined) {
      clearTimeout(this.#timer);
      this.#timer = undefined;
    }
  }

  #hasQueries(): boolean {
    for (const entry of this.#core.entries.values()) {
      if (entry.invalid === null) {
        return true;
      }
    }
    return false;
  }

  #request(maxEventBytes: number): Sent | null {
    const queries = nullRecord<LiveQueryInput>();
    const resume = nullRecord<LiveResumeEntry>();
    const resumed = new Set<string>();
    let count = 0;
    for (const [name, entry] of this.#core.entries) {
      if (entry.invalid !== null) {
        continue;
      }
      queries[name] = entry.input;
      count++;
      const state = entry.resume ? entry.store.resumeEntry() : undefined;
      if (state !== undefined) {
        resume[name] = state;
        resumed.add(name);
      }
    }
    if (count === 0) {
      return null;
    }
    return { body: resumed.size === 0 ? { queries, maxEventBytes } : { queries, resume, maxEventBytes }, resumed };
  }

  async #loop(signal: AbortSignal): Promise<void> {
    const core = this.#core;
    const options = core.options;
    const maxAttempts = options.maxReconnectAttempts ?? Number.POSITIVE_INFINITY;
    const baseDelay = nonNegative(options.reconnectDelayMs, DEFAULT_RECONNECT_DELAY_MS);
    const maxDelay = nonNegative(options.maxReconnectDelayMs, MAX_RECONNECT_DELAY_MS);
    const limit = resolveEventLimit(options.maxEventBytes, 'LiveSessionOptions');
    if (typeof limit !== 'number') {
      core.broadcast('error', limit);
      return;
    }
    let attempts = 0;
    let resyncs = 0;
    let refreshed = false;
    let held: SdkError | null = null;
    while (!signal.aborted && !core.closed) {
      const sent = this.#request(limit);
      if (sent === null) {
        return;
      }
      this.#cancelCleanup();
      const headers = options.headers;
      const opened = await this.#transport.stream({
        method: 'POST',
        path: this.#path('live'),
        idempotent: true,
        json: sent.body,
        accept: 'text/event-stream',
        options: headers === undefined ? { signal, maxAttempts: 1 } : { signal, headers, maxAttempts: 1 },
      });
      if (signal.aborted) {
        if (opened.ok) {
          opened.data.release();
          await opened.data.response.body?.cancel().catch(() => undefined);
        }
        return;
      }
      if (!opened.ok) {
        if (attempts >= maxAttempts || !reconnects(opened.error)) {
          core.broadcast('error', opened.error);
          return;
        }
        core.broadcast('reconnecting', opened.error);
        await pause(reconnectDelay(attempts++, baseDelay, maxDelay, opened.error), signal);
        continue;
      }
      if (held === null) {
        attempts = 0;
      }
      this.#opened(sent.resumed, held);
      this.#activeAt = Date.now();
      core.framed = false;
      const outcome = await this.#consume(opened.data, signal, limit);
      core.streamId = null;
      if (signal.aborted || outcome === null) {
        return;
      }
      if (outcome.kind === 'ended' && outcome.oversized === true) {
        held = outcome.error;
        for (const entry of core.entries.values()) {
          entry.resume = false;
          entry.store.invalidate();
        }
      } else if (core.framed) {
        held = null;
        attempts = 0;
      }
      switch (outcome.kind) {
        case 'terminal':
          if (outcome.error.status !== 401 || (refreshed && !core.framed) || !(await this.#transport.refreshToken()) || signal.aborted) {
            core.broadcast(outcome.status, outcome.error);
            return;
          }
          refreshed = true;
          core.broadcast('reconnecting', outcome.error);
          await pause(reconnectDelay(0, baseDelay, maxDelay, null), signal);
          break;
        case 'resync':
          resyncs++;
          if (resyncs > 2) {
            await pause(reconnectDelay(resyncs - 3, baseDelay, maxDelay, null), signal);
          }
          break;
        case 'ended':
          resyncs = 0;
          if (attempts >= maxAttempts) {
            core.broadcast('error', outcome.error);
            return;
          }
          core.broadcast('reconnecting', outcome.error);
          await pause(outcome.shutdown ? (outcome.retryMs ?? baseDelay) : reconnectDelay(attempts++, baseDelay, maxDelay, null), signal);
          break;
      }
    }
  }

  async #consume(opened: OpenResponse, signal: AbortSignal, maxEventBytes: number): Promise<Outcome | null> {
    const events = readEventStream(opened, signal, resolveIdle(this.#core.options.idleTimeoutMs), 'live stream', maxEventBytes, () => {
      this.#activeAt = Date.now();
    });
    let retryMs: number | undefined;
    try {
      for (;;) {
        const step = await events.next();
        if (step.done) {
          const end = step.value;
          switch (end.kind) {
            case 'aborted':
              return null;
            case 'dropped':
              return { kind: 'ended', error: end.error, retryMs, shutdown: false };
            case 'oversized':
              return { kind: 'ended', error: end.error, retryMs, shutdown: false, oversized: true };
            case 'fatal':
              return { kind: 'terminal', status: 'error', error: end.error };
          }
        }
        const sse = step.value;
        retryMs = sse.retry ?? retryMs;
        const outcome = this.#frames.event(sse.event, sse.data, retryMs);
        if (outcome !== null) {
          return outcome;
        }
      }
    } finally {
      await events.return({ kind: 'aborted' });
    }
  }

  #opened(resumed: ReadonlySet<string>, held: SdkError | null): void {
    const core = this.#core;
    core.error = held;
    core.streamId = null;
    for (const [name, entry] of core.entries) {
      if (entry.invalid !== null) {
        continue;
      }
      entry.verify = true;
      entry.current = resumed.has(name);
      if (entry.current) {
        entry.failed = null;
      }
      if (resumed.has(name) && held === null) {
        entry.store.setStatus('live', null);
      } else if (!entry.store.hasSnapshot) {
        entry.store.setStatus(entry.store.status === 'connecting' ? 'connecting' : 'reconnecting', held);
      }
      entry.store.refresh();
    }
    if (resumed.size > 0 && held === null) {
      core.status = 'live';
    }
  }
}
