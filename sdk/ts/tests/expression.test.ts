import { describe, expect, test } from 'bun:test';
import { tryQueryGetQuery } from '../src/canonical-query.js';
import { expr } from '../src/expression.js';
import { filter, isCanonicalFilter, resolveFilter } from '../src/filter.js';
import { toAggregateBody, toQueryBody } from '../src/query-body.js';
import { QueryBuilder, checkAggregateAnswer, toAggregateRequest, type QueryExecutor } from '../src/query.js';
import type { CollectionShape } from '../src/schema.js';
import type { FilterNode } from '../src/types.js';

const executor: QueryExecutor = () => Promise.resolve({ ok: true, data: { items: [], total: 0, limit: 50, offset: 0 } } as never);

function builder(): QueryBuilder<CollectionShape> {
  return new QueryBuilder<CollectionShape>(executor);
}

describe('expressions', () => {
  test('the builder writes the wire nodes', () => {
    expect(expr.mul(expr.field('qty'), expr.value(5))).toEqual({ op: 'Mul', args: [{ field: 'qty' }, { value: 5 }] });
    expect(expr.value('2026-01-01T00:00:00Z', 'datetime')).toEqual({ value: '2026-01-01T00:00:00Z', type: 'DateTime' });
    expect(expr.value(new Date('2026-01-02T00:00:00.000Z'))).toEqual({ value: '2026-01-02T00:00:00.000Z', type: 'DateTime' });
    expect(expr.round(expr.field('p'), 2)).toEqual({ op: 'Round', args: [{ field: 'p' }, { value: 2 }] });
    expect(expr.month(expr.field('at'), 'America/Sao_Paulo')).toEqual({
      op: 'Month',
      args: [{ field: 'at' }, { value: 'America/Sao_Paulo' }],
    });
    expect(expr.dateTrunc(expr.field('at'), 'week')).toEqual({ op: 'DateTrunc', args: [{ field: 'at' }, { value: 'week' }] });
    expect(expr.dateAdd(expr.field('at'), expr.value(1), 'month')).toEqual({
      op: 'DateAdd',
      args: [{ field: 'at' }, { value: 1 }, { value: 'month' }],
    });
    expect(expr.now()).toEqual({ op: 'Now', args: [] });
    expect(expr.if(filter.gt('qty', 1), expr.value('many'), expr.value('one'))).toEqual({
      op: 'If',
      args: [{ op: 'Gt', field: 'qty', value: 1 }, { value: 'many' }, { value: 'one' }],
    });
  });

  test('filter helpers compare expressions and pass args nodes through shorthand', () => {
    const fields = filter.compareFields('gt', 'qty', 'cap');
    expect(fields).toEqual({ op: 'Gt', args: [{ field: 'qty' }, { field: 'cap' }] });
    expect(filter.compare('in', expr.field('n'), expr.value([1, 2]))).toEqual({ op: 'In', args: [{ field: 'n' }, { value: [1, 2] }] });
    expect(filter.between('qty', 3, 5)).toEqual({ op: 'Between', field: 'qty', value: [3, 5] });
    expect(filter.betweenExpressions(expr.field('a'), expr.value(1), expr.field('b'))).toEqual({
      op: 'Between',
      args: [{ field: 'a' }, { value: 1 }, { field: 'b' }],
    });
    expect(filter.isEmpty('tags')).toEqual({ op: 'IsEmpty', field: 'tags' });
    expect(filter.isMissing('f')).toEqual({ op: 'Eq', args: [{ op: 'TypeOf', args: [{ field: 'f' }] }, { value: 'missing' }] });
    expect(filter.isJsonNull('f')).toEqual({ op: 'Eq', args: [{ op: 'TypeOf', args: [{ field: 'f' }] }, { value: 'null' }] });
    expect(isCanonicalFilter(fields)).toBe(true);
    expect(resolveFilter(fields)).toBe(fields);
    expect(resolveFilter({ $and: [fields as never, { sku: 'a' }] })).toEqual({
      op: 'And',
      children: [fields, { op: 'Eq', field: 'sku', value: 'a' }],
    });
    expect(resolveFilter({ op: 'IsEmpty', field: 'tags' } as FilterNode)).toEqual({ op: 'IsEmpty', field: 'tags' });
    expect(resolveFilter({ qty: { gte: 1 } })).toEqual({ op: 'Gte', field: 'qty', value: 1 });
  });

  test('computed select and expression sort reach the body and never the GET query string', () => {
    const revenue = expr.mul(expr.field('qty'), expr.field('price'));
    const request = builder().select('sku', { as: 'revenue', expr: revenue }).sort(revenue, 'desc').sort('id').toRequest();
    expect(request).toEqual({
      sort: [{ field: '', direction: 'Desc', expr: revenue }, { field: 'id', direction: 'Asc' }],
      select: ['sku'],
      computed: [{ as: 'revenue', expr: revenue }],
    });
    expect(toQueryBody(request)).toEqual({
      sort: [{ expr: revenue, direction: 'Desc' }, { field: 'id', direction: 'Asc' }],
      select: ['sku', { as: 'revenue', expr: revenue }],
    });
    const onlyComputed = builder().select({ as: 'r', expr: revenue }).toRequest();
    expect(onlyComputed).toEqual({ computed: [{ as: 'r', expr: revenue }] });
    expect(toQueryBody(onlyComputed)).toEqual({ select: [{ as: 'r', expr: revenue }] });
    const plain = builder().select('sku').sort('id').toRequest();
    expect(toQueryBody(plain)).toBe(plain);
    expect(tryQueryGetQuery(request)).toBeNull();
    expect(tryQueryGetQuery(builder().select('sku', { as: 'r', expr: revenue }).toRequest())).toBeNull();
    expect(tryQueryGetQuery(builder().sort(revenue).toRequest())).toBeNull();
    expect(tryQueryGetQuery(builder().select('sku').sort('id').toRequest())).toBe('?select=sku&sort=id');
  });

  test('aggregate input carries groups, metric expressions, having, sort, limit and cursor', () => {
    const month = expr.month(expr.field('sold_at'), 'America/Sao_Paulo');
    const request = toAggregateRequest({
      groupBy: ['sku', { as: 'month', expr: month }],
      metrics: [
        { as: 'revenue', function: 'sum', expr: expr.mul(expr.field('qty'), expr.field('price')) },
        { as: 'n', function: 'count' },
      ],
      having: { n: { gt: 1 } },
      sort: ['-revenue', { field: 'month' }],
      limit: 10,
      cursor: 'c1',
    });
    expect(toAggregateBody(request)).toEqual({
      groupBy: ['sku', { as: 'month', expr: month }],
      metrics: [
        { as: 'revenue', function: 'Sum', expr: { op: 'Mul', args: [{ field: 'qty' }, { field: 'price' }] } },
        { as: 'n', function: 'Count' },
      ],
      having: { op: 'Gt', field: 'n', value: 1 },
      sort: [{ field: 'revenue', direction: 'Desc' }, { field: 'month', direction: 'Asc' }],
      limit: 10,
      cursor: 'c1',
    });
    expect(request.groupBy).toEqual(['sku']);
    expect(request.groups).toEqual([{ as: 'month', expr: month }]);
    const ordered = toAggregateRequest({ groupBy: [{ as: 'm', expr: month }, 'sku'] });
    expect(ordered).toEqual({ groupBy: [], groups: [{ as: 'm', expr: month }, 'sku'] });
    expect(toAggregateBody(ordered)).toEqual({ groupBy: [{ as: 'm', expr: month }, 'sku'] });
    const plain = toAggregateRequest({ groupBy: ['sku'], cursor: null });
    expect(plain).toEqual({ groupBy: ['sku'] });
    expect(toAggregateBody(plain)).toBe(plain);
  });

  test('an aggregate answer with more rows than the limit is refused', () => {
    const rows = [{ n: 1 }, { n: 2 }];
    const refused = checkAggregateAnswer({ limit: 1 }, { rows });
    expect(refused.ok).toBe(false);
    expect(!refused.ok && refused.error.code).toBe('aggregate_option_ignored');
    const accepted = checkAggregateAnswer({ limit: 2 }, { rows, nextCursor: 'next' });
    expect(accepted.ok && accepted.data.nextCursor).toBe('next');
  });
});
