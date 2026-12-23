import { afterAll, describe, expect, test } from 'bun:test';
import { createServer, type Socket } from 'node:net';
import { createClient } from '../src/client.js';
import { createJobQueue } from '../src/jobs.js';
import { createQueueClient } from '../src/queues.js';
import type { SdkResult } from '../src/result.js';

const DOCUMENT = { id: 'a', data: { n: 1 }, createdAt: '2026-01-01T00:00:00Z', updatedAt: '2026-01-01T00:00:00Z', deleted: true };
const SEEN = '2026-01-01T00:00:00Z';
const landed: { readonly method: string; readonly path: string; readonly key: string | null }[] = [];

const target = Bun.serve({
  port: 0,
  hostname: '127.0.0.1',
  fetch(request) {
    landed.push({ method: request.method, path: new URL(request.url).pathname, key: request.headers.get('authorization') });
    return Response.json(DOCUMENT);
  },
});
const origin = `http://localhost:${target.port}`;
let status = 301;
const source = Bun.serve({
  port: 0,
  hostname: '127.0.0.1',
  fetch(request) {
    const url = new URL(request.url);
    return new Response(null, { status, headers: { location: `${origin}${url.pathname}${url.search}` } });
  },
});
const url = `http://127.0.0.1:${source.port}`;

afterAll(async () => {
  await source.stop(true);
  await target.stop(true);
});

type Client = ReturnType<typeof createClient>;

const WRITES: Readonly<Record<string, (client: Client) => PromiseLike<SdkResult<unknown>>>> = {
  insert: (client) => client.db('d').collection('c').insert({ n: 1 }),
  update: (client) => client.db('d').collection('c').update('a', { n: 1 }),
  upsert: (client) => client.db('d').collection('c').upsert('a', { n: 1 }),
  'conditional upsert': (client) => client.db('d').collection('c').upsert('a', { n: 1 }, { expectedUpdatedAt: SEEN }),
  delete: (client) => client.db('d').collection('c').delete('a'),
  'bulk insert': (client) => client.db('d').collection('c').bulkInsert([{ n: 1 }]),
  'bulk update': (client) => client.db('d').collection('c').bulkUpdate({ n: 1 }, { n: 2 }),
  'bulk delete': (client) => client.db('d').collection('c').bulkDelete({ n: 1 }),
  'live insert': (client) => client.db('d').live().mutate.insert('c', { n: 1 }).written,
  'live delete': (client) => client.db('d').live().mutate.delete('c', 'a').written,
  enqueue: (client) => createQueueClient(client.db('d')).queue('q').enqueue({ n: 1 }),
  job: (client) => createJobQueue<{ mail: { n: number } }>(client.db('d')).schedule('mail', { n: 1 }),
  'put file': (client) => client.files('p').putObject('b', 'k', 'text'),
  'put file stream': (client) => client.files('p').putObject('b', 'k', new Blob(['text']).stream()),
  'delete file': (client) => client.files('p').deleteObject('b', 'k'),
  'create bucket': (client) => client.files('p').createBucket('b'),
};

describe('a redirect', () => {
  for (const code of [301, 302, 303, 307, 308]) {
    for (const [name, write] of Object.entries(WRITES)) {
      test(`${code} fails ${name} and names the address`, async () => {
        status = code;
        landed.length = 0;
        const result = await write(createClient({ url, apiKey: 'secret' }));
        expect(result.ok).toBe(false);
        expect(landed).toEqual([]);
        if (!result.ok) {
          expect(result.error.message).toBe(`This address redirects to ${origin}. Use that as the base URL.`);
          expect(result.error.code).toBe('redirected');
          expect(result.error.status).toBe(code);
          expect(result.error.outcomeUnknown).not.toBe(true);
        }
      });
    }

    test(`${code} is followed by a read without the key`, async () => {
      status = code;
      landed.length = 0;
      const result = await createClient({ url, apiKey: 'secret' }).db('d').collection('c').get('a');
      expect(result.ok).toBe(true);
      expect(landed).toEqual([{ method: 'GET', path: '/databases/d/collections/c/documents/a', key: null }]);
    });
  }

  test('that a custom fetch followed is not reported as saved', async () => {
    status = 307;
    const client = createClient({ url, apiKey: 'secret', fetch: (input, init) => fetch(input, { ...init, redirect: 'follow' }) });
    const result = await client.db('d').collection('c').insert({ n: 1 });
    expect(result.ok).toBe(false);
    expect(result.ok ? undefined : result.error.outcomeUnknown).toBe(true);
  });
});

test('a conditional write arrives once when the connection is lost', async () => {
  const arrived: string[] = [];
  const sockets = new Set<Socket>();
  const server = createServer((socket) => {
    sockets.add(socket);
    socket.on('error', () => undefined);
    socket.on('data', (data) => {
      const head = data.toString();
      if (head.startsWith('GET')) {
        const body = JSON.stringify(DOCUMENT);
        socket.write(`HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: ${body.length}\r\n\r\n${body}`);
      } else if (/^(PUT|DELETE)/.test(head)) {
        arrived.push(head.split(' ', 1)[0] ?? '');
        socket.end();
      }
    });
  });
  await new Promise<void>((done) => server.listen(0, '127.0.0.1', done));
  const address = server.address();
  const port = typeof address === 'object' && address !== null ? address.port : 0;
  const things = createClient({ url: `http://127.0.0.1:${port}`, apiKey: 'secret' }).db('d').collection('c');
  await things.get('a');
  expect((await things.upsert('a', { n: 1 }, { expectedUpdatedAt: SEEN })).ok).toBe(false);
  await things.get('a');
  expect((await things.delete('a', { expectedUpdatedAt: SEEN })).ok).toBe(false);
  expect(arrived).toEqual(['PUT', 'DELETE']);
  for (const socket of sockets) {
    socket.destroy();
  }
  server.close();
});
