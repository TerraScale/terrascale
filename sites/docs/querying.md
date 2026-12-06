# Querying

Every read, aggregation and search compiles to parameterized SQLite SQL against the collection table. With an API key, collection routes share this short prefix:

```
/databases/{database}/collections/{collection}
```

Every route also exists under `/projects/{projectId}/databases/{database}/collections/{collection}` for user sessions and OAuth tokens. Both forms take the same requests and return the same responses; see [Routes and credentials](/data-model#routes-and-credentials).

| Method | Route | Input | Response | API key scope |
| --- | --- | --- | --- | --- |
| `GET` | `.../documents` | Query string | `QueryResponse` | `read` |
| `GET` | `.../documents/{id}` | `include`, `select` | `StoredDocument` | `read` |
| `GET` | `.../count` | `where` | `{ "count": n }` | `read` |
| `POST` | `.../query` | `QueryRequest` | `QueryResponse` | `read` |
| `POST` | `.../aggregate` | `AggregateRequest` | `AggregateResponse` | `read` |
| `GET` | `.../search` | Query string | `QueryResponse` | `read` |
| `POST` | `.../search` | `SearchRequest` | `QueryResponse` | `read` |
| `POST` | `.../bulk/insert` | `{ "documents" }` | `201` `{ "items", "count" }` | `write` |
| `POST` | `.../bulk/update` | `{ "where", "set" }` | `BulkWriteResponse` | `write` |
| `POST` | `.../bulk/delete` | `{ "where" }` | `BulkWriteResponse` | `write` |
| `POST` | `/databases/{database}/transactions` | `TransactionRequest` | `TransactionResponse` | `write` |

The examples use the `authors`, `posts` and `comments` collections from [Data Model](/data-model), where `posts.author_id` and `comments.post_id` are `Ref` fields.

To keep a query result up to date instead of polling it, use [TerraScale Live](/realtime). Every route is also browsable and callable in the interactive reference at [`/api/docs`](https://terrascale.tech/api/docs), generated from the OpenAPI 3.1 document at `/openapi.json`.

## Read with GET

The `GET` routes take everything as query string parameters, so they work from a browser, a cache or a plain `curl`.

### List documents

`GET .../documents`

| Parameter | Example | Notes |
| --- | --- | --- |
| `where` | `{"published":true}` | JSON filter, [shorthand](#shorthand-filters) or [canonical](#canonical-filters). At most 16384 characters |
| `sort` | `-views,title` | Comma-separated fields. A `-` prefix sorts descending, `+` or no prefix ascending |
| `limit` | `20` | `1` to `1000`, default `50` |
| `offset` | `40` | Rows to skip. Cannot be combined with `cursor` |
| `cursor` | `eyJr...` | `nextCursor` from the previous page. See [Pagination](#pagination) |
| `include` | `author,comments` | Comma-separated relations to embed in each document |
| `select` | `title,views` | Comma-separated fields to return. See [Field projection](#field-projection) |
| `includeTotal` | `false` | `true` by default. `false` skips the count and returns `total: -1` |

```sh
curl -s -G "$TS_URL/databases/main/collections/posts/documents" \
  -H "Authorization: Bearer $TS_KEY" \
  --data-urlencode 'where={"published":true,"views":{"$gte":100}}' \
  --data-urlencode 'sort=-views' \
  --data-urlencode 'include=author' \
  --data-urlencode 'select=title,views' \
  --data-urlencode 'limit=20'
```

The response is a [`QueryResponse`](#queryresponse). A malformed `where`, `sort`, `include` or `select` returns `400 validation_error` with the parser's message.

### Get one document

`GET .../documents/{id}` accepts `include` and `select` in the same comma-separated form:

```
GET /databases/main/collections/posts/documents/01JFPOST...?include=author,comments&select=title,views
```

An unknown id returns `404 document_not_found`.

### Count

`GET .../count` counts the documents that match an optional `where`, without returning them:

```sh
curl -s -G "$TS_URL/databases/main/collections/posts/count" \
  -H "Authorization: Bearer $TS_KEY" \
  --data-urlencode 'where={"status":"open","$or":[{"priority":"high"},{"score":{"$gte":10}}]}'
```

```json
{ "count": 12 }
```

## QueryRequest

`POST .../query` takes the same options as a JSON body. Use it for long filters, nested includes and filtered includes.

```json
{
  "where": { "published": true, "views": { "$gte": 10 } },
  "sort": ["-views", "title"],
  "include": ["author"],
  "select": ["title", "views"],
  "limit": 50,
  "offset": 0
}
```

| Property | Type | Default | Notes |
| --- | --- | --- | --- |
| `where` | filter | `null` | [Shorthand](#shorthand-filters) or [canonical](#canonical-filters). Matches every document when omitted |
| `sort` | `(string \| SortSpec)[]` | `id` ascending | `"-createdAt"` or `{ "field": "createdAt", "direction": "Desc" }`. Up to 16 entries |
| `include` | `(string \| IncludeSpec)[]` | `null` | `"author"` or a full [`IncludeSpec`](#include). Up to 16 entries |
| `select` | `string[]` | all fields | See [Field projection](#field-projection) |
| `limit` | int | `50` | `1` to `1000` |
| `offset` | int | `0` | Must be non-negative. Cannot be combined with `cursor` |
| `cursor` | string | `null` | `nextCursor` from the previous page. See [Pagination](#pagination) |
| `includeTotal` | bool | `true` | Set `false` to skip the `COUNT(*)`; `total` is then `-1` |

Shorthand strings and objects mix freely: `"sort": ["-views", { "field": "title", "direction": "Asc" }]` is valid. A sort string is a field name with an optional `-` (descending) or `+` (ascending) prefix. An include string is a relation name with default options.

### QueryResponse

```json
{
  "items": [
    {
      "id": "01JF...",
      "createdAt": "2026-12-03T10:00:10+00:00",
      "updatedAt": "2026-12-03T10:00:10+00:00",
      "data": { "title": "Hello TerraScale", "views": 42 }
    }
  ],
  "total": 1,
  "limit": 50,
  "offset": 0
}
```

`total` counts every match, ignoring `limit` and `offset`. `nextCursor` is added when the page is full.

## Field projection

`select` lists the top-level `data` keys to return, such as `["title", "views"]` or `?select=title,views`. It works on `GET .../documents`, `GET .../documents/{id}`, `POST .../query` and both search routes.

- `id`, `createdAt` and `updatedAt` are always returned, outside `data`.
- Included relations are always kept under their output key, so `select=title&include=author` returns `title` and `author`.
- Names that are not present in a document are skipped, not rejected. Up to 256 names.

## Pagination

`offset` paging is simple but re-scans skipped rows and shifts when documents are inserted. For large or busy collections, use keyset cursors:

1. Send the first query without `cursor`, usually with `"includeTotal": false`.
2. While the response has `nextCursor`, send the same query again with `"cursor": "<nextCursor>"` (or `?cursor=` on `GET .../documents`).

```json
{
  "where": { "published": true },
  "sort": ["-createdAt"],
  "limit": 100,
  "includeTotal": false,
  "cursor": "eyJrIjpbIjIwMjYtMTItMDNUMTA6MDA6MTAr..."
}
```

The cursor encodes the sort keys of the last row (with `id` as the tie-breaker), so pages stay stable under concurrent writes. Keep `where` and `sort` identical between pages: a cursor from a different sort returns `400 validation_error` (`Cursor does not match this query's sort order.`), and `cursor` with a non-zero `offset` is rejected. `nextCursor` is present whenever a page comes back full, so the last page may be empty.

## Shorthand filters

Every `where` (query, count, search, aggregate, bulk writes, includes, relation filters and [Live](/realtime) queries) accepts a compact JSON shorthand. It compiles to the [canonical filter AST](#canonical-filters) on the server, so both forms behave identically.

```json
{
  "status": "open",
  "score": { "$gte": 10, "$lt": 100 },
  "$or": [
    { "priority": "high" },
    { "tags": { "$arrayContains": "urgent" } }
  ]
}
```

compiles to:

```json
{
  "op": "And",
  "children": [
    { "op": "Eq", "field": "status", "value": "open" },
    { "op": "And", "children": [
      { "op": "Gte", "field": "score", "value": 10 },
      { "op": "Lt", "field": "score", "value": 100 }
    ]},
    { "op": "Or", "children": [
      { "op": "Eq", "field": "priority", "value": "high" },
      { "op": "ArrayContains", "field": "tags", "value": "urgent" }
    ]}
  ]
}
```

Rules:

- `{ "field": value }` with a string, number, boolean or `null` is `Eq`. Several keys in one object are joined with `And`; an empty object `{}` matches everything.
- `{ "field": { "$op": value } }` applies an operator. Several operators on one field are joined with `And`. The `$` is optional, so `{ "views": { "gte": 10 } }` also works, and operator names are case-insensitive.
- A bare array is rejected: write `{ "status": { "$in": ["open", "review"] } }` or `{ "tags": { "$arrayContains": "intro" } }`.
- Field names follow the same rules as canonical filters: typed fields, `id`, `createdAt`, `updatedAt` and JSON paths such as `meta.source.channel`.

| Field operator | Canonical `op` | Value |
| --- | --- | --- |
| `$eq`, `$neq` | `Eq`, `Neq` | Scalar or `null` |
| `$gt`, `$gte`, `$lt`, `$lte` | `Gt`, `Gte`, `Lt`, `Lte` | Scalar |
| `$in`, `$notIn` | `In`, `NotIn` | Array, up to 500 values |
| `$contains`, `$iContains` | `Contains`, `IContains` | String |
| `$startsWith`, `$endsWith` | `StartsWith`, `EndsWith` | String |
| `$arrayContains` | `ArrayContains` | Scalar |
| `$isNull` | `IsNull` | `true` for `IS NULL`, `false` for `IS NOT NULL` |
| `$exists` | `Exists` | `true` or `false` |
| `$relation` | `Relation` on the relation named by the key | `true`, `null` or a filter on the related collection |

| Logical key | Canonical `op` | Value |
| --- | --- | --- |
| `$and` | `And` | Array of filters |
| `$or` | `Or` | Array of filters |
| `$not` | `Not` | One filter object |
| `$relation` | `Relation` | `{ "name": "posts", "where": { ... } }`, `where` optional |

Authors with at least one popular post, in both relation forms:

```json
{ "posts": { "$relation": { "views": { "$gt": 1000 } } } }
```

```json
{ "$relation": { "name": "posts", "where": { "views": { "$gt": 1000 } } } }
```

An object is read as canonical only when it has an `op` key and no keys other than `op`, `field`, `value`, `children`, `relationName` and `relationFilter`. Anything else is shorthand, so a document field literally named `op` still filters as shorthand when combined with another key. Shorthand and canonical nodes can be nested inside each other.

## Canonical filters

The canonical `FilterNode` is the AST every filter compiles to, and the shape the SDK filter builders produce:

```json
{
  "op": "Eq",
  "field": "title",
  "value": "Hello",
  "children": null,
  "relationName": null,
  "relationFilter": null
}
```

`field` accepts typed fields, `id`, and JSON paths such as `meta.source.channel`.

| `op` | Uses | Example |
| --- | --- | --- |
| `Eq` | `field`, `value` | `{ "op": "Eq", "field": "published", "value": true }` |
| `Neq` | `field`, `value` | `{ "op": "Neq", "field": "status", "value": "draft" }` |
| `Gt` | `field`, `value` | `{ "op": "Gt", "field": "views", "value": 100 }` |
| `Gte` | `field`, `value` | `{ "op": "Gte", "field": "rating", "value": 4.5 }` |
| `Lt` | `field`, `value` | `{ "op": "Lt", "field": "joined_at", "value": "2026-01-01T00:00:00Z" }` |
| `Lte` | `field`, `value` | `{ "op": "Lte", "field": "views", "value": 10 }` |
| `In` | `field`, array `value` | `{ "op": "In", "field": "status", "value": ["live", "review"] }` |
| `Contains` | `field`, string `value` | `{ "op": "Contains", "field": "title", "value": "SQL" }` |
| `StartsWith` | `field`, string `value` | `{ "op": "StartsWith", "field": "email", "value": "ada" }` |
| `EndsWith` | `field`, string `value` | `{ "op": "EndsWith", "field": "email", "value": "@example.com" }` |
| `NotIn` | `field`, array `value` | `{ "op": "NotIn", "field": "status", "value": ["spam", "deleted"] }` |
| `IContains` | `field`, string `value` | `{ "op": "IContains", "field": "title", "value": "sqlite" }` |
| `ArrayContains` | `field`, scalar `value` | `{ "op": "ArrayContains", "field": "tags", "value": "intro" }` |
| `Exists` | `field`, optional boolean `value` | `{ "op": "Exists", "field": "meta.featured" }` or `"value": false` for missing |
| `IsNull` | `field`, optional `value` | `{ "op": "IsNull", "field": "rating" }` or `"value": false` for `IS NOT NULL` |
| `And` | `children` | All children match |
| `Or` | `children` | Any child matches |
| `Not` | exactly one `children` entry | Negates the child |
| `Relation` | `relationName`, optional `relationFilter` | `EXISTS` subquery on a related collection |

Notes:

- `Eq` and `Neq` with `null` compile to `IS NULL` and `IS NOT NULL`. `Neq` with a value also matches documents where the field is `null`.
- `Contains`, `StartsWith` and `EndsWith` are exact, case-sensitive substring matches. `IContains` is case-insensitive for ASCII letters (SQLite `LIKE` with escaped wildcards). An empty string matches any non-null value.
- `In` and `NotIn` take an array and may include `null`. An empty `In` matches nothing and an empty `NotIn` matches everything. `NotIn` without `null` in the list also matches documents where the field is `null`.
- `ArrayContains` matches when the field is a JSON array holding the value, such as `tags` containing `"intro"`. Non-array values never match.
- `Exists` tests whether a key is present. On a JSON path, a key explicitly set to `null` counts as present, unlike `IsNull`. On a typed column, it is the same as `IsNull` with `"value": false`.
- An empty `And` matches everything, an empty `Or` matches nothing.
- Filters nest up to 16 levels and 256 nodes, shorthand included.

Compound example in canonical form:

```json
{
  "where": {
    "op": "And",
    "children": [
      { "op": "Eq", "field": "published", "value": true },
      {
        "op": "Or",
        "children": [
          { "op": "Gte", "field": "views", "value": 1000 },
          { "op": "Eq", "field": "meta.featured", "value": true }
        ]
      },
      { "op": "Not", "children": [{ "op": "Contains", "field": "title", "value": "draft" }] }
    ]
  },
  "sort": [
    { "field": "views", "direction": "Desc" },
    { "field": "title", "direction": "Asc" }
  ],
  "select": ["title", "views"],
  "limit": 20,
  "offset": 40
}
```

The same query in shorthand:

```json
{
  "where": {
    "published": true,
    "$or": [{ "views": { "$gte": 1000 } }, { "meta.featured": true }],
    "$not": { "title": { "$contains": "draft" } }
  },
  "sort": ["-views", "title"],
  "select": ["title", "views"],
  "limit": 20,
  "offset": 40
}
```

## Relations

### Include

An include is either a relation name string, such as `"author"`, or an `IncludeSpec`:

| Property | Type | Notes |
| --- | --- | --- |
| `relation` | string | Relation name (explicit, inferred from a `Ref` field, or a child collection name) |
| `as` | string | Output key. Defaults to `relation` |
| `where` | filter | Filters the related documents. Shorthand or canonical |
| `sort` | `(string \| SortSpec)[]` | Orders the related documents |
| `limit` | int | Caps related documents per parent, `0` to `1000` |
| `include` | `(string \| IncludeSpec)[]` | Nested includes, up to 4 levels deep |

Forward (`belongsTo`), from `posts` through `author_id`:

```json
{
  "include": ["author"]
}
```

```json
{
  "id": "01JFPOST...",
  "createdAt": "2026-12-03T10:00:10+00:00",
  "updatedAt": "2026-12-03T10:00:10+00:00",
  "data": {
    "title": "Hello TerraScale",
    "author_id": "01JFAUTH...",
    "author": {
      "id": "01JFAUTH...",
      "createdAt": "2026-12-03T09:58:00+00:00",
      "updatedAt": "2026-12-03T09:58:00+00:00",
      "name": "Ada",
      "email": "ada@example.com"
    }
  }
}
```

Reverse (`hasMany`), from `authors` to every post that references the author, with a nested include:

```json
{
  "include": [
    {
      "relation": "posts",
      "as": "latest_posts",
      "where": { "published": true },
      "sort": ["-createdAt"],
      "limit": 5,
      "include": [{ "relation": "comments", "limit": 3 }]
    }
  ]
}
```

A missing `belongsTo` target is returned as `null`, an empty `hasMany` as `[]`. The `GET` routes take includes as a comma-separated list with default options, such as `?include=author,comments`.

### Relation filter

`Relation` filters compile to `EXISTS (SELECT 1 FROM related WHERE join AND relationFilter)`. Authors with at least one post over 1000 views:

```json
{ "where": { "posts": { "$relation": { "views": { "$gt": 1000 } } } } }
```

```json
{
  "where": {
    "op": "Relation",
    "relationName": "posts",
    "relationFilter": { "op": "Gt", "field": "views", "value": 1000 }
  }
}
```

Wrap it in `$not` (or `Not`) to find authors without any matching posts.

## Aggregations

`POST .../aggregate`

```json
{
  "where": { "published": true },
  "groupBy": ["author_id"],
  "metrics": [
    { "as": "posts", "function": "Count" },
    { "as": "total_views", "function": "Sum", "field": "views" },
    { "as": "avg_rating", "function": "Avg", "field": "rating" },
    { "as": "first_post", "function": "Min", "field": "createdAt" },
    { "as": "best_rating", "function": "Max", "field": "rating" }
  ]
}
```

```json
{
  "rows": [
    {
      "author_id": "01JFAUTH...",
      "posts": 12,
      "total_views": 48210,
      "avg_rating": 4.6,
      "first_post": "2026-01-14T08:00:00+00:00",
      "best_rating": 5
    }
  ]
}
```

| Property | Notes |
| --- | --- |
| `where` | Optional filter applied before grouping |
| `groupBy` | Field paths, up to 16. Each becomes a key in every row |
| `metrics` | `AggregateMetric[]`, up to 16. Defaults to `[{ "as": "count", "function": "Count" }]` |
| `metrics[].as` | Output key, matches `^[a-z][a-z0-9_]{0,62}$` |
| `metrics[].function` | `Count`, `Sum`, `Avg`, `Min` or `Max` |
| `metrics[].field` | Required for everything except `Count`. `Count` without a field counts rows |

For a plain count, `GET .../count` is shorter. To keep an aggregate up to date, run it as a [Live aggregate](/realtime#query-kinds).

## Full-text search

Every collection has an FTS5 index. `Text` fields and fields marked `searchable: true` are indexed in `Schema` and `Hybrid` collections. `Schemaless` collections index their string values. Results are ranked by BM25.

`POST .../search`

```json
{
  "query": "hybrid sqlite",
  "where": { "published": true },
  "include": ["author"],
  "select": ["title", "views"],
  "limit": 20,
  "offset": 0,
  "includeTotal": false
}
```

`GET .../search` takes the same options as query string parameters:

```sh
curl -s -G "$TS_URL/databases/main/collections/posts/search" \
  -H "Authorization: Bearer $TS_KEY" \
  --data-urlencode 'q=hybrid sqlite' \
  --data-urlencode 'where={"published":true}' \
  --data-urlencode 'include=author' \
  --data-urlencode 'select=title,views' \
  --data-urlencode 'limit=20'
```

| Option | Notes |
| --- | --- |
| `query` (body), `q` or `query` (GET) | Search terms, up to 512 characters and 32 tokens |
| `where` | Shorthand or canonical filter applied on top of the text match |
| `include`, `select` | Same as for queries |
| `limit` | `1` to `200`, default `20` |
| `offset` | Rows to skip |
| `includeTotal` | `true` by default |

The query is tokenized into letters and digits, and every token becomes a prefix term joined with `AND`, so `hybrid sqlite` matches documents containing words starting with `hybrid` and `sqlite`. Operators and quotes in the input are treated as plain text, which keeps user input safe. The response is a `QueryResponse` ordered by relevance. Search has no cursor and no `sort`: the `GET` route rejects both with `400 validation_error`; page with `offset`.

## Bulk writes

### Bulk insert

`POST .../bulk/insert` creates 1 to 250 documents in one transaction: every document is created, or none are. Each document is a JSON object and may carry its own `id`.

```json
{
  "documents": [
    { "title": "First", "author_id": "ada" },
    { "id": "second", "title": "Second", "author_id": "ada" }
  ]
}
```

```json
{
  "items": [
    { "id": "01JFNEW...", "createdAt": "...", "updatedAt": "...", "data": { "title": "First", "author_id": "ada" } },
    { "id": "second", "createdAt": "...", "updatedAt": "...", "data": { "title": "Second", "author_id": "ada" } }
  ],
  "count": 2
}
```

The response is `201`. Constraint and foreign key failures roll back the whole batch with the same errors as [transactions](#rollback), such as `409 unique_violation`. An empty list, more than 250 documents or a non-object entry returns `400 validation_error`.

### Bulk update and delete

`POST .../bulk/update` and `POST .../bulk/delete` apply one change to every document matching a `where` filter, atomically and up to 1000 documents per call. See [Bulk updates and deletes](/data-model#bulk-updates-and-deletes).

```json
{
  "where": { "updatedAt": { "$lt": "2026-01-01T00:00:00Z" } },
  "set": { "archived": true }
}
```

```json
{ "matched": 12, "affected": 12, "ids": ["01JF...", "01JF..."] }
```

All three bulk routes need the `write` scope on an API key.

## Transactions

`POST /databases/{database}/transactions` runs up to 250 operations in one SQLite transaction, across any collections in the database. Either all operations commit, or none do.

```json
{
  "operations": [
    { "op": "Create", "collection": "authors", "id": "grace", "data": { "name": "Grace", "email": "grace@example.com" } },
    { "op": "Create", "collection": "posts", "data": { "title": "Compilers", "author_id": "grace" } },
    { "op": "Update", "collection": "posts", "id": "01JFPOST...", "data": { "views": 1001 } },
    { "op": "Upsert", "collection": "authors", "id": "ada", "data": { "name": "Ada Lovelace", "email": "ada@example.com" } },
    { "op": "Delete", "collection": "comments", "id": "01JFCMT..." }
  ]
}
```

| `op` | `id` | `data` | Behaviour |
| --- | --- | --- | --- |
| `Create` | Optional | Required | Inserts a document. A ULID is generated without `id` |
| `Update` | Required | Required | Partial merge into an existing document |
| `Upsert` | Required | Required | Creates or replaces the document |
| `Delete` | Required | | Deletes the document. `onDelete` rules apply |

Operations run in order, so later operations can reference documents created earlier in the same request. `Update` data may contain [`$unset`](/data-model#removing-fields-with-unset).

```json
{
  "results": [
    { "op": "Create", "collection": "authors", "id": "grace", "document": { "id": "grace", "createdAt": "...", "updatedAt": "...", "data": { "name": "Grace", "email": "grace@example.com" } } },
    { "op": "Create", "collection": "posts", "id": "01JFNEW...", "document": { "id": "01JFNEW...", "createdAt": "...", "updatedAt": "...", "data": { "title": "Compilers", "author_id": "grace" } } },
    { "op": "Update", "collection": "posts", "id": "01JFPOST...", "document": { "id": "01JFPOST...", "createdAt": "...", "updatedAt": "...", "data": { "views": 1001 } } },
    { "op": "Upsert", "collection": "authors", "id": "ada", "document": { "id": "ada", "createdAt": "...", "updatedAt": "...", "data": { "name": "Ada Lovelace", "email": "ada@example.com" } } },
    { "op": "Delete", "collection": "comments", "id": "01JFCMT..." }
  ]
}
```

### Rollback

If any operation fails, the whole transaction rolls back and nothing is written. The response is the error of the failing operation:

| Failure | Status | `code` |
| --- | --- | --- |
| Duplicate `unique` value | `409` | `unique_violation` |
| Missing or restricted `Ref` target | `409` | `foreign_key_violation` |
| `Update` or `Delete` on a missing id | `404` | `document_not_found` |
| Unknown collection | `404` | `collection_not_found` |
| Invalid payload or empty `operations` | `400` | `validation_error` |
