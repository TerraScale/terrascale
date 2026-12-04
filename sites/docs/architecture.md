# Architecture

TerraScale v0 ships as one .NET 11 JIT application, `terrascale`. The same process serves the web console, the REST API, auth and OAuth/OIDC, files, billing, realtime, webhooks, replication and discovery. That process is exactly what runs behind `https://terrascale.tech`. Documentation is the only separate site, at `https://docs.terrascale.tech`.

```
                          https://terrascale.tech
                                    │
          ┌─────────────────────────▼─────────────────────────┐
          │                    terrascale                      │
          │                                                    │
          │  Console        /  /login  /register  /app         │  .razor SSR + Datastar SSE
          │  Static assets  wwwroot via MapStaticAssets()      │
          │  Auth + OIDC    /auth  /oauth  /.well-known        │
          │  Projects       /projects  (keys, OAuth clients)   │
          │  Databases      /projects/{id}/databases           │  TerraScale.Engine
          │  Realtime       .../events (project, db, coll.)    │  SSE
          │  Files          /projects/{id}/buckets             │
          │  Backups        .../databases/{db}/backups         │
          │  Webhooks       /projects/{id}/webhooks            │
          │  Analytics      /projects/{id}/analytics           │
          │  Billing        /billing                           │  Stripe
          │  Discovery      /discovery  /regions               │
          │  Health         /health  /ready                    │
          │  API reference  /api/docs  /openapi/terrascale.json│  Scalar
          │  Internal       /internal/replication/*  metrics   │  peer-only
          └───────┬───────────────────────────────┬────────────┘
                  │                               │
        ┌─────────▼─────────┐           ┌─────────▼─────────┐
        │    TS_DATA_DIR    │           │  S3 (optional)    │
        │  system database  │           │  Zstd-1 cold DBs  │
        │  dbs/aa/bb/*.db   │           │  cold blobs       │
        │  blobs, backups   │           │  backups          │
        └───────────────────┘           └───────────────────┘
```

## Components

| Project | Role |
| --- | --- |
| `TerraScale.Server` | The `terrascale` executable: endpoints, auth, billing, files, realtime, webhooks, tiering, replication, telemetry |
| `TerraScale.Dashboard` | Console UI built from native `.razor` components, rendered server side, with Datastar SSE patches for interactivity |
| `TerraScale.Engine` | The hybrid document + SQL engine on SQLite |
| `TerraScale.Endpoints` | Endpoint framework, OpenAPI generation and the Scalar reference at `/api/docs` |
| `TerraScale.Sdk` | The public .NET SDK. The console references only the SDK and dogfoods schema-full collections, relationships and schemaless documents through it |
| `TerraScale.AppHost` | Local multi-node cluster and replication proof suite |

Static files live in `wwwroot/` and are served through `MapStaticAssets()`. At publish time every asset gets a content-hash fingerprint and precompressed gzip and Brotli variants; at runtime each response carries a content-based `ETag`, so browsers revalidate cheaply and pick up a new release on the next request. The console authenticates with the same HTTP-only `ts_session` cookie as the API.

Every outcome in the engine, server and SDK is a C# `readonly union` consumed by exhaustive `switch` expressions, so a new failure mode is a compile error everywhere it is not handled.

## Storage engine

TerraScale is built to hold millions of small SQLite databases on one node.

| Mechanism | How it works |
| --- | --- |
| One file per database | Each project database is its own SQLite file. Tenants never share a file, lock or WAL |
| 2-level hash sharding | Files live at `dbs/aa/bb/{key}.db`, where `aa` and `bb` are the first two bytes of the SHA-256 of the database key. No directory grows past 256 entries per level |
| Per-database gates | A ref-counted `KeyedGatePool` serializes writes per database and is released when the last waiter leaves, so idle keys cost nothing |
| Hot database cache | A bounded LRU `HotDatabaseCache` keeps open handles for active databases (default 4096, `TS_ENGINE_MAX_HOT_DBS`) and closes the least recently used |
| Collections | Each collection is a real table with typed columns plus JSON storage, and an FTS5 index ranked with BM25 |
| Foreign keys | `Ref` fields compile to `FOREIGN KEY` constraints with `Restrict`, `Cascade` or `SetNull` |
| Transactions | Multi-collection writes run in one SQLite transaction per database |

Every connection opens with:

```sql
PRAGMA journal_mode = WAL;
PRAGMA synchronous = NORMAL;
PRAGMA foreign_keys = ON;
PRAGMA busy_timeout = 5000;
PRAGMA temp_store = MEMORY;
PRAGMA cache_size = -8000;
PRAGMA wal_autocheckpoint = 1000;
```

See [Data Model](/data-model) and [Querying](/querying) for the API on top.

## Tiered storage

When object storage is configured, idle databases move to S3 and come back on demand.

- **Eviction**: a background worker scans every `TS_TIERED_SCAN_INTERVAL_SECONDS`. Databases idle for `TS_TIERED_IDLE_SECONDS`, or the least recently used ones once local hot bytes exceed `TS_TIERED_HOT_MAX_BYTES`, are snapshotted, compressed with Zstd level 1, uploaded with SHA-256 checksums, and removed locally.
- **Hydration**: the first request for a cold database downloads, verifies and decompresses it under that database's gate. Concurrent requests wait on the same single-flight hydration instead of downloading twice.
- **Blobs**: with `TS_TIERED_BLOB_ENABLED=true`, file objects idle for `TS_TIERED_BLOB_IDLE_SECONDS` are served from object storage too.

`GET .../databases/{database}/storage` reports `tier` (`hot` or `cold`) and `POST .../databases/{database}/evict` evicts on demand. See [Operations](/operations#tiered-storage).

## Multi-region replication

Nodes replicate every database to every peer, active-active.

| Property | How it works |
| --- | --- |
| Op log | Every write appends an op stamped with a hybrid logical clock (HLC), origin node and per-database sequence |
| O(active) sync | Peers exchange only databases written recently (`TS_REPLICATION_ACTIVE_RETENTION_SECONDS`), so idle databases cost nothing per cycle |
| Wire compression | Push, pull and snapshot traffic between peers is Zstd level 1 |
| Conflicts | Last-writer-wins on HLC with a deterministic tie-break on origin node, so every replica picks the same winner |
| `UNIQUE` conflicts | When two regions insert the same unique value, the deterministic winner keeps it and the displaced document is reinstated once the conflict clears, instead of being silently dropped |
| Deletes | Database, collection and document deletes replicate as ops |
| Restores | A restore bumps `restore_epoch`. Replicas adopt the newer epoch and converge on the restored state |
| Catch-up | A peer that falls behind pulls a compressed snapshot, then resumes from the op log. File blobs sync through `/internal/replication/blobs` |

Peers authenticate with a shared secret sent as `X-TerraScale-Peer-Secret` (`TS_PEER_SECRET`, `TS_PEER_SECRET_FILE`, or one derived from the master key) and sync every `TS_REPLICATION_INTERVAL_MS`. Set `TS_INTERNAL_PORT` to keep that traffic off the public listener; see [Internal port](#internal-port).

### Read-your-writes bookmarks

Every database write responds with `X-TerraScale-Bookmark: {originNode}:{seq}:{hlc}`. Send it back on a later request, to any node, and that node waits until it has applied the write before answering. The response then carries `X-TerraScale-Bookmark-Status: reached`, `timeout` or `error`. Both SDKs forward the newest bookmark automatically.

## Unified web surface

| Route | Purpose |
| --- | --- |
| `/` | Landing page |
| `/login`, `/register` | Email and password, or Google and GitHub when configured |
| `/app` | Console: projects, API keys, OAuth clients, databases, collections, documents, files, billing, analytics, webhooks and cluster health |
| `/oauth/consent` | Consent screen for third-party OAuth clients |
| `/api/docs` | Interactive Scalar reference for every endpoint |
| `/openapi/terrascale.json` | The OpenAPI document behind `/api/docs` |

## Discovery

Clients and peers find services through discovery instead of hard-coded URLs.

`GET /discovery`

```json
{
  "service": "terrascale",
  "region": "eu",
  "node": "eu-1",
  "publicUrl": "https://terrascale.tech",
  "regions": [
    { "region": "eu", "name": "eu-1", "url": "https://terrascale.tech", "status": "healthy" },
    { "region": "eu", "name": "eu-2", "url": "https://eu-2.terrascale.tech", "status": "healthy" },
    { "region": "us", "name": "us-1", "url": "https://us-1.terrascale.tech", "status": "unreachable" }
  ],
  "endpoints": {
    "auth": "https://terrascale.tech/auth",
    "oAuth": "https://terrascale.tech/oauth",
    "oidcConfiguration": "https://terrascale.tech/.well-known/openid-configuration",
    "jwks": "https://terrascale.tech/.well-known/jwks.json",
    "projects": "https://terrascale.tech/projects",
    "billing": "https://terrascale.tech/billing",
    "discovery": "https://terrascale.tech/discovery",
    "regions": "https://terrascale.tech/regions",
    "docs": "https://terrascale.tech/api/docs",
    "openApi": "https://terrascale.tech/openapi/terrascale.json"
  }
}
```

`GET /regions` returns only the `regions` array. The local node is always first, and peer `status` is `healthy`, `unreachable` or `pending` based on live replication health.

`GET /discovery` also reports live `capabilities` for the answering node, so clients can feature-detect instead of guessing:

| Key | Fields |
| --- | --- |
| `tiering` | `enabled`, `coldStore` (`none`, `local` or `s3`) |
| `backups` | `enabled`, `storage`, `scheduled`, `maxPerDatabase`, `maxBytes` |
| `realtime` | `enabled`, `transport` (`sse`), `eventIdFormat` (`v1` or `v2`), `maxPerProject`, `maxPerCaller` |
| `webhooks` | `enabled`, `maxPerProject`, `maxAttempts`, `events` |
| `analytics` | `enabled`, `flushIntervalSeconds`, `minuteRetentionHours`, `hourRetentionDays` |
| `billing` | `enabled`, `provider` (`stripe`) |
| `oAuth` | `enabled`, `issuer`, `socialProviders` |
| `limits` | `maxObjectBytes`, `maxRequestBodyBytes`, `authRateLimitPerMinute` |

## Health

| Route | Response |
| --- | --- |
| `GET /health` | `{ "status": "ok", "region": "eu", "node": "eu-1" }` |
| `GET /ready` | `{ "status": "ready", ... }`, or `503 storage_unavailable` when the system database cannot be read |
| `GET /internal/metrics` | Saturation report for operators: process memory and thread pool, free disk, realtime subscribers and dropped batches, webhook in-flight deliveries and open circuit breakers, analytics buckets, replication peers, tiering backlog and object storage health |

`/health` and `/ready` are anonymous and suitable for load balancer and container probes. `/internal/metrics` is `no-store` and needs the peer secret in `X-TerraScale-Peer-Secret` (or the console's loopback credential); anything else gets `401 unauthorized`. With `TS_INTERNAL_PORT` set it answers only on the internal port.

## Request tracing and errors

Every response carries `X-Request-ID`. Errors use one envelope, including unhandled exceptions:

```json
{ "code": "validation_error", "message": "Limit must be between 1 and 1000.", "requestId": "0HN8..." }
```

Include the request id when reporting issues. Both SDKs surface it on every failure.

## Security

- **Auth rate limits**: `POST /auth/login`, `/auth/register`, `/oauth/token` and `/oauth/consent`, plus `GET /oauth/authorize`, `/oauth/consent` and the social sign-in routes, are rate limited per client IP by a local in-process limiter at `TS_AUTH_RATE_LIMIT_PER_MINUTE` (default 60). Login is also limited per account email at `TS_LOGIN_EMAIL_RATE_LIMIT_PER_MINUTE` (default twice the IP limit). Excess requests get `429 rate_limited` with `Retry-After`.
- **Trusted proxies**: `X-Forwarded-For` is honoured only from loopback, private and CGNAT ranges plus the CIDRs in `TS_TRUSTED_PROXIES`, walking back at most `TS_FORWARD_LIMIT` hops (default 2). `TS_TRUSTED_PROXIES=*` is refused in production.
- **Cookie CSRF**: unsafe requests (`POST`, `PUT`, `PATCH`, `DELETE`) that authenticate with the `ts_session` cookie must carry a same-origin `Origin`, `Sec-Fetch-Site: same-origin` or `Referer`, or they get `403 csrf_blocked`. Bearer requests are not affected.
- **Secrets at rest**: API keys, session tokens and OAuth client secrets are stored as keyed hashes. Webhook signing secrets are encrypted with the master key.
- **Webhook targets**: deliveries go only to public `https://` addresses. Private, link-local and loopback targets are blocked.

### Request body caps

Kestrel rejects oversized bodies before an endpoint reads them. A declared `Content-Length` over the cap returns `413 payload_too_large` immediately.

| Routes | Cap |
| --- | --- |
| `/auth/*` and `/oauth/*` | 32 KiB |
| `POST /billing/webhook` | 256 KiB |
| `PUT .../buckets/{bucket}/objects/{key}` and `/internal/replication/*` | `TS_MAX_OBJECT_BYTES` (default 100 MiB) plus 1 MiB; a larger object returns `413 object_too_large` |
| Everything else | 2 MiB |

### Security headers

Every response gets `X-Content-Type-Options: nosniff` and a `Referrer-Policy` (`no-referrer` on `/auth` and `/oauth`, `strict-origin-when-cross-origin` elsewhere). When `TS_PUBLIC_URL` is `https://`, responses also carry `Strict-Transport-Security: max-age=31536000; includeSubDomains`. HTML pages, `/app`, `/login`, `/register` and the auth routes add `X-Frame-Options: DENY` and `Content-Security-Policy: frame-ancestors 'none'`. Authenticated, `/auth`, `/oauth`, `/billing` and `/internal` responses, and every `5xx`, default to `Cache-Control: no-store`. File downloads add their own sandbox headers; see [Files](/files#download).

### CORS

CORS is off by default, so browsers can call the API only from the `TS_PUBLIC_URL` origin. To allow a separate frontend, list its origins in `TS_ALLOWED_ORIGINS`:

```sh
export TS_ALLOWED_ORIGINS=https://app.example.com,http://localhost:5173
```

Each entry must be a bare `http(s)://host[:port]` origin, or startup fails. Allowed origins get any method and header, a 10 minute preflight cache, and these exposed response headers: `X-TerraScale-Bookmark`, `X-Request-ID`, `X-TerraScale-Sha256`, `Content-Disposition`, `ETag`, `Last-Modified`, `Content-Range` and `Accept-Ranges`. Credentials are not allowed cross-origin, so a browser app on another origin authenticates with a Bearer token, not the `ts_session` cookie.

### Internal port

By default everything, including `/internal/*`, listens on `TS_PORT` on `0.0.0.0`. Set `TS_INTERNAL_PORT` (or only `TS_INTERNAL_BIND`, which defaults the port to `8081`) to open a second listener; `/internal/replication/*` and `/internal/metrics` then return `404 not_found` on the public port and answer only on the internal one.

```sh
export TS_PORT=8080
export TS_INTERNAL_PORT=8081
export TS_INTERNAL_BIND=10.0.0.12
```

`TS_INTERNAL_BIND` accepts an IP address, `*` or `localhost`, and defaults to `0.0.0.0`. `TS_INTERNAL_PORT` must differ from `TS_PORT`; an invalid value stops startup.

## Observability

- Logs use `Microsoft.Extensions.Logging`: JSON console in production, simple console in development.
- Errors and traces go to GlitchTip (or any Sentry-compatible backend) only when `TS_SENTRY_DSN` or `SENTRY_DSN` is set. No PII or secrets are sent.
- Per-project request metrics feed [Analytics](/operations#analytics).

## Configuration

Everything is configured with environment variables. No config file is needed.

### Core

| Variable | Default | Purpose |
| --- | --- | --- |
| `TS_PORT` | `8080` | Public HTTP port, bound on `0.0.0.0` |
| `TS_INTERNAL_PORT` | unset (`8081` when only `TS_INTERNAL_BIND` is set) | Separate listener for `/internal/*`. See [Internal port](#internal-port) |
| `TS_INTERNAL_BIND` | `0.0.0.0` | Address for the internal listener: an IP, `*` or `localhost` |
| `TS_DATA_DIR` | `./.terrascale-data` | Root for the system database, `dbs/`, blobs and local backups |
| `TS_REGION` | `local` | Region reported by discovery and health |
| `TS_NODE` | `{TS_REGION}-1` | Node name. Must be unique across the cluster |
| `TS_PUBLIC_URL` | `http://127.0.0.1:{TS_PORT}` | Public base URL used in discovery and OAuth |
| `TS_MASTER_KEY` | generated outside production | Secret used to derive the server master key. At least 32 characters |
| `TS_MASTER_KEY_FILE` | | File holding the master key secret. Takes precedence over `TS_MASTER_KEY` |
| `TS_ALLOWED_ORIGINS` | | Comma-separated browser origins allowed through CORS. See [CORS](#cors) |
| `TS_ENGINE_MAX_HOT_DBS` | `4096` | Open database handles kept in the hot LRU cache |
| `TS_MAX_OBJECT_BYTES` | `104857600` | Maximum file upload size |
| `TS_AUTH_RATE_LIMIT_PER_MINUTE` | `60` | Auth requests per client IP per minute |
| `TS_LOGIN_EMAIL_RATE_LIMIT_PER_MINUTE` | twice the IP limit | Login attempts per account email per minute |
| `TS_STRIPE_WEBHOOK_RATE_LIMIT_PER_MINUTE` | `600` | `POST /billing/webhook` requests per client IP per minute |
| `TS_TRUSTED_PROXIES` | | Extra proxy CIDRs, comma separated |
| `TS_FORWARD_LIMIT` | `2` | Maximum `X-Forwarded-For` hops trusted (up to 16) |

### Secrets and `_FILE` variables

Every secret can come from a file instead of the environment, which suits Docker and Kubernetes secrets. Point the `_FILE` variant at the file; its contents are trimmed.

| Secret | Variables |
| --- | --- |
| Master key | `TS_MASTER_KEY` or `TS_MASTER_KEY_FILE` |
| Peer secret | `TS_PEER_SECRET` or `TS_PEER_SECRET_FILE` |
| Google sign-in | `TS_GOOGLE_CLIENT_ID[_FILE]`, `TS_GOOGLE_CLIENT_SECRET[_FILE]`, also accepted as `TS_OAUTH_GOOGLE_*` |
| GitHub sign-in | `TS_GITHUB_CLIENT_ID[_FILE]`, `TS_GITHUB_CLIENT_SECRET[_FILE]`, also accepted as `TS_OAUTH_GITHUB_*` |
| Stripe | `TS_STRIPE_SECRET_KEY[_FILE]`, `TS_STRIPE_WEBHOOK_SECRET[_FILE]`, `TS_STRIPE_PRICE_PRO[_FILE]`, `TS_STRIPE_PRICE_SCALE[_FILE]`, also accepted without the `TS_` prefix |
| Object storage | Every `TS_S3_*` credential and its AWS alias; see [Object storage and tiering](#object-storage-and-tiering) |

The checks fail fast:

- A `_FILE` variable that points at a missing or empty file stops startup with a message naming the variable.
- For the master key, peer, OAuth and Stripe secrets, a set `_FILE` variable wins over the plain variable. For the object storage settings, the plain variable wins and the `_FILE` variant is the fallback.
- `TS_MASTER_KEY` shorter than 32 characters stops startup.
- In production, startup refuses to continue without an explicit `TS_MASTER_KEY` or `TS_MASTER_KEY_FILE`. A node counts as production when `TS_PUBLIC_URL` is not a loopback address, or when `ASPNETCORE_ENVIRONMENT=Production` with an explicit `TS_PUBLIC_URL` and `TS_LOCAL_DEV` is not `true`. Production startup also rejects half-configured Stripe or social sign-in, an unreadable `TS_PEERS_FILE` and `TS_TRUSTED_PROXIES=*`.

Outside production, when neither `TS_MASTER_KEY` nor `TS_MASTER_KEY_FILE` is set, the binary generates a random 32-byte key and persists it as `.master.key` (owner read/write only) inside `TS_DATA_DIR`. Back up `TS_DATA_DIR` as a whole.

### Replication

| Variable | Default | Purpose |
| --- | --- | --- |
| `TS_PEERS` | | Peers as `node=url` pairs, separated by commas, semicolons or newlines. JSON is accepted too |
| `TS_PEERS_FILE` | | JSON peer list (see below), reloaded at runtime |
| `TS_ALLOW_INSECURE_PEERS` | `false` | Allow plain `http://` peers on public hosts |
| `TS_PEER_SECRET` | derived from master key | Shared secret for peer requests |
| `TS_PEER_SECRET_FILE` | | File holding the peer secret |
| `TS_REPLICATION_INTERVAL_MS` | `2000` | Sync cycle interval (minimum `200`) |
| `TS_REPLICATION_ACTIVE_RETENTION_SECONDS` | `3600` | How long a written database stays in the active sync set |
| `TS_REPLICATION_MAX_SNAPSHOT_BYTES` | 2 GiB | Largest catch-up snapshot |
| `TS_REPLICATION_MAX_BLOB_BYTES` | 512 MiB | Largest replicated file blob |
| `TS_REPLICATION_BOOKMARK_WAIT_MS` | `3000` | How long a read waits for a bookmark (50 to 30000) |
| `TS_REPLICATION_RPC_TIMEOUT_MS` | `15000` | Timeout for one peer request |

In `node=url` form, a peer's region is the node name up to its first `-`, so `us-1` is in region `us`. Peers in the same region as the local node are supported; entries matching the local node or `TS_PUBLIC_URL` are skipped, duplicates are ignored, lines starting with `#` are comments, and trailing slashes are trimmed.

#### JSON and orchestrator peer lists

`TS_PEERS` (when it starts with `[` or `{`) and `TS_PEERS_FILE` accept a JSON array, or an object with a `peers` array. Each entry names the node as `node`, `nodeId` or `node_id`, plus an optional `region`, and either a `url` or an orchestrator-style `host` with `internalHttpPort`:

```json
{
  "peers": [
    { "node": "us-1", "region": "us", "url": "https://us-1.terrascale.tech" },
    { "nodeId": "eu-2", "host": "10.0.2.15", "internalHttpPort": 8081 }
  ]
}
```

A `host` entry becomes `http://{host}:{internalHttpPort}` (IPv6 hosts are bracketed), which pairs with `TS_INTERNAL_PORT`. Peer URLs must be absolute `http(s)` without credentials, query or fragment. Plain `http://` is accepted only for private hosts (loopback, RFC 1918, link-local, CGNAT, IPv6 ULA, single-label names, and `.internal`, `.local`, `.localhost`, `.lan`, `.svc`, `.home.arpa`) unless `TS_ALLOW_INSECURE_PEERS=true`; rejected entries are logged and skipped.

### Object storage and tiering

| Variable | Default | Purpose |
| --- | --- | --- |
| `TS_S3_ENDPOINT` | | S3-compatible endpoint. Requires `TS_S3_BUCKET`, `TS_S3_ACCESS_KEY` and `TS_S3_SECRET_KEY`, or startup fails |
| `TS_S3_BUCKET` | `terrascale` with `TS_S3_LOCAL_DIR` | Bucket name |
| `TS_S3_ACCESS_KEY`, `TS_S3_SECRET_KEY` | | Credentials |
| `TS_S3_SESSION_TOKEN` | | Session token for temporary (STS) credentials, sent as `x-amz-security-token` |
| `TS_S3_REGION` | `us-east-1` | Signing region |
| `TS_S3_PREFIX` | | Key prefix inside the bucket |
| `TS_S3_FORCE_PATH_STYLE` | `true` | Path-style addressing |
| `TS_S3_LOCAL_DIR` | | Use a local directory as the object store instead of S3 |
| `TS_S3_REQUEST_TIMEOUT_SECONDS`, `TS_S3_TRANSFER_TIMEOUT_SECONDS` | `30`, `1800` | Request and transfer timeouts |
| `TS_TIERED_ENABLED` | `true` when object storage is configured | Enable database tiering |
| `TS_TIERED_HOT_MAX_BYTES` | 10 GiB | Local hot bytes before least recently used databases are evicted |
| `TS_TIERED_IDLE_SECONDS` | `1800` | Idle time before a database is evicted |
| `TS_TIERED_SCAN_INTERVAL_SECONDS` | `60` | Eviction scan interval |
| `TS_TIERED_MAX_SNAPSHOT_BYTES` | 64 GiB | Largest database snapshot to tier |
| `TS_TIERED_BLOB_ENABLED` | `false` | Tier file blobs too |
| `TS_TIERED_BLOB_IDLE_SECONDS` | `3600` | Idle time before a blob is tiered |
| `TS_BACKUPS_DIR` | `{TS_DATA_DIR}/backups` | Local backup directory when object storage is not configured |
| `TS_BACKUPS_MAX_BYTES` | 2 GiB | Largest backup |
| `TS_BACKUPS_MAX_PER_DB` | `20` | Completed backups kept per database |
| `TS_BACKUPS_SCHEDULE_ENABLED` | `false` | Automatic backups. See [Operations](/operations#scheduled-backups) |

Each S3 setting also accepts an AWS-style alias and a `_FILE` variant of every name, checked in this order: `TS_S3_ENDPOINT`, `AWS_ENDPOINT_URL_S3`, `TS_FILES_S3_ENDPOINT`; `TS_S3_REGION`, `AWS_REGION`, `TS_FILES_S3_REGION`; `TS_S3_BUCKET`, `BUCKET_NAME`, `TS_FILES_S3_BUCKET`; `TS_S3_ACCESS_KEY`, `AWS_ACCESS_KEY_ID`, `TS_FILES_S3_ACCESS_KEY`; `TS_S3_SECRET_KEY`, `AWS_SECRET_ACCESS_KEY`, `TS_FILES_S3_SECRET_KEY`; `TS_S3_SESSION_TOKEN`, `AWS_SESSION_TOKEN`, `TS_FILES_S3_SESSION_TOKEN`. So `AWS_SECRET_ACCESS_KEY_FILE=/run/secrets/s3_secret` works as expected. See [Operations](/operations#object-storage-transfers) for multipart uploads and retries.

### Realtime, webhooks and metrics

| Variable | Default | Purpose |
| --- | --- | --- |
| `TS_REALTIME_HEARTBEAT_SECONDS` | `15` | SSE heartbeat comment interval |
| `TS_REALTIME_SUBSCRIBER_BUFFER` | `256` | Events buffered per subscriber before `overflow` |
| `TS_REALTIME_MAX_SUBSCRIBERS` | `10000` | Concurrent subscribers per node |
| `TS_REALTIME_MAX_PER_PROJECT` | `500` | Concurrent subscribers per project |
| `TS_REALTIME_MAX_PER_CALLER` | `50` | Concurrent subscribers per API key or user |
| `TS_REALTIME_DASHBOARD_RESERVE` | 10% of the node limit, at most 500 | Slots reserved for the web console |
| `TS_REALTIME_MAX_CATCHUP` | `1000` | Events replayed on reconnect before `overflow` |
| `TS_REALTIME_REAUTH_SECONDS` | `60` | How often open streams re-check their credentials (minimum 5) |
| `TS_REALTIME_EVENT_ID_FORMAT` | `v1` | `v2` emits `{nodeId}:{restoreEpoch}:{seq}:{hlc}` event ids |
| `TS_WEBHOOKS_MAX_PER_PROJECT` | `50` | Webhooks per project |
| `TS_WEBHOOKS_MAX_ATTEMPTS` | `8` | Delivery attempts |
| `TS_WEBHOOKS_BASE_RETRY_SECONDS` | `5` | Scales the retry schedule (`5` keeps it as documented) |
| `TS_WEBHOOKS_TIMEOUT_SECONDS` | `10` | Delivery request timeout |
| `TS_WEBHOOKS_MAX_CONCURRENCY` | `8` | Concurrent deliveries |
| `TS_WEBHOOKS_POLL_INTERVAL_MS` | `1000` | Delivery queue poll interval |
| `TS_WEBHOOKS_DELIVERY_RETENTION_DAYS` | `14` | Delivery history retention |
| `TS_WEBHOOKS_ALLOW_LOOPBACK` | `false` | Allow loopback targets, including `http://localhost` (local development only) |
| `TS_METRICS_FLUSH_INTERVAL_SECONDS` | `15` | Metrics flush interval |
| `TS_METRICS_1M_RETENTION_HOURS` | `48` | Minute-resolution retention |
| `TS_METRICS_1H_RETENTION_DAYS` | `90` | Hour-resolution retention |
| `TS_METRICS_MAX_INFLIGHT_BUCKETS` | `50000` | In-memory metric buckets before flush |

### Identity, billing and telemetry

| Variable | Purpose |
| --- | --- |
| `TS_OIDC_ISSUER` | OIDC issuer, defaults to `TS_PUBLIC_URL` |
| `TS_GOOGLE_CLIENT_ID`, `TS_GOOGLE_CLIENT_SECRET` | Enable Google sign-in |
| `TS_GITHUB_CLIENT_ID`, `TS_GITHUB_CLIENT_SECRET` | Enable GitHub sign-in |
| `TS_STRIPE_SECRET_KEY`, `TS_STRIPE_WEBHOOK_SECRET` | Enable Stripe billing |
| `TS_STRIPE_PRICE_PRO`, `TS_STRIPE_PRICE_SCALE` | Stripe price ids for the Pro and Scale plans |
| `TS_SENTRY_DSN` or `SENTRY_DSN` | GlitchTip or Sentry DSN |
| `TS_SENTRY_ENVIRONMENT`, `TS_SENTRY_RELEASE`, `TS_SENTRY_TRACES_SAMPLE_RATE` | Telemetry environment, release and trace sample rate (default `0.2`) |

### Single node

```sh
export TS_DATA_DIR=/var/lib/terrascale
export TS_PORT=8080
export TS_PUBLIC_URL=https://db.example.com
./terrascale
```

### Multi-region

```sh
export TS_REGION=eu
export TS_NODE=eu-1
export TS_PUBLIC_URL=https://terrascale.tech
export TS_MASTER_KEY_FILE=/run/secrets/ts_master_key
export TS_PEER_SECRET_FILE=/run/secrets/ts_peer_secret
export TS_PEERS="eu-2=https://eu-2.terrascale.tech,us-1=https://us-1.terrascale.tech"
export TS_S3_ENDPOINT=https://s3.example.com
export TS_S3_BUCKET=terrascale-eu
export TS_S3_ACCESS_KEY=...
export TS_S3_SECRET_KEY=...
./terrascale
```

## Getting the binary

`terrascale` is the published output of `src/TerraScale.Server`. Build it from a checkout with the .NET 11 SDK:

```sh
dotnet publish src/TerraScale.Server/TerraScale.Server.csproj -c Release -r linux-x64 --self-contained false -o ./out
./out/terrascale
```

The output folder holds the `terrascale` launcher, `terrascale.dll`, the native SQLite and libsodium libraries and `wwwroot/`. Keep them together, and install the ASP.NET Core 11 runtime on the host because the publish is framework-dependent. Use `-r linux-arm64` for ARM hosts.

## Docker

The repository `Dockerfile` runs that same `dotnet publish` for the build platform (`linux-x64` or `linux-arm64`) and copies the output onto a chiseled ASP.NET 11 image at `/app`. The container runs `/app/terrascale` as a non-root user with `TS_PORT=8080` and `TS_DATA_DIR=/data`.

```sh
docker build -t terrascale .
docker run -d --name terrascale \
  -p 8080:8080 \
  -e TS_PUBLIC_URL=http://localhost:8080 \
  -v terrascale-data:/data \
  terrascale
```
