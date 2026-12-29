import { describe, expect, test } from 'bun:test';
import { createClient, type FetchLike } from '../src/index.js';

function jsonResponse(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { 'content-type': 'application/json' },
  });
}

describe('queue auto-batching and edge cases', () => {
  test('first send goes single, overlapping sends batch without mixing idempotent flags', async () => {
    const calls: { url: string; count: number }[] = [];
    const fetchFn: FetchLike = async (url, init) => {
      const parsed = JSON.parse(String(init?.body ?? '{}')) as Record<string, unknown>;
      if (url.endsWith('/send')) {
        calls.push({ url: 'send', count: 1 });
        return jsonResponse({ id: `s-${calls.length}`, duplicate: false });
      }
      if (url.endsWith('/batch')) {
        const msgs = parsed['messages'] as unknown[];
        calls.push({ url: 'batch', count: msgs.length });
        return jsonResponse({ messages: msgs.map((_, i) => ({ id: `b-${calls.length}-${i}`, duplicate: false })) });
      }
      return jsonResponse({});
    };
    const client = createClient({ url: 'http://127.0.0.1:9', apiKey: 'k', fetch: fetchFn });
    const q = client.db('p', 'd').queue<{ i: number }>('jobs');
    const results = await Promise.all([
      q.send({ i: 0 }),
      q.send({ i: 1 }),
      q.send({ i: 2 }),
      q.send({ i: 3 }, { deduplicationId: 'k1' }),
      q.send({ i: 4 }, { deduplicationId: 'k2' }),
      q.send({ i: 5 }),
    ]);
    expect(results.every((r) => r.ok)).toBe(true);
    expect(calls[0]).toEqual({ url: 'send', count: 1 });
    expect(calls[1]).toEqual({ url: 'batch', count: 2 });
    expect(calls[2]).toEqual({ url: 'batch', count: 2 });
    expect(calls[3]).toEqual({ url: 'send', count: 1 });
    await client.close();
  });

  test('400 and 413 on batch fall back to single sends so only the bad item fails', async () => {
    const fetchFn: FetchLike = async (url, init) => {
      const parsed = JSON.parse(String(init?.body ?? '{}')) as Record<string, unknown>;
      if (url.endsWith('/batch')) {
        const msgs = parsed['messages'] as { body: { bad?: boolean } }[];
        if (msgs.some((m) => m.body.bad === true)) {
          return jsonResponse({ error: { code: 'validation_error', message: 'bad' } }, 413);
        }
        return jsonResponse({ messages: msgs.map((_, i) => ({ id: `b-${i}`, duplicate: false })) });
      }
      if (url.endsWith('/send')) {
        const b = parsed['body'] as { bad?: boolean; n?: number };
        if (b.bad === true) {
          return jsonResponse({ error: { code: 'payload_too_large', message: 'too big' } }, 413);
        }
        return jsonResponse({ id: `ok-${b.n ?? 0}`, duplicate: false });
      }
      return jsonResponse({});
    };
    const client = createClient({ url: 'http://127.0.0.1:9', apiKey: 'k', fetch: fetchFn });
    const q = client.db('p', 'd').queue<{ n?: number; bad?: boolean }>('jobs');
    const results = await Promise.all([
      q.send({ n: 0 }),
      q.send({ n: 1 }),
      q.send({ bad: true }),
      q.send({ n: 3 }),
    ]);
    expect(results[0]?.ok).toBe(true);
    expect(results[1]?.ok).toBe(true);
    expect(results[2]?.ok).toBe(false);
    if (results[2] && !results[2].ok) {
      expect(results[2].error.status).toBe(413);
    }
    expect(results[3]?.ok).toBe(true);
    await client.close();
  });

  test('autoBatch false and custom headers bypass batching', async () => {
    const urls: string[] = [];
    const fetchFn: FetchLike = async (url) => {
      urls.push(url.split('/').pop() ?? '');
      return jsonResponse({ id: `m-${urls.length}`, duplicate: false });
    };
    const client = createClient({ url: 'http://127.0.0.1:9', apiKey: 'k', fetch: fetchFn });
    const qOff = client.db('p', 'd').queue('jobs', { autoBatch: false });
    await Promise.all([qOff.send(1), qOff.send(2), qOff.send(3)]);
    expect(urls).toEqual(['send', 'send', 'send']);
    urls.length = 0;
    const qOn = client.db('p', 'd').queue('jobs');
    await Promise.all([
      qOn.send(1, { headers: { 'x-one': '1' } }),
      qOn.send(2, { timeoutMs: 5000 }),
    ]);
    expect(urls).toEqual(['send', 'send']);
    await client.close();
  });

  test('duplicate ack ids are never combined in one ack batch and lost returns lease_lost', async () => {
    const ackBatches: { id: string; lease: string }[][] = [];
    const fetchFn: FetchLike = async (url, init) => {
      const parsed = JSON.parse(String(init?.body ?? '{}')) as Record<string, unknown>;
      if (url.endsWith('/ack')) {
        return jsonResponse({ id: String(parsed['id']) });
      }
      if (url.endsWith('/ack/batch')) {
        const msgs = parsed['messages'] as { id: string; lease: string }[];
        ackBatches.push(msgs);
        return jsonResponse({ acknowledged: msgs.filter((m) => m.id !== 'm2').length, lost: msgs.some((m) => m.id === 'm2') ? ['m2'] : [] });
      }
      return jsonResponse({});
    };
    const client = createClient({ url: 'http://127.0.0.1:9', apiKey: 'k', fetch: fetchFn });
    const q = client.db('p', 'd').queue('jobs');
    const res = await Promise.all([
      q.ack({ id: 'm1', lease: 'l1' }),
      q.ack({ id: 'm2', lease: 'l2' }),
      q.ack({ id: 'm3', lease: 'l3' }),
      q.ack({ id: 'm2', lease: 'l2-dup' }),
    ]);
    expect(res[0]?.ok).toBe(true);
    expect(res[1]?.ok).toBe(false);
    if (res[1] && !res[1].ok) {
      expect(res[1].error.code).toBe('lease_lost');
      expect(res[1].error.status).toBe(409);
    }
    expect(res[2]?.ok).toBe(true);
    for (const batch of ackBatches) {
      const ids = batch.map((m) => m.id);
      expect(new Set(ids).size).toBe(ids.length);
    }
    await client.close();
  });

  test('replay rejects conflicting modes and empty ids', async () => {
    const client = createClient({ url: 'http://127.0.0.1:9', apiKey: 'k', fetch: async () => jsonResponse({ replayed: 0, notFound: [] }) });
    const q = client.db('p', 'd').queue('jobs');
    expect((await q.replay({ id: 'a', all: true } as never)).ok).toBe(false);
    expect((await q.replay({ id: 'a', ids: ['b'] } as never)).ok).toBe(false);
    expect((await q.replay({ ids: ['a', ''] })).ok).toBe(false);
    expect((await q.replay({ all: false } as never)).ok).toBe(false);
    await client.close();
  });

  test('metrics, errors, project listQueues, and project queueMetrics hit expected paths', async () => {
    const seen: string[] = [];
    const fetchFn: FetchLike = async (url) => {
      seen.push(url);
      return jsonResponse({ projectId: 'p', database: 'd', queue: 'jobs', queues: [], groups: [], series: [], scanned: 0, truncated: false });
    };
    const client = createClient({ url: 'http://127.0.0.1:9', apiKey: 'k', fetch: fetchFn });
    const q = client.db('p', 'd').queue('jobs');
    expect((await q.metrics({ range: '1h' })).ok).toBe(true);
    expect((await q.errors()).ok).toBe(true);
    expect((await client.projects.listQueues('p', { limit: 10, sort: 'depth' })).ok).toBe(true);
    expect((await client.projects.queueMetrics('p', { range: '24h', database: 'd' })).ok).toBe(true);
    expect(seen).toEqual([
      'http://127.0.0.1:9/projects/p/databases/d/queues/jobs/metrics?range=1h',
      'http://127.0.0.1:9/projects/p/databases/d/queues/jobs/errors',
      'http://127.0.0.1:9/projects/p/queues?limit=10&sort=depth',
      'http://127.0.0.1:9/projects/p/queue-metrics?range=24h&database=d',
    ]);
    await client.close();
  });

  test('close rejects subsequent sends immediately without hanging', async () => {
    const client = createClient({ url: 'http://127.0.0.1:9', apiKey: 'k', fetch: async () => jsonResponse({ id: 'x', duplicate: false }) });
    const q = client.db('p', 'd').queue('jobs');
    await client.close();
    const res = await q.send({ after: true });
    expect(res.ok).toBe(false);
    if (!res.ok) {
      expect(res.error.kind).toBe('aborted');
    }
  });
});
