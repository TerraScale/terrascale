import type { LiveReadable } from './live/store.js';

export type Equals<T> = (left: T, right: T) => boolean;

export interface SignalOptions<T> {
  readonly equals?: Equals<T>;
}

export interface ReadonlySignal<T> {
  readonly value: T;
  readonly get: () => T;
  readonly peek: () => T;
  readonly subscribe: (listener: (value: T) => void) => () => void;
}

export interface Signal<T> extends ReadonlySignal<T> {
  value: T;
  readonly set: (value: T) => void;
  readonly update: (fn: (value: T) => T) => void;
}

export interface DisposableSignal<T> extends ReadonlySignal<T> {
  readonly dispose: () => void;
}

const CLEAN = 0;
const CHECK = 1;
const DIRTY = 2;

type State = typeof CLEAN | typeof CHECK | typeof DIRTY;

const MAX_FLUSH_ROUNDS = 1000;

let observer: Node | undefined;
let gets: Node[] | null = null;
let getsIndex = 0;
let queue: Node[] = [];
let batchDepth = 0;
let flushing = false;
let writeClock = 0;

function report(cause: unknown): void {
  queueMicrotask(() => {
    throw cause;
  });
}

function track(node: Node): void {
  const current = observer as Node;
  if (gets === null && current.sources !== null && current.sources[getsIndex] === node) {
    getsIndex++;
  } else if (gets === null) {
    gets = [node];
  } else {
    gets.push(node);
  }
}

function flush(): void {
  if (batchDepth > 0 || flushing) {
    return;
  }
  flushing = true;
  try {
    let rounds = 0;
    while (queue.length > 0) {
      if (++rounds > MAX_FLUSH_ROUNDS) {
        queue = [];
        report(new Error('Signal effects did not settle; an effect keeps writing to a signal it reads.'));
        return;
      }
      const pending = queue;
      queue = [];
      for (const node of pending) {
        if (!node.disposed) {
          try {
            node.refresh();
          } catch (cause) {
            report(cause);
          }
        }
      }
    }
  } finally {
    flushing = false;
  }
}

class Node {
  value: unknown;
  readonly fn: (() => unknown) | undefined;
  readonly effect: boolean;
  readonly equals: Equals<unknown>;
  state: State;
  observers: Node[] | null = null;
  sources: Node[] | null = null;
  cleanup: (() => void) | undefined;
  disposed = false;
  changedAt = 0;

  constructor(value: unknown, fn: (() => unknown) | undefined, effect: boolean, equals: Equals<unknown>) {
    this.value = value;
    this.fn = fn;
    this.effect = effect;
    this.equals = equals;
    this.state = fn === undefined ? CLEAN : DIRTY;
  }

  read(): unknown {
    if (observer !== undefined) {
      track(this);
    }
    if (this.fn !== undefined) {
      this.refresh();
    }
    return this.value;
  }

  write(value: unknown): void {
    if (this.equals(this.value, value)) {
      return;
    }
    this.value = value;
    this.changedAt = ++writeClock;
    for (const next of this.observers ?? []) {
      next.stale(DIRTY);
    }
    flush();
  }

  stale(state: State): void {
    if (this.state >= state) {
      return;
    }
    if (this.state === CLEAN && this.effect) {
      queue.push(this);
    }
    this.state = state;
    for (const next of this.observers ?? []) {
      next.stale(CHECK);
    }
  }

  refresh(): void {
    if (this.state === CHECK) {
      for (const source of this.sources ?? []) {
        source.refresh();
        if ((this.state as State) === DIRTY) {
          break;
        }
      }
    }
    if (this.state === DIRTY) {
      this.update();
    } else {
      this.state = CLEAN;
    }
  }

  update(): void {
    const started = writeClock;
    const previous = this.value;
    const savedObserver = observer;
    const savedGets = gets;
    const savedIndex = getsIndex;
    const cleanup = this.cleanup;
    this.cleanup = undefined;
    if (cleanup !== undefined) {
      untrack(cleanup);
    }
    observer = this;
    gets = null;
    getsIndex = 0;
    try {
      const result = (this.fn as () => unknown)();
      if (this.effect) {
        this.cleanup = typeof result === 'function' ? (result as () => void) : undefined;
      } else {
        this.value = result;
      }
      this.link();
    } finally {
      observer = savedObserver;
      gets = savedGets;
      getsIndex = savedIndex;
    }
    if (!this.effect && !this.equals(previous, this.value)) {
      for (const next of this.observers ?? []) {
        next.state = DIRTY;
      }
    }
    const sources = this.sources ?? [];
    this.state = sources.some((source) => source.changedAt > started)
      ? DIRTY
      : sources.some((source) => source.state !== CLEAN)
        ? CHECK
        : CLEAN;
    if (this.effect && this.state !== CLEAN) {
      queue.push(this);
    }
  }

  link(): void {
    const fresh = gets;
    if (fresh !== null) {
      this.unlink(getsIndex);
      if (this.sources !== null && getsIndex > 0) {
        this.sources.length = getsIndex + fresh.length;
        fresh.forEach((source, offset) => {
          (this.sources as Node[])[getsIndex + offset] = source;
        });
      } else {
        this.sources = fresh;
      }
      for (let index = getsIndex; index < this.sources.length; index++) {
        const source = this.sources[index] as Node;
        (source.observers ??= []).push(this);
      }
    } else if (this.sources !== null && getsIndex < this.sources.length) {
      this.unlink(getsIndex);
      this.sources.length = getsIndex;
    }
  }

  unlink(from: number): void {
    const sources = this.sources ?? [];
    for (let index = from; index < sources.length; index++) {
      const observers = sources[index]?.observers;
      const at = observers?.indexOf(this) ?? -1;
      if (observers !== null && observers !== undefined && at >= 0) {
        observers[at] = observers[observers.length - 1] as Node;
        observers.pop();
      }
    }
  }

  dispose(): void {
    this.disposed = true;
    this.unlink(0);
    this.sources = null;
    const cleanup = this.cleanup;
    this.cleanup = undefined;
    if (cleanup !== undefined) {
      untrack(cleanup);
    }
  }
}

export function untrack<T>(fn: () => T): T {
  const saved = observer;
  observer = undefined;
  try {
    return fn();
  } finally {
    observer = saved;
  }
}

export function batch<T>(fn: () => T): T {
  batchDepth++;
  try {
    return fn();
  } finally {
    batchDepth--;
    flush();
  }
}

export function effect(fn: () => void | (() => void)): () => void {
  const node = new Node(undefined, fn, true, Object.is);
  node.refresh();
  flush();
  return () => node.dispose();
}

class ReadonlySignalImpl<T> implements ReadonlySignal<T> {
  protected readonly node: Node;

  constructor(node: Node) {
    this.node = node;
  }

  get value(): T {
    return this.node.read() as T;
  }

  readonly get = (): T => this.node.read() as T;

  readonly peek = (): T => untrack(() => this.node.read() as T);

  readonly subscribe = (listener: (value: T) => void): (() => void) =>
    effect(() => {
      const value = this.node.read() as T;
      untrack(() => listener(value));
    });

  toJSON(): T {
    return this.peek();
  }
}

class SignalImpl<T> extends ReadonlySignalImpl<T> implements Signal<T> {
  override get value(): T {
    return this.node.read() as T;
  }

  override set value(value: T) {
    this.node.write(value);
  }

  readonly set = (value: T): void => this.node.write(value);

  readonly update = (fn: (value: T) => T): void => this.node.write(fn(this.peek()));
}

class LiveSignalImpl<T> extends ReadonlySignalImpl<T> implements DisposableSignal<T> {
  #stop: (() => void) | undefined;

  constructor(node: Node, stop: () => void) {
    super(node);
    this.#stop = stop;
  }

  readonly dispose = (): void => {
    const stop = this.#stop;
    this.#stop = undefined;
    stop?.();
  };
}

export function signal<T>(initial: T, options?: SignalOptions<T>): Signal<T> {
  return new SignalImpl<T>(new Node(initial, undefined, false, (options?.equals ?? Object.is) as Equals<unknown>));
}

export function computed<T>(fn: () => T, options?: SignalOptions<T>): ReadonlySignal<T> {
  return new ReadonlySignalImpl<T>(new Node(undefined, fn, false, (options?.equals ?? Object.is) as Equals<unknown>));
}

export function toSignal<S>(source: LiveReadable<S>): DisposableSignal<S> {
  const node = new Node(source.get(), undefined, false, Object.is);
  const stop = source.subscribe(() => node.write(source.get()));
  return new LiveSignalImpl<S>(node, stop);
}

export function isSignal(value: unknown): value is ReadonlySignal<unknown> {
  return value instanceof ReadonlySignalImpl;
}
