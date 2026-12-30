import { callbackError } from './http-errors.js';
import { trimTrailingSlashes, type RequestPath } from './http-path.js';
import type { Transport } from './http.js';
import { invalid, utf8Length } from './queue-payload.js';
import { createSdkError, fail, ok, type SdkError, type SdkResult } from './result.js';
import type { ChannelBroadcast, ChannelClientFrame, ChannelServerFrame, PresenceMember } from './types-queues.js';

export const MAX_CHANNEL_FRAME_BYTES = 64 * 1024;

const CHANNEL_NAME = /^[A-Za-z0-9_:-]{1,96}$/;
const MAX_PENDING_FRAMES = 256;
const SOCKET_OPEN = 1;

export interface WebSocketEventLike {
  readonly data?: unknown;
  readonly code?: number;
  readonly reason?: string;
}

export interface WebSocketLike {
  readonly readyState: number;
  send(data: string): void;
  close(code?: number, reason?: string): void;
  addEventListener(type: 'open' | 'close' | 'error' | 'message', listener: (event: WebSocketEventLike) => void): void;
}

export interface WebSocketInitLike {
  readonly authorization: string | null;
  readonly protocols?: readonly string[];
}

export type WebSocketFactory = (url: string, init: WebSocketInitLike) => WebSocketLike;

export type RealtimeStatus = 'idle' | 'connecting' | 'open' | 'reconnecting' | 'closed';

export type ChannelStatus = 'pending' | 'subscribed' | 'closed';

export interface RealtimeOptions {
  readonly webSocket?: WebSocketFactory;
  readonly reconnect?: boolean;
  readonly minReconnectDelayMs?: number;
  readonly maxReconnectDelayMs?: number;
  readonly maxReconnectAttempts?: number;
}

export type ChannelEventListener<T> = (data: T, message: ChannelBroadcast<T>) => void;

export type PresenceListener<P> = (members: readonly PresenceMember<P>[]) => void;

export type ChannelErrorListener = (error: SdkError) => void;

export interface ChannelListeners<T = unknown, P = unknown> {
  readonly events?: Readonly<Record<string, ChannelEventListener<T>>>;
  readonly onBroadcast?: ChannelEventListener<T>;
  readonly onPresence?: PresenceListener<P>;
  readonly onError?: ChannelErrorListener;
  readonly onSubscribed?: () => void;
}

interface Deferred {
  readonly promise: Promise<SdkResult<void>>;
  readonly resolve: (result: SdkResult<void>) => void;
}

function deferred(): Deferred {
  let resolve: (result: SdkResult<void>) => void = () => undefined;
  const promise = new Promise<SdkResult<void>>((done) => {
    resolve = done;
  });
  return { promise, resolve };
}

const FATAL_CLOSE_REASONS = new Set([
  'api_key_revoked',
  'session_revoked',
  'unauthorized',
  'forbidden',
  'insufficient_scope',
  'insufficient_role',
  'project_deleted',
  'database_deleted',
  'quota_exceeded',
]);

function closedError(message = 'The realtime connection is closed.'): SdkError {
  return createSdkError('network', 'socket_closed', message);
}

function statusForCode(code: string): number | null {
  switch (code) {
    case 'unauthorized':
      return 401;
    case 'forbidden':
    case 'insufficient_scope':
    case 'insufficient_role':
      return 403;
    case 'validation_error':
    case 'invalid_name':
    case 'bad_request':
      return 400;
    case 'frame_too_large':
    case 'payload_too_large':
      return 413;
    case 'rate_limited':
      return 429;
    default:
      return null;
  }
}

function frameError(frame: ChannelServerFrame): SdkError {
  const code = typeof frame.code === 'string' && frame.code !== '' ? frame.code : 'server_error';
  const status = statusForCode(code);
  const message = typeof frame.message === 'string' ? frame.message : 'The realtime server reported an error.';
  return status === null ? createSdkError('network', code, message) : createSdkError('http', code, message, status);
}

function socketUrl(base: string, path: string): string | null {
  const joined = `${trimTrailingSlashes(base)}${path}`;
  let parsed: URL;
  try {
    const origin = typeof location !== 'undefined' ? location.href : undefined;
    parsed = origin === undefined ? new URL(joined) : new URL(joined, origin);
  } catch {
    return null;
  }
  if (parsed.protocol === 'https:') {
    parsed.protocol = 'wss:';
  } else if (parsed.protocol === 'http:') {
    parsed.protocol = 'ws:';
  } else if (parsed.protocol !== 'ws:' && parsed.protocol !== 'wss:') {
    return null;
  }
  return parsed.toString();
}

export function defaultWebSocketFactory(url: string, init: WebSocketInitLike): WebSocketLike {
  const ctor = (globalThis as { readonly WebSocket?: unknown }).WebSocket;
  if (typeof ctor !== 'function') {
    throw new TypeError('WebSocket is not available in this runtime; pass a webSocket factory.');
  }
  const Socket = ctor as new (url: string, options?: unknown) => WebSocketLike;
  const browser = typeof document !== 'undefined';
  if (browser) {
    return init.protocols !== undefined && init.protocols.length > 0 ? new Socket(url, [...init.protocols]) : new Socket(url);
  }
  return init.authorization === null ? new Socket(url) : new Socket(url, { headers: { authorization: init.authorization } });
}

function safeCall(run: () => void, report: ((error: SdkError) => void) | null): void {
  try {
    run();
  } catch (cause) {
    if (report !== null) {
      try {
        report(callbackError('A channel listener threw', cause));
      } catch {
        return;
      }
    }
  }
}

export class ChannelState {
  readonly name: string;
  readonly views = new Set<ChannelSubscription>();
  readonly pending: string[] = [];
  presenceData: { readonly value: unknown } | null = null;
  members: readonly PresenceMember[] = [];
  subscribed = false;
  ready: Deferred = deferred();

  constructor(name: string) {
    this.name = name;
  }
}

export class ChannelSubscription<T = unknown, P = unknown> {
  readonly name: string;
  readonly #connection: RealtimeChannels;
  readonly #state: ChannelState | null;
  readonly #events = new Map<string, Set<ChannelEventListener<T>>>();
  readonly #presence = new Set<PresenceListener<P>>();
  readonly #errors = new Set<ChannelErrorListener>();
  readonly #subscribedListeners = new Set<() => void>();
  readonly #closedError: SdkError | null;
  #released = false;

  constructor(connection: RealtimeChannels, name: string, state: ChannelState | null, error: SdkError | null) {
    this.#connection = connection;
    this.name = name;
    this.#state = state;
    this.#closedError = error;
    this.#released = state === null;
  }

  get status(): ChannelStatus {
    if (this.#released || this.#state === null) {
      return 'closed';
    }
    return this.#state.subscribed ? 'subscribed' : 'pending';
  }

  get presence(): readonly PresenceMember<P>[] {
    return (this.#state?.members ?? []) as readonly PresenceMember<P>[];
  }

  ready(): Promise<SdkResult<void>> {
    if (this.#state === null) {
      return Promise.resolve(fail(this.#closedError ?? closedError()));
    }
    if (this.#released) {
      return Promise.resolve(fail(closedError('The channel subscription was released.')));
    }
    return this.#state.subscribed ? Promise.resolve(ok(undefined)) : this.#state.ready.promise;
  }

  on(event: string, listener: ChannelEventListener<T>): () => void {
    let set = this.#events.get(event);
    if (set === undefined) {
      set = new Set();
      this.#events.set(event, set);
    }
    set.add(listener);
    return () => {
      set.delete(listener);
    };
  }

  onPresence(listener: PresenceListener<P>): () => void {
    this.#presence.add(listener);
    return () => {
      this.#presence.delete(listener);
    };
  }

  onError(listener: ChannelErrorListener): () => void {
    this.#errors.add(listener);
    return () => {
      this.#errors.delete(listener);
    };
  }

  onSubscribed(listener: () => void): () => void {
    this.#subscribedListeners.add(listener);
    return () => {
      this.#subscribedListeners.delete(listener);
    };
  }

  broadcast(event: string, data: T): SdkResult<void> {
    if (event === '') {
      return fail(invalid('Channel event name must not be empty.'));
    }
    return this.#send({ op: 'broadcast', channel: this.name, event, data });
  }

  track(data: P): SdkResult<void> {
    const sent = this.#send({ op: 'track', channel: this.name, data });
    if (sent.ok && this.#state !== null) {
      this.#state.presenceData = { value: data };
    }
    return sent;
  }

  untrack(): SdkResult<void> {
    const sent = this.#send({ op: 'untrack', channel: this.name });
    if (sent.ok && this.#state !== null) {
      this.#state.presenceData = null;
    }
    return sent;
  }

  unsubscribe(): void {
    if (this.#released || this.#state === null) {
      return;
    }
    this.#released = true;
    this.#connection.release(this.#state, this as ChannelSubscription);
  }

  emitBroadcast(message: ChannelBroadcast<unknown>): void {
    const typed = message as ChannelBroadcast<T>;
    const report = this.#reporter();
    for (const key of [message.event, '*']) {
      const set = this.#events.get(key);
      if (set === undefined) {
        continue;
      }
      for (const listener of set) {
        safeCall(() => listener(typed.data, typed), report);
      }
    }
  }

  emitPresence(members: readonly PresenceMember[]): void {
    const report = this.#reporter();
    for (const listener of this.#presence) {
      safeCall(() => listener(members as readonly PresenceMember<P>[]), report);
    }
  }

  emitSubscribed(): void {
    const report = this.#reporter();
    for (const listener of this.#subscribedListeners) {
      safeCall(listener, report);
    }
  }

  emitError(error: SdkError): void {
    for (const listener of this.#errors) {
      safeCall(() => listener(error), null);
    }
  }

  #reporter(): ((error: SdkError) => void) | null {
    return this.#errors.size === 0 ? null : (error) => this.emitError(error);
  }

  #send(frame: ChannelClientFrame): SdkResult<void> {
    if (this.#state === null || this.#released) {
      return fail(this.#closedError ?? closedError('The channel subscription was released.'));
    }
    return this.#connection.enqueue(this.#state, frame);
  }
}

export class RealtimeChannels {
  readonly #transport: Transport;
  readonly #path: RequestPath;
  readonly #options: RealtimeOptions;
  readonly #channels = new Map<string, ChannelState>();
  readonly #statusListeners = new Set<(status: RealtimeStatus) => void>();
  #socket: WebSocketLike | null = null;
  #status: RealtimeStatus = 'idle';
  #generation = 0;
  #attempt = 0;
  #retryAfterMs: number | null = null;
  #fatalClose: SdkError | null = null;
  #timer: ReturnType<typeof setTimeout> | undefined;
  #closed = false;

  constructor(transport: Transport, path: RequestPath, options: RealtimeOptions = {}) {
    this.#transport = transport;
    this.#path = path;
    this.#options = options;
  }

  get status(): RealtimeStatus {
    return this.#status;
  }

  get closed(): boolean {
    return this.#closed;
  }

  get channelNames(): readonly string[] {
    return [...this.#channels.keys()];
  }

  onStatus(listener: (status: RealtimeStatus) => void): () => void {
    this.#statusListeners.add(listener);
    return () => {
      this.#statusListeners.delete(listener);
    };
  }

  channel<T = unknown, P = unknown>(name: string, listeners?: ChannelListeners<T, P>): ChannelSubscription<T, P> {
    if (this.#closed) {
      return new ChannelSubscription<T, P>(this, name, null, closedError());
    }
    if (typeof this.#path !== 'string') {
      return new ChannelSubscription<T, P>(this, name, null, this.#path.invalid);
    }
    if (!CHANNEL_NAME.test(name)) {
      const error = invalid(`Invalid channel name ${JSON.stringify(name)}: use 1 to 96 letters, digits, '_', ':' or '-'.`, 'invalid_name');
      return new ChannelSubscription<T, P>(this, name, null, error);
    }
    let state = this.#channels.get(name);
    const created = state === undefined;
    if (state === undefined) {
      state = new ChannelState(name);
      this.#channels.set(name, state);
    }
    const view = new ChannelSubscription<T, P>(this, name, state, null);
    state.views.add(view as ChannelSubscription);
    if (listeners !== undefined) {
      attachListeners(view, listeners);
    }
    if (created) {
      this.#sendSubscribe(state);
    }
    this.#ensureSocket();
    return view;
  }

  reconnect(): void {
    if (this.#closed) {
      return;
    }
    this.#attempt = 0;
    this.#dropSocket(1000, 'reconnect');
    this.#ensureSocket();
  }

  close(): void {
    if (this.#closed) {
      return;
    }
    this.#closed = true;
    this.#clearTimer();
    this.#generation++;
    this.#dropSocket(1000, 'closed');
    const error = closedError();
    for (const state of this.#channels.values()) {
      state.ready.resolve(fail(error));
      for (const view of state.views) {
        view.unsubscribe();
      }
    }
    this.#channels.clear();
    this.#setStatus('closed');
  }

  enqueue(state: ChannelState, frame: ChannelClientFrame): SdkResult<void> {
    const text = encodeFrame(frame);
    if (!text.ok) {
      return text;
    }
    if (frame.op !== 'broadcast' && !state.subscribed) {
      return ok(undefined);
    }
    if (state.subscribed && this.#sendRaw(text.data)) {
      return ok(undefined);
    }
    if (state.pending.length >= MAX_PENDING_FRAMES) {
      return fail(createSdkError('invalid', 'limit_exceeded', `At most ${MAX_PENDING_FRAMES} broadcasts can wait for a channel subscription.`));
    }
    state.pending.push(text.data);
    return ok(undefined);
  }

  release(state: ChannelState, view: ChannelSubscription): void {
    state.views.delete(view);
    if (state.views.size > 0 || this.#channels.get(state.name) !== state) {
      return;
    }
    this.#channels.delete(state.name);
    state.ready.resolve(fail(closedError('The channel subscription was released.')));
    if (state.subscribed) {
      const text = encodeFrame({ op: 'unsubscribe', channel: state.name });
      if (text.ok) {
        this.#sendRaw(text.data);
      }
    }
    if (this.#channels.size === 0 && !this.#closed) {
      this.#clearTimer();
      this.#generation++;
      this.#dropSocket(1000, 'idle');
      this.#setStatus('idle');
    }
  }

  #sendRaw(text: string): boolean {
    const socket = this.#socket;
    if (socket === null || socket.readyState !== SOCKET_OPEN) {
      return false;
    }
    try {
      socket.send(text);
      return true;
    } catch {
      return false;
    }
  }

  #sendSubscribe(state: ChannelState): void {
    const text = encodeFrame({ op: 'subscribe', channel: state.name });
    if (text.ok) {
      this.#sendRaw(text.data);
    }
  }

  #ensureSocket(): void {
    if (this.#closed || this.#socket !== null || this.#timer !== undefined || this.#status === 'connecting') {
      return;
    }
    void this.#connect();
  }

  async #connect(): Promise<void> {
    const generation = ++this.#generation;
    this.#setStatus(this.#attempt === 0 ? 'connecting' : 'reconnecting');
    const path = this.#path;
    const url = typeof path === 'string' ? socketUrl(this.#transport.baseUrl, path) : null;
    if (url === null) {
      this.#fail(invalid('The client URL cannot be turned into a WebSocket URL.', 'socket_unavailable'));
      return;
    }
    const auth = await this.#transport.authorization();
    if (generation !== this.#generation || this.#closed) {
      return;
    }
    if (!auth.ok) {
      this.#broadcastError(auth.error);
      this.#scheduleReconnect();
      return;
    }
    const browser = typeof document !== 'undefined';
    let socketInit: WebSocketInitLike = { authorization: auth.data };
    if (browser && auth.data !== null && this.#options.webSocket === undefined && typeof path === 'string') {
      const ticketPath = path.replace(/\/socket$/, '/ticket');
      const ticketRes = await this.#transport.json<{ readonly ticket: string; readonly protocol?: string }>({
        method: 'POST',
        path: ticketPath,
      });
      if (generation !== this.#generation || this.#closed) {
        return;
      }
      if (!ticketRes.ok) {
        if (ticketRes.error.status === 401 || ticketRes.error.status === 403) {
          this.#fail(ticketRes.error);
          return;
        }
        this.#broadcastError(ticketRes.error);
        this.#scheduleReconnect();
        return;
      }
      const proto = typeof ticketRes.data.protocol === 'string' && ticketRes.data.protocol !== '' ? ticketRes.data.protocol : 'terrascale.v1';
      socketInit = { authorization: null, protocols: [proto, `terrascale.ticket.${ticketRes.data.ticket}`] };
    }
    let socket: WebSocketLike;
    try {
      socket = (this.#options.webSocket ?? defaultWebSocketFactory)(url, socketInit);
    } catch (cause) {
      this.#fail(createSdkError('invalid', 'socket_unavailable', cause instanceof Error ? cause.message : 'The WebSocket could not be created.', null, cause));
      return;
    }
    this.#socket = socket;
    socket.addEventListener('open', () => {
      if (this.#socket !== socket) {
        return;
      }
      this.#attempt = 0;
      this.#setStatus('open');
      for (const state of this.#channels.values()) {
        this.#sendSubscribe(state);
      }
    });
    socket.addEventListener('message', (event) => {
      if (this.#socket === socket && typeof event.data === 'string') {
        this.#receive(event.data);
      }
    });
    socket.addEventListener('close', (event) => {
      if (this.#socket !== socket) {
        return;
      }
      this.#socket = null;
      this.#resetChannels();
      const reason = typeof event.reason === 'string' ? event.reason : '';
      if (this.#fatalClose !== null) {
        const error = this.#fatalClose;
        this.#fatalClose = null;
        this.#fail(error);
        return;
      }
      if (reason !== '' && FATAL_CLOSE_REASONS.has(reason)) {
        this.#fail(frameError({ op: 'error', channel: '', code: reason, message: `The connection was closed: ${reason}.` }));
        return;
      }
      if (!this.#closed && this.#channels.size > 0) {
        this.#scheduleReconnect();
      } else if (!this.#closed) {
        this.#setStatus('idle');
      }
    });
  }

  #receive(text: string): void {
    let frame: ChannelServerFrame;
    try {
      frame = JSON.parse(text) as ChannelServerFrame;
    } catch {
      return;
    }
    if (typeof frame !== 'object' || frame === null || typeof frame.op !== 'string') {
      return;
    }
    const state = typeof frame.channel === 'string' ? this.#channels.get(frame.channel) : undefined;
    switch (frame.op) {
      case 'subscribed':
        if (state !== undefined) {
          this.#onSubscribed(state);
        }
        return;
      case 'unsubscribed':
        if (state !== undefined) {
          state.subscribed = false;
        }
        return;
      case 'broadcast':
        if (state !== undefined && typeof frame.event === 'string') {
          const message: ChannelBroadcast<unknown> = { channel: state.name, event: frame.event, data: frame.data ?? null };
          for (const view of state.views) {
            view.emitBroadcast(message);
          }
        }
        return;
      case 'presence':
        if (state !== undefined) {
          state.members = Array.isArray(frame.data) ? (frame.data as PresenceMember[]) : [];
          for (const view of state.views) {
            view.emitPresence(state.members);
          }
        }
        return;
      case 'error': {
        const error = frameError(frame);
        const rawRetry = (frame as { readonly retryAfterMs?: unknown }).retryAfterMs;
        if (typeof rawRetry === 'number' && Number.isFinite(rawRetry) && rawRetry > 0) {
          this.#retryAfterMs = Math.min(rawRetry, 60_000);
        }
        if (state === undefined) {
          if (typeof frame.code === 'string' && FATAL_CLOSE_REASONS.has(frame.code)) {
            this.#fatalClose = error;
          }
          this.#broadcastError(error);
          return;
        }
        if (!state.subscribed) {
          state.ready.resolve(fail(error));
        }
        for (const view of state.views) {
          view.emitError(error);
        }
        return;
      }
    }
  }

  #onSubscribed(state: ChannelState): void {
    state.subscribed = true;
    state.ready.resolve(ok(undefined));
    if (state.presenceData !== null) {
      const text = encodeFrame({ op: 'track', channel: state.name, data: state.presenceData.value });
      if (text.ok) {
        this.#sendRaw(text.data);
      }
    }
    const pending = state.pending.splice(0, state.pending.length);
    for (const text of pending) {
      if (!this.#sendRaw(text)) {
        state.pending.push(text);
      }
    }
    for (const view of state.views) {
      view.emitSubscribed();
    }
  }

  #resetChannels(): void {
    for (const state of this.#channels.values()) {
      if (state.subscribed) {
        state.subscribed = false;
        state.ready = deferred();
      }
    }
  }

  #scheduleReconnect(): void {
    const max = this.#options.maxReconnectAttempts ?? Number.POSITIVE_INFINITY;
    if (this.#options.reconnect === false || this.#attempt >= max) {
      this.#fail(closedError('The realtime connection closed and will not reconnect.'));
      return;
    }
    const min = Math.max(50, this.#options.minReconnectDelayMs ?? 500);
    const cap = Math.max(min, this.#options.maxReconnectDelayMs ?? 30_000);
    let delay: number;
    if (this.#retryAfterMs !== null) {
      delay = this.#retryAfterMs;
      this.#retryAfterMs = null;
    } else {
      const base = Math.min(cap, min * 2 ** Math.min(this.#attempt, 16));
      delay = Math.floor(base / 2 + Math.random() * (base / 2));
    }
    this.#attempt++;
    this.#setStatus('reconnecting');
    this.#clearTimer();
    this.#timer = setTimeout(() => {
      this.#timer = undefined;
      if (!this.#closed && this.#socket === null && this.#channels.size > 0) {
        void this.#connect();
      }
    }, delay);
  }

  #fail(error: SdkError): void {
    for (const state of this.#channels.values()) {
      state.ready.resolve(fail(error));
    }
    this.#broadcastError(error);
    this.#clearTimer();
    this.#dropSocket(1000, 'failed');
    this.#setStatus('closed');
    this.#attempt = 0;
    this.#generation++;
    for (const state of this.#channels.values()) {
      state.ready = deferred();
    }
  }

  #broadcastError(error: SdkError): void {
    for (const state of this.#channels.values()) {
      for (const view of state.views) {
        view.emitError(error);
      }
    }
  }

  #dropSocket(code: number, reason: string): void {
    const socket = this.#socket;
    this.#socket = null;
    this.#resetChannels();
    if (socket !== null) {
      try {
        socket.close(code, reason);
      } catch {
        return;
      }
    }
  }

  #clearTimer(): void {
    if (this.#timer !== undefined) {
      clearTimeout(this.#timer);
      this.#timer = undefined;
    }
  }

  #setStatus(status: RealtimeStatus): void {
    if (this.#status === status) {
      return;
    }
    this.#status = status;
    for (const listener of this.#statusListeners) {
      safeCall(() => listener(status), null);
    }
  }
}

function encodeFrame(frame: ChannelClientFrame): SdkResult<string> {
  let text: string;
  try {
    text = JSON.stringify(frame);
  } catch {
    return fail(invalid('Channel data must be JSON-serializable.', 'invalid_document'));
  }
  if (utf8Length(text) > MAX_CHANNEL_FRAME_BYTES) {
    return fail(createSdkError('invalid', 'frame_too_large', `Channel frames are limited to ${MAX_CHANNEL_FRAME_BYTES} bytes.`));
  }
  return ok(text);
}

function attachListeners<T, P>(view: ChannelSubscription<T, P>, listeners: ChannelListeners<T, P>): void {
  const events = listeners.events;
  if (events !== undefined) {
    for (const event of Object.keys(events)) {
      const listener = events[event];
      if (listener !== undefined) {
        view.on(event, listener);
      }
    }
  }
  if (listeners.onBroadcast !== undefined) {
    view.on('*', listeners.onBroadcast);
  }
  if (listeners.onPresence !== undefined) {
    view.onPresence(listeners.onPresence);
  }
  if (listeners.onError !== undefined) {
    view.onError(listeners.onError);
  }
  if (listeners.onSubscribed !== undefined) {
    view.onSubscribed(listeners.onSubscribed);
  }
}
