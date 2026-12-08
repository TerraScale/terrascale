import { defineCollection, field } from "@terrascale/sdk";

export const authorsDef = defineCollection({
  name: "authors",
  mode: "schema",
  fields: {
    name: field.text({ required: true, minLength: 1, maxLength: 120 }),
    email: field.text({ required: true, unique: true }),
    region: field.text({ required: true }),
  },
});

export const articlesDef = defineCollection({
  name: "articles",
  mode: "hybrid",
  fields: {
    title: field.text({ required: true, maxLength: 200, searchable: true }),
    body: field.text({ required: true, maxLength: 2000, searchable: true }),
    category: field.text({ required: true }),
    score: field.whole({ required: true, min: 0 }),
    views: field.whole({ min: 0, defaultValue: "0" }),
    published: field.bool(),
    rating: field.real({ min: 0, max: 5 }),
    author_id: field.ref("authors", { required: true, onDelete: "cascade" }),
  },
  indexes: [
    { name: "by_category_score", fields: ["category", "score"] },
    { name: "by_author", fields: ["author_id"] },
  ],
});

export const scratchDef = defineCollection({
  name: "scratch",
  mode: "schemaless",
  fields: {},
});

export const backupRecordsDef = defineCollection({
  name: "backup_records",
  mode: "schema",
  fields: {
    seq: field.whole({ required: true, min: 0 }),
    bucket: field.text({ required: true }),
    payload: field.text({ required: true }),
  },
  indexes: [{ name: "by_seq", fields: ["seq"] }],
});

export const tieringRecordsDef = defineCollection({
  name: "tiering_records",
  mode: "schema",
  fields: {
    seq: field.whole({ required: true, min: 0 }),
    memo: field.text({ required: true }),
  },
});

export const replOrdersDef = defineCollection({
  name: "repl_orders",
  mode: "schema",
  fields: {
    code: field.text({ required: true }),
    origin: field.text({ required: true }),
    amount: field.whole({ required: true, min: 0 }),
  },
  indexes: [{ name: "by_origin", fields: ["origin"] }],
});

export const webhookItemsDef = defineCollection({
  name: "webhook_items",
  mode: "schema",
  fields: {
    marker: field.text({ required: true }),
    seq: field.whole({ required: true, min: 0 }),
  },
});

const TOPICS = [
  "distributed sqlite replication hybrid storage",
  "causal consistency multi region edge routing",
  "zstd cold tiering snapshot backup recovery",
  "reactive live queries optimistic ui mutations",
  "fulltext bm25 search indexing analytics",
  "atomic transactions relational foreign keys",
  "streaming cursor pagination ndjson export",
  "hmac webhook delivery cryptographic verification",
] as const;

export function makeArticle(i: number, authorId: string, categories: number, categoryOverride?: string) {
  const topic = TOPICS[i % TOPICS.length] ?? TOPICS[0];
  return {
    title: `Article ${i}: ${topic}`,
    body: `TerraScale benchmark document ${i} covering ${topic} across cloud regions with predictable latency.`,
    category: categoryOverride ?? `cat-${i % categories}`,
    score: (i * 37) % 1000,
    views: i % 50,
    published: i % 5 !== 0,
    rating: ((i % 50) + 1) / 10,
    author_id: authorId,
  };
}

export function makeLargeDoc(i: number, targetBytes: number): Record<string, unknown> {
  const chunkText = "terrascale-large-document-segment-".repeat(16);
  const chunkCount = Math.max(1, Math.ceil(targetBytes / (chunkText.length + 48)));
  return {
    kind: "large",
    owner: `owner-${i}`,
    meta: {
      version: i,
      tags: ["bench", "large", `run-${i}`],
      nested: { level1: { level2: { level3: { marker: `deep-${i}`, flags: [true, false, true] } } } },
    },
    chunks: Array.from({ length: chunkCount }, (_, k) => ({ idx: k, text: `${chunkText}${k}`, checksum: (k * 2654435761) % 4294967296 })),
  };
}
