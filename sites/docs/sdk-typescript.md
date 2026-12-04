# TypeScript SDK

`@terrascale/sdk` is the typed TypeScript client for TerraScale. It has zero runtime dependencies, uses the platform `fetch`, and runs on Node.js, Bun, Deno, Cloudflare Workers and browsers.

Every call returns an `SdkResult<T>` union instead of throwing, so expected failures are part of the type. Writes return an `X-TerraScale-Bookmark` that the client forwards automatically, so you read your own writes even across regions.

## Install

::: code-group

```sh [npm]
npm install @terrascale/sdk
```

```sh [pnpm]
pnpm add @terrascale/sdk
```

```sh [bun]
bun add @terrascale/sdk
```

:::

## Connect

```ts
import { createClient } from '@terrascale/sdk'

const ts = createClient({
  url: 'https://terrascale.tech',
  apiKey: process.env.TS_KEY ?? null
})

const projectId = process.env.TS_PROJECT ?? ''
const db = ts.db(projectId, 'main')
```

| Option | Default | Purpose |
| --- | --- | --- |
| `url` | | Base URL, such as `https://terrascale.tech` or `http://127.0.0.1:8080` |
| `apiKey` | `null` | Project API key (`ts_key_...`) sent as `Authorization: Bearer` |
| `token` | `null` | Session token (`ts_sess_...`). Takes precedence over `apiKey` |
| `credentials` | | Pass `'include'` in browsers to reuse the `ts_session` cookie |
| `fetch` | `globalThis.fetch` | Custom fetch implementation |
| `headers` | | Extra headers on every request |
| `timeoutMs` | none | Per-request timeout. Override per call with `{ timeoutMs }` |
| `bookmark` | `null` | Initial causal bookmark (see [Bookmarks](#read-your-writes-bookmarks)) |
| `forwardBookmarks` | `true` | Send the latest bookmark on every request |

The client exposes `ts.auth`, `ts.projects`, `ts.billing`, `ts.analytics`, `ts.oauthClients` and `ts.discovery`, plus the factories `ts.db(projectId, database)`, `ts.files(projectId)` and `ts.webhooks(projectId)`.

## Results, not exceptions

Every method resolves to `SdkResult<T>`:

```ts
type SdkResult<T> = { ok: true; data: T } | { ok: false; error: SdkError }
```

Narrow on `ok`, then switch on `error.category`. The switch below is exhaustive, so TypeScript flags it if a new category is added.

```ts
import { isRetryable, type SdkError, type SdkResult } from '@terrascale/sdk'

function describe(error: SdkError): string {
  switch (error.category) {
    case 'validation':
      return `invalid input: ${error.message}`
    case 'unauthorized':
    case 'forbidden':
      return `check your token: ${error.code}`
    case 'plan_limit_exceeded':
      return 'upgrade your plan'
    case 'not_found':
      return `missing: ${error.code}`
    case 'conflict':
      return `conflict: ${error.code}`
    case 'payload_too_large':
      return 'payload too large'
    case 'rate_limited':
    case 'service_unavailable':
      return `retry in ${error.retryAfterSeconds ?? 1}s`
    case 'server':
    case 'unexpected':
    case 'network':
    case 'timeout':
    case 'aborted':
    case 'parse':
    case 'invalid':
      return `${error.kind} failure (request ${error.requestId ?? 'n/a'})`
  }
}

function unwrap<T>(result: SdkResult<T>): T {
  if (!result.ok) {
    throw new Error(describe(result.error))
  }
  return result.data
}
```

`SdkError` carries `kind` (`http`, `network`, `timeout`, `aborted`, `parse`, `invalid`), `category`, `status`, the API `code` (such as `unique_violation`), `message`, and, when the server sent them, `requestId` (from `X-Request-ID`) and `retryAfterSeconds`. `isRetryable(error)` is `true` for rate limits, `503`, `5xx`, network errors and timeouts.

The remaining examples use `unwrap` for brevity.

## Accounts, projects and keys

```ts
const session = await ts.auth.register({ email: 'ada@example.com', password: 'correct-horse-battery', name: 'Ada' })
if (session.ok) {
  console.log(session.data.user.id)
}

const project = unwrap(await ts.projects.create('blog'))
const key = unwrap(await ts.projects.createKey(project.id, 'backend'))
console.log(key.secret)

unwrap(await ts.projects.createDatabase(project.id, 'main'))
```

`register`, `login` and `logout` store or clear the session token on the client. Pass `{ persistToken: false }` to keep the client unchanged. Projects, API keys and OAuth clients require a session token; API keys cannot manage them.

## Schema-full collections

Describe collections once with `defineCollection` and the `field` builders. The definition drives both the `CreateCollectionRequest` and the TypeScript types for inserts, updates, filters, sorts and includes.

```ts
import { defineCollection, field } from '@terrascale/sdk'

export const authors = defineCollection({
  name: 'authors',
  mode: 'schema',
  fields: {
    name: field.text({ required: true, minLength: 1, maxLength: 120 }),
    email: field.text({ required: true, unique: true }),
    tier: field.text({ allowedValues: ['free', 'pro', 'scale'] })
  }
})

export const posts = defineCollection({
  name: 'posts',
  mode: 'hybrid',
  fields: {
    title: field.text({ required: true, maxLength: 200 }),
    views: field.whole({ min: 0, defaultValue: '0' }),
    rating: field.real({ min: 0, max: 5 }),
    published: field.bool(),
    author_id: field.ref('authors', { required: true, onDelete: 'cascade' })
  },
  indexes: [{ name: 'by_author_views', fields: ['author_id', 'views'] }]
})

const created = await db.createCollection(authors)
if (!created.ok) {
  console.error(created.error.code, created.error.message, created.error.requestId)
}
unwrap(await db.createCollection(posts))
```

| Builder | Wire type | Constraint options |
| --- | --- | --- |
| `field.text()` | `Text` | `minLength`, `maxLength`, `allowedValues` |
| `field.whole()` | `Whole` | `min`, `max` |
| `field.real()` | `Real` | `min`, `max` |
| `field.bool()` | `Bool` | |
| `field.datetime()` | `DateTime` | |
| `field.json()` | `Json` | |
| `field.ref(collection)` | `Ref` | `onDelete`: `'restrict'`, `'cascade'` or `'setNull'` |

Every builder also accepts `required`, `unique`, `searchable` and `defaultValue` (a string). Modes are `'schemaless'`, `'schema'` and `'hybrid'`. Field names follow `^[a-z][a-z0-9_]{0,62}$`, so use snake_case such as `author_id`. `id`, `createdAt` and `updatedAt` are system fields on every document.

Add a field to a live collection:

```ts
const postsCol = db.collection(posts)
unwrap(await postsCol.addField('category', field.text({ searchable: true })))
```

## Documents

`db.collection(definition)` returns a typed handle. `db.collection('name')` returns an untyped handle for collections you did not define in code.

```ts
const authorsCol = db.collection(authors)

const ada = unwrap(await authorsCol.insert({ name: 'Ada', email: 'ada@example.com', tier: 'pro' }))

const post = unwrap(
  await postsCol.insert({ title: 'Hello TerraScale', author_id: ada.id, published: true, tags: ['intro'] })
)

unwrap(await postsCol.update(post.id, { views: 42 }))
unwrap(await postsCol.upsert('welcome', { title: 'Welcome', author_id: ada.id }))

const loaded = unwrap(await postsCol.get(post.id, { include: ['author'] }))
console.log(loaded.data.title, loaded.createdAt, loaded.updatedAt)

unwrap(await postsCol.delete('welcome'))
```

`posts` is a `hybrid` collection, so `tags` is stored as JSON next to the typed columns. Every read returns `StoredDocument<T>`: `{ id, createdAt, updatedAt, data }`.

## Schemaless documents

```ts
const events = db.collection('events')
unwrap(await events.create())
unwrap(await events.insert({ type: 'signup', meta: { source: 'web' } }))
unwrap(await events.createIndex('by_source', ['meta.source']))
```

An untyped handle's `create()` makes a `Schemaless` collection. JSON paths such as `meta.source` work in filters, sorts and indexes.

## Queries

`query()` returns an immutable builder. Field names, operators and values are checked against the collection definition.

```ts
const page = unwrap(
  await postsCol
    .query()
    .where('published', 'eq', true)
    .and('views', 'gte', 10)
    .include('author')
    .sort('views', 'desc')
    .limit(20)
    .run()
)

for (const item of page.items) {
  console.log(item.data.title, item.data.views, item.data.author)
}
```

Pass a callback for compound filters. `f` exposes `eq`, `neq`, `gt`, `gte`, `lt`, `lte`, `in`, `contains`, `startsWith`, `endsWith`, `isNull`, `isNotNull`, `and`, `or`, `not` and `relation`.

```ts
const flagged = await postsCol
  .query()
  .where((f) => f.or(f.gte('views', 1000), f.isNull('rating')))
  .not((f) => f.contains('title', 'draft'))
  .select('title', 'views')
  .first()
```

`run()` returns `{ items, total, limit, offset }`. `first()` returns the first document or `null`. Use `runQuery(request)` to send a raw `QueryRequest` as documented in [Querying](/querying).

## Relationships

A `Ref` field such as `author_id` is a real SQLite foreign key and exposes the `author` relation automatically. Add named relations to existing collections with `addRelation`:

```ts
unwrap(await db.addRelation('posts', 'writer', { targetCollection: 'authors', localField: 'author_id' }))
```

`RelationSpec` takes `targetCollection`, `localField`, `targetField` (default `id`) and `many` (default `false`). The same method exists on a collection handle as `postsCol.addRelation(name, spec)`.

Include a reverse (`hasMany`) relation by naming the child collection, with nested filters, sorts and limits:

```ts
const prolific = unwrap(
  await db
    .collection('authors')
    .query()
    .whereRelation('posts', (f) => f.gt('views', 1000))
    .include('posts', {
      as: 'latest_posts',
      where: (f) => f.eq('published', true),
      sort: [{ field: 'createdAt', direction: 'desc' }],
      limit: 5
    })
    .run()
)
```

## Aggregations and search

```ts
const stats = unwrap(
  await postsCol.aggregate({
    where: (f) => f.eq('published', true),
    groupBy: ['author_id'],
    metrics: [
      { as: 'posts', function: 'count' },
      { as: 'total_views', function: 'sum', field: 'views' },
      { as: 'avg_rating', function: 'avg', field: 'rating' }
    ]
  })
)

for (const row of stats.rows) {
  console.log(row.author_id, row.posts, row.total_views, row.avg_rating)
}

const hits = unwrap(await postsCol.search('hybrid sqlite', { limit: 20 }))
```

Rows are typed with the `groupBy` fields and metric aliases. `search` runs BM25-ranked FTS5 search.

## Transactions

```ts
const tx = unwrap(
  await db.transaction((t) => {
    t.create(authors, { name: 'Grace', email: 'grace@example.com' }, { id: 'grace' })
      .create(posts, { title: 'Compilers', author_id: 'grace' })
      .update(posts, post.id, { views: 1001 })
      .delete('comments', '01JFCMT')
  })
)
console.log(tx.results.length)
```

All operations commit in one SQLite transaction or none do. A failure returns `ok: false` with the failing operation's error, such as `foreign_key_violation`.

## Realtime

`subscribe()` opens a Server-Sent Events stream on `GET .../collections/{collection}/events` and yields typed change events. It reconnects with `Last-Event-ID` and exponential backoff (honouring `retry:` and `Retry-After`).

```ts
const controller = new AbortController()
const subscription = postsCol.subscribe({ afterSeq: 0, signal: controller.signal })

for await (const change of subscription) {
  if (change.eventType === 'overflow') {
    console.warn('resync needed', change.overflowReason, subscription.lastEventId)
    break
  }
  console.log(change.eventType, change.documentId, change.seq, change.hlc, change.document?.title)
}

if (subscription.error !== null) {
  console.error(subscription.error.code, isRetryable(subscription.error))
}
```

| Option | Default | Purpose |
| --- | --- | --- |
| `afterSeq` | | Replay changes after this sequence before streaming live |
| `lastEventId` | | Resume from a previous `subscription.lastEventId` |
| `reconnect` | `true` | Reconnect after a dropped stream |
| `reconnectDelayMs` | `1000` | Base backoff delay |
| `maxReconnectAttempts` | `10` | Attempts before giving up |
| `signal` | | Abort to close the stream. `subscription.close()` does the same |

Each event has `eventId` (`{seq}:{hlc}`), `seq`, `hlc`, `opId`, `originNode`, `eventType` (`insert`, `update`, `delete` or `overflow`), `database`, `collection`, `documentId`, `document` and `timestamp`. `hlc` is a string holding the exact 64-bit hybrid logical clock, parsed from the raw payload so no precision is lost. See [Realtime](/realtime) for the wire format.

## Files

```ts
const files = ts.files(projectId)
unwrap(await files.createBucket('avatars'))

const avatars = files.bucket('avatars')
const info = unwrap(await avatars.put('users/ada.png', new Uint8Array([137, 80, 78, 71]), { contentType: 'image/png' }))
console.log(info.sizeBytes, info.sha256)

const download = unwrap(await avatars.get('users/ada.png'))
const bytes = unwrap(await download.bytes())

for (const obj of unwrap(await avatars.list({ prefix: 'users/' }))) {
  console.log(obj.key, obj.sizeBytes)
}

unwrap(await avatars.delete('users/ada.png'))
```

`put` accepts `Uint8Array`, `ArrayBuffer`, `Blob`, `string` or `ReadableStream<Uint8Array>`. Downloads expose `body` as a stream plus `arrayBuffer()`, `bytes()`, `text()` and `blob()`, each returning an `SdkResult`.

## Backups and restore

```ts
const backup = unwrap(await db.createBackup({ label: 'before-migration' }))
const all = unwrap(await db.listBackups())

const archive = unwrap(await db.downloadBackup(backup.id))
console.log(archive.fileName, archive.sha256)

const restored = unwrap(await db.restoreBackup(backup.id))
console.log(restored.restoreEpoch, restored.lastSeq)

unwrap(await db.deleteBackup(backup.id))
```

Backups are Zstd-compressed SQLite snapshots with SHA-256 checksums. A restore bumps the database `restoreEpoch` so every replica converges on the restored state. See [Operations](/operations#backups-and-restore).

## Tiered storage

```ts
const storage = unwrap(await db.getStorage())
console.log(storage.tier, storage.tieringEnabled, storage.localBytes, storage.restoreEpoch)

const evicted = await db.evict()
if (evicted.ok) {
  console.log(evicted.data.s3Key, evicted.data.compressedBytes)
} else {
  console.log(evicted.error.code)
}
```

`tier` is `hot` or `cold`. Cold databases hydrate transparently on the next request. `evict()` fails with `tiering_disabled` when the node has no object storage configured.

## Billing

```ts
for (const plan of unwrap(await ts.billing.plans())) {
  console.log(plan.slug, plan.monthlyPriceCents / 100, plan.limits.maxStorageBytes)
}

const subscription = unwrap(await ts.billing.subscription())

const checkout = unwrap(
  await ts.billing.checkout({
    planSlug: 'scale',
    successUrl: 'https://example.com/billing/success',
    cancelUrl: 'https://example.com/billing/cancel'
  })
)

const portal = unwrap(await ts.billing.portal({ returnUrl: 'https://example.com/settings' }))
const usage = unwrap(await ts.billing.usage(projectId))
console.log(usage.monthlyRequests, usage.limits.maxMonthlyRequests)
```

Plans are `free` ($0), `pro` ($29/mo) and `scale` ($99/mo). See [Auth & Billing](/auth-and-billing#plans).

## Analytics

```ts
const analytics = unwrap(await ts.analytics.getAnalytics(projectId, { range: '24h', database: 'main' }))
console.log(analytics.totals.requests, analytics.totals.latencyMs.p95, analytics.storage.coldDbBytes)

const summary = unwrap(await ts.analytics.getMetricsSummary(projectId, { range: '7d' }))
console.log(summary.errorRate, summary.p99Ms)
```

`range` is `'1h'` (default), `'24h'`, `'7d'` or `'30d'`.

## Webhooks

```ts
const hooks = ts.webhooks(projectId)

const hook = unwrap(
  await hooks.create({
    url: 'https://example.com/hooks/terrascale',
    events: ['document.created', 'document.updated', 'backup.completed'],
    description: 'search indexer'
  })
)
console.log(hook.secret)

unwrap(await hooks.update(hook.id, { enabled: false }))
const ping = unwrap(await hooks.test(hook.id))

for (const delivery of unwrap(await hooks.listDeliveries(hook.id, { limit: 20 }))) {
  console.log(delivery.eventType, delivery.status, delivery.attemptCount, delivery.lastStatusCode)
}
```

The `whsec_...` secret is returned once. See [Webhooks](/webhooks) for event types and signature verification.

## OAuth clients and discovery

```ts
const oauthClient = unwrap(
  await ts.oauthClients.create(projectId, { name: 'cli', redirectUris: ['http://127.0.0.1:7777/callback'] })
)
console.log(oauthClient.client.clientId)

const discovery = unwrap(await ts.discovery.discovery())
console.log(discovery.endpoints.oidcConfiguration, discovery.endpoints.openApi, discovery.regions.length)
```

`ts.discovery` also offers `health()`, `ready()`, `regions()`, `openIdConfiguration()` and `jwks()`.

## Read-your-writes bookmarks

Every database write returns `X-TerraScale-Bookmark: {originNode}:{seq}:{hlc}`. The client keeps the newest bookmark it has seen (`ts.bookmark`) and sends it on later requests. A node that has not yet replicated that write waits for it before answering, and reports `X-TerraScale-Bookmark-Status: reached` or `timeout`.

Carry a bookmark to another client, such as one pinned to a different region:

```ts
const replica = createClient({
  url: 'https://us-1.terrascale.tech',
  apiKey: process.env.TS_KEY ?? null,
  bookmark: ts.bookmark
})

const fresh = unwrap(await replica.db(projectId, 'main').collection(posts).get(post.id))
```

`ts.setBookmark(null)` clears it, and `forwardBookmarks: false` turns forwarding off. `BOOKMARK_HEADER`, `REQUEST_ID_HEADER` and `parseBookmark` are exported for custom transports.
