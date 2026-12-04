# TypeScript SDK

`@terrascale/sdk` is the typed TypeScript client for TerraScale. It runs on Node.js, Bun, Deno, Cloudflare Workers and browsers, has zero runtime dependencies, and accepts the exact JSON shapes documented in [Querying](/querying).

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
import { TerraScaleClient } from '@terrascale/sdk'

const ts = new TerraScaleClient({
  baseUrl: 'https://terrascale.tech',
  apiKey: process.env.TS_KEY
})
```

`apiKey` accepts a project API key (`ts_key_...`) or a session token (`ts_sess_...`). In the browser, omit it and pass `credentials: 'include'` to reuse the `ts_session` cookie.

## Projects, databases and collections

```ts
const project = await ts.projects.create({ name: 'blog' })
const { secret } = await ts.projects.createKey(project.id, { name: 'backend' })

await ts.project(project.id).databases.create({ name: 'main' })
const db = ts.project(project.id).database('main')

await db.collections.create({
  name: 'authors',
  mode: 'Schema',
  fields: [
    { name: 'name', type: 'Text', required: true },
    { name: 'email', type: 'Text', required: true, unique: true }
  ]
})

await db.collections.create({
  name: 'posts',
  mode: 'Hybrid',
  fields: [
    { name: 'title', type: 'Text', required: true },
    { name: 'views', type: 'Whole', defaultValue: '0' },
    { name: 'published', type: 'Bool' },
    { name: 'author_id', type: 'Ref', required: true, refCollection: 'authors', onDelete: 'Cascade' }
  ],
  indexes: [{ name: 'by_author_views', fields: ['author_id', 'views'] }]
})

await db.collections.addField('posts', { field: { name: 'category', type: 'Text', searchable: true } })
await db.collections.createIndex('posts', { name: 'by_category', fields: ['category'] })
```

## Typed documents

```ts
interface Author {
  name: string
  email: string
}

interface Post {
  title: string
  views: number
  published: boolean
  author_id: string
  tags?: string[]
}

const authors = db.collection<Author>('authors')
const posts = db.collection<Post>('posts')
```

## CRUD

```ts
const ada = await authors.create({ name: 'Ada', email: 'ada@example.com' })

const post = await posts.create({
  title: 'Hello TerraScale',
  views: 0,
  published: true,
  author_id: ada.id,
  tags: ['intro']
})

const loaded = await posts.get(post.id)
console.log(loaded.data.title)

await posts.update(post.id, { views: 42 })

await posts.upsert('welcome', { title: 'Welcome', views: 0, published: false, author_id: ada.id })

await posts.delete('welcome')
```

Every call returns `StoredDocument<T>`: `{ id, createdAt, updatedAt, data }`.

## Filters

Use the `f` helpers, or pass raw `FilterNode` objects. Both produce the same JSON.

```ts
import { f } from '@terrascale/sdk'

const page = await posts.query({
  where: f.and(
    f.eq('published', true),
    f.or(f.gte('views', 1000), f.eq('meta.featured', true)),
    f.not(f.contains('title', 'draft'))
  ),
  sort: [
    { field: 'views', direction: 'Desc' },
    { field: 'title', direction: 'Asc' }
  ],
  select: ['title', 'views'],
  limit: 20,
  offset: 0
})

console.log(`${page.items.length} of ${page.total}`)

const raw = await posts.query({
  where: { op: 'In', field: 'meta.channel', value: ['web', 'mobile'] }
})
```

Helpers: `f.eq`, `f.neq`, `f.gt`, `f.gte`, `f.lt`, `f.lte`, `f.in`, `f.contains`, `f.startsWith`, `f.endsWith`, `f.isNull`, `f.and`, `f.or`, `f.not` and `f.relation`.

## Relations and includes

```ts
const withAuthor = await posts.query({
  where: f.eq('published', true),
  include: [{ relation: 'author' }],
  limit: 10
})

for (const item of withAuthor.items) {
  const author = item.data.author as StoredAuthor | null
  console.log(item.data.title, author?.name)
}

type StoredAuthor = Author & { id: string; createdAt: string; updatedAt: string }

const prolific = await authors.query({
  where: f.relation('posts', f.gt('views', 1000)),
  include: [
    {
      relation: 'posts',
      as: 'latest_posts',
      where: f.eq('published', true),
      sort: [{ field: 'createdAt', direction: 'Desc' }],
      limit: 5,
      include: [{ relation: 'comments', limit: 3 }]
    }
  ]
})

const single = await posts.get(post.id, { include: ['author', 'comments'] })
```

## Aggregations

```ts
const { rows } = await posts.aggregate({
  where: f.eq('published', true),
  groupBy: ['author_id'],
  metrics: [
    { as: 'posts', function: 'Count' },
    { as: 'total_views', function: 'Sum', field: 'views' },
    { as: 'avg_rating', function: 'Avg', field: 'rating' },
    { as: 'first_post', function: 'Min', field: 'createdAt' },
    { as: 'best_rating', function: 'Max', field: 'rating' }
  ]
})

for (const row of rows) {
  console.log(row.author_id, row.posts, row.total_views)
}
```

## FTS5 search

```ts
const hits = await posts.search({ query: 'hybrid sqlite', limit: 20 })

for (const hit of hits.items) {
  console.log(hit.data.title)
}
```

## ACID transactions

```ts
const { results } = await db.transaction([
  { op: 'Create', collection: 'authors', id: 'grace', data: { name: 'Grace', email: 'grace@example.com' } },
  { op: 'Create', collection: 'posts', data: { title: 'Compilers', views: 0, published: true, author_id: 'grace' } },
  { op: 'Update', collection: 'posts', id: post.id, data: { views: 1001 } },
  { op: 'Upsert', collection: 'authors', id: 'ada', data: { name: 'Ada Lovelace', email: 'ada@example.com' } },
  { op: 'Delete', collection: 'comments', id: '01JFCMT' }
])

console.log(results.length)
```

Any failure rolls back every operation and rejects with `TerraScaleError`:

```ts
import { TerraScaleError } from '@terrascale/sdk'

try {
  await db.transaction([
    { op: 'Create', collection: 'posts', data: { title: 'Orphan', author_id: 'missing-author' } }
  ])
} catch (error) {
  if (error instanceof TerraScaleError && error.code === 'foreign_key_violation') {
    console.log(error.status, error.message)
  }
}
```

## Files

```ts
const files = ts.project(project.id).files

await files.createBucket({ name: 'avatars' })

const info = await files.put('avatars', 'users/ada.png', await Bun.file('ada.png').arrayBuffer(), {
  contentType: 'image/png'
})
console.log(info.sizeBytes, info.sha256)

const response = await files.get('avatars', 'users/ada.png')
const bytes = new Uint8Array(await response.arrayBuffer())

const { items } = await files.list('avatars', { prefix: 'users/' })
for (const obj of items) {
  console.log(obj.key, obj.contentType, obj.sizeBytes)
}

await files.delete('avatars', 'users/ada.png')
```

`put` accepts `ArrayBuffer`, `Uint8Array`, `Blob` or a `ReadableStream`. See [Files](/files) for key rules and integrity checks.
