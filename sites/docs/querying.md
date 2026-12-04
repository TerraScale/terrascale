# Querying

Every query, aggregation and search compiles to parameterized SQLite SQL against the collection table. Collection routes share this prefix:

```
/projects/{projectId}/databases/{database}/collections/{collection}
```

| Method | Route | Body | Response |
| --- | --- | --- | --- |
| `POST` | `.../query` | `QueryRequest` | `QueryResponse` |
| `POST` | `.../aggregate` | `AggregateRequest` | `AggregateResponse` |
| `POST` | `.../search` | `SearchRequest` | `QueryResponse` |
| `POST` | `.../bulk/update` | `{ "where", "set" }` | `BulkWriteResponse` |
| `POST` | `.../bulk/delete` | `{ "where" }` | `BulkWriteResponse` |
| `POST` | `/projects/{projectId}/databases/{database}/transactions` | `TransactionRequest` | `TransactionResponse` |

The examples use the `authors`, `posts` and `comments` collections from [Data Model](/data-model), where `posts.author_id` and `comments.post_id` are `Ref` fields.

To stream changes instead of polling, see [Realtime](/realtime). Every route is also browsable in the interactive reference at `/api/docs`.

## QueryRequest

```json
{
  "where": { "op": "Eq", "field": "published", "value": true },
  "sort": [{ "field": "views", "direction": "Desc" }],
  "include": [{ "relation": "author" }],
  "select": ["title", "views"],
  "limit": 50,
  "offset": 0
}
```

| Property | Type | Default | Notes |
| --- | --- | --- | --- |
| `where` | `FilterNode` | `null` | Matches every document when omitted |
| `sort` | `SortSpec[]` | `id` ascending | `direction` is `Asc` or `Desc` |
| `include` | `IncludeSpec[]` | `null` | Load related documents |
| `select` | `string[]` | all fields | Projects the returned `data` |
| `limit` | int | `50` | `1` to `1000` |
| `offset` | int | `0` | Must be non-negative. Cannot be combined with `cursor` |
| `cursor` | string | `null` | `nextCursor` from the previous page. See [Pagination](#pagination) |
| `includeTotal` | bool | `true` | Set `false` to skip the `COUNT(*)`; `total` is then `-1` |

`QueryResponse`:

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

## Pagination

`offset` paging is simple but re-scans skipped rows and shifts when documents are inserted. For large or live collections, use keyset cursors:

1. Send the first query without `cursor`, usually with `"includeTotal": false`.
2. While the response has `nextCursor`, send the same query again with `"cursor": "<nextCursor>"`.

```json
{
  "where": { "op": "Eq", "field": "published", "value": true },
  "sort": [{ "field": "createdAt", "direction": "Desc" }],
  "limit": 100,
  "includeTotal": false,
  "cursor": "eyJrIjpbIjIwMjYtMTItMDNUMTA6MDA6MTAr..."
}
```

The cursor encodes the sort keys of the last row (with `id` as the tie-breaker), so pages stay stable under concurrent writes. Keep `where` and `sort` identical between pages: a cursor from a different sort returns `400 validation_error` (`Cursor does not match this query's sort order.`), and `cursor` with a non-zero `offset` is rejected. `nextCursor` is present whenever a page comes back full, so the last page may be empty.

## Filters

A `FilterNode` has this shape:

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
- Filters nest up to 16 levels.

Compound example:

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

## Relations

### Include

`IncludeSpec`:

| Property | Type | Notes |
| --- | --- | --- |
| `relation` | string | Relation name (explicit, inferred from a `Ref` field, or a child collection name) |
| `as` | string | Output key. Defaults to `relation` |
| `where` | `FilterNode` | Filters the related documents |
| `sort` | `SortSpec[]` | Orders the related documents |
| `limit` | int | Caps related documents per parent |
| `include` | `IncludeSpec[]` | Nested includes, up to 4 levels deep |

Forward (`belongsTo`), from `posts` through `author_id`:

```json
{
  "include": [{ "relation": "author" }]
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
      "where": { "op": "Eq", "field": "published", "value": true },
      "sort": [{ "field": "createdAt", "direction": "Desc" }],
      "limit": 5,
      "include": [{ "relation": "comments", "limit": 3 }]
    }
  ]
}
```

A missing `belongsTo` target is returned as `null`, an empty `hasMany` as `[]`.

Single documents accept includes as a query string:

```
GET .../collections/posts/documents/{id}?include=author,comments
```

### Relation filter

`Relation` filters compile to `EXISTS (SELECT 1 FROM related WHERE join AND relationFilter)`. Authors with at least one post over 1000 views:

```json
{
  "where": {
    "op": "Relation",
    "relationName": "posts",
    "relationFilter": { "op": "Gt", "field": "views", "value": 1000 }
  }
}
```

Wrap it in `Not` to find authors without any matching posts.

## Aggregations

`POST .../aggregate`

```json
{
  "where": { "op": "Eq", "field": "published", "value": true },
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
| `where` | Optional `FilterNode` applied before grouping |
| `groupBy` | Field paths. Each becomes a key in every row |
| `metrics` | `AggregateMetric[]`. Defaults to `[{ "as": "count", "function": "Count" }]` |
| `metrics[].as` | Output key, matches `^[a-z][a-z0-9_]{0,62}$` |
| `metrics[].function` | `Count`, `Sum`, `Avg`, `Min` or `Max` |
| `metrics[].field` | Required for everything except `Count`. `Count` without a field counts rows |

## Full-Text Search

Every collection has an FTS5 index. `Text` fields and fields marked `searchable: true` are indexed in `Schema` and `Hybrid` collections. `Schemaless` collections index their string values. Results are ranked by BM25.

`POST .../search`

```json
{ "query": "hybrid sqlite", "limit": 20, "offset": 0 }
```

The query is tokenized into letters and digits, and every token becomes a prefix term joined with `AND`, so `hybrid sqlite` matches documents containing words starting with `hybrid` and `sqlite`. Operators and quotes in the input are treated as plain text, which keeps user input safe. The response is a `QueryResponse` ordered by relevance.

## Bulk mutations

`POST .../bulk/update` and `POST .../bulk/delete` apply one change to every document matching a `where` filter, atomically and up to 1000 documents per call. See [Bulk updates and deletes](/data-model#bulk-updates-and-deletes).

```json
{
  "where": { "op": "Lt", "field": "updatedAt", "value": "2026-01-01T00:00:00Z" },
  "set": { "archived": true }
}
```

## Transactions

`POST /projects/{projectId}/databases/{database}/transactions` runs every operation in one SQLite transaction, across any collections in the database. Either all operations commit, or none do.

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
