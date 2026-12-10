namespace TerraScale.Docs.Pages.ViewModels;

internal static class OperationsSnippets
{
    public const string S01 = """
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
        """;

    public const string S02 = """
        { "databaseKey": "p_01JFPROJ..._main", "databaseName": "main", "tier": "hot", "hydrated": true, "rawBytes": 1105920 }
        """;

    public const string S03 = """
        curl -s -X POST $TS_URL/projects/$TS_PROJECT/databases/main/backups \
          -H "Authorization: Bearer $TS_KEY" \
          -H 'Content-Type: application/json' \
          -d '{"label":"before-migration"}'
        """;

    public const string S04 = """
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
          "createdByNode": "gru-1",
          "label": "before-migration",
          "createdAt": "2026-12-03T10:20:00+00:00"
        }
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
            { "endpointGroup": "queries", "requests": 9120, "errors": 3, "p95Ms": 12.4, "bytesOut": 40894464 }
          ],
          "storage": { "hotDbBytes": 1105920, "coldDbBytes": 211804, "blobBytes": 48213, "totalBytes": 1365937 }
        }
        """;
}
