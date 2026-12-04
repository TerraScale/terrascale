# Operations

Storage tiering, backups and analytics are part of every project. All routes below accept the owner's session or a project API key. Reads need the `read` scope; evict, hydrate and every backup route need `admin`.

## Tiered storage

With object storage configured (`TS_S3_ENDPOINT` or `TS_S3_LOCAL_DIR`), idle databases move to S3 as Zstd level 1 snapshots and hydrate transparently on their next request. See [Architecture](/architecture#tiered-storage) for the eviction policy and settings.

| Method | Route | Response |
| --- | --- | --- |
| `GET` | `/projects/{projectId}/databases/{database}` | `DatabaseDetails`: `id`, `projectId`, `name`, `createdAt`, `collectionCount`, `tier`, `hot`, `localBytes`, `lastSeq`, `maxHlc`, `restoreEpoch` |
| `GET` | `/projects/{projectId}/databases/{database}/storage` | `DatabaseStorageStatus` |
| `POST` | `/projects/{projectId}/databases/{database}/evict` | `EvictDatabaseResponse` |
| `POST` | `/projects/{projectId}/databases/{database}/hydrate` | `HydrateDatabaseResponse` |

```json
{
  "databaseKey": "p_01JFPROJ..._main",
  "projectId": "01JFPROJ...",
  "databaseName": "main",
  "tier": "hot",
  "tieringEnabled": true,
  "localBytes": 1105920,
  "lastSeq": 412,
  "maxHlc": 1733220000000123,
  "rawBytes": 0,
  "compressedBytes": 0,
  "restoreEpoch": 0
}
```

`tier` is `hot` (local SQLite file) or `cold` (in object storage). After an eviction, `s3Key`, `rawBytes`, `compressedBytes`, `rawSha256`, `lastEvictedAt` and `lastEvictedNode` describe the cold copy.

| Status | `code` | Cause |
| --- | --- | --- |
| `400` | `tiering_disabled` | No object storage on this node |
| `409` | `eviction_conflict` | The database is busy. Retry shortly |
| `409` | `database_empty` | Nothing to evict yet |

### Hydrate

Any request to a cold database hydrates it on demand. `POST .../hydrate` does it ahead of time, for example before a traffic spike or a batch job, so the first real request does not pay the download:

```json
{ "databaseKey": "p_01JFPROJ..._main", "databaseName": "main", "tier": "hot", "hydrated": true, "rawBytes": 1105920 }
```

`hydrated` is `false` when the database was already hot, and `rawBytes` is then its local size.

| Status | `code` | Cause |
| --- | --- | --- |
| `400` | `tiering_disabled` | No object storage on this node |
| `409` | `database_empty` | No cold snapshot and no local data on this node |
| `409` | `snapshot_stale` | The cold snapshot predates the latest restore |
| `409` | `database_deleted` | The database was deleted after its snapshot was taken |
| `500` | `snapshot_corrupt` | The snapshot failed checksum verification |
| `503` | `cold_storage_unavailable` | Object storage is unreachable. Retry shortly |

### Object storage transfers

The built-in S3 client signs requests with SigV4 and works with AWS S3 and S3-compatible stores.

- **Multipart**: objects over 64 MiB upload in 64 MiB parts (up to 10,000 parts). A failed multipart upload is aborted so no orphaned parts are left behind.
- **Retries**: every request is attempted up to 4 times on network errors and on `429`, `500`, `502`, `503` and `504`, with jittered exponential backoff from 200 ms up to 5 seconds. A `Retry-After` header is honoured up to 5 seconds.
- **Timeouts**: `TS_S3_REQUEST_TIMEOUT_SECONDS` (default 30) per request and `TS_S3_TRANSFER_TIMEOUT_SECONDS` (default 1800) per transfer.
- **Temporary credentials**: set `TS_S3_SESSION_TOKEN` (or `AWS_SESSION_TOKEN`) alongside the access key for STS or instance-role credentials.
- **Secrets from files**: every setting has an AWS alias and a `_FILE` variant, such as `AWS_SECRET_ACCESS_KEY_FILE=/run/secrets/s3_secret`. See [Object storage and tiering](/architecture#object-storage-and-tiering) for the full list.

## Backups and restore

TerraScale offers snapshot backup and restore: each backup is a consistent SQLite snapshot of one database at the moment it was taken, compressed with Zstd and checksummed with SHA-256. Restoring brings the database back to exactly that snapshot; there is no continuous log for restoring to an arbitrary moment in between. Backups go to object storage when it is configured, otherwise to `TS_BACKUPS_DIR`.

| Method | Route | Body | Response |
| --- | --- | --- | --- |
| `POST` | `.../databases/{database}/backups` | `{ "label": "before-migration" }` (optional) | `201` `BackupInfo` |
| `GET` | `.../databases/{database}/backups` | | `{ "items": BackupInfo[] }` |
| `GET` | `.../databases/{database}/backups/{backupId}/download` | | `application/zstd` file with `X-TerraScale-Sha256` |
| `POST` | `.../databases/{database}/backups/{backupId}/restore` | | `RestoreBackupResponse` |
| `DELETE` | `.../databases/{database}/backups/{backupId}` | | `{ "id": "...", "deleted": true }` |

```sh
curl -s -X POST $TS_URL/projects/$TS_PROJECT/databases/main/backups \
  -H "Authorization: Bearer $TS_KEY" \
  -H 'Content-Type: application/json' \
  -d '{"label":"before-migration"}'
```

```json
{
  "id": "01JFBAK...",
  "projectId": "01JFPROJ...",
  "databaseName": "main",
  "databaseKey": "p_01JFPROJ..._main",
  "status": "completed",
  "storageBackend": "s3",
  "objectKey": "backups/...",
  "rawBytes": 1105920,
  "compressedBytes": 211804,
  "rawSha256": "9f86d081...",
  "compressedSha256": "2c26b46b...",
  "lastSeq": 412,
  "maxHlc": 1733220000000123,
  "createdByNode": "eu-1",
  "label": "before-migration",
  "createdAt": "2026-12-03T10:20:00+00:00"
}
```

A restore verifies both checksums, replaces the database file and bumps the database `restoreEpoch`. Replicas adopt the newer epoch and converge on the restored state, so a restore in one region applies everywhere. Realtime subscribers resuming from before the restore get an `overflow` with `restore_epoch_changed`. Backups fire the `backup.completed`, `backup.failed`, `backup.restored` and `backup.deleted` [webhooks](/webhooks#events).

A database keeps at most `TS_BACKUPS_MAX_PER_DB` (default 20) completed backups. Creating another returns `409 backup_conflict`; delete an older one first.

| Status | `code` | Cause |
| --- | --- | --- |
| `404` | `backup_not_found` | Unknown backup id |
| `409` | `backup_conflict` | The database is empty, cold or busy, or already has `TS_BACKUPS_MAX_PER_DB` backups |
| `413` | `backup_too_large` | Larger than `TS_BACKUPS_MAX_BYTES` (default 2 GiB) |
| `500` | `backup_corrupt` | A checksum did not match |

### Scheduled backups

Set `TS_BACKUPS_SCHEDULE_ENABLED=true` to back up every database automatically. The scheduler starts 30 seconds after boot and runs every `TS_BACKUPS_INTERVAL_HOURS`.

| Variable | Default | Purpose |
| --- | --- | --- |
| `TS_BACKUPS_SCHEDULE_ENABLED` | `false` | Turn the scheduler on (`true`, `1`, `yes` or `on`) |
| `TS_BACKUPS_INTERVAL_HOURS` | `24` | Hours between runs, `1` to `720` |
| `TS_BACKUPS_RETENTION_COUNT` | `7` | Scheduled backups kept per database, capped by `TS_BACKUPS_MAX_PER_DB` |
| `TS_BACKUPS_RETENTION_DAYS` | `30` | Scheduled backups older than this are deleted. `0` keeps them regardless of age |
| `TS_BACKUPS_MAX_PER_DB` | `20` | Completed backups per database, manual and scheduled together |

Each run:

1. Skips any database that already has a completed backup newer than 90% of the interval, so manual backups count.
2. Prunes old scheduled backups (and failed ones) down to the retention count and age, keeping a slot free.
3. Creates a backup labelled `scheduled`.

Manual backups, with any other label, are never pruned by the scheduler. In a cluster only one node runs the schedule: the reachable node whose name sorts first, so each database is backed up once per interval. `GET /discovery` reports `capabilities.backups.scheduled`.

## Analytics

Every request is metered per project and database: count, status class, bytes in and out, and latency. Minute buckets are kept for 48 hours and hourly buckets for 90 days.

| Method | Route | Query | Response |
| --- | --- | --- | --- |
| `GET` | `/projects/{projectId}/analytics` | `range`, optional `database` | `ProjectAnalytics` |
| `GET` | `/projects/{projectId}/metrics/summary` | `range` | `MetricsSummary` |

`range` is `1h` (default, minute resolution), `24h`, `7d` (hourly) or `30d` (daily). Anything else returns `400 invalid_range`.

```sh
curl -s "$TS_URL/projects/$TS_PROJECT/analytics?range=24h&database=main" \
  -H "Authorization: Bearer $TS_KEY"
```

```json
{
  "projectId": "01JFPROJ...",
  "range": "24h",
  "database": "main",
  "totals": {
    "requests": 18420,
    "status2xx": 18311,
    "status4xx": 102,
    "status5xx": 7,
    "errorRate": 0.0059,
    "bytesIn": 4194304,
    "bytesOut": 52428800,
    "latencyMs": { "p50": 3.1, "p95": 11.8, "p99": 27.4, "avg": 4.6 }
  },
  "series": [
    { "bucketStart": "2026-12-03T09:00:00+00:00", "requests": 812, "errors": 4, "bytesIn": 180224, "bytesOut": 2306867, "p50Ms": 3.0, "p95Ms": 11.2, "p99Ms": 25.9 }
  ],
  "endpoints": [
    { "endpointGroup": "queries", "requests": 9120, "errors": 3, "p95Ms": 12.4, "bytesOut": 40894464 }
  ],
  "storage": { "hotDbBytes": 1105920, "coldDbBytes": 211804, "blobBytes": 48213, "totalBytes": 1365937 }
}
```

`endpointGroup` is one of `documents`, `queries`, `search`, `aggregate`, `transactions`, `collections`, `databases`, `files`, `realtime`, `backups`, `webhooks`, `analytics`, `billing`, `keys`, `storage` or `other`. `metrics/summary` returns the same totals flattened: `requests`, `errors`, `errorRate`, `p50Ms`, `p95Ms`, `p99Ms`, `bytesIn`, `bytesOut`, `hotDbBytes`, `coldDbBytes` and `blobBytes`.

## SDKs

| Task | TypeScript | .NET |
| --- | --- | --- |
| Storage status | `db.getStorage()` | `db.GetStorageAsync()` |
| Evict | `db.evict()` | `db.EvictAsync()` |
| Hydrate | `db.hydrate()` | `db.HydrateAsync()` |
| Database details | `db.get()` | `db.GetDetailsAsync()` |
| Backups | `db.createBackup()`, `listBackups()`, `downloadBackup()`, `restoreBackup()`, `deleteBackup()` | `CreateBackupAsync`, `ListBackupsAsync`, `DownloadBackupAsync`, `RestoreBackupAsync`, `DeleteBackupAsync` |
| Analytics | `ts.analytics.getAnalytics()`, `getMetricsSummary()` | `client.Analytics.GetAnalyticsAsync()`, `GetMetricsSummaryAsync()` |
