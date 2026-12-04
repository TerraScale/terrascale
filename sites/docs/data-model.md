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
/projects/{projectId}/databases/{database}/collections
```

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

`POST /projects/{projectId}/databases/{database}/collections` returns `201` with the full `CollectionDefinition`.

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

## Indexes

Indexes accept typed fields and JSON paths (up to 8 segments, such as `meta.source.channel`). Multiple fields create a composite index.

`POST .../collections/{collection}/indexes` returns `201` with the updated `CollectionDefinition`.

```json
{ "name": "by_source_published", "fields": ["meta.source", "published"], "unique": false }
```

`DELETE .../collections/{collection}/indexes/{index}` returns `{ "id": "by_source_published", "deleted": true }`.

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

## Documents

| Method | Route | Body | Result |
| --- | --- | --- | --- |
| `POST` | `.../collections/{collection}/documents` | JSON object, optional `id` | `201` `StoredDocument` |
| `GET` | `.../collections/{collection}/documents/{id}?include=author,comments` | | `StoredDocument` |
| `PATCH` | `.../collections/{collection}/documents/{id}` | Partial JSON object | Merged `StoredDocument` |
| `PUT` | `.../collections/{collection}/documents/{id}` | Full JSON object | Created or replaced `StoredDocument` |
| `DELETE` | `.../collections/{collection}/documents/{id}` | | `{ "id": "...", "deleted": true }` |

`StoredDocument`:

```json
{
  "id": "01JF...",
  "createdAt": "2026-12-03T10:00:10+00:00",
  "updatedAt": "2026-12-03T10:00:10+00:00",
  "data": { "title": "Hello TerraScale", "views": 42 }
}
```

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
| `403` | `forbidden` |
| `404` | `project_not_found`, `database_not_found`, `collection_not_found`, `document_not_found` |
| `409` | `collection_exists`, `unique_violation`, `foreign_key_violation` |
| `500` | `storage_error` |
