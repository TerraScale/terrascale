# Data Model

TerraScale is a hybrid document + SQL database. Each project owns any number of databases, every database is its own SQLite file, and every collection inside it is a real SQLite table.

```
project
└── database          one SQLite file (WAL, FTS5, foreign_keys = ON)
    └── collection    one table + one FTS5 index
        └── document  one row
```

All collection routes live under:

```
/databases/{database}/collections                          API key, project inferred
/projects/{projectId}/databases/{database}/collections     any credential
```

## Routes and credentials

Every data route comes in two forms with the same request and response contract:

| Form | Example | Credential | Project |
| --- | --- | --- | --- |
| Short | `/databases/main/collections/posts/documents` | Project API key (`ts_key_...`) | Inferred from the key |
| Project-scoped | `/projects/{projectId}/databases/main/collections/posts/documents` | API key, user session or OAuth access token | Named in the path |

An API key belongs to exactly one project, so the short form is all a backend needs. A user session or OAuth access token acts for a user across all of their projects, so it must name the project: calling a short route with one returns `403 api_key_required`. An API key on a `/projects/{projectId}/...` route works only for its own project; any other `projectId` returns `403 forbidden`.

The short form covers these roots, each with its project-scoped twin:

| Short root | Covers |
| --- | --- |
| `/databases` | Databases, collections, schema, documents, queries, search, bulk writes, transactions, [Live](/realtime), change streams, backups and storage tiering |
| `/buckets` | [Files](/files): buckets and objects |
| `/webhooks` | [Webhooks](/webhooks), deliveries, tests and secret rotation |
| `/events` | The project-wide [change stream](/realtime#raw-change-streams) |
| `/analytics`, `/metrics/summary`, `/usage` | Project analytics, metrics and plan usage |

Project management (`/projects`, `/projects/{projectId}/keys` and `/projects/{projectId}/oauth/clients`) has no short form; see [Auth & Billing](/auth-and-billing) for who may call it.

Both forms are listed in the interactive Scalar reference at [`/api/docs`](https://terrascale.tech/api/docs), generated from the OpenAPI 3.1 document at `/openapi/terrascale.json` (also served as `/openapi.json`).

## Databases

| Method | Route | Body | Result |
| --- | --- | --- | --- |
| `POST` | `/databases` | `{ "name": "main" }` | `201` `DatabaseInfo` |
| `GET` | `/databases?limit=&cursor=` | | `{ "items": DatabaseInfo[], "nextCursor": "..." }` |
| `GET` | `/databases/{database}` | | `DatabaseDetails` with `collectionCount`, `tier`, `localBytes`, `lastSeq`, `maxHlc` and `restoreEpoch` |
| `DELETE` | `/databases/{database}` | | `{ "id": "...", "deleted": true }`, or `409 database_busy` while it is in use |

Each route also exists under `/projects/{projectId}`, such as `POST /projects/{projectId}/databases`. Lists use [cursor pagination](/auth-and-billing#cursor-pagination). Schema changes (databases, collections, fields, indexes, relations) need an API key with the `admin` scope; document writes, bulk writes and transactions need `write`; reads, queries, search, aggregates, change streams and Live queries need `read`.

## Collection modes

| Mode | Typed fields | Unknown keys | Use it for |
| --- | --- | --- | --- |
| `Schemaless` | Not allowed | Stored as JSON | Prototyping, event payloads, flexible content |
| `Schema` | Required | Rejected with `400 validation_error` | Strict relational data |
| `Hybrid` | Allowed | Stored as JSON next to typed columns | Typed core fields plus flexible extras |

Typed fields become real columns, so they are indexed, constrained and compared natively. JSON keys are still filterable, sortable and indexable through JSON paths.

## Field types

`FieldType` values:

| Type | Stored as | JSON value |
| --- | --- | --- |
| `Text` | `TEXT` | string |
| `Whole` | `INTEGER` | integer |
| `Real` | `REAL` | number |
| `Bool` | `INTEGER` (0/1) | `true` / `false` |
| `DateTime` | `TEXT` (ISO 8601) | string |
| `Json` | `TEXT` (JSON) | object or array |
| `Ref` | `TEXT` + `FOREIGN KEY` | document id of `refCollection` |

## Field definition

```json
{
  "name": "author_id",
  "type": "Ref",
  "required": true,
  "unique": false,
  "refCollection": "authors",
  "onDelete": "Cascade",
  "defaultValue": null,
  "searchable": false
}
```

| Property | Type | Default | Notes |
| --- | --- | --- | --- |
| `name` | string | | snake_case, matching `^[a-z][a-z0-9_]{0,62}$`. `id`, `createdAt`, `updatedAt`, `_data` and `_extra` are reserved. |
| `type` | `FieldType` | | See table above. |
| `required` | bool | `false` | Missing values fail with `400 validation_error`. |
| `unique` | bool | `false` | Adds a `UNIQUE` constraint. Duplicates fail with `409 unique_violation`. |
| `refCollection` | string | `null` | Required for `Ref`, forbidden for other types. |
| `onDelete` | `OnDeleteAction` | `Restrict` | `Restrict`, `Cascade` or `SetNull`. |
| `defaultValue` | string | `null` | Applied when the key is missing. |
| `searchable` | bool | `false` | Adds the field to the FTS5 index. `Text` fields are always searchable. |
| `min`, `max` | number | `null` | Inclusive bounds. `Whole` and `Real` only. |
| `minLength`, `maxLength` | int | `null` | Inclusive string length bounds. `Text` only. |
| `allowedValues` | string[] | `null` | Restricts the value to a fixed set. `Text` only. |

Every document also has the system fields `id`, `createdAt` and `updatedAt`, which are filterable and sortable like any other field.

### Constraints

Constraints are checked on every insert, update, upsert and transaction, and a violation returns `400 validation_error` with a precise message such as `Field 'rating' must be less than or equal to 5.`

```json
{
  "name": "reviews",
  "mode": "Schema",
  "fields": [
    { "name": "title", "type": "Text", "required": true, "minLength": 1, "maxLength": 200 },
    { "name": "rating", "type": "Whole", "required": true, "min": 1, "max": 5 },
    { "name": "status", "type": "Text", "allowedValues": ["draft", "published", "archived"] }
  ]
}
```

Declaring `min`/`max` on a non-numeric field, or `minLength`/`maxLength`/`allowedValues` on a non-`Text` field, fails collection creation with `400 validation_error`.

## Create a collection

`POST /databases/{database}/collections` returns `201` with the full `CollectionDefinition`.

```json
{
  "name": "authors",
  "mode": "Schema",
  "fields": [
    { "name": "name", "type": "Text", "required": true },
    { "name": "email", "type": "Text", "required": true, "unique": true },
    { "name": "joined_at", "type": "DateTime" }
  ]
}
```

```json
{
  "name": "posts",
  "mode": "Hybrid",
  "fields": [
    { "name": "title", "type": "Text", "required": true },
    { "name": "body", "type": "Text" },
    { "name": "views", "type": "Whole", "defaultValue": "0" },
    { "name": "rating", "type": "Real" },
    { "name": "published", "type": "Bool" },
    { "name": "meta", "type": "Json" },
    { "name": "author_id", "type": "Ref", "required": true, "refCollection": "authors", "onDelete": "Cascade" }
  ],
  "indexes": [
    { "name": "by_author_views", "fields": ["author_id", "views"] }
  ],
  "relations": [
    { "name": "author", "targetCollection": "authors", "localField": "author_id", "targetField": "id", "many": false }
  ]
}
```

Request shape (`CreateCollectionRequest`):

| Property | Type | Default |
| --- | --- | --- |
| `name` | string | |
| `mode` | `CollectionMode` | `Schemaless` |
| `fields` | `FieldDefinition[]` | `[]` |
| `indexes` | `IndexDefinition[]` | `[]` |
| `relations` | `RelationDefinition[]` | `[]` |

Other collection routes:

| Method | Route | Result |
| --- | --- | --- |
| `GET` | `.../collections` | `{ "items": CollectionDefinition[] }` |
| `GET` | `.../collections/{collection}` | `CollectionDefinition` |
| `DELETE` | `.../collections/{collection}` | Drops the table and its FTS5 index |

## Schema evolution

Collections change online, without downtime or a rebuild. Every change runs in one SQLite transaction with the schema metadata, replicates to every region, and returns the updated `CollectionDefinition`.

| Method | Route | Change |
| --- | --- | --- |
| `POST` | `.../collections/{collection}/fields` | [Add a typed field](#online-field-addition) |
| `DELETE` | `.../collections/{collection}/fields/{field}` | [Drop a typed field](#drop-a-field) |
| `POST` | `.../collections/{collection}/relations` | [Add a relation](#add-a-relation) |
| `DELETE` | `.../collections/{collection}/relations/{relation}` | [Drop a relation](#drop-a-relation) |
| `GET` | `.../collections/{collection}/indexes` | [List indexes](#indexes) |
| `POST` | `.../collections/{collection}/indexes` | [Create an index](#indexes) |
| `DELETE` | `.../collections/{collection}/indexes/{index}` | [Drop an index](#indexes) |

## Foreign keys

`Ref` fields compile to SQLite `FOREIGN KEY ... REFERENCES` constraints, and every connection runs with `PRAGMA foreign_keys = ON`. The target collection must already exist (or be the collection itself, for self-references).

| `onDelete` | Deleting the referenced document |
| --- | --- |
| `Restrict` | Fails with `409 foreign_key_violation` while children exist |
| `Cascade` | Deletes every child document in the same statement |
| `SetNull` | Sets the child field to `null`. Cannot be combined with `required: true` |

Inserting a `Ref` value that points at a missing document also fails with `409 foreign_key_violation`.

## Relations

Relations power `include` and the `Relation` filter in [Querying](/querying#relations). There are three ways to get one:

1. **Explicit**: list it in `relations` with `name`, `targetCollection`, `localField`, `targetField` (default `id`) and `many` (default `false`), or add it later with `POST .../collections/{collection}/relations`.
2. **Inferred belongsTo**: a `Ref` field named `author_id` or `authorId` exposes a relation named `author`. The field name itself (`author_id`) also works.
3. **Inferred hasMany**: from `authors`, use the child collection name (`posts`) when `posts` has a `Ref` field pointing at `authors`.

### Add a relation

`POST .../collections/{collection}/relations` returns `200` with the updated `CollectionDefinition`.

```json
{
  "relation": { "name": "writer", "targetCollection": "authors", "localField": "author_id", "targetField": "id", "many": false }
}
```

Relations are metadata only, so adding one never rewrites data. They replicate to every region like any other schema change.

### Drop a relation

`DELETE .../collections/{collection}/relations/{relation}` removes an explicit relation and returns `200` with the updated `CollectionDefinition`. Data is untouched. Inferred relations come from `Ref` fields and cannot be dropped this way. An unknown name returns `400 validation_error`.

## Indexes

Indexes accept typed fields and JSON paths (up to 8 segments, such as `meta.source.channel`). Multiple fields create a composite index.

`POST .../collections/{collection}/indexes` returns `201` with the updated `CollectionDefinition`.

```json
{ "name": "by_source_published", "fields": ["meta.source", "published"], "unique": false }
```

`DELETE .../collections/{collection}/indexes/{index}` returns `{ "id": "by_source_published", "deleted": true }`.

`GET .../collections/{collection}/indexes` lists every index, including the implicit ones TerraScale creates for `unique` fields:

```json
{
  "items": [
    { "name": "by_source_published", "fields": ["meta.source", "published"], "unique": false, "implicit": false },
    { "name": "email_unique", "fields": ["email"], "unique": true, "implicit": true }
  ]
}
```

## Online field addition

Add a typed field to a live `Schema` or `Hybrid` collection without downtime. `POST .../collections/{collection}/fields` returns `200` with the updated `CollectionDefinition`.

```json
{
  "field": { "name": "category", "type": "Text", "searchable": true }
}
```

Rules:

- `Schemaless` collections cannot gain typed columns. Create a `Schema` or `Hybrid` collection instead.
- A new `required` field must provide a `defaultValue`, which existing documents receive. Optional fields start as `null`.

## Drop a field

`DELETE .../collections/{collection}/fields/{field}` removes a typed column from a `Schema` or `Hybrid` collection and returns `200` with the updated `CollectionDefinition`. The column's values are deleted with it, and the FTS5 index is rebuilt when the field was searchable.

The drop is refused with `400 validation_error` while anything still depends on the field:

- the collection is `Schemaless`, or the field does not exist
- the field is a `Ref` (foreign keys cannot be dropped)
- an index uses the field (drop the index first)
- the field is the `localField` of a relation on this collection, or the `targetField` of a relation on another collection (drop the relation first)

## Documents

| Method | Route | Body | Result |
| --- | --- | --- | --- |
| `POST` | `.../collections/{collection}/documents` | JSON object, optional `id` | `201` `StoredDocument` |
| `GET` | `.../collections/{collection}/documents?where=&sort=&limit=&include=&select=` | | [`QueryResponse`](/querying#list-documents) |
| `GET` | `.../collections/{collection}/documents/{id}?include=author,comments&select=title` | | `StoredDocument` |
| `GET` | `.../collections/{collection}/count?where=` | | `{ "count": n }` |
| `PATCH` | `.../collections/{collection}/documents/{id}` | Partial JSON object, optional `$unset` | Merged `StoredDocument` |
| `PUT` | `.../collections/{collection}/documents/{id}` | Full JSON object | Created or replaced `StoredDocument` |
| `DELETE` | `.../collections/{collection}/documents/{id}` | | `{ "id": "...", "deleted": true }` |
| `POST` | `.../collections/{collection}/bulk/insert` | `{ "documents": [...] }`, 1 to 250 | `201` `{ "items": StoredDocument[], "count": n }` |
| `POST` | `.../collections/{collection}/bulk/update` | `{ "where", "set" }` | `BulkWriteResponse` |
| `POST` | `.../collections/{collection}/bulk/delete` | `{ "where" }` | `BulkWriteResponse` |

`where` takes the compact [shorthand](/querying#shorthand-filters) (`{"status":"open"}`) or the canonical filter AST. `include` embeds [related documents](/querying#include) and `select` [projects](/querying#field-projection) the returned `data` to the listed fields.

`StoredDocument`:

```json
{
  "id": "01JF...",
  "createdAt": "2026-12-03T10:00:10+00:00",
  "updatedAt": "2026-12-03T10:00:10+00:00",
  "data": { "title": "Hello TerraScale", "views": 42 }
}
```

### Removing fields with `$unset`

A `PATCH` merges the keys you send. To remove keys, list them in `$unset`:

```json
{ "status": "archived", "$unset": ["draft_notes", "meta"] }
```

- Flexible JSON keys are removed from the document.
- Optional typed fields are set to `null`. Required typed fields cannot be unset (`400 validation_error`).
- On a strict `Schema` collection, unknown names are rejected.
- `id`, `createdAt` and `updatedAt` cannot be unset.

`$unset` only applies to partial updates: `PATCH`, transaction `Update` operations and bulk updates.

### Optimistic concurrency

`PATCH` and `DELETE` accept the `updatedAt` you last read, either as an `If-Match` header or an `expectedUpdatedAt` query parameter. The write happens only if the document is unchanged; otherwise it returns `412 precondition_failed` with the current `updatedAt` in the message, and you can re-read and retry.

```sh
curl -s -X PATCH "$TS_URL/databases/main/collections/posts/documents/01JFPOST..." \
  -H "Authorization: Bearer $TS_KEY" \
  -H 'Content-Type: application/json' \
  -H 'If-Match: "2026-12-03T10:00:10+00:00"' \
  -d '{"views": 43}'
```

The value must be the ISO 8601 `updatedAt` exactly as returned; surrounding quotes are optional.

### Bulk updates and deletes

Bulk routes apply one change to every document matching a [`FilterNode`](/querying#canonical-filters) or its [shorthand](/querying#shorthand-filters), in a single transaction:

```json
{
  "where": { "status": "draft" },
  "set": { "status": "archived", "$unset": ["draft_notes"] }
}
```

```json
{ "matched": 12, "affected": 12, "ids": ["01JF...", "01JF..."] }
```

- `where` is required, so an empty body can never rewrite or delete a whole collection. It accepts the shorthand or the canonical filter.
- `set` is merged like a `PATCH`, including `$unset`, and every constraint and foreign key is checked.
- A filter matching more than 1000 documents is refused with `400 validation_error`; narrow it and repeat.
- Deletes follow each `Ref` field's `onDelete` rule. Any failure rolls back the whole batch.
- Bulk routes need an API key with the `write` scope.

`POST .../bulk/insert` creates 1 to 250 documents atomically; see [Bulk insert](/querying#bulk-insert). Every changed document produces the usual realtime events, Live diffs and `document.created`, `document.updated` or `document.deleted` webhooks.

## Errors

Every error uses the same envelope:

```json
{ "code": "unique_violation", "message": "UNIQUE constraint failed: authors.email" }
```

| Status | `code` |
| --- | --- |
| `400` | `validation_error` |
| `401` | `unauthorized` |
| `402` | `plan_limit_exceeded` |
| `403` | `forbidden`, `insufficient_scope`, `api_key_required` |
| `404` | `project_not_found`, `database_not_found`, `collection_not_found`, `document_not_found` |
| `409` | `collection_exists`, `unique_violation`, `foreign_key_violation`, `database_busy` |
| `412` | `precondition_failed` |
| `500` | `storage_error` |
