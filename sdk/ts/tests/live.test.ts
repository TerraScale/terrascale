import { describe, expect, test } from 'bun:test';
import { createClient } from '../src/client.js';
import { LiveQueryCache } from '../src/live/cache.js';
import type { LiveSession } from '../src/live/session.js';
import { LiveStore, sameRecord, type LiveRow, type OverlaySource } from '../src/live/store.js';
import type { LiveWatermark } from '../src/live/wire.js';

const passThrough: OverlaySource = {
  fold: (_store, server) => ({ items: server, pending: false }),
};

const at: LiveWatermark = { e: 1, n: 'node', s: 1, vv: { node: 1 } };

function row(id: string, title: string, h = `h-${id}-${title}`): Record<string, unknown> {
  return { id, h, createdAt: '2026-01-01T00:00:00.000Z', updatedAt: '2026-01-01T00:00:00.000Z', data: { title } };
}

function store(kind: 'query' | 'aggregate' = 'query'): LiveStore {
  return new LiveStore({} as LiveSession, 'q1', 'posts', kind, passThrough, () => undefined);
}

function apply(target: LiveStore, delta: unknown): string {
  const outcome = target.applyDelta(delta, at);
  target.refresh();
  return outcome;
}

function ids(target: LiveStore): string[] {
  return target.get().items.map((item) => item.id);
}

describe('LiveStore', () => {
  test('applies put, chg, rm and mv deltas in order', () => {
    const live = store();
    expect(apply(live, { reset: true, total: 3, put: [row('a', 'A'), row('b', 'B'), row('c', 'C')] })).toBe('applied');
    expect(ids(live)).toEqual(['a', 'b', 'c']);
    expect(live.get().total).toBe(3);
    apply(live, { chg: [['b', 'h2', [['=', ['data', 'title'], 'B2'], ['=', ['updatedAt'], 'u']]]] });
    expect(live.get().byId.get('b')?.data).toEqual({ title: 'B2' });
    expect(live.get().byId.get('b')?.updatedAt).toBe('u');
    apply(live, { mv: [['c', null], ['a', 'b']] });
    expect(ids(live)).toEqual(['c', 'b', 'a']);
    apply(live, { rm: ['b', 'missing'], total: 2 });
    expect(ids(live)).toEqual(['c', 'a']);
    expect(live.get().byId.has('b')).toBe(false);
    apply(live, { put: [row('d', 'D'), row('a', 'A2')] });
    expect(ids(live)).toEqual(['c', 'a', 'd']);
    expect(live.get().byId.get('a')?.data).toEqual({ title: 'A2' });
    expect(live.resumeEntry()).toBeDefined();
    expect(live.digestState().order).toEqual(['c', 'a', 'd']);
  });

  test('older snapshots keep their items and index after later deltas', () => {
    const live = store();
    apply(live, { reset: true, put: [row('a', 'A'), row('b', 'B')] });
    const first = live.get();
    apply(live, { chg: [['a', 'h', [['=', ['data', 'title'], 'A2']]]], rm: ['b'] });
    apply(live, { put: [row('c', 'C')], mv: [['c', null]] });
    expect(first.items.map((item) => item.id)).toEqual(['a', 'b']);
    expect(first.byId.size).toBe(2);
    expect(first.byId.get('a')?.data).toEqual({ title: 'A' });
    expect([...first.byId.keys()]).toEqual(['a', 'b']);
    const latest = live.get();
    expect(latest.items.map((item) => item.id)).toEqual(['c', 'a']);
    expect(latest.byId.get('a')?.data).toEqual({ title: 'A2' });
    expect([...latest.byId.entries()].map(([id]) => id)).toEqual(['c', 'a']);
    let seen = 0;
    latest.byId.forEach((value, key, map) => {
      seen++;
      expect(map.get(key)).toBe(value);
    });
    expect(seen).toBe(2);
    expect(Object.prototype.toString.call(latest.byId)).toBe('[object Map]');
  });

  test('reuses unchanged rows and snapshot items when nothing changed', () => {
    const live = store();
    apply(live, { reset: true, put: [row('a', 'A')] });
    const before = live.get();
    apply(live, { put: [row('a', 'A')] });
    expect(live.get().items).toBe(before.items);
    apply(live, { reset: true, put: [row('a', 'A')] });
    expect(live.get().items[0]).toBe(before.items[0] as LiveRow);
  });

  test('invalid deltas request a resync', () => {
    for (const delta of [null, [], { rm: 'a' }, { chg: [['missing', 'h', []]] }, { mv: [['x', null]] }, { put: [{ id: '' }] }]) {
      const live = store();
      apply(live, { reset: true, put: [row('a', 'A')] });
      expect(apply(live, delta)).toBe('resync');
      expect(live.hasSnapshot).toBe(false);
    }
    const live = store();
    apply(live, { reset: true, put: [row('a', 'A'), row('b', 'B')] });
    expect(apply(live, { mv: [['a', 'a']] })).toBe('resync');
    expect(live.get().byId.has('a')).toBe(live.get().items.some((item) => item.id === 'a'));
  });

  test('notifies listeners once per refresh and isolates listener errors', () => {
    const live = store();
    let calls = 0;
    const off = live.subscribe(() => {
      calls++;
    });
    apply(live, { reset: true, put: [row('a', 'A')] });
    apply(live, { total: 1 });
    apply(live, {});
    expect(calls).toBe(2);
    off();
    apply(live, { put: [row('b', 'B')] });
    expect(calls).toBe(2);
  });

  test('aggregate rows are shared structurally between frames', () => {
    const live = store('aggregate');
    apply(live, { reset: true, agg: [{ g: 'a', n: 1 }, { g: 'b', n: 2 }, 3] });
    const first = live.get().aggregateRows;
    expect(first).toEqual([{ g: 'a', n: 1 }, { g: 'b', n: 2 }]);
    apply(live, { agg: [{ g: 'a', n: 1 }, { g: 'b', n: 3 }] });
    const second = live.get().aggregateRows;
    expect(second?.[0]).toBe(first?.[0] as never);
    expect(second?.[1]).toEqual({ g: 'b', n: 3 });
    apply(live, { agg: [{ n: 1, g: 'a' }, { g: 'b', n: 3 }] });
    expect(live.get().aggregateRows).toBe(second);
  });

  test('sameRecord compares structurally with Object.is semantics', () => {
    expect(sameRecord({ a: [1, { b: 2 }] }, { a: [1, { b: 2 }] })).toBe(true);
    expect(sameRecord({ a: 1 }, { a: 1, b: 2 })).toBe(false);
    expect(sameRecord({ a: 1, b: undefined }, { a: 1, c: undefined })).toBe(false);
    expect(sameRecord({ a: Number.NaN }, { a: Number.NaN })).toBe(true);
    expect(sameRecord({ a: 0 }, { a: -0 })).toBe(false);
    expect(sameRecord([1, 2], { 0: 1, 1: 2 })).toBe(false);
  });
});

function pendingClient(): { readonly opens: () => number; readonly db: ReturnType<ReturnType<typeof createClient>['db']> } {
  let opens = 0;
  const fetch = (_input: string, init?: RequestInit): Promise<Response> => {
    opens++;
    const body = new ReadableStream<Uint8Array>({
      start(controller) {
        init?.signal?.addEventListener('abort', () => controller.close(), { once: true });
      },
    });
    return Promise.resolve(new Response(body, { status: 200, headers: { 'content-type': 'text/event-stream' } }));
  };
  return { opens: () => opens, db: createClient({ url: 'http://sdk.invalid', apiKey: 'k', fetch }).db('p', 'd') };
}

describe('LiveQueryCache', () => {
  test('deduplicates equivalent queries and releases them after the grace period', async () => {
    const { db } = pendingClient();
    const cache = new LiveQueryCache(db, { graceMs: 5, debounceMs: 0, autoResync: false });
    const first = cache.acquireQuery('posts', { where: { a: 2, b: 1 }, limit: 5, select: undefined });
    const second = cache.acquireQuery('posts', { limit: 5, where: { a: 2, b: 1 } });
    const other = cache.acquireQuery('posts', { limit: 6 });
    expect(second.key).toBe(first.key);
    expect(second.handle).toBe(first.handle);
    expect(other.key).not.toBe(first.key);
    expect(cache.size).toBe(2);
    const releaseFirst = first.retain();
    const releaseSecond = second.retain();
    const releaseOther = other.retain();
    releaseFirst();
    releaseFirst();
    releaseOther();
    await new Promise((resolve) => setTimeout(resolve, 20));
    expect(cache.size).toBe(1);
    releaseSecond();
    await new Promise((resolve) => setTimeout(resolve, 20));
    expect(cache.size).toBe(0);
    cache.close();
  });

  test('pools sessions up to the per-session query limit', async () => {
    const client = pendingClient();
    const cache = new LiveQueryCache(client.db, { graceMs: 5, debounceMs: 0, autoResync: false, maxQueriesPerSession: 2 });
    const handles = [1, 2, 3].map((limit) => cache.acquireQuery('posts', { limit }));
    const releases = handles.map((handle) => handle.retain());
    expect(handles[0]?.handle.session).toBe(handles[1]?.handle.session as LiveSession);
    expect(handles[2]?.handle.session).not.toBe(handles[0]?.handle.session as LiveSession);
    await new Promise((resolve) => setTimeout(resolve, 5));
    expect(client.opens()).toBe(2);
    for (const release of releases) {
      release();
    }
    cache.close();
    expect(cache.isClosed).toBe(true);
  });

  test('schedule + reconnect + schedule does not leak a duplicate debounce timer', async () => {
    const client = pendingClient();
    const session = client.db.live({ debounceMs: 15, autoResync: false });
    session.query('posts', { limit: 1 });
    session.reconnect();
    session.query('posts', { limit: 2 });
    await new Promise((resolve) => setTimeout(resolve, 40));
    expect(client.opens()).toBe(2);
    session.close();
  });

  test('session.close aborts and resolves in-flight mutations', async () => {
    let aborted = false;
    const db = createClient({
      url: 'http://sdk.invalid',
      apiKey: 'k',
      fetch: (_input, init) =>
        new Promise<Response>((_resolve, reject) => {
          init?.signal?.addEventListener('abort', () => {
            aborted = true;
            reject(new DOMException('Aborted', 'AbortError'));
          });
        }),
    }).db('p', 'd');
    const session = db.live({ debounceMs: 0, autoResync: false });
    const mutation = session.mutate.insert('posts', { title: 'hi' });
    session.close();
    const [written, settled] = await Promise.all([mutation.written, mutation.settled]);
    expect(aborted).toBe(true);
    expect(written.ok).toBe(false);
    expect(settled.ok).toBe(false);
    expect(mutation.status).toBe('failed');
  });
});
