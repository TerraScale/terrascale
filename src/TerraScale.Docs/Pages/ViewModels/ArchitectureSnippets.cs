namespace TerraScale.Docs.Pages.ViewModels;

internal static class ArchitectureSnippets
{
    public const string S01 = """
                    https://terrascale.tech  (single domain via /paths)
                    https://{gru,fra,sjc}.terrascale.tech  (regional endpoints)
                    https://files.terrascale.tech  (direct multi-GB files)
                                            │
                  ┌─────────────────────────▼─────────────────────────┐
                  │                    terrascale                      │
                  │                                                    │
                  │  Console & docs /  /docs  /login  /register  /app  │  .razor SSR + Datastar SSE
                  │  Static assets  wwwroot via MapStaticAssets()      │
                  │  Auth + OIDC    /auth  /oauth  /.well-known        │
                  │  Projects       /projects  (keys, OAuth clients)   │
                  │  Databases      /projects/{id}/databases           │  TerraScale.Engine + region proxy
                  │  Read CDN       GET documents, count, search       │  v0. read token + Cache-Tag purge
                  │  Realtime       .../events  .../live               │  SSE
                  │  Files          /projects/{id}/buckets             │  direct via files.terrascale.tech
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
        """;

    public const string S02 = """
        PRAGMA journal_mode = WAL;
        PRAGMA synchronous = NORMAL;
        PRAGMA foreign_keys = ON;
        PRAGMA busy_timeout = 5000;
        PRAGMA temp_store = MEMORY;
        PRAGMA cache_size = -8000;
        PRAGMA wal_autocheckpoint = 1000;
        """;

    public const string S03 = """
        {
          "service": "terrascale",
          "region": "gru",
          "node": "gru-1",
          "publicUrl": "https://terrascale.tech",
          "regions": [
            { "region": "gru", "name": "gru-1", "url": "https://gru.terrascale.tech", "status": "healthy" },
            { "region": "fra", "name": "fra-1", "url": "https://fra.terrascale.tech", "status": "healthy" },
            { "region": "sjc", "name": "sjc-1", "url": "https://sjc.terrascale.tech", "status": "healthy" }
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
        """;

    public const string S04 = """
        { "code": "validation_error", "message": "Limit must be between 1 and 1000.", "requestId": "0HN8..." }
        """;

    public const string S05 = """
        export TS_ALLOWED_ORIGINS=https://app.example.com,http://localhost:5173
        """;

    public const string S06 = """
        export TS_PORT=8080
        export TS_INTERNAL_PORT=8081
        export TS_INTERNAL_BIND=10.0.0.12
        """;

    public const string S07 = """
        {
          "peers": [
            { "node": "fra-1", "region": "fra", "url": "https://fra.terrascale.tech" },
            { "nodeId": "sjc-1", "host": "10.0.2.15", "internalHttpPort": 8081 }
          ]
        }
        """;

    public const string S08 = """
        export TS_DATA_DIR=/var/lib/terrascale
        export TS_PORT=8080
        export TS_PUBLIC_URL=https://db.example.com
        export TS_MASTER_KEY_FILE=/run/secrets/ts_master_key
        ./terrascale
        """;

    public const string S09 = """
        export TS_REGION=gru
        export TS_NODE=gru-1
        export TS_PUBLIC_URL=https://terrascale.tech
        export TS_MASTER_KEY_FILE=/run/secrets/ts_master_key
        export TS_PEER_SECRET_FILE=/run/secrets/ts_peer_secret
        export TS_PEERS="fra-1=https://fra.terrascale.tech,sjc-1=https://sjc.terrascale.tech"
        export TS_S3_ENDPOINT=https://s3.example.com
        export TS_S3_BUCKET=terrascale-gru
        export TS_S3_ACCESS_KEY=...
        export TS_S3_SECRET_KEY=...
        ./terrascale
        """;

    public const string S12 = """
        curl -s -X POST https://terrascale.tech/projects/$TS_PROJECT/databases \
          -H "Authorization: Bearer $TS_KEY" \
          -H 'Content-Type: application/json' \
          -d '{"name":"brazil_only","regions":["gru"]}'
        """;

    public const string S13 = """
        Cache-Control: public, max-age=0, must-revalidate
        Cloudflare-CDN-Cache-Control: max-age=60, stale-while-revalidate=300
        ETag: W/"9f86d081884c7d659a2feaa0c55ad015"
        Cache-Tag: db:{projectId}:{database},col:{projectId}:{database}:{collection},doc:{projectId}:{database}:{collection}:{id}
        """;

    public const string S10 = """
        dotnet publish src/TerraScale.Server/TerraScale.Server.csproj -c Release -r linux-x64 --self-contained false -o ./out
        TS_LOCAL_DEV=true ./out/terrascale
        """;

    public const string S11 = """
        docker build -t terrascale .
        docker run -d --name terrascale \
          -p 8080:8080 \
          -e TS_PUBLIC_URL=http://localhost:8080 \
          -e TS_LOCAL_DEV=true \
          -v terrascale-data:/data \
          terrascale
        """;
}
