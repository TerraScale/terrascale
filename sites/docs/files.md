# Files

Files store binary objects in project-scoped buckets on the same `terrascale` node as your databases. Every object is hashed with SHA-256 on upload, and keys are validated so they can never escape their bucket.

## Routes

With a project API key, use the short `/buckets/...` routes: the project is inferred from the key. User sessions and OAuth access tokens use the project-scoped twins under `/projects/{projectId}/buckets/...`, which take the same requests and return the same responses. A session on a short route gets `403 api_key_required`; see [Routes and credentials](/data-model#routes-and-credentials).

| Short route (API key) | Project-scoped twin |
| --- | --- |
| `/buckets` | `/projects/{projectId}/buckets` |
| `/buckets/{bucket}` | `/projects/{projectId}/buckets/{bucket}` |
| `/buckets/{bucket}/objects` | `/projects/{projectId}/buckets/{bucket}/objects` |
| `/buckets/{bucket}/objects/{key}` | `/projects/{projectId}/buckets/{bucket}/objects/{key}` |

The tables and examples below use the short form.

## Buckets

| Method | Route | Body | Response |
| --- | --- | --- | --- |
| `POST` | `/buckets` | `{ "name": "avatars" }` | `201` `BucketInfo` |
| `GET` | `/buckets?limit=&cursor=` | | `{ "items": BucketInfo[], "nextCursor": "..." }` |
| `DELETE` | `/buckets/{bucket}` | | `{ "id": "...", "deleted": true }` |

```json
{ "id": "01JFBKT...", "projectId": "01JFPROJ...", "name": "avatars", "createdAt": "2026-12-03T10:05:00+00:00" }
```

Bucket names match `^[a-z][a-z0-9_]{0,62}$`. A duplicate name returns `409 conflict`. Deleting a bucket removes all of its objects. Creating and deleting buckets needs the `admin` scope on an API key; reading needs `read` and writing or deleting objects needs `write`.

## Objects

| Method | Route | Response |
| --- | --- | --- |
| `PUT` | `/buckets/{bucket}/objects/{key}` | `ObjectInfo` |
| `GET` | `/buckets/{bucket}/objects/{key}` | Raw bytes with the stored `Content-Type`, `200`, `206` or `304` |
| `HEAD` | `/buckets/{bucket}/objects/{key}` | Headers only, `200` or `304` |
| `GET` | `/buckets/{bucket}/objects?prefix=users/&limit=&cursor=` | `{ "items": ObjectInfo[], "nextCursor": "..." }` |
| `DELETE` | `/buckets/{bucket}/objects/{key}` | `{ "id": "...", "deleted": true }` |

`{key}` may contain slashes, so `users/ada/avatar.png` is one key.

### Upload

The request body is the raw file. `Content-Type` is stored with the object and defaults to `application/octet-stream` when it is missing, a wildcard or malformed. A `PUT` to an existing key replaces it. Bodies larger than `TS_MAX_OBJECT_BYTES` (default 100 MiB) are rejected with `413 object_too_large`, and uploads that would take the account past its plan storage return `402 plan_limit_exceeded`.

Send `If-None-Match: *` to create the object only if the key is free. When the key already exists the upload is refused with `412 precondition_failed` and the stored object is untouched, even if two uploads race.

```sh
curl -s -X PUT "$TS_URL/buckets/avatars/objects/users/ada.png" \
  -H "Authorization: Bearer $TS_KEY" \
  -H 'Content-Type: image/png' \
  -H 'If-None-Match: *' \
  --data-binary @ada.png
```

```sh
curl -s -X PUT "$TS_URL/buckets/avatars/objects/users/ada.png" \
  -H "Authorization: Bearer $TS_KEY" \
  -H 'Content-Type: image/png' \
  --data-binary @ada.png
```

```json
{
  "id": "01JFOBJ...",
  "bucketId": "01JFBKT...",
  "key": "users/ada.png",
  "contentType": "image/png",
  "sizeBytes": 48213,
  "sha256": "9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08",
  "updatedAt": "2026-12-03T10:05:10+00:00"
}
```

### Download

```sh
curl -s "$TS_URL/buckets/avatars/objects/users/ada.png" \
  -H "Authorization: Bearer $TS_KEY" \
  -o ada.png
```

Every `GET` and `HEAD` carries:

| Header | Value |
| --- | --- |
| `ETag` | `"{sha256}"`, the object's SHA-256 in quotes |
| `Last-Modified` | The object's `updatedAt` |
| `X-TerraScale-Sha256` | The object's SHA-256 |
| `Accept-Ranges` | `bytes` |
| `Content-Disposition` | `attachment; filename="ada.png"` by default |
| `Content-Security-Policy` | `sandbox` |
| `X-Content-Type-Options` | `nosniff` |

Downloads are attachments in a sandbox by default, so an uploaded HTML or SVG file can never run script on your origin. The file name is the last key segment, reduced to letters, digits, `.`, `-` and `_`.

#### Inline display

Add `?disposition=inline` to show safe media in the browser (`<img>`, `<video>`, PDF viewer). Inline is honoured only for `image/png`, `image/jpeg`, `image/webp`, `image/gif`, `application/pdf` and `video/*` or `audio/*` types; anything with `svg`, `html`, `xml` or `javascript` in its type, and every other type, stays an attachment. The `sandbox` policy applies either way.

#### Conditional requests

Send the `ETag` back in `If-None-Match` to revalidate a cached copy. When it still matches, `GET` and `HEAD` return `304 Not Modified` with no body. `If-None-Match: *` matches any existing object.

```sh
curl -s -o /dev/null -w '%{http_code}\n' \
  "$TS_URL/buckets/avatars/objects/users/ada.png" \
  -H "Authorization: Bearer $TS_KEY" \
  -H 'If-None-Match: "9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08"'
```

#### Range requests

`GET` honours a single `Range` header for resumable downloads and media seeking, and answers `206 Partial Content` with `Content-Range`. An unsatisfiable range returns `416`. `If-Range` with the `ETag` or `Last-Modified` falls back to the full object when it no longer matches.

```sh
curl -s "$TS_URL/buckets/avatars/objects/videos/intro.mp4" \
  -H "Authorization: Bearer $TS_KEY" \
  -H 'Range: bytes=0-1048575' \
  -o intro.part
```

#### HEAD

`HEAD` returns the same headers as `GET` plus `Content-Type` and `Content-Length`, without reading the blob. Use it to check existence, size or freshness cheaply.

### List

```sh
curl -s "$TS_URL/buckets/avatars/objects?prefix=users/&limit=100" \
  -H "Authorization: Bearer $TS_KEY"
```

Bucket and object lists use cursor pagination. `limit` is 1 to 1000 (default 1000). When more items remain, the response carries `nextCursor`; pass it back as `cursor` with the same `prefix` to get the next page. `nextCursor` is omitted on the last page.

### Delete

```sh
curl -s -X DELETE "$TS_URL/buckets/avatars/objects/users/ada.png" \
  -H "Authorization: Bearer $TS_KEY"
```

## SHA-256 verification

The server hashes the bytes while it streams them to disk and returns the digest as `sha256`. Writes go to a temporary file first and are moved into place only when complete, so readers never see a partial object. Compare the digest with your local hash to confirm an upload end to end:

```sh
sha256sum ada.png
```

With blob tiering on (`TS_TIERED_BLOB_ENABLED=true`), deleting an object or bucket removes the metadata and local copy first, then the copy in object storage. If that last step fails, the response is `502 object_storage_error`: the object or bucket is already gone from the API, and the stray blobs in object storage are left for the operator to clean up.

## Tiering, replication and events

- With `TS_TIERED_BLOB_ENABLED=true`, objects idle for `TS_TIERED_BLOB_IDLE_SECONDS` move to object storage and are fetched back on the next download. See [Architecture](/architecture#tiered-storage).
- Objects replicate to every peer region with the rest of the project.
- Uploads and deletes fire the `file.uploaded` and `file.deleted` [webhooks](/webhooks).
- Plan limits cap buckets per project and total storage. Uploads count against the account's whole storage: database files, backups and objects. See [Quotas](/auth-and-billing#quotas).

## SDKs

- TypeScript: [`ts.files()`](/sdk-typescript#files) with an API key, or `ts.files(projectId)` with a session
- .NET: [`client.Files()`](/sdk-dotnet#files) with an API key, or `client.Files(projectId)` with a session

## Key rules

Keys are rejected with `400 invalid_key` when they:

- are empty or longer than 512 characters
- contain a NUL byte
- contain an empty, `.` or `..` path segment, such as `a//b`, `./a` or `../secrets`
- contain a backslash (`\`), so `reports\q1.txt` can never alias `reports/q1.txt`
- resolve outside the bucket directory after normalization

A leading `/` is ignored. Path traversal is impossible by construction: every key resolves strictly inside its own project and bucket.

## Errors

| Status | `code` |
| --- | --- |
| `400` | `invalid_key`, `validation_error` |
| `401` | `unauthorized` |
| `402` | `plan_limit_exceeded` |
| `403` | `forbidden`, `insufficient_scope`, `api_key_required` |
| `404` | `project_not_found`, `bucket_not_found`, `object_not_found` |
| `409` | `conflict` |
| `412` | `precondition_failed` |
| `413` | `object_too_large` |
| `416` | Range not satisfiable |
| `500` | `storage_error` |
| `502` | `object_storage_error` |
