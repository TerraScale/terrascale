import { describe, expect, test } from 'bun:test';
import { isNewerBookmark, parseBookmark, type ParsedBookmark } from '../src/bookmark.js';
import { createClient } from '../src/client.js';
import { buildUrl, keyPath, pathOf, Transport } from '../src/http.js';

interface Captured {
  readonly url: string;
  readonly init: RequestInit;
}

function recorder(respond: (url: string) => Response = () => Response.json({ ok: true })): {
  readonly calls: Captured[];
  readonly fetch: (input: string, init?: RequestInit) => Promise<Response>;
} {
  const calls: Captured[] = [];
  return {
    calls,
    fetch: (input, init) => {
      calls.push({ url: input, init: init ?? {} });
      return Promise.resolve(respond(input));
    },
  };
}

function headerOf(call: Captured | undefined, name: string): string | null {
  return new Headers(call?.init.headers).get(name);
}

function referenceNewer(candidate: string, current: string | null): boolean {
  const parse = (text: string): { seq: bigint; hlc: bigint } => {
    const parts = text.split(':');
    return { seq: BigInt(parts[parts.length - 2] ?? '0'), hlc: BigInt(parts[parts.length - 1] ?? '0') };
  };
  if (current === null) {
    return true;
  }
  const a = parse(candidate);
  const b = parse(current);
  return a.hlc > b.hlc || (a.hlc === b.hlc && a.seq > b.seq);
}

describe('bookmarks', () => {
  test('parses node, seq and hlc with exact 64-bit precision', () => {
    const parsed = parseBookmark(' node-a:42:18446744073709551615 ');
    expect(parsed?.originNode).toBe('node-a');
    expect(parsed?.seq).toBe(42n);
    expect(parsed?.hlc).toBe(18446744073709551615n);
    expect(JSON.stringify(parsed)).toBe('{"originNode":"node-a","seq":"42","hlc":"18446744073709551615"}');
    expect(parseBookmark('a:b:1:2')?.originNode).toBe('a:b');
    expect(parseBookmark('n:007:0009')?.seq).toBe(7n);
  });

  test('rejects malformed bookmarks', () => {
    for (const raw of [null, undefined, '', '   ', 'n:1', ':1:2', 'n::2', 'n:1:', 'n:1:2x', 'n:-1:2', 'n:1:2.5', '1:2', ' :1:2']) {
      expect(parseBookmark(raw)).toBeNull();
    }
  });

  test('ordering matches a BigInt reference across random and boundary values', () => {
    const values = ['0', '1', '9', '10', '999999999999999', '1000000000000000', '9007199254740993', '1765000000000000000', '1765000000000000001', '18446744073709551615', '123456789012345678901234567890123', '0000123'];
    let state = 12345;
    const random = (): string => {
      state = (Math.imul(state, 1103515245) + 12345) >>> 0;
      const pick = values[state % values.length] ?? '0';
      return state % 3 === 0 ? `${pick}${state % 10}` : pick;
    };
    for (let index = 0; index < 4000; index++) {
      const left = `n${index % 3}:${random()}:${random()}`;
      const right = `m:${random()}:${random()}`;
      const a = parseBookmark(left) as ParsedBookmark;
      const b = parseBookmark(right) as ParsedBookmark;
      expect(isNewerBookmark(a, b)).toBe(referenceNewer(left, right));
      expect(isNewerBookmark(b, a)).toBe(referenceNewer(right, left));
    }
  });

  test('compares against plain object bookmarks', () => {
    const parsed = parseBookmark('n:5:100') as ParsedBookmark;
    expect(isNewerBookmark(parsed, { originNode: 'x', seq: 4n, hlc: 100n })).toBe(true);
    expect(isNewerBookmark({ originNode: 'x', seq: 1n, hlc: 101n }, parsed)).toBe(true);
    expect(isNewerBookmark(parsed, null)).toBe(true);
  });

  test('the transport forwards only newer bookmarks', async () => {
    const bookmarks = ['n:5:100', 'n:4:100', 'n:1:99', 'n:6:100', 'bad'];
    let index = 0;
    const fake = recorder(() => new Response('{}', { headers: { 'x-terrascale-bookmark': bookmarks[index++] ?? 'bad' } }));
    const client = createClient({ url: 'http://sdk.invalid', apiKey: 'k', fetch: fake.fetch });
    const db = client.db('p', 'd');
    for (let call = 0; call < bookmarks.length; call++) {
      await db.collection('posts').get('x');
    }
    expect(headerOf(fake.calls[1], 'x-terrascale-bookmark')).toBe('n:5:100');
    expect(headerOf(fake.calls[3], 'x-terrascale-bookmark')).toBe('n:5:100');
    expect(headerOf(fake.calls[4], 'x-terrascale-bookmark')).toBe('n:6:100');
  });
});

describe('transport', () => {
  test('an empty token never falls back to the API key', async () => {
    const fake = recorder();
    const client = createClient({ url: 'http://sdk.invalid/', token: '', apiKey: 'tsk_live', fetch: fake.fetch });
    const empty = await client.db('p', 'd').collection('posts').get('a');
    const scoped = await createClient({ url: 'http://sdk.invalid/', apiKey: 'tsk_live', fetch: fake.fetch }).withToken('').db('p', 'd').collection('posts').get('a');
    expect(empty.ok || scoped.ok).toBe(false);
    expect(fake.calls.length).toBe(0);
    await createClient({ url: 'http://sdk.invalid/', apiKey: 'tsk_live', fetch: fake.fetch }).db('p', 'd').collection('posts').get('a');
    expect(headerOf(fake.calls[0], 'authorization')).toBe('Bearer tsk_live');
    expect(fake.calls[0]?.url).toBe('http://sdk.invalid/projects/p/databases/d/collections/posts/documents/a');
  });

  test('a real token wins over the API key', async () => {
    const fake = recorder();
    await createClient({ url: 'http://sdk.invalid', token: 'jwt', apiKey: 'tsk', fetch: fake.fetch }).db('p', 'd').collection('c').get('a');
    expect(headerOf(fake.calls[0], 'authorization')).toBe('Bearer jwt');
  });

  test('timeouts above the timer limit do not fire immediately', async () => {
    const fake = recorder();
    const fetchWithDelay = async (input: string, init?: RequestInit): Promise<Response> => {
      await new Promise((resolve) => setTimeout(resolve, 15));
      if (init?.signal?.aborted === true) {
        throw new Error('aborted');
      }
      return fake.fetch(input, init);
    };
    for (const timeoutMs of [2 ** 31, Number.MAX_SAFE_INTEGER, Number.POSITIVE_INFINITY]) {
      const client = createClient({ url: 'http://sdk.invalid', apiKey: 'k', fetch: fetchWithDelay, timeoutMs });
      const result = await client.db('p', 'd').collection('c').get('a');
      expect(result.ok).toBe(true);
    }
  });

  test('short timeouts still time out', async () => {
    const client = createClient({
      url: 'http://sdk.invalid',
      apiKey: 'k',
      timeoutMs: 5,
      fetch: (_input, init) =>
        new Promise((_resolve, reject) => {
          init?.signal?.addEventListener('abort', () => reject(new Error('aborted')));
        }),
    });
    const result = await client.db('p', 'd').collection('c').get('a');
    expect(result.ok).toBe(false);
    expect(result.ok ? null : result.error.code).toBe('timeout');
  });

  test('JSON bodies are sent with a content type and errors become results', async () => {
    const fake = recorder(() => Response.json({ code: 'conflict', message: 'taken', requestId: 'r1' }, { status: 409 }));
    const result = await createClient({ url: 'http://sdk.invalid', apiKey: 'k', fetch: fake.fetch })
      .db('p', 'd')
      .collection('c')
      .insert({ title: 'x' });
    expect(headerOf(fake.calls[0], 'content-type')).toBe('application/json');
    expect(fake.calls[0]?.init.method).toBe('POST');
    expect(result.ok ? null : [result.error.code, result.error.status, result.error.requestId]).toEqual(['conflict', 409, 'r1']);
  });

  test('blank bodies with a positive content length are empty responses, never invalid JSON', async () => {
    const blank = () => new Response('   ', { headers: { 'content-type': 'application/json', 'content-length': '3' } });
    const client = createClient({ url: 'http://sdk.invalid', apiKey: 'k', fetch: recorder(blank).fetch });
    const streamed = await client.db('p', 'd').collection('c').get('a');
    expect(streamed.ok ? null : streamed.error.code).toBe('empty_response');
    const transport = new Transport({ baseUrl: 'http://sdk.invalid', fetch: recorder(blank).fetch }, { token: null, apiKey: 'k', bookmark: null });
    const direct = await transport.jsonWithHeaders('GET', '/p/d/collections/c/documents/a');
    expect(direct.ok ? null : direct.error.code).toBe('empty_response');
    const malformed = createClient({ url: 'http://sdk.invalid', apiKey: 'k', fetch: recorder(() => new Response('{"id":')).fetch });
    const broken = await malformed.db('p', 'd').collection('c').get('a');
    expect(broken.ok ? null : broken.error.code).toBe('invalid_json');
  });

  test('path helpers reject traversal and encode segments', () => {
    expect(pathOf('a b', 'c/d')).toBe('/a%20b/c%2Fd');
    expect(typeof pathOf('..')).toBe('object');
    expect(typeof pathOf('ok', '')).toBe('object');
    expect(buildUrl('http://x///', '/p', { a: '1 2', b: undefined, c: "it's" })).toBe("http://x/p?a=1+2&c=it%27s");
  });

  test('path helpers reject lone UTF-16 surrogates instead of throwing', () => {
    for (const segment of ['\ud800', '\udfff', 'a\ud800', 'a\ud83db', '\udc00a', 'ab\udbff', '\ud83d\ud83d']) {
      const path = pathOf('ok', segment);
      expect(typeof path).toBe('object');
      expect(typeof path === 'object' ? path.invalid.code : null).toBe('validation_error');
      expect(typeof path === 'object' ? path.invalid.message : '').toBe(`Invalid path segment ${JSON.stringify(segment)}: lone UTF-16 surrogates are not allowed.`);
      const key = keyPath(`folder/${segment}`);
      expect(typeof key === 'object' ? key.invalid.code : null).toBe('validation_error');
      expect(typeof key === 'object' ? key.invalid.message : '').toBe(`Invalid object key ${JSON.stringify(`folder/${segment}`)}: lone UTF-16 surrogates are not allowed.`);
    }
    expect(pathOf('a\ud83d\ude00b', '\ud83d\ude00', '\ud800\udc00', '\udbff\udfff')).toBe('/a%F0%9F%98%80b/%F0%9F%98%80/%F0%90%80%80/%F4%8F%BF%BF');
    expect(keyPath('\ud83d\ude00/\udbff\udfff')).toBe('%F0%9F%98%80/%F4%8F%BF%BF');
  });

  test('region hints pin apex baseUrl to regional origin and fall back on 5xx/network errors', async () => {
    const urls: string[] = [];
    let call = 0;
    const fetch = (input: string): Promise<Response> => {
      urls.push(input);
      call++;
      if (call === 1) {
        return Promise.resolve(Response.json({ id: 'a', data: {} }, { headers: { 'x-terrascale-regions': 'gru,fra' } }));
      }
      if (call === 2) {
        return Promise.resolve(Response.json({ id: 'a', data: {} }));
      }
      if (call === 3) {
        return Promise.resolve(new Response('bad gateway', { status: 502 }));
      }
      return Promise.resolve(Response.json({ id: 'a', data: {} }));
    };
    const client = createClient({ url: 'https://terrascale.tech', apiKey: 'k', fetch });
    const col = client.db('p', 'br').collection('items');
    expect((await col.get('a')).ok).toBe(true);
    expect((await col.get('a')).ok).toBe(true);
    expect((await col.get('a')).ok).toBe(true);
    expect(urls).toEqual([
      'https://terrascale.tech/projects/p/databases/br/collections/items/documents/a',
      'https://gru.terrascale.tech/projects/p/databases/br/collections/items/documents/a',
      'https://gru.terrascale.tech/projects/p/databases/br/collections/items/documents/a',
      'https://terrascale.tech/projects/p/databases/br/collections/items/documents/a',
    ]);
  });

  test('region hints do not rewrite localhost, IP, or already-prefixed hosts', async () => {
    for (const baseUrl of ['http://127.0.0.1:8080', 'http://localhost:8080', 'https://gru.terrascale.tech']) {
      const fake = recorder(() => Response.json({ id: 'a', data: {} }, { headers: { 'x-terrascale-regions': 'gru' } }));
      const col = createClient({ url: baseUrl, apiKey: 'k', fetch: fake.fetch }).db('p', 'd').collection('c');
      await col.get('a');
      await col.get('a');
      expect(fake.calls.map((c) => c.url)).toEqual([
        `${baseUrl}/projects/p/databases/d/collections/c/documents/a`,
        `${baseUrl}/projects/p/databases/d/collections/c/documents/a`,
      ]);
    }
  });

  test('region hint fallback does not replay non-idempotent writes on 5xx', async () => {
    const urls: string[] = [];
    let call = 0;
    const fetch = (input: string): Promise<Response> => {
      urls.push(input);
      call++;
      if (call === 1) {
        return Promise.resolve(Response.json({ id: 'a', data: {} }, { headers: { 'x-terrascale-regions': 'gru' } }));
      }
      if (call === 2) {
        return Promise.resolve(new Response('bad gateway', { status: 502 }));
      }
      return Promise.resolve(Response.json({ id: 'b', data: {} }, { status: 201 }));
    };
    const col = createClient({ url: 'https://terrascale.tech', apiKey: 'k', fetch }).db('p', 'br').collection('items');
    expect((await col.get('a')).ok).toBe(true);
    const inserted = await col.insert({ name: 'once' });
    expect(inserted.ok).toBe(false);
    expect(urls).toEqual([
      'https://terrascale.tech/projects/p/databases/br/collections/items/documents/a',
      'https://gru.terrascale.tech/projects/p/databases/br/collections/items/documents',
    ]);
  });

  test('aborting while tokenProvider resolves does not send fetch', async () => {
    let fetchCalls = 0;
    let releaseToken!: (value: string) => void;
    const client = createClient({
      url: 'http://sdk.invalid',
      getToken: () => new Promise<string>((resolve) => {
        releaseToken = resolve;
      }),
      fetch: () => {
        fetchCalls++;
        return Promise.resolve(Response.json({ id: 'a', data: {} }));
      },
    });
    const controller = new AbortController();
    const pending = client.db('p', 'd').collection('c').get('a', { signal: controller.signal });
    await Promise.resolve();
    controller.abort();
    releaseToken('tok1');
    const result = await pending;
    expect(result.ok).toBe(false);
    expect(result.ok ? null : result.error.kind).toBe('aborted');
    expect(fetchCalls).toBe(0);
  });

  test('a read token is used only for the user it was issued to when getToken switches users', async () => {
    const exp = Math.floor(Date.now() / 1000) + 3600;
    const payload = btoa(JSON.stringify({ p: 'p', s: 'read', exp })).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
    let user: string | null = 'ana';
    const sent: (string | null)[] = [];
    const client = createClient({
      url: 'http://sdk.invalid',
      getToken: () => user,
      fetch: (_input, init) => {
        const auth = new Headers(init?.headers).get('authorization');
        sent.push(auth);
        const headers = { 'x-terrascale-read-token': `v0.${payload}.${auth?.split('.').at(-1)?.replace('Bearer ', '') ?? 'none'}` };
        return Promise.resolve(Response.json({ id: 'a', createdAt: 'c', updatedAt: 'u', data: {} }, { headers }));
      },
    });
    const items = client.db('p', 'd').collection('c');
    for (const next of ['ana', 'ana', 'bob', 'bob', null]) {
      user = next;
      expect((await items.get('a')).ok).toBe(true);
    }
    expect(sent).toEqual(['Bearer ana', `Bearer v0.${payload}.ana`, 'Bearer bob', `Bearer v0.${payload}.bob`, null]);
  });

  test('in-flight read token response from old auth epoch is ignored after setToken', async () => {
    const exp = Math.floor(Date.now() / 1000) + 3600;
    const payload = btoa(JSON.stringify({ p: 'p', s: 'read', exp })).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '');
    const oldReadToken = `v0.${payload}.sig`;
    let releaseFirst!: (response: Response) => void;
    const authHeaders: (string | null)[] = [];
    const client = createClient({
      url: 'http://sdk.invalid',
      token: 'userA',
      fetch: (_input, init) => {
        authHeaders.push(new Headers(init?.headers).get('authorization'));
        if (authHeaders.length === 1) {
          return new Promise<Response>((resolve) => {
            releaseFirst = resolve;
          });
        }
        return Promise.resolve(Response.json({ id: 'b', data: {} }));
      },
    });
    const col = client.db('p', 'd').collection('c');
    const first = col.get('a');
    client.setToken('userB');
    releaseFirst(Response.json({ id: 'a', data: {} }, { headers: { 'x-terrascale-read-token': oldReadToken } }));
    expect((await first).ok).toBe(true);
    expect((await col.get('b')).ok).toBe(true);
    expect(authHeaders).toEqual(['Bearer userA', 'Bearer userB']);
  });
});
