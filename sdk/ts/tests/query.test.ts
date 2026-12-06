import { describe, expect, test } from 'bun:test';
import { mergeUnsetPatch } from '../src/collection.js';
import { canonicalKey } from '../src/live/cache.js';
import { QueryBuilder, type QueryExecutor } from '../src/query.js';
import type { CollectionShape } from '../src/schema.js';
import type { QueryRequest } from '../src/types.js';

type Shape = CollectionShape;

const requests: QueryRequest[] = [];

const executor: QueryExecutor = (request) => {
  requests.push(request);
  return Promise.resolve({ ok: true, data: { items: [{ id: 'a' }], total: 1, nextCursor: null } } as never);
};

function builder(): QueryBuilder<Shape> {
  return new QueryBuilder<Shape>(executor);
}

describe('QueryBuilder', () => {
  test('builds the canonical request shape for a chained query', () => {
    const request = builder()
      .whereEq('category', 'cat-1')
      .whereGte('score', 3)
      .whereLt('views', 900)
      .whereIsNotNull('title')
      .sort('score', 'desc')
      .sort('views', 'asc')
      .limit(20)
      .offset(2)
      .toRequest();
    expect(JSON.stringify(request)).toBe(
      '{"where":{"op":"And","children":[{"op":"Eq","field":"category","value":"cat-1"},{"op":"Gte","field":"score","value":3},{"op":"Lt","field":"views","value":900},{"op":"IsNull","field":"title","value":false}]},"sort":[{"field":"score","direction":"Desc"},{"field":"views","direction":"Asc"}],"limit":20,"offset":2}',
    );
  });

  test('a single clause is not wrapped and an empty builder sends an empty request', () => {
    expect(builder().whereEq('a', null).toRequest()).toEqual({ where: { op: 'Eq', field: 'a', value: null } });
    expect(builder().toRequest()).toEqual({});
    expect(builder().whereIsNull('a').toRequest()).toEqual({ where: { op: 'IsNull', field: 'a' } });
  });

  test('or, not and relation clauses combine like sequential combine()', () => {
    const request = builder().where('a', 'eq', 1).or('b', 'eq', 2).where('c', 'gt', 3).not({ d: 4 }).whereRelation('author').toRequest();
    expect(request.where).toEqual({
      op: 'And',
      children: [
        { op: 'Or', children: [{ op: 'Eq', field: 'a', value: 1 }, { op: 'Eq', field: 'b', value: 2 }] },
        { op: 'Gt', field: 'c', value: 3 },
        { op: 'Not', children: [{ op: 'Eq', field: 'd', value: 4 }] },
        { op: 'Relation', relationName: 'author' },
      ],
    });
  });

  test('an initial And filter is extended instead of nested', () => {
    const request = builder()
      .where({ op: 'And', children: [{ op: 'Eq', field: 'x', value: 1 }] })
      .whereIn('y', [1, 2])
      .toRequest();
    expect(request.where).toEqual({
      op: 'And',
      children: [
        { op: 'Eq', field: 'x', value: 1 },
        { op: 'In', field: 'y', value: [1, 2] },
      ],
    });
  });

  test('builders are immutable and safe to branch', () => {
    const base = builder().whereEq('a', 1).sort('a');
    const left = base.whereEq('b', 2).limit(5);
    const right = base.whereEq('c', 3).sort('c', 'desc');
    expect(base.toRequest()).toEqual({ where: { op: 'Eq', field: 'a', value: 1 }, sort: [{ field: 'a', direction: 'Asc' }] });
    expect(left.toRequest().where).toEqual({ op: 'And', children: [{ op: 'Eq', field: 'a', value: 1 }, { op: 'Eq', field: 'b', value: 2 }] });
    expect(right.toRequest().sort).toEqual([
      { field: 'a', direction: 'Asc' },
      { field: 'c', direction: 'Desc' },
    ]);
    expect(left.toRequest().limit).toBe(5);
    expect(right.toRequest().limit).toBeUndefined();
    const first = left.toRequest();
    const second = left.toRequest();
    expect(first).toEqual(second);
    expect(first.sort).not.toBe(second.sort);
  });

  test('select, include, cursor and includeTotal are carried through', () => {
    const request = builder()
      .select('title', 'score')
      .include('author', { as: 'writer', limit: 1 })
      .cursor('abc')
      .includeTotal()
      .toRequest();
    expect(request).toEqual({
      include: [{ relation: 'author', as: 'writer', limit: 1 }],
      select: ['title', 'score'],
      cursor: 'abc',
      includeTotal: true,
    });
    expect(builder().cursor('').cursor(null).toRequest()).toEqual({});
  });

  test('the QueryState constructor still seeds the builder', () => {
    const seeded = new QueryBuilder<Shape>(executor, {
      where: { op: 'Eq', field: 'a', value: 1 },
      sort: [{ field: 'z', direction: 'Desc' }],
      include: [],
      select: undefined,
      limit: 3,
      offset: undefined,
    });
    expect(seeded.whereEq('b', 2).sort('y').toRequest()).toEqual({
      where: { op: 'And', children: [{ op: 'Eq', field: 'a', value: 1 }, { op: 'Eq', field: 'b', value: 2 }] },
      sort: [
        { field: 'z', direction: 'Desc' },
        { field: 'y', direction: 'Asc' },
      ],
      limit: 3,
    });
  });

  test('first() asks for one row without a total', async () => {
    requests.length = 0;
    const result = await builder().whereEq('a', 1).limit(50).first();
    expect(result.ok && result.data?.id).toBe('a');
    expect(requests[0]).toEqual({ where: { op: 'Eq', field: 'a', value: 1 }, limit: 1, includeTotal: false });
  });

  test('dates and shorthand filters are normalized', () => {
    const when = new Date('2026-01-02T03:04:05.000Z');
    expect(builder().whereGt('at', when).toRequest().where).toEqual({ op: 'Gt', field: 'at', value: '2026-01-02T03:04:05.000Z' });
    expect(builder().where({ score: { gte: 1, lt: 5 } }).toRequest().where).toEqual({
      op: 'And',
      children: [
        { op: 'Gte', field: 'score', value: 1 },
        { op: 'Lt', field: 'score', value: 5 },
      ],
    });
  });
});

describe('mergeUnsetPatch', () => {
  test('merges and deduplicates without mutating the caller patch', () => {
    const patch = { title: 'x', $unset: ['a', 'b'] };
    const merged = mergeUnsetPatch(patch, ['b', 'c']);
    expect(merged).toEqual({ ok: true, data: { title: 'x', $unset: ['a', 'b', 'c'] } });
    expect(patch.$unset).toEqual(['a', 'b']);
    expect(mergeUnsetPatch(patch, undefined)).toEqual({ ok: true, data: patch });
  });

  test('validates entries', () => {
    expect(mergeUnsetPatch({ $unset: 'a' }, undefined).ok).toBe(false);
    expect(mergeUnsetPatch({ a: 1 }, ['  ']).ok).toBe(false);
    expect(mergeUnsetPatch({ a: 1 }, [1 as unknown as string]).ok).toBe(false);
  });

  test('ignores an inherited $unset from a polluted prototype', () => {
    const proto = Object.prototype as Record<string, unknown>;
    proto['$unset'] = ['owned'];
    try {
      const patch = { title: 'x' };
      expect(mergeUnsetPatch(patch, undefined)).toEqual({ ok: true, data: patch });
      const merged = mergeUnsetPatch(patch, ['a']);
      expect(merged.ok && Object.hasOwn(merged.data, '$unset') ? (merged.data as { $unset: string[] }).$unset : null).toEqual(['a']);
    } finally {
      delete proto['$unset'];
    }
  });
});

describe('canonicalKey', () => {
  test('is stable under key order and skips undefined object values', () => {
    expect(canonicalKey('query', 'posts', { b: 1, a: { d: 2, c: undefined } })).toBe(canonicalKey('query', 'posts', { a: { d: 2 }, b: 1 }));
    expect(canonicalKey('query', 'posts')).toBe('"query":"posts"');
  });

  test('distinguishes undefined from null inside arrays', () => {
    expect(canonicalKey('q', 'c', [undefined])).not.toBe(canonicalKey('q', 'c', [null]));
    expect(canonicalKey('q', 'c', [undefined])).toBe(canonicalKey('q', 'c', [undefined]));
  });

  test('encodes dates, regexps, maps and sets by value', () => {
    expect(canonicalKey('q', 'c', new Date(0))).toBe(canonicalKey('q', 'c', '1970-01-01T00:00:00.000Z'));
    expect(canonicalKey('q', 'c', /a/g)).not.toBe(canonicalKey('q', 'c', /b/g));
    expect(canonicalKey('q', 'c', /a/g)).toBe(canonicalKey('q', 'c', /a/g));
    expect(canonicalKey('q', 'c', new Map([['a', 1], ['b', 2]]))).toBe(canonicalKey('q', 'c', new Map([['b', 2], ['a', 1]])));
    expect(canonicalKey('q', 'c', new Map([['a', 1]]))).not.toBe(canonicalKey('q', 'c', new Map([['a', 2]])));
    expect(canonicalKey('q', 'c', new Set([1, 2]))).toBe(canonicalKey('q', 'c', new Set([2, 1])));
    expect(canonicalKey('q', 'c', new Set([1]))).not.toBe(canonicalKey('q', 'c', {}));
  });

  test('gives distinct symbols with equal descriptions distinct keys', () => {
    const one = Symbol('s');
    const two = Symbol('s');
    expect(canonicalKey('q', 'c', [one])).not.toBe(canonicalKey('q', 'c', [two]));
    expect(canonicalKey('q', 'c', [one])).toBe(canonicalKey('q', 'c', [one]));
    expect(canonicalKey('q', 'c', [Symbol.for('k')])).toBe(canonicalKey('q', 'c', [Symbol.for('k')]));
  });

  test('handles cycles and functions', () => {
    const cyclic: Record<string, unknown> = { a: 1 };
    cyclic['self'] = cyclic;
    expect(canonicalKey('q', 'c', cyclic)).toContain('#cycle');
    const fn = (): void => undefined;
    expect(canonicalKey('q', 'c', { fn })).toBe(canonicalKey('q', 'c', { fn }));
    expect(canonicalKey('q', 'c', { fn })).not.toBe(canonicalKey('q', 'c', { fn: (): void => undefined }));
  });
});
