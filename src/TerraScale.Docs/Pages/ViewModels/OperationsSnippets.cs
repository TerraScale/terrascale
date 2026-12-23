namespace TerraScale.Docs.Pages.ViewModels;

internal static class OperationsSnippets
{
    public const string S03 = """
        curl -s -X POST $TS_URL/projects/$TS_PROJECT/databases/main/backups \
          -H "Authorization: Bearer $TS_KEY" \
          -H 'Content-Type: application/json' \
          -d '{"label":"before-migration"}'
        """;

    public const string S05 = """
        curl -s "$TS_URL/projects/$TS_PROJECT/analytics?range=24h&database=main" \
          -H "Authorization: Bearer $TS_KEY"
        """;

    public const string S06 = """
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
            { "endpointGroup": "queries", "requests": 9120, "errors": 3, "p95Ms": 12.4, "avgMs": 5.2, "latencySamples": 9120, "bytesOut": 40894464 }
          ],
          "routes": [
            { "kind": "route", "name": "Query documents", "method": "POST", "route": "/projects/{projectId}/databases/{database}/collections/{collection}/query", "area": "Documents", "endpointGroup": "queries", "requests": 9120, "errors": 3, "p95Ms": 12.4, "avgMs": 5.2, "latencySamples": 9120, "bytesOut": 40894464 },
            { "kind": "route", "name": "Create API key", "method": "POST", "route": "/projects/{projectId}/keys", "area": "Projects", "endpointGroup": "keys", "requests": 4, "errors": 0, "p95Ms": 0, "avgMs": 9.1, "latencySamples": 4, "bytesOut": 1840 }
          ],
          "storage": { "hotDbBytes": 1105920, "coldDbBytes": 211804, "blobBytes": 48213, "totalBytes": 1365937 }
        }
        """;

    public const string S07 = """
        curl -s "$TS_URL/projects/$TS_PROJECT/apps/brew/logs?limit=2" \
          -H "Authorization: Bearer $TS_KEY"
        """;

    public const string S08 = """
        {
          "items": [
            { "at": "2026-12-03T09:14:02.511+00:00", "durationMs": 38, "method": "POST", "trigger": "invoke", "status": 502, "version": "9f2c...e41a", "error": "app_failed" },
            { "at": "2026-12-03T09:13:57.090+00:00", "durationMs": 12, "method": "GET", "trigger": "web", "status": 200, "version": "9f2c...e41a", "error": null }
          ],
          "retained": 37
        }
        """;
}
