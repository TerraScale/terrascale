import { describe, expect, test } from 'bun:test';
import { createClient, MAX_QUEUE_ERROR_LENGTH, type FetchLike } from '../src/index.js';

function jsonResponse(body: unknown, status = 200): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { 'content-type': 'application/json' },
  });
}

function delivery(id: string, body: unknown, expiresInMs = 30_000) {
  return {
    id,
    lease: `lease-${id}`,
    body,
    attempt: 1,
    enqueuedAt: new Date().toISOString(),
    expiresAt: new Date(Date.now() + expiresInMs).toISOString(),
  };
}

describe('native queue client', () => {
  test('send emits compact single-key JSON and validates limits', async () => {
    const seen: { url: string; body: string }[] = [];
    const fetchFn: FetchLike = async (url, init) => {
      seen.push({ url, body: String(init?.body ?? '') });
      return jsonResponse({ id: 'm1', duplicate: false });
    };
    const q = createClient({ url: 'http://127.0.0.1:9', apiKey: 'k', fetch: fetchFn }).db('p', 'd').queue<{ n: number }>('jobs');
    const res = await q.send({ n: 42 });
    expect(res.ok).toBe(true);
    expect(seen[0]?.url).toBe('http://127.0.0.1:9/projects/p/databases/d/queues/jobs/send');
    expect(seen[0]?.body).toBe('{"body":{"n":42}}');
  });

  test('a send without a deduplication id is repeated only when nothing was stored', async () => {
    for (const [code, calls] of [['queue_moving', 2], ['queue_owner_unavailable', 1]] as const) {
      let seen = 0;
      const fetchFn: FetchLike = async () => {
        seen++;
        return seen === 1
          ? new Response(JSON.stringify({ code, message: 'x' }), { status: 503, headers: { 'content-type': 'application/json', 'retry-after': '0' } })
          : jsonResponse({ id: 'm1', duplicate: false });
      };
      const q = createClient({ url: 'http://127.0.0.1:9', apiKey: 'k', fetch: fetchFn }).db('p', 'd').queue<{ n: number }>('jobs');
      const res = await q.send({ n: 1 });
      expect(res.ok).toBe(calls === 2);
      expect(seen).toBe(calls);
    }
  });

  test('sendBatch and sendBodiesBatch serialize batches cleanly', async () => {
    const bodies: string[] = [];
    const fetchFn: FetchLike = async (_url, init) => {
      bodies.push(String(init?.body ?? ''));
      return jsonResponse({ messages: [{ id: '1', duplicate: false }, { id: '2', duplicate: false }] });
    };
    const q = createClient({ url: 'http://127.0.0.1:9', apiKey: 'k', fetch: fetchFn }).db('p', 'd').queue<{ n: number }>('jobs');
    expect((await q.sendBatch([{ body: { n: 1 } }, { body: { n: 2 }, group: 'g1' }])).ok).toBe(true);
    expect((await q.sendBodiesBatch([{ n: 3 }, { n: 4 }])).ok).toBe(true);
    expect(bodies[0]).toBe('{"messages":[{"body":{"n":1}},{"body":{"n":2},"group":"g1"}]}');
    expect(bodies[1]).toBe('{"messages":[{"body":{"n":3}},{"body":{"n":4}}]}');
  });

  test('topics, settings, cancel and ackAndReceive use the expected requests', async () => {
    const seen: { method: string; path: string; body: string }[] = [];
    const answers: Record<string, unknown> = {
      publish: { queues: [{ queue: 'mail', id: 'm1', duplicate: false }] },
      batch: { messages: [{ queues: [] }, { queues: [{ queue: 'mail', id: 'm2', duplicate: true }] }] },
      topics: { topics: [{ topic: 'orders', queues: [{ queue: 'mail' }] }] },
      receive: { messages: [delivery('n1', { n: 1 })], acknowledged: 1, lost: ['m9'] },
      send: { id: 'm3', duplicate: false, replaced: 'm2' },
    };
    const fetchFn: FetchLike = async (url, init) => {
      const path = new URL(url).pathname.replace('/databases/d/', '');
      seen.push({ method: init?.method ?? 'GET', path, body: String(init?.body ?? '') });
      return jsonResponse(answers[path.split('/').at(-1) ?? ''] ?? { name: 'mail', paused: true });
    };
    const db = createClient({ url: 'http://127.0.0.1:9', apiKey: 'k', fetch: fetchFn }).db('d');
    const topic = db.topic<{ n: number }>('orders');
    const queue = db.queue<{ n: number }>('mail', { autoBatch: false });
    const last = (): string => {
      const call = seen.at(-1)!;
      return `${call.method} ${call.path} ${call.body}`;
    };

    await topic.subscribe(queue, { filter: { n: { gte: 1 } } });
    expect(last()).toBe('PUT topics/orders/queues/mail {"filter":{"n":{"gte":1}}}');
    const published = await topic.publish({ n: 1 }, { priority: 9, expiresInMs: 60_000 });
    expect(published.ok && published.data.queues[0]?.id).toBe('m1');
    expect(last()).toBe('POST topics/orders/publish {"body":{"n":1},"priority":9,"expiresInMs":60000}');
    const batch = await topic.publishBatch([{ body: { n: 1 } }, { body: { n: 2 }, deduplicationId: 'a' }]);
    expect(batch.ok && batch.data[1]?.queues[0]?.duplicate).toBe(true);
    const topics = await db.topics();
    expect(topics.ok && topics.data.topics[0]?.queues[0]?.queue).toBe('mail');
    await topic.unsubscribe('mail');
    expect(last()).toBe('DELETE topics/orders/queues/mail ');

    const exchange = await queue.ackAndReceive([{ id: 'm1', lease: 'l1' }], { limit: 250 });
    expect(exchange.ok && [exchange.data.acknowledged, exchange.data.lost, exchange.data.messages.length]).toEqual([1, ['m9'], 1]);
    expect(JSON.parse(seen.at(-1)!.body)).toEqual({ limit: 250, ack: [{ id: 'm1', lease: 'l1' }] });
    const sent = await queue.send({ n: 1 }, { deduplicationId: 'a', onDuplicate: 'replace' });
    expect(sent.ok && sent.data.replaced).toBe('m2');
    await queue.cancel('m3');
    expect(last()).toBe('DELETE queues/mail/messages/m3 ');
    await queue.pause();
    expect(last()).toBe('PATCH queues/mail {"paused":true}');
    const calls = seen.length;
    expect((await queue.send({ n: 1 }, { group: 'g', priority: 1 })).ok).toBe(false);
    expect((await topic.publishBatch([])).ok).toBe(false);
    expect(seen.length).toBe(calls);
  });

  test('consume reports finished messages with the next receive, and alone to an older server', async () => {
    for (const older of [false, true]) {
      const acked = new Set<string>();
      const alone: string[] = [];
      let handed = 0;
      const stop = new AbortController();
      const fetchFn: FetchLike = async (url, init) => {
        const body = JSON.parse(String(init?.body ?? '{}')) as { ack?: { id: string }[]; messages?: { id: string }[]; id?: string; limit?: number };
        if (url.endsWith('/receive')) {
          if (!older) for (const ref of body.ack ?? []) acked.add(ref.id);
          if (handed >= 1_000) await new Promise((resolve) => setTimeout(resolve, 5));
          const count = Math.min(body.limit ?? 1, 1_000 - handed);
          const messages = Array.from({ length: count }, () => delivery(`m${handed++}`, { n: 1 }));
          return jsonResponse(older || body.ack === undefined ? { messages } : { messages, acknowledged: body.ack.length, lost: [] });
        }
        for (const ref of body.messages ?? [{ id: body.id! }]) {
          acked.add(ref.id);
          alone.push(ref.id);
        }
        return jsonResponse(url.endsWith('/batch') ? { acknowledged: body.messages!.length, lost: [] } : { id: body.id });
      };
      const queue = createClient({ url: 'http://127.0.0.1:9', apiKey: 'k', fetch: fetchFn }).db('d').queue<{ n: number }>('jobs');
      let handled = 0;
      const outcome = await queue.consume(async () => {
        if (++handled === 1_000) stop.abort();
      }, { concurrency: 20, signal: stop.signal });
      expect(outcome.ok).toBe(true);
      expect([handled, acked.size]).toEqual([1_000, 1_000]);
      if (older) expect(alone.length).toBe(1_000);
    }
  });

  test('a stopped worker gives back what it did not start, one by one to an older server', async () => {
    for (const older of [false, true]) {
      const back: string[] = [];
      const calls: string[] = [];
      let handed = 0;
      const stop = new AbortController();
      const fetchFn: FetchLike = async (url, init) => {
        const body = JSON.parse(String(init?.body ?? '{}')) as { id?: string; limit?: number; messages?: { id: string }[] };
        const action = new URL(url).pathname.split('/queues/jobs/')[1]!;
        calls.push(action);
        if (action === 'receive') {
          await new Promise((resolve) => setTimeout(resolve, 5));
          return jsonResponse({ messages: Array.from({ length: body.limit ?? 1 }, () => delivery(`m${handed++}`, { n: 1 })) });
        }
        if (action === 'release' && older) {
          return jsonResponse({ code: 'not_found', message: 'x' }, 404);
        }
        if (action === 'release' || action === 'retry') {
          back.push(...(body.messages?.map(({ id }) => id) ?? [body.id!]));
          return jsonResponse({ id: body.id, released: body.messages?.length, lost: [] });
        }
        return jsonResponse({ acknowledged: body.messages?.length ?? 1, lost: [], id: body.id });
      };
      const queue = createClient({ url: 'http://127.0.0.1:9', apiKey: 'k', fetch: fetchFn }).db('d').queue<{ n: number }>('jobs');
      let handled = 0;
      const outcome = await queue.consume(async () => {
        if (++handled === 20) stop.abort();
      }, { concurrency: 4, signal: stop.signal });
      expect(outcome.ok).toBe(true);
      expect(new Set(back).size).toBe(back.length);
      expect(back.length + handled).toBe(handed);
      expect(calls.includes('retry')).toBe(older);
    }
  });

  test('ackBatch posts id+lease refs and parses lost ids', async () => {
    let sentUrl = '';
    let sentBody = '';
    const fetchFn: FetchLike = async (url, init) => {
      sentUrl = url;
      sentBody = String(init?.body ?? '');
      return jsonResponse({ acknowledged: 1, lost: ['m2'] });
    };
    const q = createClient({ url: 'http://127.0.0.1:9', apiKey: 'k', fetch: fetchFn }).db('p', 'd').queue('jobs');
    const empty = await q.ackBatch([]);
    expect(empty.ok).toBe(false);
    const bad = await q.ackBatch([{ id: 'm1', lease: '' }]);
    expect(bad.ok).toBe(false);
    const res = await q.ackBatch([
      { id: 'm1', lease: 'l1' },
      { id: 'm2', lease: 'l2' },
    ]);
    expect(res.ok).toBe(true);
    if (res.ok) {
      expect(res.data).toEqual({ acknowledged: 1, lost: ['m2'] });
    }
    expect(sentUrl).toBe('http://127.0.0.1:9/projects/p/databases/d/queues/jobs/ack/batch');
    expect(sentBody).toBe('{"messages":[{"id":"m1","lease":"l1"},{"id":"m2","lease":"l2"}]}');
  });

  test('consume batches acks, counts lost leases, retries failures with truncated error text', async () => {
    const ackBatches: { id: string; lease: string }[][] = [];
    const retries: { id: string; error?: string; delayMs?: number }[] = [];
    let receiveCount = 0;
    const fetchFn: FetchLike = async (url, init) => {
      const body = JSON.parse(String(init?.body ?? '{}')) as Record<string, unknown>;
      if (url.endsWith('/receive')) {
        receiveCount++;
        if (receiveCount === 1) {
          return jsonResponse({
            messages: [
              delivery('m1', { kind: 'ok' }),
              delivery('m2', { kind: 'ok' }),
              delivery('m3', { kind: 'throw' }),
              delivery('m4', { kind: 'retry' }),
            ],
          });
        }
        return jsonResponse({ messages: [] });
      }
      if (url.endsWith('/ack/batch')) {
        const msgs = body['messages'] as { id: string; lease: string }[];
        ackBatches.push(msgs);
        return jsonResponse({ acknowledged: msgs.length - 1, lost: ['m2'] });
      }
      if (url.endsWith('/retry')) {
        retries.push(body as { id: string; error?: string; delayMs?: number });
        return jsonResponse({ id: String(body['id']) });
      }
      return jsonResponse({});
    };
    const q = createClient({ url: 'http://127.0.0.1:9', apiKey: 'k', fetch: fetchFn }).db('p', 'd').queue<{ kind: string }>('jobs');
    const summary = await q.consume(
      (msg) => {
        if (msg.body.kind === 'throw') {
          throw new Error('x'.repeat(MAX_QUEUE_ERROR_LENGTH + 500));
        }
        if (msg.body.kind === 'retry') {
          return { retryDelayMs: 25 };
        }
        return undefined;
      },
      { concurrency: 4, maxMessages: 4, autoExtend: false, retryDelayMs: 10 },
    );
    expect(summary.ok).toBe(true);
    if (summary.ok) {
      expect(summary.data.received).toBe(4);
      expect(summary.data.acknowledged).toBe(1);
      expect(summary.data.leaseLost).toBe(1);
      expect(summary.data.failed).toBe(1);
      expect(summary.data.retried).toBe(2);
    }
    expect(ackBatches).toEqual([[{ id: 'm1', lease: 'lease-m1' }, { id: 'm2', lease: 'lease-m2' }]]);
    const thrownRetry = retries.find((r) => r.id === 'm3');
    expect(thrownRetry?.delayMs).toBe(10);
    expect(thrownRetry?.error?.length).toBe(MAX_QUEUE_ERROR_LENGTH);
    const manualRetry = retries.find((r) => r.id === 'm4');
    expect(manualRetry?.delayMs).toBe(25);
  });

  test('consume prefetches next batch, extends waiting lease, and skips lost prefetched message', async () => {
    let receiveCalls = 0;
    const extended: string[] = [];
    const handled: string[] = [];
    const acked: string[] = [];
    let releaseFirst!: () => void;
    const firstGate = new Promise<void>((resolve) => {
      releaseFirst = resolve;
    });
    const fetchFn: FetchLike = async (url, init) => {
      const body = JSON.parse(String(init?.body ?? '{}')) as Record<string, unknown>;
      if (url.endsWith('/receive')) {
        receiveCalls++;
        if (receiveCalls === 1) {
          return jsonResponse({ messages: [delivery('p1', 'a', 800)] });
        }
        if (receiveCalls === 2) {
          return jsonResponse({ messages: [delivery('p2', 'b', 800)] });
        }
        return jsonResponse({ messages: [] });
      }
      if (url.endsWith('/extend')) {
        const id = String(body['id']);
        extended.push(id);
        if (id === 'p2') {
          return jsonResponse({ error: { code: 'lease_lost', message: 'gone' } }, 409);
        }
        return jsonResponse({ id, expiresAt: new Date(Date.now() + 30_000).toISOString() });
      }
      if (url.endsWith('/ack')) {
        acked.push(String(body['id']));
        return jsonResponse({ id: String(body['id']) });
      }
      return jsonResponse({});
    };
    const q = createClient({ url: 'http://127.0.0.1:9', apiKey: 'k', fetch: fetchFn }).db('p', 'd').queue<string>('jobs');
    const consuming = q.consume(
      async (msg) => {
        handled.push(msg.id);
        if (msg.id === 'p1') {
          await firstGate;
        }
      },
      { concurrency: 1, prefetch: 1, maxMessages: 2, autoExtend: true },
    );
    await new Promise((resolve) => setTimeout(resolve, 650));
    expect(receiveCalls).toBeGreaterThanOrEqual(2);
    expect(extended).toContain('p1');
    expect(extended).toContain('p2');
    releaseFirst();
    const res = await consuming;
    expect(res.ok).toBe(true);
    if (res.ok) {
      expect(res.data.acknowledged).toBe(1);
      expect(res.data.leaseLost).toBe(1);
    }
    expect(handled).toEqual(['p1']);
    expect(acked).toEqual(['p1']);
  });

  test('consume aborts cleanly, finishes running handlers, acks them, and drops unstarted prefetched messages', async () => {
    const controller = new AbortController();
    const acked: string[] = [];
    const handled: string[] = [];
    let releaseHandler!: () => void;
    const gate = new Promise<void>((resolve) => {
      releaseHandler = resolve;
    });
    const fetchFn: FetchLike = async (url, init) => {
      const body = JSON.parse(String(init?.body ?? '{}')) as Record<string, unknown>;
      if (url.endsWith('/receive')) {
        return jsonResponse({ messages: [delivery('s1', 1), delivery('s2', 2)] });
      }
      if (url.endsWith('/ack')) {
        acked.push(String(body['id']));
        return jsonResponse({ id: String(body['id']) });
      }
      return jsonResponse({});
    };
    const q = createClient({ url: 'http://127.0.0.1:9', apiKey: 'k', fetch: fetchFn }).db('p', 'd').queue<number>('jobs');
    const consuming = q.consume(
      async (msg) => {
        handled.push(msg.id);
        await gate;
      },
      { concurrency: 1, prefetch: 1, autoExtend: false, signal: controller.signal },
    );
    await new Promise((resolve) => setTimeout(resolve, 25));
    controller.abort();
    releaseHandler();
    const res = await consuming;
    expect(res.ok).toBe(true);
    if (res.ok) {
      expect(res.data.received).toBe(2);
      expect(res.data.acknowledged).toBe(1);
    }
    expect(handled).toEqual(['s1']);
    expect(acked).toEqual(['s1']);
  });
});
