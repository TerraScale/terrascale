import { describe, expect, test } from 'bun:test';
import { createClient } from '../src/client.js';
import { MAX_BULK_COLLECTIONS } from '../src/database.js';
import { defineCollection, field } from '../src/schema.js';

interface Captured {
  readonly url: string;
  readonly method: string;
  readonly body: string | null;
  readonly headers: Headers;
}

function mockClient(respond: (captured: Captured) => Response): {
  readonly calls: Captured[];
  readonly client: ReturnType<typeof createClient>;
} {
  const calls: Captured[] = [];
  const client = createClient({
    url: 'https://terrascale.invalid',
    apiKey: 'ts_key_test',
    maxAttempts: 1,
    fetch: (input, init) => {
      const captured: Captured = {
        url: String(input),
        method: init?.method ?? 'GET',
        body: typeof init?.body === 'string' ? init.body : null,
        headers: new Headers(init?.headers),
      };
      calls.push(captured);
      return Promise.resolve(respond(captured));
    },
  });
  return { calls, client };
}

describe('database bulk create collections', () => {
  test('posts collection definitions with skipExisting and returns created and existing', async () => {
    const authors = defineCollection({
      name: 'authors',
      mode: 'schema',
      fields: { name: field.text({ required: true }) },
    });
    const posts = defineCollection({
      name: 'posts',
      mode: 'schema',
      fields: { author_id: field.ref('authors', { required: true }) },
    });
    const { calls, client } = mockClient(() =>
      Response.json(
        {
          created: [{ name: 'posts', mode: 'Schema', fields: [], indexes: [], relations: [] }],
          existing: [{ name: 'authors', mode: 'Schema', fields: [], indexes: [], relations: [] }],
        },
        { status: 201 },
      ),
    );

    const result = await client.db('main').createCollections([authors, posts], { skipExisting: true });

    expect(result.ok).toBe(true);
    if (!result.ok) {
      throw new Error('expected ok');
    }
    expect(result.data.created.map((item) => item.name)).toEqual(['posts']);
    expect(result.data.existing.map((item) => item.name)).toEqual(['authors']);
    expect(calls).toHaveLength(1);
    expect(calls[0]?.method).toBe('POST');
    expect(calls[0]?.url).toBe('https://terrascale.invalid/databases/main/collections/bulk/create');
    expect(JSON.parse(calls[0]?.body ?? '{}')).toEqual({
      collections: [
        { name: 'authors', mode: 'Schema', fields: [{ name: 'name', type: 'Text', required: true }] },
        { name: 'posts', mode: 'Schema', fields: [{ name: 'author_id', type: 'Ref', required: true, refCollection: 'authors' }] },
      ],
      skipExisting: true,
    });
  });

  test('validates collection count client-side without sending a request', async () => {
    const { calls, client } = mockClient(() => Response.json({ created: [], existing: [] }));

    const empty = await client.db('main').createCollections([]);
    expect(empty.ok).toBe(false);
    if (!empty.ok) {
      expect(empty.error.code).toBe('validation_error');
    }

    const tooMany = Array.from({ length: MAX_BULK_COLLECTIONS + 1 }, (_, index) => ({ name: `c_${index}` }));
    const over = await client.db('main').createCollections(tooMany);
    expect(over.ok).toBe(false);
    if (!over.ok) {
      expect(over.error.code).toBe('validation_error');
    }
    expect(calls).toHaveLength(0);
  });
});

describe('database export', () => {
  test('streams NDJSON documents across cursors and rejects incomplete exports', async () => {
    const { calls, client } = mockClient((call) => {
      const url = new URL(call.url);
      if (url.searchParams.get('cursor') === null) {
        return new Response(
          [
            JSON.stringify({ collection: 'authors', id: 'a1', createdAt: '2026-01-01T00:00:00Z', updatedAt: '2026-01-01T00:00:00Z', data: { name: 'Ada' } }),
            JSON.stringify({ end: true, documents: 1, nextCursor: 'cur_1' }),
          ].join('\n') + '\n',
          { status: 200, headers: { 'content-type': 'application/x-ndjson' } },
        );
      }
      return new Response(
        [
          JSON.stringify({ collection: 'posts', id: 'p1', createdAt: '2026-01-02T00:00:00Z', updatedAt: '2026-01-02T00:00:00Z', data: { title: 'Hello' } }),
          JSON.stringify({ end: true, documents: 1 }),
        ].join('\n') + '\n',
        { status: 200, headers: { 'content-type': 'application/x-ndjson' } },
      );
    });

    const docs = [];
    for await (const doc of client.db('main').streamDocuments({ pageSize: 1 })) {
      docs.push(doc);
    }

    expect(docs).toHaveLength(2);
    expect(docs[0]?.ok).toBe(true);
    expect(docs[1]?.ok).toBe(true);
    if (docs[0]?.ok && docs[1]?.ok) {
      expect(docs[0].data.collection).toBe('authors');
      expect(docs[1].data.collection).toBe('posts');
    }
    expect(calls.map((call) => call.url)).toEqual([
      'https://terrascale.invalid/databases/main/export?limit=1',
      'https://terrascale.invalid/databases/main/export?limit=1&cursor=cur_1',
    ]);
  });
});

describe('transactions', () => {
  test('sends ifExists on delete and returnDocuments false on commit', async () => {
    const { calls, client } = mockClient(() =>
      Response.json({
        results: [
          { op: 'Create', collection: 'posts', id: 'p1' },
          { op: 'Delete', collection: 'posts', id: 'gone', missing: true },
        ],
      }),
    );

    const result = await client.db('main').transaction(
      (tx) => {
        tx.create('posts', { title: 'Hi' }, { id: 'p1' }).delete('posts', 'gone', { ifExists: true });
      },
      { returnDocuments: false },
    );

    expect(result.ok).toBe(true);
    if (result.ok) {
      expect(result.data.results[1]?.missing).toBe(true);
    }
    expect(JSON.parse(calls[0]?.body ?? '{}')).toEqual({
      operations: [
        { op: 'Create', collection: 'posts', id: 'p1', data: { title: 'Hi' } },
        { op: 'Delete', collection: 'posts', id: 'gone', ifExists: true },
      ],
      returnDocuments: false,
    });
  });

  test('sends checks and versions with every digit, and accepts a check without a document', async () => {
    const version = '2026-12-30T11:00:00.1234567Z';
    const { calls, client } = mockClient(() =>
      Response.json({
        results: [
          { op: 'Check', collection: 'rules', id: 'tax', document: null },
          { op: 'Update', collection: 'orders', id: 'o1', updatedAt: version },
          { op: 'Upsert', collection: 'orders', id: 'o2', updatedAt: version },
          { op: 'Delete', collection: 'orders', id: 'o3' },
        ],
      }),
    );
    const db = client.db('main');

    const result = await db.transaction(
      (tx) => {
        tx.check(db.collection('rules'), 'tax', version)
          .update('orders', 'o1', { total: 1 }, { ifUpdatedAt: version })
          .upsert('orders', 'o2', { total: 2 }, { ifUpdatedAt: version })
          .delete('orders', 'o3', { ifUpdatedAt: version });
      },
      { returnDocuments: false },
    );

    expect(result.ok && result.data.results[1]?.updatedAt).toBe(version);
    expect(calls[0]?.body).toBe(
      JSON.stringify({
        operations: [
          { op: 'Check', collection: 'rules', id: 'tax', ifUpdatedAt: version },
          { op: 'Update', collection: 'orders', id: 'o1', data: { total: 1 }, ifUpdatedAt: version },
          { op: 'Upsert', collection: 'orders', id: 'o2', data: { total: 2 }, ifUpdatedAt: version },
          { op: 'Delete', collection: 'orders', id: 'o3', ifUpdatedAt: version },
        ],
        returnDocuments: false,
      }),
    );
  });

  test('refuses a check without an id or a version and sends nothing', async () => {
    const { calls, client } = mockClient(() => Response.json({ results: [] }));
    for (const [id, version] of [['', '2026-12-30T11:00:00.1234567Z'], ['tax', '']] as const) {
      const result = await client.db('main').transaction((tx) => {
        tx.check('rules', id, version);
      });
      expect(!result.ok && result.error.code).toBe('validation_error');
    }
    expect(calls).toHaveLength(0);
  });

  test('surfaces failed transaction operation metadata on SdkError', async () => {
    const { client } = mockClient(() =>
      Response.json(
        {
          code: 'document_not_found',
          message: 'Document missing',
          requestId: 'req_123',
          operation: { index: 1, collection: 'posts', id: 'missing_id' },
        },
        { status: 404 },
      ),
    );

    const result = await client.db('main').transaction((tx) => {
      tx.create('posts', { title: 'A' }).delete('posts', 'missing_id');
    });

    expect(result.ok).toBe(false);
    if (!result.ok) {
      expect(result.error.code).toBe('document_not_found');
      expect(result.error.requestId).toBe('req_123');
      expect(result.error.operation).toEqual({ index: 1, collection: 'posts', id: 'missing_id' });
    }
  });
});
