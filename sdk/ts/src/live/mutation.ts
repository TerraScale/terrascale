import { BOOKMARK_HEADER, type CallSpec, type ParsedBookmark, type RequestOptions, type Transport } from '../http.js';
import { isRecord as isPlainRecord } from '../http-errors.js';
import { createSdkError, ok, type SdkError, type SdkResult } from '../result.js';
import type { DeletedResponse, StoredDocument } from '../types.js';
import type { LiveQueryHandle, LiveRow } from './store.js';
import { copyRecord, defineOwn } from './wire.js';

export type LiveMutationKind = 'insert' | 'update' | 'delete';

export type LiveMutationStatus = 'pending' | 'written' | 'stale' | 'settled' | 'failed';

export type InsertPosition = 'start' | 'end' | ((items: readonly LiveRow<unknown>[]) => number);

export type LiveCollectionRef = string | { readonly name: string };

export interface LiveMutation<T> {
  readonly id: string;
  readonly kind: LiveMutationKind;
  readonly collection: string;
  readonly status: LiveMutationStatus;
  readonly bookmark: string | null;
  readonly written: Promise<SdkResult<T>>;
  readonly settled: Promise<SdkResult<T>>;
}

export interface LiveInsertOptions extends RequestOptions {
  readonly id?: string;
  readonly into?: readonly LiveQueryHandle<unknown>[];
  readonly at?: InsertPosition;
}

export interface LiveUpdateOptions extends RequestOptions {
  readonly unset?: readonly string[];
}

export interface LiveMutations {
  insert<T extends object = Record<string, unknown>>(
    collection: LiveCollectionRef,
    data: T,
    options?: LiveInsertOptions,
  ): LiveMutation<StoredDocument<T>>;
  update<T extends object = Record<string, unknown>>(
    collection: LiveCollectionRef,
    id: string,
    patch: Partial<T>,
    options?: LiveUpdateOptions,
  ): LiveMutation<StoredDocument<T>>;
  delete(collection: LiveCollectionRef, id: string, options?: RequestOptions): LiveMutation<DeletedResponse>;
}

export interface WriteOutcome<T> {
  readonly result: SdkResult<T>;
  readonly bookmark: string | null;
}

const CROCKFORD = '0123456789ABCDEFGHJKMNPQRSTVWXYZ';

let lastTime = -1;
const lastRandom = new Uint8Array(16);

export function ulid(now: number = Date.now()): string {
  const time = Math.max(0, Math.floor(now));
  if (time === lastTime) {
    let index = 15;
    while (index >= 0 && lastRandom[index] === 31) {
      lastRandom[index] = 0;
      index--;
    }
    if (index >= 0) {
      lastRandom[index] = (lastRandom[index] ?? 0) + 1;
    }
  } else {
    lastTime = time;
    const crypto = globalThis.crypto as Crypto | undefined;
    if (typeof crypto?.getRandomValues === 'function') {
      crypto.getRandomValues(lastRandom);
    } else {
      for (let index = 0; index < 16; index++) {
        lastRandom[index] = Math.floor(Math.random() * 32);
      }
    }
    for (let index = 0; index < 16; index++) {
      lastRandom[index] = (lastRandom[index] ?? 0) & 31;
    }
  }
  let prefix = '';
  let remaining = time;
  for (let index = 0; index < 10; index++) {
    prefix = CROCKFORD.charAt(remaining % 32) + prefix;
    remaining = Math.floor(remaining / 32);
  }
  let suffix = '';
  for (const digit of lastRandom) {
    suffix += CROCKFORD.charAt(digit);
  }
  return prefix + suffix;
}

export async function writeWithBookmark<T>(transport: Transport, spec: CallSpec): Promise<WriteOutcome<T>> {
  const response = await transport.jsonWithHeaders<T>(spec.method, spec.path, spec);
  if (!response.ok) {
    return { result: response, bookmark: null };
  }
  return { result: ok(response.data.data), bookmark: response.data.headers.get(BOOKMARK_HEADER) };
}

export function collectionName(ref: LiveCollectionRef): string {
  return typeof ref === 'string' ? ref : ref.name;
}

export function mergeData(data: unknown, patch: Readonly<Record<string, unknown>>, unset: readonly string[]): Record<string, unknown> {
  const next = isPlainRecord(data) ? copyRecord(data) : {};
  for (const key of Object.keys(patch)) {
    const value = patch[key];
    if (value !== undefined) {
      defineOwn(next, key, value);
    }
  }
  for (const key of unset) {
    if (Object.hasOwn(next, key)) {
      delete next[key];
    }
  }
  return next;
}

function invalidUnset(message: string): SdkError {
  return createSdkError('invalid', 'validation_error', message);
}

function collectUnset(source: unknown, label: string, seen: Set<string>, out: string[]): SdkError | null {
  if (source === undefined) {
    return null;
  }
  if (!Array.isArray(source)) {
    return invalidUnset(`${label} must be an array of field names.`);
  }
  for (let index = 0; index < source.length; index++) {
    const field: unknown = source[index];
    if (typeof field !== 'string' || field.trim().length === 0) {
      return invalidUnset(`${label} entries must be non-empty field names.`);
    }
    if (!seen.has(field)) {
      seen.add(field);
      out.push(field);
    }
  }
  return null;
}

export function mergeUnset(fromPatch: unknown, fromOptions: unknown): readonly string[] | SdkError {
  const seen = new Set<string>();
  const out: string[] = [];
  return collectUnset(fromPatch, 'patch.$unset', seen, out) ?? collectUnset(fromOptions, 'options.unset', seen, out) ?? out;
}

export function sameList(left: readonly object[], right: readonly object[]): boolean {
  return left.length === right.length && left.every((item, index) => item === right[index]);
}

export class PendingMutation<T> implements LiveMutation<T> {
  readonly id: string;
  readonly kind: LiveMutationKind;
  readonly collection: string;
  readonly written: Promise<SdkResult<T>>;
  readonly settled: Promise<SdkResult<T>>;
  readonly patch: Readonly<Record<string, unknown>>;
  readonly unset: readonly string[];
  readonly row: LiveRow<unknown> | null;
  readonly into: ReadonlySet<object>;
  readonly cleared = new Set<object>();
  at: InsertPosition;
  status: LiveMutationStatus = 'pending';
  bookmark: string | null = null;
  parsed: ParsedBookmark | null = null;
  result: SdkResult<T> | null = null;
  timer: ReturnType<typeof setTimeout> | undefined;
  expired = false;
  readonly controller = new AbortController();
  #resolveWritten!: (result: SdkResult<T>) => void;
  #resolveSettled!: (result: SdkResult<T>) => void;

  constructor(
    kind: LiveMutationKind,
    collection: string,
    id: string,
    extra: {
      readonly patch?: Readonly<Record<string, unknown>>;
      readonly unset?: readonly string[];
      readonly row?: LiveRow<unknown>;
      readonly into?: readonly object[];
      readonly at?: InsertPosition;
    },
  ) {
    this.kind = kind;
    this.collection = collection;
    this.id = id;
    this.patch = extra.patch ?? {};
    this.unset = extra.unset ?? [];
    this.row = extra.row ?? null;
    this.into = new Set(extra.into ?? []);
    this.at = extra.at ?? 'start';
    this.written = new Promise((resolve) => {
      this.#resolveWritten = resolve;
    });
    this.settled = new Promise((resolve) => {
      this.#resolveSettled = resolve;
    });
  }

  resolveWritten(result: SdkResult<T>): void {
    this.#resolveWritten(result);
  }

  finish(status: 'settled' | 'stale' | 'failed', result: SdkResult<T>): void {
    if (this.timer !== undefined) {
      clearTimeout(this.timer);
      this.timer = undefined;
    }
    this.status = status;
    this.#resolveSettled(result);
  }
}

export type AnyMutation = PendingMutation<unknown>;

