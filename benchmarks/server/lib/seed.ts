import { createHmac, randomUUID } from "node:crypto";
import { Api } from "./client.ts";
import { Random, words } from "./random.ts";

export const sizes = {
  authors: 500,
  articles: 20_000,
  events: 30_000,
  vectors: 4_000,
  dimensions: 384,
  tenants: 60,
  tenantCollections: 40,
} as const;

export const billing = { webhookSecret: "whsec_terrascale_server_bench", proPrice: "price_terrascale_server_bench_pro" } as const;

export type Seed = {
  readonly projectId: string;
  readonly token: string;
  readonly session: string;
};

export const pad = (value: number): string => String(value).padStart(6, "0");
export const articleId = (index: number): string => `art_${pad(index)}`;
export const authorId = (index: number): string => `aut_${pad(index)}`;
export const eventId = (index: number): string => `evt_${pad(index)}`;
export const vectorId = (index: number): string => `vec_${pad(index)}`;
export const tenantName = (index: number): string => `tenant_${pad(index)}`;
export const category = (index: number): string => `category-${index % 25}`;
export const countries = ["br", "us", "de", "jp", "in", "gb", "fr", "ca", "au", "mx"] as const;
export const kinds = ["page_view", "click", "signup", "purchase", "refund"] as const;

export function article(index: number): Record<string, unknown> {
  const random = new Random(index + 1);
  return {
    title: words(random, 7),
    body: words(random, 70),
    category: category(random.int(25)),
    score: random.int(100_000),
    views: random.int(50_000),
    published: random.int(5) !== 0,
    rating: random.int(500) / 100,
    author_id: authorId(random.int(sizes.authors)),
  };
}

export function event(index: number): Record<string, unknown> {
  const random = new Random(index + 1_000_003);
  return {
    kind: random.pick(kinds),
    user: `user_${random.int(3_000)}`,
    amount: random.int(100_000) / 100,
    at: new Date(1_750_000_000_000 + index * 60_000).toISOString(),
    meta: { country: random.pick(countries), device: random.int(2) === 0 ? "mobile" : "desktop", tags: [words(random, 1), words(random, 1)] },
    note: words(random, 12),
  };
}

export function vector(index: number): number[] {
  const random = new Random(index + 7_000_003);
  return Array.from({ length: sizes.dimensions }, () => Math.round((random.next() * 2 - 1) * 1e6) / 1e6);
}

async function bulk(api: Api, base: string, collection: string, count: number, size: number, make: (index: number) => Record<string, unknown>): Promise<void> {
  for (let from = 0; from < count; from += size) {
    const documents = Array.from({ length: Math.min(size, count - from) }, (_, offset) => make(from + offset));
    await api.expect(201, { method: "POST", path: `${base}/collections/${collection}/bulk/insert`, json: { documents } });
  }
}

async function upgrade(api: Api, userId: string): Promise<void> {
  const now = Math.floor(Date.now() / 1_000);
  const id = randomUUID().replaceAll("-", "");
  const payload = JSON.stringify({
    id: `evt_${id}`,
    object: "event",
    api_version: "2025-03-31.basil",
    created: now,
    livemode: false,
    pending_webhooks: 1,
    type: "customer.subscription.created",
    data: {
      object: {
        id: `sub_${id.slice(0, 14)}`,
        object: "subscription",
        customer: `cus_${id}`,
        status: "active",
        cancel_at_period_end: false,
        metadata: { userId },
        items: {
          object: "list",
          data: [{
            id: `si_${id.slice(0, 14)}`,
            object: "subscription_item",
            current_period_start: now,
            current_period_end: now + 30 * 86_400,
            price: { id: billing.proPrice, object: "price" },
          }],
        },
      },
    },
  });
  const signature = createHmac("sha256", billing.webhookSecret).update(`${now}.${payload}`).digest("hex");
  await api.expect(200, {
    method: "POST",
    path: "/billing/webhook",
    body: Buffer.from(payload),
    headers: { "Content-Type": "application/json", "Stripe-Signature": `t=${now},v1=${signature}` },
  });
}

export async function seedData(url: string): Promise<Seed> {
  const anonymous = new Api(url);
  const registered = await anonymous.json(201, {
    method: "POST",
    path: "/auth/register",
    json: { email: `bench-${randomUUID().slice(0, 8)}@example.com`, password: "correct-horse-battery-staple", name: "Bench" },
  });
  const session = String(registered["token"]);
  await upgrade(anonymous, String((registered["user"] as Record<string, unknown>)["id"]));
  const owner = new Api(url, session);
  const projectId = String((await owner.json(201, { method: "POST", path: "/projects", json: { name: "bench" } }))["id"]);
  const token = String((await owner.json(201, { method: "POST", path: `/projects/${projectId}/keys`, json: { name: "bench", scopes: ["read", "write", "admin"] } }))["secret"]);
  const api = new Api(url, token);
  const project = `/projects/${projectId}`;
  const base = `${project}/databases/shop`;
  await api.expect(201, { method: "POST", path: `${project}/databases`, json: { name: "shop" } });
  await api.expect(201, {
    method: "POST",
    path: `${base}/collections`,
    json: {
      name: "authors",
      mode: "Schema",
      fields: [
        { name: "name", type: "Text", required: true },
        { name: "email", type: "Text", required: true, unique: true },
        { name: "country", type: "Text", required: true },
      ],
    },
  });
  await api.expect(201, {
    method: "POST",
    path: `${base}/collections`,
    json: {
      name: "articles",
      mode: "Hybrid",
      fields: [
        { name: "title", type: "Text", required: true, searchable: true },
        { name: "body", type: "Text", required: true, searchable: true },
        { name: "category", type: "Text", required: true },
        { name: "score", type: "Whole", required: true },
        { name: "views", type: "Whole" },
        { name: "published", type: "Bool" },
        { name: "rating", type: "Real" },
        { name: "author_id", type: "Ref", required: true, refCollection: "authors", onDelete: "Cascade" },
      ],
      indexes: [{ name: "by_category_score", fields: ["category", "score"] }],
    },
  });
  for (const name of ["events", "embeddings", "scratch"]) {
    await api.expect(201, { method: "POST", path: `${base}/collections`, json: { name, mode: "Schemaless" } });
  }
  await bulk(api, base, "authors", sizes.authors, 250, (index) => ({
    id: authorId(index),
    name: `Author ${index}`,
    email: `author-${index}@example.com`,
    country: countries[index % countries.length],
  }));
  await bulk(api, base, "articles", sizes.articles, 250, (index) => ({ id: articleId(index), ...article(index) }));
  await bulk(api, base, "events", sizes.events, 250, (index) => ({ id: eventId(index), ...event(index) }));
  await bulk(api, base, "embeddings", sizes.vectors, 100, (index) => ({ id: vectorId(index), kind: index % 4, embedding: vector(index) }));
  const pending = Array.from({ length: sizes.tenants }, (_, index) => index);
  await Promise.all(Array.from({ length: 4 }, async () => {
    for (let index = pending.shift(); index !== undefined; index = pending.shift()) {
      const tenant = `${project}/databases/${tenantName(index)}`;
      await api.expect(201, { method: "POST", path: `${project}/databases`, json: { name: tenantName(index) } });
      for (let number = 0; number < sizes.tenantCollections; number++) {
        await api.expect(201, {
          method: "POST",
          path: `${tenant}/collections`,
          json: {
            name: `table_${number}`,
            mode: "Schema",
            fields: [
              { name: "name", type: "Text", required: true },
              { name: "status", type: "Text", required: true },
              { name: "quantity", type: "Whole" },
              { name: "price", type: "Real" },
              { name: "active", type: "Bool" },
            ],
            indexes: [{ name: "by_status", fields: ["status"] }],
          },
        });
      }
      for (const number of [0, 1]) {
        await api.expect(201, {
          method: "POST",
          path: `${tenant}/collections/table_${number}/bulk/insert`,
          json: {
            documents: Array.from({ length: 100 }, (_, row) => ({
              id: `row_${row}`,
              name: `Row ${row}`,
              status: row % 3 === 0 ? "open" : "closed",
              quantity: row,
              price: row / 4,
              active: row % 2 === 0,
            })),
          },
        });
      }
    }
  }));
  await api.expect(201, { method: "POST", path: `${project}/buckets`, json: { name: "assets" } });
  for (const [name, bytes] of [["small.bin", 65_536], ["large.bin", 8_388_608]] as const) {
    const random = new Random(bytes);
    const body = Buffer.from(Uint8Array.from({ length: bytes }, () => random.int(256)));
    await api.expect(200, { method: "PUT", path: `${project}/buckets/assets/objects/${name}`, body, headers: { "Content-Type": "application/octet-stream" } });
  }
  api.close();
  owner.close();
  anonymous.close();
  return { projectId, token, session };
}
