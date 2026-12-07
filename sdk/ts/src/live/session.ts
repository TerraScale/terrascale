import type { CollectionHandle } from '../collection.js';
import { resolveFilter } from '../filter.js';
import {
  DEFAULT_RECONNECT_DELAY_MS,
  MAX_RECONNECT_DELAY_MS,
  readEventStream,
  reconnectDelay,
  reconnects,
  resolveIdle,
} from '../event-stream.js';
import type { OpenResponse, RequestPath, Transport } from '../http.js';
import { QueryBuilder, toAggregateRequest, toSortSpecs } from '../query.js';
import { createSdkError, type SdkError } from '../result.js';
import { pause } from '../retry.js';
import type { AnyCollectionDef, CollectionShape, ShapeOf, UntypedShape } from '../schema.js';
import type { SearchRequest } from '../types.js';
import { DEFAULT_SETTLE_TIMEOUT_MS, OptimisticLayer, type LiveMutations } from './optimistic.js';
import {
  DEFAULT_DEBOUNCE_MS,
  STALE_STREAM_MS,
  invalidInput,
  nonNegative,
  rejectExecution,
  targetName,
  wireError,
  withIncludes,
  withSelect,
  type LiveAggregateOptions,
  type LiveDocOptions,
  type LiveNameOptions,
  type LiveQueryArg,
  type LiveQueryConfigure,
  type LiveQueryOptions,
  type LiveSearchOptions,
  type LiveSessionOptions,
  type Target,
} from './options.js';
import { watchEnvironment } from './environment.js';
import { LiveStore, type LiveQueryHandle, type LiveQueryKind, type LiveStatus } from './store.js';
import {
  nullRecord,
  parseFrame,
  parseWireError,
  parseWireReason,
  verifyDigest,
  type LiveQueryInput,
  type LiveRequest,
  type LiveResumeEntry,
  type LiveWatermark,
  type LiveWireFrame,
} from './wire.js';

export type {
  LiveAggregateOptions,
  LiveDocOptions,
  LiveNameOptions,
  LiveQueryArg,
  LiveQueryConfigure,
  LiveQueryOptions,
  LiveSearchOptions,
  LiveSessionOptions,
} from './options.js';

type AnyStore = LiveStore<unknown, string>;

interface Entry {
  readonly store: AnyStore;
  readonly input: LiveQueryInput;
  readonly invalid: SdkError | null;
  resume: boolean;
  touched: boolean;
  fresh: boolean;
  verify: boolean;
  deltas: number;
  idle: ReturnType<typeof setTimeout> | undefined;
  idleDigest: string;
  idleVersion: number;
  idleAt: number;
}

const DIGEST_SAMPLE = 16;

const IDLE_DIGEST_MS = 1000;

const RELEASE_CLEANUP_MS = 30_000;

const NO_RESYNC: readonly string[] = Object.freeze([]);

interface Sent {
  readonly body: LiveRequest;
  readonly resumed: ReadonlySet<string>;
}

type Outcome =
  | { readonly kind: 'ended'; readonly error: SdkError; readonly retryMs: number | undefined; readonly shutdown: boolean; readonly oversized?: true }
  | { readonly kind: 'resync' }
  | { readonly kind: 'terminal'; readonly status: 'error' | 'closed'; readonly error: SdkError };

export class LiveSession {
  readonly #transport: Transport;
  readonly #path: (...rest: readonly string[]) => RequestPath;
  readonly #options: LiveSessionOptions;
  readonly #entries = new Map<string, Entry>();
  readonly #layer: OptimisticLayer;
  #counter = 0;
  #closed = false;
  #scheduled = false;
  #timer: ReturnType<typeof setTimeout> | undefined;
  #cleanup: ReturnType<typeof setTimeout> | undefined;
  #controller: AbortController | null = null;
  #verify: boolean;
  #status: LiveStatus = 'connecting';
  #error: SdkError | null = null;
  #watermark: LiveWatermark | null = null;
  #owner: AnyStore | null = null;
  #detach: (() => void) | undefined;
  #unwatch: (() => void) | undefined;
  #activeAt = 0;
  #framed = false;
  #held: SdkError | null = null;

  constructor(transport: Transport, path: (...rest: readonly string[]) => RequestPath, options: LiveSessionOptions = {}) {
    this.#transport = transport;
    this.#path = path;
    this.#options = options;
    this.#verify = options.verifyDigests !== false;
    this.#layer = new OptimisticLayer({
      transport,
      settleTimeoutMs: nonNegative(options.settleTimeoutMs, DEFAULT_SETTLE_TIMEOUT_MS),
      path: (...rest) => path(...rest),
      watches: (collection) => {
        for (const entry of this.#entries.values()) {
          if (entry.store.collection === collection) {
            return true;
          }
        }
        return false;
      },
      watermark: () => this.#watermark,
      refresh: (collections) => this.#refresh(collections),
    });
    const signal = options.signal;
    if (signal !== undefined) {
      if (signal.aborted) {
        this.#closed = true;
        this.#status = 'closed';
      } else {
        const onAbort = (): void => this.close();
        signal.addEventListener('abort', onAbort, { once: true });
        this.#detach = () => signal.removeEventListener('abort', onAbort);
      }
    }
    if (!this.#closed && options.autoResync !== false) {
      this.#unwatch = this.#watchEnvironment();
    }
  }

  get mutate(): LiveMutations {
    return this.#layer;
  }

  get status(): LiveStatus {
    return this.#status;
  }

  get error(): SdkError | null {
    return this.#error;
  }

  get watermark(): LiveWatermark | null {
    return this.#watermark;
  }

  get closed(): boolean {
    return this.#closed;
  }

  get isClosed(): boolean {
    return this.#closed;
  }

  get size(): number {
    return this.#entries.size;
  }

  query<TDef extends AnyCollectionDef, TIncluded extends object = {}>(
    collection: TDef,
    input?: LiveQueryArg<ShapeOf<TDef>, TIncluded>,
    options?: LiveNameOptions,
  ): LiveQueryHandle<ShapeOf<TDef>['data'] & TIncluded>;
  query<TShape extends CollectionShape, TIncluded extends object = {}>(
    collection: CollectionHandle<TShape>,
    input?: LiveQueryArg<TShape, TIncluded>,
    options?: LiveNameOptions,
  ): LiveQueryHandle<TShape['data'] & TIncluded>;
  query<TData extends object = Record<string, unknown>, TIncluded extends object = {}>(
    collection: string,
    input?: LiveQueryArg<UntypedShape<TData>, TIncluded>,
    options?: LiveNameOptions,
  ): LiveQueryHandle<TData & TIncluded>;
  query(collection: Target, input?: unknown, options?: LiveNameOptions): LiveQueryHandle<unknown> {
    const name = targetName(collection);
    if (typeof input === 'function') {
      return this.#add(options?.name, 'query', name, this.#fromBuilder(name, input as LiveQueryConfigure<CollectionShape, object>));
    }
    const config = (input ?? {}) as LiveQueryOptions;
    const sort = toSortSpecs(config.sort);
    return this.#add(options?.name ?? config.name, 'query', name, {
      collection: name,
      ...(config.where === undefined ? {} : { where: resolveFilter(config.where) }),
      ...(sort === undefined || sort.length === 0 ? {} : { sort }),
      ...withIncludes(config.include),
      ...withSelect(config.select),
      ...(config.limit === undefined ? {} : { limit: config.limit }),
      total: config.total === true,
    });
  }

  doc<TDef extends AnyCollectionDef>(
    collection: TDef,
    id: string,
    options?: LiveDocOptions<ShapeOf<TDef>['field']>,
  ): LiveQueryHandle<ShapeOf<TDef>['data']>;
  doc<TShape extends CollectionShape>(
    collection: CollectionHandle<TShape>,
    id: string,
    options?: LiveDocOptions<TShape['field']>,
  ): LiveQueryHandle<TShape['data']>;
  doc<TData extends object = Record<string, unknown>>(
    collection: string,
    id: string,
    options?: LiveDocOptions,
  ): LiveQueryHandle<TData>;
  doc(collection: Target, id: string, options?: LiveDocOptions): LiveQueryHandle<unknown> {
    const name = targetName(collection);
    const input: LiveQueryInput = { collection: name, id, ...withIncludes(options?.include), ...withSelect(options?.select) };
    return this.#add(options?.name, 'doc', name, id === '' ? invalidInput('A live document id must not be empty.') : input);
  }

  aggregate<TDef extends AnyCollectionDef, const TGroup extends string = never, const TAs extends string = never>(
    collection: TDef,
    input: LiveAggregateOptions<ShapeOf<TDef>['field'], TGroup, TAs>,
  ): LiveQueryHandle<never, TGroup | TAs>;
  aggregate<TShape extends CollectionShape, const TGroup extends string = never, const TAs extends string = never>(
    collection: CollectionHandle<TShape>,
    input: LiveAggregateOptions<TShape['field'], TGroup, TAs>,
  ): LiveQueryHandle<never, TGroup | TAs>;
  aggregate<const TGroup extends string = never, const TAs extends string = never>(
    collection: string,
    input: LiveAggregateOptions<string, TGroup, TAs>,
  ): LiveQueryHandle<never, TGroup | TAs>;
  aggregate(collection: Target, input: LiveAggregateOptions): LiveQueryHandle<unknown> {
    const name = targetName(collection);
    return this.#add(input.name, 'aggregate', name, { collection: name, aggregate: toAggregateRequest(input) });
  }

  search<TDef extends AnyCollectionDef>(
    collection: TDef,
    query: string,
    options?: LiveSearchOptions<ShapeOf<TDef>['field'], ShapeOf<TDef>['relation']>,
  ): LiveQueryHandle<ShapeOf<TDef>['data']>;
  search<TShape extends CollectionShape>(
    collection: CollectionHandle<TShape>,
    query: string,
    options?: LiveSearchOptions<TShape['field'], TShape['relation']>,
  ): LiveQueryHandle<TShape['data']>;
  search<TData extends object = Record<string, unknown>>(
    collection: string,
    query: string,
    options?: LiveSearchOptions,
  ): LiveQueryHandle<TData>;
  search(collection: Target, query: string, options?: LiveSearchOptions): LiveQueryHandle<unknown> {
    const name = targetName(collection);
    const search: SearchRequest = {
      query,
      ...(options?.limit === undefined ? {} : { limit: options.limit }),
      ...(options?.where === undefined ? {} : { where: resolveFilter(options.where) }),
      ...withIncludes(options?.include),
      ...withSelect(options?.select),
    };
    return this.#add(options?.name, 'search', name, { collection: name, search });
  }

  own<T, K extends string>(handle: LiveQueryHandle<T, K>): LiveQueryHandle<T, K> {
    const entry = this.#entries.get(handle.name);
    if (entry !== undefined && (entry.store as object) === handle) {
      this.#owner = entry.store;
    }
    return handle;
  }

  reconnect(): void {
    if (!this.#closed) {
      this.#connect();
    }
  }

  resync(): void {
    if (!this.#closed && this.#entries.size > 0) {
      this.#connect();
    }
  }

  close(): void {
    if (this.#closed) {
      return;
    }
    this.#closed = true;
    this.#status = 'closed';
    this.#cancelSchedule();
    this.#cancelCleanup();
    this.#controller?.abort();
    this.#controller = null;
    const entries = [...this.#entries.values()];
    this.#entries.clear();
    for (const entry of entries) {
      clearTimeout(entry.idle);
      entry.store.markClosed(null);
    }
    this.#layer.close(createSdkError('aborted', 'aborted', 'The live session was closed before the write was confirmed.'));
    const detach = this.#detach;
    this.#detach = undefined;
    detach?.();
    const unwatch = this.#unwatch;
    this.#unwatch = undefined;
    unwatch?.();
  }

  #watchEnvironment(): (() => void) | undefined {
    return watchEnvironment(
      () => this.resync(),
      () => {
        const status = this.#status;
        if (status === 'reconnecting' || status === 'error' || (status === 'live' && Date.now() - this.#activeAt > STALE_STREAM_MS)) {
          this.resync();
        }
      },
    );
  }

  #fromBuilder(collection: string, configure: LiveQueryConfigure<CollectionShape, object>): LiveQueryInput | SdkError {
    const built: unknown = configure(new QueryBuilder<CollectionShape>(rejectExecution));
    if (!(built instanceof QueryBuilder)) {
      return invalidInput('A live query builder callback must return the query builder.');
    }
    const request = built.toRequest();
    if ((request.offset !== undefined && request.offset > 0) || request.cursor !== undefined) {
      return invalidInput('Live queries do not support offset or cursor paging; use limit instead.');
    }
    return {
      collection,
      ...(request.where === undefined ? {} : { where: request.where }),
      ...(request.sort === undefined ? {} : { sort: request.sort }),
      ...(request.include === undefined ? {} : { include: request.include }),
      ...(request.select === undefined ? {} : { select: request.select }),
      ...(request.limit === undefined ? {} : { limit: request.limit }),
      total: request.includeTotal === true,
    };
  }

  #add(requested: string | undefined, kind: LiveQueryKind, collection: string, input: LiveQueryInput | SdkError): LiveQueryHandle<unknown> {
    const name = requested !== undefined && requested !== '' ? requested : `q${++this.#counter}`;
    this.#entries.get(name)?.store.close();
    const store: AnyStore = new LiveStore<unknown, string>(this, name, collection, kind, this.#layer, (closing) => this.#release(closing));
    const invalid = 'collection' in input ? null : input;
    if (this.#closed) {
      store.markClosed(null);
      return store;
    }
    const query = invalid === null ? (input as LiveQueryInput) : { collection };
    this.#entries.set(name, { store, input: query, invalid, resume: false, touched: false, fresh: false, verify: true, deltas: 0, idle: undefined, idleDigest: '', idleVersion: 0, idleAt: 0 });
    if (invalid !== null) {
      store.setStatus('error', invalid);
      store.refresh();
      return store;
    }
    this.#schedule();
    return store;
  }

  #release(store: AnyStore): void {
    if (this.#owner === store) {
      this.close();
      return;
    }
    const entry = this.#entries.get(store.name);
    if (entry?.store === store) {
      clearTimeout(entry.idle);
      this.#entries.delete(store.name);
      if (this.#entries.size === 0) {
        this.#cancelCleanup();
        this.#schedule();
      } else if (entry.invalid === null && this.#controller !== null) {
        this.#cancelCleanup();
        this.#cleanup = setTimeout(() => {
          this.#cleanup = undefined;
          if (this.#status === 'live') {
            this.#connect();
          }
        }, RELEASE_CLEANUP_MS);
      }
      this.#layer.release(store.collection);
    }
    store.markClosed(null);
  }

  #schedule(): void {
    if (this.#closed || this.#scheduled) {
      return;
    }
    this.#scheduled = true;
    queueMicrotask(() => {
      if (this.#closed || !this.#scheduled) {
        return;
      }
      const delay = nonNegative(this.#options.debounceMs, DEFAULT_DEBOUNCE_MS);
      if (delay === 0) {
        this.#scheduled = false;
        this.#connect();
        return;
      }
      this.#timer = setTimeout(() => {
        this.#timer = undefined;
        this.#scheduled = false;
        this.#connect();
      }, delay);
    });
  }

  #cancelCleanup(): void {
    clearTimeout(this.#cleanup);
    this.#cleanup = undefined;
  }

  #cancelSchedule(): void {
    this.#scheduled = false;
    if (this.#timer !== undefined) {
      clearTimeout(this.#timer);
      this.#timer = undefined;
    }
  }

  #connect(): void {
    this.#cancelSchedule();
    this.#controller?.abort();
    this.#controller = null;
    if (this.#closed || this.#request() === null) {
      return;
    }
    const controller = new AbortController();
    this.#controller = controller;
    void this.#loop(controller.signal);
  }

  #request(): Sent | null {
    const queries = nullRecord<LiveQueryInput>();
    const resume = nullRecord<LiveResumeEntry>();
    const resumed = new Set<string>();
    let count = 0;
    for (const [name, entry] of this.#entries) {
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
    return { body: resumed.size === 0 ? { queries } : { queries, resume }, resumed };
  }

  async #loop(signal: AbortSignal): Promise<void> {
    const options = this.#options;
    const maxAttempts = options.maxReconnectAttempts ?? Number.POSITIVE_INFINITY;
    const baseDelay = nonNegative(options.reconnectDelayMs, DEFAULT_RECONNECT_DELAY_MS);
    const maxDelay = nonNegative(options.maxReconnectDelayMs, MAX_RECONNECT_DELAY_MS);
    let attempts = 0;
    let resyncs = 0;
    let refreshed = false;
    while (!signal.aborted && !this.#closed) {
      const sent = this.#request();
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
          this.#broadcast('error', opened.error);
          return;
        }
        this.#broadcast('reconnecting', opened.error);
        await pause(reconnectDelay(attempts++, baseDelay, maxDelay, opened.error), signal);
        continue;
      }
      if (this.#held === null) {
        attempts = 0;
      }
      this.#opened(sent.resumed, this.#held);
      this.#activeAt = Date.now();
      this.#framed = false;
      const outcome = await this.#consume(opened.data, signal);
      if (signal.aborted || outcome === null) {
        return;
      }
      if (outcome.kind === 'ended' && outcome.oversized === true) {
        this.#held = outcome.error;
        for (const entry of this.#entries.values()) {
          entry.resume = false;
          entry.store.invalidate();
        }
      } else if (this.#framed) {
        this.#held = null;
        attempts = 0;
      }
      switch (outcome.kind) {
        case 'terminal':
          if (outcome.error.status !== 401 || (refreshed && !this.#framed) || !(await this.#transport.refreshToken()) || signal.aborted) {
            this.#broadcast(outcome.status, outcome.error);
            return;
          }
          refreshed = true;
          this.#broadcast('reconnecting', outcome.error);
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
            this.#broadcast('error', outcome.error);
            return;
          }
          this.#broadcast('reconnecting', outcome.error);
          await pause(outcome.shutdown ? (outcome.retryMs ?? baseDelay) : reconnectDelay(attempts++, baseDelay, maxDelay, null), signal);
          break;
      }
    }
  }

  async #consume(opened: OpenResponse, signal: AbortSignal): Promise<Outcome | null> {
    const events = readEventStream(opened, signal, resolveIdle(this.#options.idleTimeoutMs), 'live stream', this.#options.maxEventBytes, () => {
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
        const outcome = this.#event(sse.event, sse.data, retryMs);
        if (outcome !== null) {
          return outcome;
        }
      }
    } finally {
      await events.return({ kind: 'aborted' });
    }
  }

  #opened(resumed: ReadonlySet<string>, held: SdkError | null): void {
    this.#error = held;
    for (const [name, entry] of this.#entries) {
      if (entry.invalid !== null) {
        continue;
      }
      entry.verify = true;
      entry.fresh = false;
      if (resumed.has(name) && held === null) {
        entry.store.setStatus('live', null);
      } else if (!entry.store.hasSnapshot) {
        entry.store.setStatus(entry.store.status === 'connecting' ? 'connecting' : 'reconnecting', held);
      }
      entry.store.refresh();
    }
    if (resumed.size > 0 && held === null) {
      this.#status = 'live';
    }
  }

  #broadcast(status: LiveStatus, error: SdkError | null): void {
    if (this.#closed) {
      return;
    }
    this.#status = status;
    this.#error = error;
    for (const entry of this.#entries.values()) {
      if (entry.invalid === null) {
        entry.store.setStatus(status, error);
        entry.store.refresh();
      }
    }
  }

  #refresh(collections: ReadonlySet<string>): void {
    for (const entry of this.#entries.values()) {
      if (collections.has(entry.store.collection)) {
        entry.store.refresh();
      }
    }
  }

  #event(event: string, data: string, retryMs: number | undefined): Outcome | null {
    switch (event) {
      case 'live': {
        const frame = parseFrame(data);
        const resync = frame === null ? [...this.#entries.keys()] : this.#apply(frame);
        if (resync.length === 0) {
          return null;
        }
        for (const name of resync) {
          const entry = this.#entries.get(name);
          if (entry !== undefined) {
            entry.resume = false;
            entry.store.invalidate();
          }
        }
        return { kind: 'resync' };
      }
      case 'error': {
        const error = parseWireError(data);
        const entry = error.q === undefined ? undefined : this.#entries.get(error.q);
        if (entry !== undefined) {
          entry.store.setStatus('error', wireError(error));
          entry.store.refresh();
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

  #apply(frame: LiveWireFrame): readonly string[] {
    this.#framed = true;
    this.#watermark = frame.w;
    this.#status = 'live';
    let resync: string[] | null = null;
    let touched = 0;
    const queries = frame.q;
    for (const name in queries) {
      if (!Object.hasOwn(queries, name)) {
        continue;
      }
      const entry = this.#entries.get(name);
      if (entry === undefined || entry.invalid !== null) {
        continue;
      }
      const delta: unknown = queries[name];
      if (entry.store.applyDelta(delta, frame.w) === 'resync') {
        (resync ??= []).push(name);
        continue;
      }
      entry.resume = true;
      entry.touched = true;
      entry.fresh = true;
      touched++;
      entry.store.setStatus('live', null);
      this.#check(name, entry, delta);
    }
    if (this.#held !== null && [...this.#entries.values()].every((entry) => entry.fresh || entry.invalid !== null)) {
      this.#held = null;
    }
    this.#error = this.#held;
    const settled = this.#layer.observe(frame.w);
    if (touched > 0 || settled.size > 0) {
      for (const entry of this.#entries.values()) {
        if (entry.touched || settled.has(entry.store.collection)) {
          entry.touched = false;
          entry.store.refresh();
        }
      }
    }
    return resync ?? NO_RESYNC;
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
      entry.idle ??= setTimeout(() => this.#idle(name, entry), IDLE_DIGEST_MS);
      return;
    }
    entry.idleDigest = '';
    entry.verify = false;
    this.#verifyDigest(name, entry, expected, reset);
  }

  #idle(name: string, entry: Entry): void {
    entry.idle = undefined;
    const expected = entry.idleDigest;
    if (expected === '' || this.#closed || this.#entries.get(name) !== entry) {
      return;
    }
    const wait = entry.idleAt + IDLE_DIGEST_MS - Date.now();
    if (wait > 0) {
      entry.idle = setTimeout(() => this.#idle(name, entry), wait);
      return;
    }
    entry.idleDigest = '';
    if (this.#verify && entry.store.version === entry.idleVersion) {
      this.#verifyDigest(name, entry, expected, false);
    }
  }

  #verifyDigest(name: string, entry: Entry, expected: string, reset: boolean): void {
    const store = entry.store;
    const version = store.version;
    const state = store.digestState();
    void verifyDigest(state.total, state.order, state.hashes, expected).then((verdict) => {
      if (verdict === null) {
        this.#verify = false;
        return;
      }
      if (verdict || this.#closed || store.version !== version || this.#entries.get(name) !== entry) {
        return;
      }
      if (reset) {
        this.#verify = false;
        return;
      }
      entry.resume = false;
      store.invalidate();
      this.#connect();
    });
  }
}
