# Architecture

TerraScale ships as one self-contained binary, `terrascale`. The same process serves the web console, the REST API, auth, files and discovery, which is exactly what runs behind `https://terrascale.tech`. Documentation is the only separate site, at `https://docs.terrascale.tech`.

```
                         https://terrascale.tech
                                   │
                         ┌─────────▼─────────┐
                         │    terrascale     │  single binary
                         │                   │
                         │  Web UI           │  /  /login  /register  /app
                         │  Auth + OIDC      │  /auth  /.well-known
                         │  Projects + keys  │  /projects
                         │  Database engine  │  /projects/{id}/databases
                         │  Files            │  /projects/{id}/buckets
                         │  Billing          │  /billing
                         │  Discovery        │  /discovery  /regions
                         │  Health           │  /health  /ready
                         │  API reference    │  /api/docs
                         └─────────┬─────────┘
                                   │
                         ┌─────────▼─────────┐
                         │    TS_DATA_DIR    │
                         │  system database  │  users, sessions, projects, keys
                         │  one SQLite file  │  per project database
                         │  blob directory   │  per project and bucket
                         └───────────────────┘
```

## Storage engine

Every project database is its own SQLite file. Each connection opens with:

```sql
PRAGMA journal_mode = WAL;
PRAGMA synchronous = NORMAL;
PRAGMA foreign_keys = ON;
PRAGMA busy_timeout = 5000;
```

| Feature | How it works |
| --- | --- |
| WAL | Readers never block the writer, and the writer never blocks readers |
| Foreign keys | `Ref` fields become `FOREIGN KEY` constraints enforced by SQLite |
| Collections | Each collection is a `col_{name}` table with typed `f_{field}` columns plus JSON storage |
| Full-text search | Each collection has an `fts_{name}` FTS5 table ranked with BM25 |
| Transactions | Multi-collection writes run in one SQLite transaction per database |
| Isolation | Databases never share a file, so one tenant cannot lock or corrupt another |

See [Data Model](/data-model) and [Querying](/querying) for the API on top.

## Unified web surface

| Route | Purpose |
| --- | --- |
| `/` | Landing page and entry point |
| `/login` | Sign in with email and password or a social provider |
| `/register` | Create an account |
| `/app` | Console: projects, API keys, databases, collections, files and billing |
| `/api/docs` | Interactive OpenAPI reference (Scalar) for every endpoint |

The console uses the same public API as the SDKs, authenticated by the HTTP-only `ts_session` cookie.

## Discovery

Clients and peers find services through discovery instead of hard-coded URLs.

`GET /discovery`

```json
{
  "service": "terrascale",
  "region": "eu-west",
  "node": "eu-west-1",
  "publicUrl": "https://terrascale.tech",
  "regions": [
    { "region": "eu-west", "name": "eu-west", "url": "https://terrascale.tech", "status": "healthy" },
    { "region": "us-east", "name": "us-east", "url": "https://us-east.terrascale.tech", "status": "healthy" }
  ],
  "endpoints": {
    "auth": "https://terrascale.tech/auth",
    "projects": "https://terrascale.tech/projects",
    "discovery": "https://terrascale.tech/discovery",
    "docs": "https://terrascale.tech/api/docs",
    "dashboard": "https://terrascale.tech"
  }
}
```

`GET /regions` returns only the `regions` array. The local node is always first.

## Health

| Route | Response |
| --- | --- |
| `GET /health` | `{ "status": "ok", "region": "eu-west", "node": "eu-west-1" }` |
| `GET /ready` | `{ "status": "ready", "region": "eu-west", "node": "eu-west-1" }` |

Both are anonymous and suitable for load balancer and container probes.

## Configuration

Everything is configured with environment variables. No config file is needed.

| Variable | Default | Purpose |
| --- | --- | --- |
| `TS_PORT` | `8080` | HTTP port, bound on `0.0.0.0` |
| `TS_DATA_DIR` | `./.terrascale-data` | Root for the system database, project databases and blobs |
| `TS_REGION` | `local` | Region name reported by discovery and health |
| `TS_NODE` | `{TS_REGION}-1` | Node name within the region |
| `TS_PUBLIC_URL` | `http://127.0.0.1:{TS_PORT}` | Public base URL used in discovery responses |
| `TS_MASTER_KEY` | generated | Secret used to derive the server master key |
| `TS_MASTER_KEY_FILE` | | File containing the master key secret, used when `TS_MASTER_KEY` is unset |
| `TS_PEERS` | | Other regions as `region=url` pairs, comma separated |

When neither `TS_MASTER_KEY` nor `TS_MASTER_KEY_FILE` is set, the binary generates a random 32-byte key and persists it as `.master.key` inside `TS_DATA_DIR`. Back up `TS_DATA_DIR` as a whole.

### Single node

```sh
export TS_DATA_DIR=/var/lib/terrascale
export TS_PORT=8080
export TS_PUBLIC_URL=https://db.example.com
./terrascale
```

### Multi-region

```sh
export TS_REGION=eu-west
export TS_NODE=eu-west-1
export TS_PUBLIC_URL=https://terrascale.tech
export TS_MASTER_KEY_FILE=/run/secrets/ts_master_key
export TS_PEERS="us-east=https://us-east.terrascale.tech,ap-south=https://ap-south.terrascale.tech"
./terrascale
```

Peers whose region matches the local `TS_REGION` are ignored, and trailing slashes are trimmed.

## Docker

The repository `Dockerfile` builds the same self-contained single-file binary into a chiseled image with `TS_PORT=8080` and `TS_DATA_DIR=/data`.

```sh
docker build -t terrascale .
docker run -d --name terrascale \
  -p 8080:8080 \
  -e TS_PUBLIC_URL=http://localhost:8080 \
  -v terrascale-data:/data \
  terrascale
```

## Request tracing

Every response carries an `X-Request-ID` header (a 26-character ULID). Include it when reporting issues. Errors always use the same envelope:

```json
{ "code": "validation_error", "message": "Limit must be between 1 and 1000." }
```
