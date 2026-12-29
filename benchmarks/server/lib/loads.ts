import { encodeRequest, type Reply } from "./client.ts";
import type { Load } from "./measure.ts";
import { Random, vocabulary, words } from "./random.ts";
import { article, articleId, authorId, category, countries, event, eventId, kinds, sizes, tenantName, vector, vectorId, type Seed } from "./seed.ts";

const body = (reply: Reply): Buffer => reply.body;

export type Group = "read" | "query" | "search" | "write" | "tenant" | "file";

export type NamedLoad = Load & { readonly group: Group };

export function loads(seed: Seed): NamedLoad[] {
  const project = `/projects/${seed.projectId}`;
  const base = `${project}/databases/shop/collections`;
  const get = (path: string): Buffer => encodeRequest({ method: "GET", path, token: seed.token });
  const send = (method: string, path: string, json: unknown): Buffer => encodeRequest({ method, path, token: seed.token, json });
  const query = (collection: string, json: unknown): Buffer => send("POST", `${base}/${collection}/query`, json);
  const search = (collection: string, json: unknown): Buffer => send("POST", `${base}/${collection}/search`, json);
  const shuffled = (index: number, count: number): number => (index * 7_919 + 13) % count;
  const read = { status: 200, digest: body } as const;
  const vectors = Array.from({ length: 200 }, (_, index) => vector(index + 1_000_000));
  return [
    { group: "read", name: "get_by_id", concurrency: 8, warmup: 6_000, operations: 10_000, ...read, request: (i) => get(`${base}/articles/documents/${articleId(shuffled(i, sizes.articles))}`) },
    { group: "read", name: "get_by_id_repeated", concurrency: 8, warmup: 6_000, operations: 15_000, ...read, request: (i) => get(`${base}/articles/documents/${articleId(i % 200)}`) },
    { group: "read", name: "get_with_include", concurrency: 8, warmup: 3_000, operations: 5_000, ...read, request: (i) => get(`${base}/articles/documents/${articleId(shuffled(i, sizes.articles))}?include=author`) },
    { group: "read", name: "list_first_page", concurrency: 8, warmup: 600, operations: 1_500, ...read, request: (i) => get(`${base}/events/documents?limit=50&offset=${i % 2_500}`) },
    { group: "read", name: "count_filtered", concurrency: 4, warmup: 100, operations: 400, ...read, request: (i) => get(`${base}/articles/count?where=${encodeURIComponent(JSON.stringify({ category: category(i), score: { gte: i * 7 } }))}`) },
    {
      group: "query", name: "query_indexed_sorted", concurrency: 8, warmup: 600, operations: 2_000, ...read,
      request: (i) => query("articles", { where: { category: category(i), score: { gte: i * 3 } }, sort: [{ field: "score", direction: "Desc" }], limit: 20 }),
    },
    {
      group: "query", name: "query_no_total", concurrency: 8, warmup: 600, operations: 2_000, ...read,
      request: (i) => query("articles", { where: { category: category(i), score: { gte: i * 3 } }, sort: [{ field: "score", direction: "Desc" }], limit: 20, includeTotal: false }),
    },
    {
      group: "query", name: "query_with_include", concurrency: 8, warmup: 400, operations: 1_000, ...read,
      request: (i) => query("articles", { where: { category: category(i), score: { gte: i * 5 } }, sort: [{ field: "score", direction: "Desc" }], include: [{ relation: "author" }], limit: 20, includeTotal: false }),
    },
    {
      group: "query", name: "query_schema_unindexed", concurrency: 4, warmup: 60, operations: 200, ...read,
      request: (i) => query("articles", { where: { views: { gte: 20_000 + i * 31 }, published: true }, sort: [{ field: "rating", direction: "Desc" }], limit: 20 }),
    },
    {
      group: "query", name: "query_schemaless", concurrency: 4, warmup: 60, operations: 200, ...read,
      request: (i) => query("events", { where: { kind: kinds[i % kinds.length], "meta.country": countries[i % countries.length], amount: { gte: i } }, sort: [{ field: "amount", direction: "Desc" }], limit: 20 }),
    },
    {
      group: "query", name: "query_schemaless_equality", concurrency: 4, warmup: 100, operations: 400, ...read,
      request: (i) => query("events", { where: { user: `user_${shuffled(i, 3_000)}` }, limit: 20 }),
    },
    ...[20, 500].map((values): NamedLoad => ({
      group: "query", name: `query_schemaless_list_${values}`, concurrency: 4, warmup: 60, operations: 200, ...read,
      request: (i) => query("events", { where: { user: { in: Array.from({ length: values }, (_, k) => `user_${k === 0 ? shuffled(i, 3_000) : 10_000 + i + k}`) } }, limit: 20 }),
    })),
    {
      group: "query", name: "aggregate_grouped", concurrency: 4, warmup: 20, operations: 60, ...read,
      request: (i) => send("POST", `${base}/articles/aggregate`, {
        where: { score: { gte: i * 11 } },
        groupBy: ["category"],
        metrics: [{ as: "docs", function: "Count" }, { as: "views", function: "Sum", field: "views" }, { as: "rating", function: "Avg", field: "rating" }],
      }),
    },
    {
      group: "search", name: "search_text", concurrency: 4, warmup: 100, operations: 300, ...read,
      request: (i) => search("articles", { query: `${vocabulary[40 + (i % 900)]} ${vocabulary[100 + ((i * 7) % 900)]}`, limit: 20 }),
    },
    {
      group: "search", name: "search_text_filtered", concurrency: 4, warmup: 60, operations: 200, ...read,
      request: (i) => search("articles", { query: vocabulary[20 + (i % 500)], where: { category: category(i) }, limit: 20 }),
    },
    {
      group: "search", name: "search_common_word", concurrency: 4, warmup: 20, operations: 60, ...read,
      request: (i) => search("articles", { query: vocabulary[i % 20], limit: 20, offset: i }),
    },
    {
      group: "search", name: "search_vector", concurrency: 2, warmup: 10, operations: 40, ...read,
      request: (i) => send("POST", `${base}/embeddings/vector-search`, { field: "embedding", vector: vectors[i % vectors.length], limit: 10 }),
    },
    {
      group: "search", name: "search_vector_filtered", concurrency: 2, warmup: 10, operations: 40, ...read,
      request: (i) => send("POST", `${base}/embeddings/vector-search`, { field: "embedding", vector: vectors[i % vectors.length], where: { kind: i % 4 }, limit: 10 }),
    },
    ...[false, true].map((filtered): NamedLoad => ({
      group: "search", name: filtered ? "search_vector_repeated_filtered" : "search_vector_repeated",
      concurrency: 2, warmup: 24, operations: 80, ...read,
      request: (i) => send("POST", `${base}/embeddings/vector-search`, {
        field: "embedding", vector: vectors[120 + i % 8], where: filtered ? { kind: i % 4 } : undefined, limit: 10,
      }),
    })),
    {
      group: "search", name: "search_vector_before_vectors", concurrency: 2, warmup: 10, operations: 40, ...read,
      request: (i) => send("POST", `${base}/articles/vector-search`, { field: "embedding", vector: vectors[i % vectors.length], limit: 10 }),
    },
    {
      group: "search", name: "search_vector_between_writes", concurrency: 1, warmup: 12, operations: 80, status: 200,
      digest: (reply) => (reply.body.includes("\"items\"") ? reply.body : ""),
      request: (i) => i % 4 === 0
        ? send("PATCH", `${base}/embeddings/documents/${vectorId(shuffled(i, sizes.vectors))}`, { embedding: vector(i + 2_000_000) })
        : i % 4 === 2
          ? send("PATCH", `${base}/articles/documents/${articleId(shuffled(i, sizes.articles))}`, { views: i })
          : send("POST", `${base}/embeddings/vector-search`, { field: "embedding", vector: vectors[i % vectors.length], limit: 10 }),
    },
    {
      group: "write", name: "insert_sequential", concurrency: 1, warmup: 300, operations: 600, status: 201,
      request: (i) => send("POST", `${base}/scratch/documents`, { id: `seq_${i}`, ...event(i) }),
    },
    {
      group: "write", name: "insert_concurrent", concurrency: 16, warmup: 1_000, operations: 5_000, status: 201,
      request: (i) => send("POST", `${base}/scratch/documents`, { id: `con_${i}`, ...event(i) }),
    },
    {
      group: "write", name: "insert_searchable", concurrency: 16, warmup: 500, operations: 2_000, status: 201,
      request: (i) => send("POST", `${base}/articles/documents`, { id: `new_${i}`, ...article(i + 100_000) }),
    },
    {
      group: "write", name: "patch_concurrent", concurrency: 16, warmup: 500, operations: 3_000, status: 200,
      request: (i) => send("PATCH", `${base}/articles/documents/${articleId(shuffled(i, sizes.articles))}`, { views: i }),
    },
    {
      group: "write", name: "bulk_insert_250", concurrency: 2, warmup: 6, operations: 30, status: 201,
      request: (i) => send("POST", `${base}/scratch/bulk/insert`, { documents: Array.from({ length: 250 }, (_, row) => ({ id: `bulk_${i}_${row}`, ...event(i * 250 + row) })) }),
    },
    {
      group: "write", name: "transaction_3", concurrency: 8, warmup: 300, operations: 1_500, status: 200,
      request: (i) => send("POST", `${project}/databases/shop/transactions`, {
        operations: [
          { op: "Create", collection: "authors", id: `tx_${i}`, data: { name: `Tx ${i}`, email: `tx-${i}@example.com`, country: "br" } },
          { op: "Create", collection: "articles", id: `txa_${i}`, data: { ...article(i + 200_000), author_id: `tx_${i}` } },
          { op: "Update", collection: "articles", id: articleId(shuffled(i, sizes.articles)), data: { views: i } },
        ],
      }),
    },
    {
      group: "write", name: "read_after_write_mix", concurrency: 8, warmup: 500, operations: 4_000, status: 200,
      request: (i) => {
        const id = articleId(shuffled(i, sizes.articles));
        return i % 10 === 0 ? send("PATCH", `${base}/articles/documents/${id}`, { views: i }) : get(`${base}/articles/documents/${articleId(i % 200)}`);
      },
    },
    {
      group: "tenant", name: "tenant_get", concurrency: 8, warmup: 3_000, operations: 6_000, ...read,
      request: (i) => get(`${project}/databases/${tenantName(i % sizes.tenants)}/collections/table_${i % 2}/documents/row_${Math.floor(i / 120) % 100}`),
    },
    {
      group: "tenant", name: "tenant_insert", concurrency: 8, warmup: 500, operations: 2_000, status: 201,
      request: (i) => send("POST", `${project}/databases/${tenantName(i % sizes.tenants)}/collections/table_3/documents`, { id: `t_${i}`, name: words(new Random(i), 3), status: "open", quantity: i, price: 1.5, active: true }),
    },
    {
      group: "tenant", name: "tenant_list_collections", concurrency: 4, warmup: 100, operations: 300, ...read,
      request: (i) => get(`${project}/databases/${tenantName(i % sizes.tenants)}/collections`),
    },
    {
      group: "file", name: "file_download_64k", concurrency: 8, warmup: 300, operations: 1_500, ...read,
      request: () => get(`${project}/buckets/assets/objects/small.bin`),
    },
    {
      group: "file", name: "file_download_8m", concurrency: 2, warmup: 4, operations: 20, ...read,
      request: () => get(`${project}/buckets/assets/objects/large.bin`),
    },
    {
      group: "file", name: "file_upload_64k", concurrency: 4, warmup: 40, operations: 200, status: 200,
      request: (i) => encodeRequest({ method: "PUT", path: `${project}/buckets/assets/objects/uploads/${i}.bin`, token: seed.token, body: Buffer.alloc(65_536, i % 256), headers: { "Content-Type": "application/octet-stream" } }),
    },
    {
      group: "query", name: "authors_by_unique", concurrency: 8, warmup: 1_000, operations: 2_000, ...read,
      request: (i) => query("authors", { where: { email: `author-${shuffled(i, sizes.authors)}@example.com`, country: { neq: `x${i}` } }, limit: 1 }),
    },
    {
      group: "query", name: "query_ids_in", concurrency: 8, warmup: 300, operations: 1_000, ...read,
      request: (i) => query("events", { where: { id: { in: Array.from({ length: 20 }, (_, n) => eventId(shuffled(i * 20 + n, sizes.events))) } }, limit: 20 }),
    },
    {
      group: "query", name: "articles_of_author", concurrency: 8, warmup: 300, operations: 1_000, ...read,
      request: (i) => query("articles", { where: { author_id: authorId(shuffled(i, sizes.authors)), views: { gte: i } }, limit: 20 }),
    },
  ];
}
