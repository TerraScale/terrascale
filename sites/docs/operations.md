# Operations

Storage tiering, backups and analytics are part of every project. All routes below accept a project API key or the owner's session.

## Tiered storage

With object storage configured (`TS_S3_ENDPOINT` or `TS_S3_LOCAL_DIR`), idle databases move to S3 as Zstd level 1 snapshots and hydrate transparently on their next request. See [Architecture](/architecture#tiered-storage) for the eviction policy and settings.

| Method | Route | Response |
| --- | --- | --- |
| `GET` | `/projects/{projectId}/databases/{database}/storage` | `DatabaseStorageStatus` |
| `POST` | `/projects/{projectId}/databases/{database}/evict` | `EvictDatabaseResponse` |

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

## Backups and restore

Backups are point-in-time SQLite snapshots, compressed with Zstd and checksummed with SHA-256. They go to object storage when it is configured, otherwise to `TS_BACKUPS_DIR`.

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

A restore verifies both checksums, replaces the database file and bumps the database `restoreEpoch`. Replicas adopt the newer epoch and converge on the restored state, so a restore in one region applies everywhere. A completed backup fires the `backup.completed` [webhook](/webhooks).

| Status | `code` | Cause |
| --- | --- | --- |
| `404` | `backup_not_found` | Unknown backup id |
| `409` | `backup_conflict` | The database is empty, cold or busy. Retry shortly |
| `413` | `backup_too_large` | Larger than `TS_BACKUPS_MAX_BYTES` (default 2 GiB) |
| `500` | `backup_corrupt` | A checksum did not match |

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
| Backups | `db.createBackup()`, `listBackups()`, `downloadBackup()`, `restoreBackup()`, `deleteBackup()` | `CreateBackupAsync`, `ListBackupsAsync`, `DownloadBackupAsync`, `RestoreBackupAsync`, `DeleteBackupAsync` |
| Analytics | `ts.analytics.getAnalytics()`, `getMetricsSummary()` | `client.Analytics.GetAnalyticsAsync()`, `GetMetricsSummaryAsync()` |
