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

The package is ESM only and needs Node.js 20 or newer (`engines.node >= 20`). It has three entry points, each with its own types:

| Import | Contents |
| --- | --- |
| `@terrascale/sdk` | The client, collections, queries, [Live queries](#live-queries), files, webhooks and every type |
| `@terrascale/sdk/signals` | A tiny reactive signals library that turns Live handles into signals |
| `@terrascale/sdk/react` | `useLive` and `useSignal` hooks. `react` is only needed if you import this entry |

Deep imports such as `@terrascale/sdk/dist/http.js` are not supported.

To build or pack the SDK from this repository, use the `sdk/ts` scripts. `npm pack` and `npm publish` run `prepack`, which compiles `src/` into `dist/` first:

```sh
npm --prefix sdk/ts ci
npm --prefix sdk/ts run build
cd sdk/ts && npm pack
```

Install the resulting `terrascale-sdk-0.1.0.tgz` in another project with `npm install ./terrascale-sdk-0.1.0.tgz`.

## Connect

```ts
import { createClient } from '@terrascale/sdk'

const ts = createClient({
  url: 'https://terrascale.tech',
  apiKey: process.env.TS_KEY ?? null
})

const db = ts.db('main')
```

With an API key, `ts.db(name)` calls the short `/databases/{name}/...` routes and the project is inferred from the key (`db.projectInferred` is `true`). With a user session or OAuth token, name the project: `ts.db(projectId, 'main')` calls `/projects/{projectId}/databases/main/...`. Both return the same `DatabaseClient`. See [Routes and credentials](/data-model#routes-and-credentials).

```ts
const sessionClient = createClient({ url: 'https://terrascale.tech', token: process.env.TS_TOKEN ?? null })
const projectId = process.env.TS_PROJECT ?? ''
const scoped = sessionClient.db(projectId, 'main')
```

| Option | Default | Purpose |
| --- | --- | --- |
| `url` | | Base URL, such as `https://terrascale.tech` or `http://127.0.0.1:8080` |
| `apiKey` | `null` | Project API key (`ts_key_...`) sent as `Authorization: Bearer` |
| `token` | `null` | Session token (`ts_sess_...`). Takes precedence over `apiKey` |
| `credentials` | | Pass `'include'` in a same-origin browser app to reuse the `ts_session` cookie |
| `fetch` | `globalThis.fetch` | Custom fetch implementation |
| `headers` | | Extra headers on every request |
| `timeoutMs` | `30000` | Per-request timeout in milliseconds. `0` or `null` disables it. Override per call with `{ timeoutMs }` |
| `bookmark` | `null` | Initial causal bookmark (see [Bookmarks](#read-your-writes-bookmarks)) |
| `forwardBookmarks` | `true` | Send the latest bookmark on every request |

A timed-out request fails with `kind: 'timeout'`. For JSON calls the timeout covers the whole request, including reading the response body. For file downloads, backup downloads and event streams it covers only the wait for response headers, so a long download or an open `subscribe()` is not cut off.

The client exposes `ts.auth`, `ts.projects`, `ts.billing`, `ts.analytics`, `ts.oauthClients`, `ts.discovery` and `ts.databases`, plus the factories `ts.db(database)` or `ts.db(projectId, database)`, `ts.files()` or `ts.files(projectId)`, and `ts.webhooks()` or `ts.webhooks(projectId)`. `ts.withToken(token)` returns a new client that shares the transport settings but carries its own token, and `ts.setToken(token)` changes the token in place.

`ts.databases` manages the API key's own project through the short `/databases` routes (`unwrap` is defined in [Results, not exceptions](#results-not-exceptions)):

```ts
const created = unwrap(await ts.databases.create('analytics'))
const all = unwrap(await ts.databases.list())
const details = unwrap(await ts.databases.get('main'))
const page = unwrap(await ts.databases.listPage({ limit: 50 }))
unwrap(await ts.databases.delete('analytics'))
const main = ts.databases.db('main')
```

### Browsers and CORS

A browser app served from the same origin as the API needs nothing extra. An app on another origin, such as a Vite dev server on `http://localhost:5173`, works only if the server lists that origin in `TS_ALLOWED_ORIGINS` (see [CORS](/architecture#cors)). Cross-origin requests cannot carry cookies, so authenticate with `token` or `apiKey` there, not `credentials: 'include'`. Never ship a project API key to a browser; use a session token or an OAuth access token instead.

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

`SdkError` carries `kind` (`http`, `network`, `timeout`, `aborted`, `parse`, `invalid`), `category`, `status`, the API `code` (such as `unique_violation`), `message`, and, when the server sent them, `requestId` (from `X-Request-ID`) and `retryAfterSeconds`. `isRetryable(error)` is `true` for rate limits, `503`, `5xx`, network errors and timeouts, except the codes that will not change on retry: `feature_unavailable`, `billing_not_configured`, `provider_not_configured` and `tiering_disabled`.

`code` is typed as `SdkErrorCode`, which is the exported `KnownErrorCode` union widened with `string`. `KnownErrorCode` covers the server codes, such as `owner_session_required`, `precondition_failed` and `database_busy`, and the SDK's own codes: `network_error`, `timeout`, `aborted`, `parse_error`, `idle_timeout`, `stream_ended`, `invalid_event_stream`, and the webhook verification codes (`signature_*` and `crypto_unavailable`). Any other code still arrives as a plain string.

`403` failures such as `insufficient_scope`, `owner_session_required` and `csrf_blocked` have category `forbidden`. A failed write precondition (`412 precondition_failed`) has category `conflict`. When a proxy answers with an HTML error page instead of JSON, `message` holds a short summary rather than the raw HTML.

Paths are checked before any request is sent. An empty, `.` or `..` segment in a collection, document, bucket or object key, or a segment containing `\` or a control character such as NUL, fails with `kind: 'invalid'` and code `validation_error`. A key such as `users/../avatar.png` is therefore never sent, so it cannot delete a parent resource.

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

`register`, `login`, `logout`, `logoutAll` and `deleteMe` store or clear the session token on the client. Pass `{ persistToken: false }` to keep the client unchanged, which is what a server handling many users should do; then call `ts.withToken(session.data.token)` per user. Projects, API keys and OAuth clients require a session token; API keys cannot manage them (`403 owner_session_required`).

### Account lifecycle

```ts
unwrap(await ts.auth.updateMe({ name: 'Ada Lovelace' }))
unwrap(await ts.auth.changePassword({ currentPassword: 'correct-horse-battery', newPassword: 'even-longer-passphrase' }))

for (const s of unwrap(await ts.auth.listSessions())) {
  console.log(s.id, s.current, s.createdAt, s.expiresAt)
}
unwrap(await ts.auth.revokeSession('01JFSESSION...'))

unwrap(await ts.auth.logoutAll())

const start = ts.auth.socialStartUrl('github', '/dashboard')
if (start.ok) {
  window.location.assign(start.data)
}
```

| Method | Route |
| --- | --- |
| `me()` | `GET /auth/me` |
| `updateMe({ name })` | `PATCH /auth/me` |
| `deleteMe()` | `DELETE /auth/me` |
| `changePassword({ currentPassword, newPassword })` | `POST /auth/password` |
| `listSessions()` | `GET /auth/sessions` |
| `revokeSession(sessionId)` | `DELETE /auth/sessions/{sessionId}` |
| `logoutAll()` | `POST /auth/logout-all` |
| `socialStartUrl(provider, next?)` | Builds `/auth/social/{provider}/start?next=...` without a request |

`logoutAll` revokes every session including the current one, and `deleteMe` deletes the account with all its projects, so both clear the client's token. See [Account lifecycle](/auth-and-billing#account-lifecycle) for the server rules.

### Projects and scoped keys

```ts
unwrap(await ts.projects.update(project.id, { name: 'blog-prod' }))
console.log(unwrap(await ts.projects.get(project.id)).name)

const reader = unwrap(
  await ts.projects.createKey(project.id, 'analytics-reader', {
    scopes: ['read'],
    expiresAt: new Date(Date.now() + 30 * 24 * 3600 * 1000)
  })
)

const rotated = unwrap(await ts.projects.rotateKey(project.id, reader.key.id))
console.log(rotated.secret)

for (const k of unwrap(await ts.projects.listKeys(project.id))) {
  console.log(k.name, k.scopes, k.expiresAt, k.lastUsedAt)
}

const details = unwrap(await ts.projects.getDatabase(project.id, 'main'))
```

Omit `scopes` for a full-access key, or list any of `'read'`, `'write'` and `'admin'`. `rotateKey` replaces the secret in place: the key keeps its id, name, scopes and expiry, and the old secret stops working. See [Scopes](/auth-and-billing#scopes).

### Pagination

Every list method has a `...Page` twin that takes `{ limit, cursor }` (`{ limit, before }` for webhook deliveries) and returns `{ items, nextCursor }`. The plain list methods return the first page as an array and accept the same options.

```ts
let cursor: string | null = null
do {
  const result = await ts.projects.listPage({ limit: 50, cursor })
  const page = unwrap(result)
  for (const p of page.items) {
    console.log(p.id, p.name)
  }
  cursor = page.nextCursor
} while (cursor !== null)
```

| Pages | Method |
| --- | --- |
| Projects | `ts.projects.listPage(options)` |
| API keys | `ts.projects.listKeysPage(projectId, options)` |
| Databases | `ts.projects.listDatabasesPage(projectId, options)` |
| OAuth clients | `ts.oauthClients.listPage(projectId, options)` |
| Buckets | `files.listBucketsPage(options)` |
| Objects | `files.listObjectsPage(bucket, { prefix, limit, cursor })` or `bucket.listPage(...)` |
| Webhook deliveries | `hooks.listDeliveriesPage(webhookId, { limit, before })` |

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

### Schema evolution

```ts
unwrap(await postsCol.dropField('category'))
unwrap(await db.dropRelation('posts', 'writer'))

for (const index of unwrap(await postsCol.listIndexes())) {
  console.log(index.name, index.fields, index.unique, index.implicit)
}

const info = unwrap(await db.get())
console.log(info.collectionCount, info.tier, info.lastSeq, info.restoreEpoch)
```

`dropField` and `dropRelation` return the updated `CollectionDefinition` and exist on both `db` (with a collection argument) and collection handles. `listIndexes` includes the implicit `{field}_unique` index behind every unique field, flagged `implicit: true`. See [Schema evolution](/data-model#schema-evolution) for which fields can be dropped.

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

const loaded = unwrap(await postsCol.get(post.id, { include: ['author'], select: ['title', 'views'] }))
console.log(loaded.data.title, loaded.createdAt, loaded.updatedAt)

unwrap(await postsCol.delete('welcome'))
```

`posts` is a `hybrid` collection, so `tags` is stored as JSON next to the typed columns. Every read returns `StoredDocument<T>`: `{ id, createdAt, updatedAt, data }`. `get(id, { include, select })` sends `?include=` and `?select=`, so `data` holds only the selected fields plus the included relations.

### Conditional writes and `$unset`

Pass the `updatedAt` you last read as `expectedUpdatedAt` to make an update or delete fail if someone else changed the document first. List fields in `unset` to remove them in the same patch.

```ts
const current = unwrap(await postsCol.get(post.id))

const saved = await postsCol.update(
  post.id,
  { views: (current.data.views ?? 0) + 1 },
  { expectedUpdatedAt: current.updatedAt, unset: ['rating'] }
)
if (!saved.ok && saved.error.code === 'precondition_failed') {
  console.log('changed by someone else, reload and retry')
}

unwrap(await postsCol.delete(post.id, { expectedUpdatedAt: current.updatedAt }))
```

`expectedUpdatedAt` takes the ISO string or a `Date`. A mismatch fails with `412 precondition_failed` (category `conflict`). See [Optimistic concurrency](/data-model#optimistic-concurrency).

### Bulk inserts, updates and deletes

```ts
const batch = unwrap(await postsCol.bulkInsert([
  { title: 'First post', authorId: author.id, published: true, views: 0 },
  { title: 'Second post', authorId: author.id, published: false, views: 0 }
]))
console.log(batch.count, batch.items.map((p) => p.id))

const archived = unwrap(await postsCol.bulkUpdate((f) => f.lt('views', 10), { published: false }))
console.log(archived.matched, archived.affected, archived.ids)

unwrap(await postsCol.bulkDelete((f) => f.and(f.eq('published', false), f.lt('views', 1))))
```

All three run atomically and require the `write` scope on API keys. `bulkInsert` accepts 1–250 documents in one transaction. `bulkUpdate` and `bulkDelete` take a callback, a [shorthand object](#shorthand-filters) such as `{ published: false }`, or a canonical `FilterNode` and fail with `400 validation_error` if more than 1000 documents match. See [Bulk updates and deletes](/data-model#bulk-updates-and-deletes).

## Schemaless documents

```ts
const events = db.collection('events')
unwrap(await events.create())
unwrap(await events.insert({ type: 'signup', meta: { source: 'web' } }))
unwrap(await events.createIndex('by_source', ['meta.source']))
```

An untyped handle's `create()` makes a `Schemaless` collection. JSON paths such as `meta.source` work in filters, sorts and indexes.

## Queries

### List, count and get

`list()` calls `GET .../documents` with everything in the query string:

```ts
const top = unwrap(
  await postsCol.list({
    where: { published: true, views: { gte: 10 } },
    sort: ['-views', 'title'],
    include: ['author'],
    select: ['title', 'views'],
    limit: 20
  })
)
console.log(top.total, top.items.map((item) => item.data.title))

const openCount = unwrap(await postsCol.count({ published: true }))
const allCount = unwrap(await postsCol.count())
```

| `list` option | Notes |
| --- | --- |
| `where` | Shorthand object, canonical `FilterNode` or `(f) => ...` callback |
| `sort` | `'-views'`, `['-views', 'title']` or `{ field, direction }` objects |
| `include`, `select` | Relation and field names |
| `limit`, `offset`, `cursor`, `includeTotal` | As in [Querying](/querying#list-documents) |

`count(where?)` resolves to a plain `number`. It runs a `Count` aggregate, so it works with every filter the aggregate route accepts.

### Shorthand filters

Every `where` in the SDK, including `list`, `count`, `search`, bulk writes, the query builder and Live queries, accepts the same shorthand as the [API](/querying#shorthand-filters):

```ts
const urgent = unwrap(
  await db.collection('tickets').list({
    where: {
      status: 'open',
      score: { gte: 10 },
      $or: [{ priority: 'high' }, { tags: { arrayContains: 'urgent' } }],
      $not: { title: { contains: 'test' } }
    }
  })
)

const withPosts = unwrap(
  await db.collection('authors').list({ where: { posts: { relation: { views: { gt: 1000 } } } } })
)
```

Operator keys are `eq`, `neq`, `gt`, `gte`, `lt`, `lte`, `in`, `notIn`, `contains`, `iContains`, `startsWith`, `endsWith`, `arrayContains`, `isNull`, `exists` and `relation`; logical keys are `$and`, `$or`, `$not` and `$relation`. For typed collections, field keys and operator values are checked against the definition. The `$`-prefixed operator spelling of the HTTP API, such as `{ $gte: 10 }`, also works on untyped handles. Dates become ISO strings. `compileShorthand(where)` returns the canonical `FilterNode` the SDK sends.

### Query builder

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

Pass a callback for compound filters. `f` exposes `eq`, `neq`, `gt`, `gte`, `lt`, `lte`, `in`, `notIn`, `contains`, `iContains`, `startsWith`, `endsWith`, `arrayContains`, `exists`, `isNull`, `isNotNull`, `and`, `or`, `not` and `relation`. `contains`, `startsWith` and `endsWith` are case-sensitive; use `iContains` to ignore case.

```ts
const flagged = await postsCol
  .query()
  .where((f) => f.or(f.gte('views', 1000), f.isNull('rating')))
  .not((f) => f.contains('title', 'draft'))
  .select('title', 'views')
  .first()
```

```ts
const tagged = await postsCol
  .query()
  .where((f) => f.and(f.arrayContains('tags', 'intro'), f.exists('rating'), f.notIn('author_id', ['spam-bot'])))
  .where((f) => f.iContains('title', 'terrascale'))
  .run()
```

`run()` returns `{ items, total, limit, offset, nextCursor }`, where `nextCursor` is present only when another page exists. `first()` returns the first document or `null`. Use `runQuery(request)` to send a raw `QueryRequest` as documented in [Querying](/querying).

### Cursor pagination

`cursor()` continues from the previous page's `nextCursor`, which is more stable than `offset` while documents are being written. `includeTotal(false)` skips the count query when you do not need `total`.

```ts
const newest = postsCol.query().sort('createdAt', 'desc').limit(100).includeTotal(false)

let page = unwrap(await newest.run())
for (;;) {
  for (const item of page.items) {
    console.log(item.id)
  }
  if (!page.nextCursor) {
    break
  }
  page = unwrap(await newest.cursor(page.nextCursor).run())
}
```

A cursor is only valid for the same filter and sort. See [Pagination](/querying#pagination).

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

const hits = unwrap(
  await postsCol.search('hybrid sqlite', {
    where: { published: true },
    include: ['author'],
    select: ['title', 'views'],
    includeTotal: false,
    limit: 20
  })
)
```

Rows are typed with the `groupBy` fields and metric aliases. `search(query, options)` runs BM25-ranked FTS5 search through `POST .../search`; `where`, `include`, `select`, `includeTotal`, `limit` (1 to 200, default 20) and `offset` are optional.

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

## Live queries

`db.live()` opens one [TerraScale Live](/realtime#terrascale-live) stream (`POST /databases/{database}/live`) and keeps the results of up to 16 queries, documents, searches and aggregates current in memory. The SDK applies every `put`, `chg`, `rm` and `mv` for you, verifies each query digest and reconnects with resume, so a reconnect transfers only what changed.

```ts
const live = db.live()

const top = live.query(postsCol, (q) =>
  q.where('published', 'eq', true).include('author').sort('views', 'desc').limit(20).includeTotal()
)
const drafts = live.query('posts', { where: { published: false }, sort: ['-updatedAt'], limit: 50, total: true })
const one = live.doc(postsCol, 'live-queries', { select: ['title', 'views'] })
const hits = live.search(postsCol, 'hybrid sqlite', { where: { published: true }, limit: 10 })
const byAuthor = live.aggregate(postsCol, {
  where: { published: true },
  groupBy: ['author_id'],
  metrics: [
    { as: 'posts', function: 'count' },
    { as: 'views', function: 'sum', field: 'views' }
  ]
})

const stop = top.subscribe(() => {
  const snap = top.get()
  console.log(snap.status, snap.total, snap.items.map((row) => row.data.title))
})

stop()
top.close()
live.close()
```

| Method | Live query kind | Options |
| --- | --- | --- |
| `query(collection, options \| builder, { name })` | `list` | `where`, `sort`, `include`, `select`, `limit` (1 to 500, default 50), `total`, `name`. Or a `(q) => q...` builder callback; `offset` and cursors are rejected |
| `doc(collection, id, options)` | `document` | `include`, `select`, `name` |
| `search(collection, text, options)` | `search` | `where`, `limit`, `include`, `select`, `name` |
| `aggregate(collection, options)` | `aggregate` | `where`, `groupBy`, `metrics`, `name` |

`collection` is a name, a `defineCollection` definition or a collection handle; definitions and typed handles type the rows. `where` takes the same canonical, shorthand or callback filters as [queries](#shorthand-filters). `name` sets the stream alias; it defaults to a generated one.

Adding or closing a handle reconnects the session after `debounceMs`, resuming every other query from its last digest. For a single query, `col.live(query?, options?)` opens a session that the handle owns: closing the handle closes the session.

```ts
const feed = postsCol.live({ where: { published: true }, sort: ['-views'], limit: 10 })
feed.subscribe(() => console.log(feed.get().items.length))
feed.close()
```

### Handles and snapshots

Every method returns a `LiveQueryHandle`:

| Member | Purpose |
| --- | --- |
| `subscribe(listener)` | Call `listener` after every change. Returns an unsubscribe function |
| `get()` | The current immutable `LiveSnapshot`. A new object after every change, so `===` detects changes |
| `name`, `collection`, `kind`, `session`, `closed` | The alias, collection, `query`, `doc`, `aggregate` or `search`, owning session, and whether it is closed |
| `close()` | Remove the query from the stream |

| `LiveSnapshot` field | Meaning |
| --- | --- |
| `items` | Rows in server order, as `{ id, createdAt, updatedAt, data, pending? }`. A document query has zero or one row |
| `byId` | The same rows in a `Map` keyed by id |
| `total` | Total matches when `total` was requested, else `null` |
| `aggregateRows` | Aggregate rows, typed with the `groupBy` fields and metric aliases. `null` for other kinds |
| `status` | `connecting`, `live`, `reconnecting`, `error` or `closed` |
| `error` | The `SdkError` for this query or the session, such as `limit_exceeded` or `collection_not_found` |
| `at` | The watermark `{ e, n, s, vv }` of the frame the snapshot reflects |
| `pending` | `true` while an optimistic mutation is overlaid on the rows |

The session itself exposes `status`, `error`, `watermark`, `closed`, `size` (the number of open queries), `reconnect()` and `close()`.

| `db.live(options)` | Default | Purpose |
| --- | --- | --- |
| `debounceMs` | `16` | Wait before reconnecting after queries are added or closed |
| `reconnectDelayMs` | `1000` | Base reconnect backoff, doubled per attempt |
| `maxReconnectDelayMs` | `30000` | Backoff ceiling. A server `retry:` or `Retry-After` is honoured |
| `maxReconnectAttempts` | unlimited | Attempts before the session moves to `error` |
| `idleTimeoutMs` | `60000` | Reconnect when nothing, not even a heartbeat, arrives for this long. `null` or `0` disables it |
| `verifyDigests` | `true` | Recompute each query digest and resynchronize on a mismatch |
| `settleTimeoutMs` | `30000` | Mark an optimistic mutation `stale` when the stream has not confirmed it by then |
| `signal`, `headers` | | Abort to close the session; extra headers on the stream request |

A revoked key or session (`revoked`) moves the session to `error`, and a deleted database or project or an exceeded quota (`closed`) moves it to `closed`; either way `error.code` is the server reason, such as `api_key_revoked` or `database_deleted`. `shutdown` reconnects, normally to another node. An `error` event for one query moves only that handle to `error`. A stream-level `error` reconnects when it is retryable and ends the session otherwise. See [Lifecycle events](/realtime#lifecycle-events).

### Optimistic mutations

`live.mutate` writes through the normal document routes and overlays the change on every live query of that collection until the stream confirms it:

```ts
const created = live.mutate.insert('posts', { title: 'Draft', views: 0, published: true }, { into: [top], at: 'start' })
const bumped = live.mutate.update('posts', 'live-queries', { views: 100 }, { unset: ['rating'] })
const removed = live.mutate.delete('posts', 'old-post')

const written = await created.written
const settled = await created.settled
if (!settled.ok) {
  console.error(settled.error.code)
}
```

| Call | Request | Overlay |
| --- | --- | --- |
| `insert(collection, data, { id, into, at })` | `POST .../documents` with a client ULID unless `id` is given | Added to the handles in `into` at `at` (`'start'`, `'end'` or a function returning an index), marked `pending: true` |
| `update(collection, id, patch, { unset })` | `PATCH .../documents/{id}` with `$unset` | Patch merged into the row wherever it appears |
| `delete(collection, id)` | `DELETE .../documents/{id}` | Row hidden |

Each call returns a `LiveMutation` with `id`, `kind`, `collection`, `status`, `bookmark` and two promises: `written` resolves with the HTTP result, `settled` once the stream has caught up. The status moves `pending`, then `written`, then `settled` when a frame's `vv` covers the write's `X-TerraScale-Bookmark`, so the overlay is dropped in the same render the server rows arrive. A failed write becomes `failed` and its overlay is rolled back. A write the stream has not confirmed after `settleTimeoutMs` becomes `stale` and stays overlaid until a later frame covers it or the session closes. Writes to collections no live query watches settle as soon as they are written. Aggregates are never overlaid.

### Signals and React

`@terrascale/sdk/signals` is a small dependency-free signals library. `toSignal(handle)` turns any handle into a read-only signal of its snapshot:

```ts
import { computed, effect, toSignal } from '@terrascale/sdk/signals'

const topSignal = toSignal(top)
const titles = computed(() => topSignal.value.items.map((row) => row.data.title))

const dispose = effect(() => {
  console.log(titles.value)
})

dispose()
topSignal.dispose()
```

It also exports `signal`, `batch`, `untrack` and `isSignal`. Signals expose `value`, `get()`, `peek()` and `subscribe()`; writable signals add `set()` and `update()`.

`@terrascale/sdk/react` binds handles and signals to React with `useSyncExternalStore`, so components re-render only when the snapshot changes:

```tsx
import { useLive, useSignal } from '@terrascale/sdk/react'

function TopPosts() {
  const snap = useLive(top)
  const names = useSignal(titles)
  if (snap.status === 'connecting') {
    return <p>Loading</p>
  }
  return (
    <ul>
      {snap.items.map((row) => (
        <li key={row.id} style={{ opacity: row.pending ? 0.5 : 1 }}>
          {row.data.title} ({row.data.views})
        </li>
      ))}
      <li>{names.length} posts</li>
    </ul>
  )
}
```

## Realtime

For an audit feed of every insert, update and delete, rather than query results, `subscribe()` opens a raw change stream ([Raw change streams](/realtime#raw-change-streams)) and yields typed change events. It is available at three levels:

| Call | Stream | Resume |
| --- | --- | --- |
| `collection.subscribe(options)` | One collection | `afterSeq`, `lastEventId` |
| `db.subscribe(options)` | Every collection in the database | `afterSeq`, `lastEventId` |
| `ts.projects.subscribe(projectId, options)` | Every database in the project | Live only |

The subscription reconnects with `Last-Event-ID` and exponential backoff capped at 30 seconds, honouring `retry:` and `Retry-After`. Transient failures on the first connect are retried too.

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
| `afterSeq` | | Replay changes after this sequence before streaming live. Not on the project stream |
| `lastEventId` | | Resume from a previous `subscription.lastEventId`. Not on the project stream |
| `events` | all | Only these event types, such as `['insert', 'delete']` |
| `documentId` | | Only changes to this document |
| `reconnect` | `true` | Reconnect after a dropped stream |
| `reconnectDelayMs` | `1000` | Base backoff delay, doubled per attempt up to 30 s |
| `maxReconnectAttempts` | `10` | Attempts before giving up |
| `idleTimeoutMs` | `60000` | Reconnect when nothing, not even a heartbeat, arrives for this long. `0` or `null` disables it |
| `signal` | | Abort to close the stream. `subscription.close()` does the same |
| `headers` | | Extra headers on the stream request |

```ts
const feed = db.subscribe({ events: ['insert'], idleTimeoutMs: 45_000 })
for await (const change of feed) {
  console.log(change.collection, change.documentId)
}

const everything = ts.projects.subscribe(projectId, { events: ['delete'] })
```

Each event has `eventId`, `seq`, `hlc`, `opId`, `originNode`, `eventType` (`insert`, `update`, `delete` or `overflow`), `database`, `collection`, `documentId`, `document` and `timestamp`. `eventId` is `{seq}:{hlc}`, or `{nodeId}:{restoreEpoch}:{seq}:{hlc}` when the server uses the `v2` format; `parseEventId` reads both. `hlc` is a string holding the exact 64-bit hybrid logical clock, parsed from the raw payload so no precision is lost.

The stream ends on its own when the server sends a terminal event:

- `overflow` is yielded as a change with `overflowReason`, and the loop then ends. Re-query, or resubscribe from `subscription.lastEventId`.
- `shutdown` makes the SDK reconnect, normally to another node.
- `revoked` and `closed` end the loop and set `subscription.error` with the server's reason as `code`, such as `credentials_revoked` or `project_deleted`.

Frames without a `data:` line, such as comments and heartbeats, are skipped. See [Realtime](/realtime) for the wire format.

## Files

```ts
const files = ts.files()
unwrap(await files.createBucket('avatars'))

const avatars = files.bucket('avatars')
const info = unwrap(await avatars.put('users/ada.png', new Uint8Array([137, 80, 78, 71]), { contentType: 'image/png' }))
console.log(info.sizeBytes, info.sha256)

const download = unwrap(await avatars.get('users/ada.png'))
const bytes = unwrap(await download.bytes())

for (const obj of unwrap(await avatars.list({ prefix: 'users/', limit: 100 }))) {
  console.log(obj.key, obj.sizeBytes)
}

unwrap(await avatars.delete('users/ada.png'))
```

`put` accepts `Uint8Array`, `ArrayBuffer`, `Blob`, `string` or `ReadableStream<Uint8Array>`. Downloads expose `body` as a stream plus `arrayBuffer()`, `bytes()`, `text()` and `blob()`, each returning an `SdkResult`. If you read `body` yourself and stop early, call `download.close()` so the connection and abort listener are released.

### Caching, ranges and HEAD

```ts
const created = await avatars.put('users/grace.png', bytes, { contentType: 'image/png', ifNoneMatch: '*' })
if (!created.ok && created.error.code === 'precondition_failed') {
  console.log('already exists')
}

const meta = unwrap(await avatars.head('users/ada.png'))
console.log(meta.etag, meta.lastModified, meta.contentLength, meta.sha256)

if (meta.etag !== null) {
  const again = unwrap(await avatars.get('users/ada.png', { ifNoneMatch: meta.etag }))
  if (again.notModified) {
    await again.close()
  }
}

const firstKb = unwrap(await avatars.get('users/ada.png', { range: { start: 0, end: 1023 } }))
console.log(firstKb.status, firstKb.partial, firstKb.contentRange)

const preview = unwrap(await avatars.get('users/ada.png', { disposition: 'inline' }))
```

| Option | On | Effect |
| --- | --- | --- |
| `ifNoneMatch: '*'` | `put` | Create only. Fails with `412 precondition_failed` if the key exists |
| `ifNoneMatch: etag` | `get`, `head` | Returns `notModified: true` (HTTP 304, no body) when the ETag still matches |
| `range` | `get` | `{ start, end? }`, `{ suffix }` or a raw `bytes=...` string. Returns `206` with `partial: true` and `contentRange` |
| `disposition: 'inline'` | `get` | Ask for inline display. The server only honours it for safe media types |

`DownloadedObject` and `head()` results carry `status`, `notModified`, `etag`, `lastModified`, `contentType`, `contentLength` and `sha256`. See [Files](/files#download).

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

`tier` is `hot` or `cold`. Cold databases hydrate transparently on the next request; call `db.hydrate()` to warm one up ahead of traffic. It returns `{ databaseKey, databaseName, tier, hydrated, rawBytes }`, where `hydrated` is `false` if the database was already hot. `evict()` fails with `tiering_disabled` when the node has no object storage configured. See [Hydrate](/operations#hydrate).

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

const account = unwrap(await ts.billing.getAccountUsage())
console.log(account.effectivePlanSlug, account.subscriptionStatus, account.storageBytes, account.limits.maxStorageBytes)
```

`getAccountUsage()` (`GET /billing/usage`, session token only) sums every project you own: counts, database, backup and object bytes, and the limits of your effective plan. A request over a quota fails with `402 plan_limit_exceeded` (category `plan_limit_exceeded`). See [Quotas](/auth-and-billing#quotas).

Plans are `free` ($0), `pro` ($29/mo) and `scale` ($99/mo). See [Auth & Billing](/auth-and-billing#plans).

## Analytics

```ts
const analytics = unwrap(await ts.analytics.getAnalytics(projectId, { range: '24h', database: 'main' }))
console.log(analytics.totals.requests, analytics.totals.latencyMs.p95, analytics.storage.coldDbBytes)

const summary = unwrap(await ts.analytics.getMetricsSummary(projectId, { range: '7d' }))
console.log(summary.errorRate, summary.p99Ms)
```

`range` is `'1h'` (default), `'24h'`, `'7d'` or `'30d'`. With an API key, omit `projectId` to use the short `/analytics`, `/metrics/summary` and `/usage` routes (`ts.analytics.getAnalytics({ range: '24h' })`, `ts.analytics.getMetricsSummary()`, `ts.billing.usage()`).

## Webhooks

```ts
const hooks = ts.webhooks()
```

Pass `ts.webhooks(projectId)` when authenticating with a user JWT. With an API key, `ts.webhooks()` infers the project via `/webhooks`:

```ts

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
console.log(ping.status, ping.lastStatusCode)

const page = unwrap(await hooks.listDeliveriesPage(hook.id, { limit: 20 }))
for (const delivery of page.items) {
  console.log(delivery.eventType, delivery.status, delivery.attemptCount, delivery.lastStatusCode)
}
const older = unwrap(await hooks.listDeliveriesPage(hook.id, { limit: 20, before: page.nextCursor }))

const rotated = unwrap(await hooks.rotateSecret(hook.id))
console.log(rotated.secret, rotated.previousSecretExpiresAt)

const failed = page.items.find((d) => d.status === 'failed')
if (failed !== undefined) {
  unwrap(await hooks.redeliver(hook.id, failed.id))
}
```

The `whsec_...` secret is returned once by `create` and `rotateSecret`. After a rotation the old secret keeps signing alongside the new one until `previousSecretExpiresAt` (24 hours). `test` delivers a ping synchronously and returns the finished delivery. See [Webhooks](/webhooks) for event types, retries and errors.

### Verify signatures

`verifyWebhookSignature` checks the `X-TerraScale-Signature` header with WebCrypto HMAC-SHA256, so it runs on Node.js 20+, Bun, Deno, Workers and browsers. It accepts headers with several `v1=` values, which the server sends during a secret rotation.

```ts
import { verifyWebhookSignature, WEBHOOK_SIGNATURE_HEADER } from '@terrascale/sdk'

export async function handle(request: Request): Promise<Response> {
  const raw = await request.text()
  const verified = await verifyWebhookSignature(
    process.env.TS_WEBHOOK_SECRET ?? '',
    request.headers.get(WEBHOOK_SIGNATURE_HEADER),
    raw,
    { toleranceSeconds: 300 }
  )
  if (!verified.ok) {
    return new Response(verified.error.message, { status: 400 })
  }
  const event = JSON.parse(raw)
  console.log(event.type, verified.data.timestamp)
  return new Response(null, { status: 204 })
}
```

Pass the raw body (`string`, `Uint8Array` or `ArrayBuffer`), not re-serialized JSON. `toleranceSeconds` defaults to `DEFAULT_WEBHOOK_TOLERANCE_SECONDS` (300); `now` overrides the clock in tests. On success `data` holds the signed `timestamp` and the `signatureIndex` of the matching `v1` value. `parseWebhookSignature` exposes the parsed header, and `WEBHOOK_EVENT_HEADER` and `WEBHOOK_DELIVERY_HEADER` name the other delivery headers.

## OAuth clients and discovery

```ts
const oauthClient = unwrap(
  await ts.oauthClients.create(projectId, { name: 'cli', redirectUris: ['http://127.0.0.1:7777/callback'] })
)
const clientId = oauthClient.client.clientId

const discovery = unwrap(await ts.discovery.discovery())
console.log(discovery.endpoints.oidcConfiguration, discovery.endpoints.openApi, discovery.regions.length)
```

`ts.discovery` also offers `health()`, `ready()`, `regions()`, `openIdConfiguration()` and `jwks()`. `discovery.capabilities` reports which optional features this node has enabled.

Manage a client and run the token flow:

| Method | Route |
| --- | --- |
| `ts.oauthClients.update(projectId, clientId, input)` | `PATCH /projects/{projectId}/oauth/clients/{clientId}` |
| `ts.oauthClients.rotateSecret(projectId, clientId)` | `POST .../oauth/clients/{clientId}/rotate-secret`. Confidential clients only |
| `ts.oauthClients.listPage(projectId, { limit, cursor })` | `GET /projects/{projectId}/oauth/clients` |
| `ts.oauthClients.exchangeCode(input)` | `POST /oauth/token` with `grant_type=authorization_code` |
| `ts.oauthClients.refreshToken(input)` | `POST /oauth/token` with `grant_type=refresh_token` |
| `ts.oauthClients.revokeToken(input)` | `POST /oauth/revoke` |
| `ts.oauthClients.getUserInfo(accessToken?)` | `GET /oauth/userinfo` |

```ts
const tokens = unwrap(
  await ts.oauthClients.exchangeCode({
    clientId,
    code: 'code-from-callback',
    redirectUri: 'http://127.0.0.1:7777/callback',
    codeVerifier: 'pkce-verifier'
  })
)
const me = unwrap(await ts.oauthClients.getUserInfo(tokens.access_token))
unwrap(await ts.oauthClients.revokeToken({ clientId, token: tokens.refresh_token ?? '' }))
```

See [OAuth](/auth-and-billing#oauth-oidc) for the flow and which tokens revocation affects.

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
