import { createClient } from '@terrascale/sdk';
import { articles } from '../lib/schema.ts';

const url = (process.env.TS_URL ?? 'https://terrascale.tech').trim();
const database = (process.env.TS_DATABASE ?? 'main').trim();
const apiKey = (process.env.TS_KEY ?? '').trim();

if (apiKey.length === 0) {
  console.error('Set TS_KEY in your environment before running the seed script.');
  process.exit(1);
}

const ts = createClient({ url, apiKey, timeoutMs: 15_000 });
const db = ts.db(database);

const created = await db.createCollection(articles);
if (!created.ok && created.error.code !== 'collection_exists') {
  console.error(`Failed to create articles collection: ${created.error.code} (${created.error.message})`);
  process.exit(1);
}

const seedDocs = [
  {
    id: 'guide-free-read-cdn',
    data: {
      slug: 'free-read-cdn-server-reads',
      title: 'CDN-Friendly Server Reads with TerraScale',
      summary: 'Use forwardBookmarks: false and canonical GET queries on read-only endpoints so repeat reads hit the Free Read CDN.',
      category: 'guides',
      published: true,
      published_at: '2026-01-15T12:00:00Z',
      internal_notes: 'Editorial review note: verify field projection hides this value.',
    },
  },
  {
    id: 'arch-edge-isolation',
    data: {
      slug: 'safe-server-environment-bindings',
      title: 'Keeping API Keys Strictly Server-Side',
      summary: 'Bind TS_KEY only in server runtime configuration, project public fields explicitly, and never expose arbitrary query proxies.',
      category: 'architecture',
      published: true,
      published_at: '2026-02-01T09:30:00Z',
      internal_notes: 'Security review note: never serialize internal_notes.',
    },
  },
  {
    id: 'changelog-starter-kit',
    data: {
      slug: 'framework-starter-templates',
      title: 'Next.js and Cloudflare Workers Starters',
      summary: 'Runnable templates using @terrascale/sdk with bounded public reads, strict TypeScript schemas, and edge cache headers.',
      category: 'changelog',
      published: true,
      published_at: '2026-03-10T16:00:00Z',
      internal_notes: 'Release checklist: confirm draft rows return 404.',
    },
  },
  {
    id: 'draft-internal-roadmap',
    data: {
      slug: 'internal-draft-roadmap',
      title: 'Unpublished Draft Article',
      summary: 'This unpublished record must never appear in public list, search, count, or detail responses.',
      category: 'architecture',
      published: false,
      published_at: '2026-04-01T00:00:00Z',
      internal_notes: 'Confidential draft content that must remain private.',
    },
  },
] as const;

const col = db.collection(articles);
for (const entry of seedDocs) {
  const saved = await col.upsert(entry.id, entry.data);
  if (!saved.ok) {
    console.error(`Failed to seed ${entry.id}: ${saved.error.code} (${saved.error.message})`);
    process.exit(1);
  }
}

console.log(`Seeded ${seedDocs.length} articles into database "${database}" at ${url}.`);
