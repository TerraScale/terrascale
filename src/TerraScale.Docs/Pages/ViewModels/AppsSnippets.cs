namespace TerraScale.Docs.Pages.ViewModels;

internal static class AppsSnippets
{
    public const string FullManifest = """
        {
          "abi": 2,
          "name": "shop",
          "component": "dist/app.wasm",
          "wire": "json",
          "instances": "long-lived",
          "limits": { "memoryMb": 128, "timeoutMs": 30000, "concurrency": 16 },
          "databases": {
            "main": { "name": "shop", "access": "write" },
            "tenant": { "tenant": true, "access": "write" }
          },
          "buckets": {
            "files": { "name": "uploads", "access": "write" }
          },
          "routes": [
            { "host": "*.example.app", "path": "/retail", "tenant": "subdomain", "reserved": ["www", "api"] }
          ],
          "assets": { "directory": "public", "path": "/assets" },
          "uploads": [
            { "path": "/upload", "bucket": "files", "prefix": "in/", "maxBytes": 104857600, "access": "user" }
          ],
          "fetch": { "allow": ["api.example.com", "*.sefaz.gov.br"] },
          "sockets": { "origins": [] },
          "crons": [
            { "name": "nightly", "schedule": "0 3 * * *", "timezone": "America/Sao_Paulo", "export": "on_cron" }
          ],
          "queues": [
            { "name": "orders", "database": "main", "export": "on_queue_message", "maxAttempts": 5, "concurrency": 2 }
          ]
        }
        """;
}
