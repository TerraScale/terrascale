# Files

Files store binary objects in project-scoped buckets on the same `terrascale` node as your databases. Every object is hashed with SHA-256 on upload, and keys are validated so they can never escape their bucket.

## Buckets

| Method | Route | Body | Response |
| --- | --- | --- | --- |
| `POST` | `/projects/{projectId}/buckets` | `{ "name": "avatars" }` | `201` `BucketInfo` |
| `GET` | `/projects/{projectId}/buckets` | | `{ "items": BucketInfo[] }` |
| `DELETE` | `/projects/{projectId}/buckets/{bucket}` | | `{ "id": "...", "deleted": true }` |

```json
{ "id": "01JFBKT...", "projectId": "01JFPROJ...", "name": "avatars", "createdAt": "2026-12-03T10:05:00+00:00" }
```

Bucket names match `^[a-z][a-z0-9_]{0,62}$`. A duplicate name returns `409 conflict`. Deleting a bucket removes all of its objects.

## Objects

| Method | Route | Response |
| --- | --- | --- |
| `PUT` | `/projects/{projectId}/buckets/{bucket}/objects/{key}` | `ObjectInfo` |
| `GET` | `/projects/{projectId}/buckets/{bucket}/objects/{key}` | Raw bytes with the stored `Content-Type` |
| `GET` | `/projects/{projectId}/buckets/{bucket}/objects?prefix=users/` | `{ "items": ObjectInfo[] }` |
| `DELETE` | `/projects/{projectId}/buckets/{bucket}/objects/{key}` | `{ "id": "...", "deleted": true }` |

`{key}` may contain slashes, so `users/ada/avatar.png` is one key.

### Upload

The request body is the raw file. `Content-Type` is stored with the object and defaults to `application/octet-stream`. A `PUT` to an existing key replaces it. Bodies larger than `TS_MAX_OBJECT_BYTES` (default 100 MiB) are rejected with `413 object_too_large`.

```sh
curl -s -X PUT "$TS_URL/projects/$TS_PROJECT/buckets/avatars/objects/users/ada.png" \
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
curl -s "$TS_URL/projects/$TS_PROJECT/buckets/avatars/objects/users/ada.png" \
  -H "Authorization: Bearer $TS_KEY" \
  -o ada.png
```

### List

```sh
curl -s "$TS_URL/projects/$TS_PROJECT/buckets/avatars/objects?prefix=users/" \
  -H "Authorization: Bearer $TS_KEY"
```

### Delete

```sh
curl -s -X DELETE "$TS_URL/projects/$TS_PROJECT/buckets/avatars/objects/users/ada.png" \
  -H "Authorization: Bearer $TS_KEY"
```

## SHA-256 verification

The server hashes the bytes while it streams them to disk and returns the digest as `sha256`. Writes go to a temporary file first and are moved into place only when complete, so readers never see a partial object. Compare the digest with your local hash to confirm an upload end to end:

```sh
sha256sum ada.png
```

## Tiering, replication and events

- With `TS_TIERED_BLOB_ENABLED=true`, objects idle for `TS_TIERED_BLOB_IDLE_SECONDS` move to object storage and are fetched back on the next download. See [Architecture](/architecture#tiered-storage).
- Objects replicate to every peer region with the rest of the project.
- Uploads and deletes fire the `file.uploaded` and `file.deleted` [webhooks](/webhooks).
- Plan limits cap buckets per project and total storage. See [Plans](/auth-and-billing#plans).

## SDKs

- TypeScript: [`ts.files(projectId)`](/sdk-typescript#files)
- .NET: [`client.Files(projectId)`](/sdk-dotnet#files)

## Key rules

Keys are rejected with `400 invalid_key` when they:

- are empty or longer than 512 characters
- contain a NUL byte
- contain an empty, `.` or `..` path segment, such as `a//b`, `./a` or `../secrets`
- resolve outside the bucket directory after normalization

Backslashes are normalized to `/` and a leading `/` is ignored. Path traversal is impossible by construction: every key resolves strictly inside its own project and bucket.

## Errors

| Status | `code` |
| --- | --- |
| `400` | `invalid_key`, `validation_error` |
| `401` | `unauthorized` |
| `402` | `plan_limit_exceeded` |
| `403` | `forbidden` |
| `404` | `project_not_found`, `bucket_not_found`, `object_not_found` |
| `409` | `conflict` |
| `413` | `object_too_large` |
| `500` | `storage_error` |
