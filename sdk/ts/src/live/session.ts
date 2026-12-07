import type { CollectionHandle } from '../collection.js';
import { resolveFilter } from '../filter.js';
import type { RequestOptions, RequestPath, Transport } from '../http.js';
import { QueryBuilder, toAggregateRequest, toSortSpecs } from '../query.js';
import { DEFAULT_IDLE_TIMEOUT_MS } from '../realtime.js';
import { createSdkError, isRetryable, type SdkError } from '../result.js';
import type { AnyCollectionDef, CollectionShape, ShapeOf, UntypedShape } from '../schema.js';
import type { SearchRequest } from '../types.js';
import { DEFAULT_SETTLE_TIMEOUT_MS, OptimisticLayer, type LiveMutations } from './optimistic.js';
import {
  DEFAULT_DEBOUNCE_MS,
  MAX_BACKOFF_MS,
  STALE_STREAM_MS,
  invalidInput,
  nonNegative,
  rejectExecution,
  sleep,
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
import { LiveStore, type LiveQueryHandle, type LiveQueryKind, type LiveStatus } from './store.js';
import { consumeLiveStream, type StreamOutcome } from './stream.js';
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
}

const NO_RESYNC: readonly string[] = Object.freeze([]);

interface Sent {
  readonly body: LiveRequest;
  readonly resumed: ReadonlySet<string>;
}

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
  #controller: AbortController | null = null;
  #verify: boolean;
  #status: LiveStatus = 'connecting';
  #error: SdkError | null = null;
  #watermark: LiveWatermark | null = null;
  #owner: AnyStore | null = null;
  #detach: (() => void) | undefined;
  #unwatch: (() => void) | undefined;
  #activeAt = 0;
  #frames = 0;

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
    this.#controller?.abort();
    this.#controller = null;
    const entries = [...this.#entries.values()];
    this.#entries.clear();
    for (const entry of entries) {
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
    const win = typeof window === 'undefined' ? undefined : window;
    const doc = typeof document === 'undefined' ? undefined : document;
    const onWindow = win !== undefined && typeof win.addEventListener === 'function';
    const onDocument = doc !== undefined && typeof doc.addEventListener === 'function';
    if (!onWindow && !onDocument) {
      return undefined;
    }
    const onOnline = (): void => this.resync();
    const onVisible = (): void => {
      if (doc?.visibilityState !== 'visible') {
        return;
      }
      const status = this.#status;
      if (status === 'reconnecting' || status === 'error' || (status === 'live' && Date.now() - this.#activeAt > STALE_STREAM_MS)) {
        this.resync();
      }
    };
    if (onWindow) {
      win.addEventListener('online', onOnline);
    }
    if (onDocument) {
      doc.addEventListener('visibilitychange', onVisible);
    }
    return () => {
      if (onWindow) {
        win.removeEventListener('online', onOnline);
      }
      if (onDocument) {
        doc.removeEventListener('visibilitychange', onVisible);
      }
    };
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
    this.#entries.set(name, { store, input: invalid === null ? (input as LiveQueryInput) : { collection }, invalid, resume: false, touched: false });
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
    if (this.#entries.get(store.name)?.store === store) {
      this.#entries.delete(store.name);
      this.#schedule();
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
    const maxAttempts = this.#options.maxReconnectAttempts ?? Number.POSITIVE_INFINITY;
    let baseDelay = nonNegative(this.#options.reconnectDelayMs, 1000);
    let attempts = 0;
    let resyncs = 0;
    let reauthed = false;
    while (!signal.aborted && !this.#closed) {
      const sent = this.#request();
      if (sent === null) {
        return;
      }
      const headers = this.#options.headers;
      const options: RequestOptions = headers === undefined ? { signal, maxAttempts: 1 } : { signal, headers, maxAttempts: 1 };
      const opened = await this.#transport.stream({
        method: 'POST',
        path: this.#path('live'),
        idempotent: true,
        json: sent.body,
        accept: 'text/event-stream',
        options,
      });
      if (signal.aborted) {
        if (opened.ok) {
          opened.data.release();
          await opened.data.response.body?.cancel().catch(() => undefined);
        }
        return;
      }
      if (!opened.ok) {
        if (!isRetryable(opened.error) || attempts >= maxAttempts) {
          this.#broadcast('error', opened.error);
          return;
        }
        this.#broadcast('reconnecting', opened.error);
        await sleep(this.#backoff(opened.error, attempts++, baseDelay), signal);
        continue;
      }
      this.#opened(sent.resumed);
      const frames = this.#frames;
      const idleMs = this.#options.idleTimeoutMs === undefined ? DEFAULT_IDLE_TIMEOUT_MS : this.#options.idleTimeoutMs;
      this.#activeAt = Date.now();
      const outcome = await consumeLiveStream(
        opened.data,
        signal,
        idleMs,
        (event, data, delivered, retryMs) => this.#event(event, data, delivered, retryMs),
        () => {
          this.#activeAt = Date.now();
        },
      );
      if (signal.aborted || outcome.kind === 'aborted') {
        return;
      }
      if (outcome.kind === 'terminal') {
        reauthed &&= this.#frames === frames;
        if (outcome.error.status !== 401 || reauthed || !(await this.#transport.refreshToken()) || signal.aborted) {
          this.#broadcast(outcome.status, outcome.error);
          return;
        }
        reauthed = true;
        this.#broadcast('reconnecting', outcome.error);
        continue;
      }
      if (outcome.delivered) {
        attempts = 0;
      }
      if (outcome.kind === 'resync') {
        resyncs++;
        if (resyncs > 2) {
          await sleep(this.#backoff(null, Math.min(resyncs - 3, 16), baseDelay), signal);
        }
        continue;
      }
      resyncs = 0;
      const shutdownDelay = outcome.retryMs ?? baseDelay;
      if (attempts >= maxAttempts) {
        this.#broadcast('error', outcome.error);
        return;
      }
      this.#broadcast('reconnecting', outcome.error);
      await sleep(outcome.shutdown ? shutdownDelay : this.#backoff(null, attempts++, baseDelay), signal);
    }
  }

  #backoff(error: SdkError | null, attempts: number, baseMs: number): number {
    const max = nonNegative(this.#options.maxReconnectDelayMs, MAX_BACKOFF_MS);
    if (error?.retryAfterSeconds !== undefined && error.retryAfterSeconds > 0) {
      return Math.min(error.retryAfterSeconds * 1000, max);
    }
    const delay = Math.min(baseMs * 2 ** Math.min(attempts, 16), max);
    return Math.round(delay * (0.8 + Math.random() * 0.4));
  }

  #opened(resumed: ReadonlySet<string>): void {
    this.#error = null;
    for (const [name, entry] of this.#entries) {
      if (entry.invalid !== null) {
        continue;
      }
      if (resumed.has(name)) {
        entry.store.setStatus('live', null);
      } else if (!entry.store.hasSnapshot) {
        entry.store.setStatus(entry.store.status === 'connecting' ? 'connecting' : 'reconnecting', null);
      }
      entry.store.refresh();
    }
    if (resumed.size > 0) {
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

  #event(event: string, data: string, delivered: boolean, retryMs: number | undefined): StreamOutcome | null {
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
        return { kind: 'resync', delivered: true };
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
          ? { kind: 'ended', error: wireError(error), delivered, retryMs, shutdown: false }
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
        return { kind: 'ended', error, delivered, retryMs: retryMs ?? 5000, shutdown: true };
      }
      default:
        return null;
    }
  }

  #apply(frame: LiveWireFrame): readonly string[] {
    this.#frames++;
    this.#watermark = frame.w;
    this.#status = 'live';
    this.#error = null;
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
      touched++;
      entry.store.setStatus('live', null);
      this.#check(name, entry, delta);
    }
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
    const store = entry.store;
    const version = store.version;
    const reset = record['reset'] === true;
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
