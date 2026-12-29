namespace TerraScale.Docs.Pages.ViewModels;

internal static class AppsVerticalsSnippets
{
    public const string Manifest = """
        {
          "abi": 2,
          "name": "retail",
          "component": "dist/app.wasm",
          "wire": "json",
          "instances": "long-lived",
          "tenancy": { "required": true, "feature": "retail" },
          "databases": {
            "main": { "name": "erp_shared", "access": "write", "scope": "tenant", "tenantField": "tenant_id" },
            "catalog": { "name": "shared_catalog", "access": "read", "scope": "shared" }
          },
          "buckets": {
            "uploads": { "name": "erp_files", "access": "write", "scope": "tenant" },
            "templates": { "name": "shared_templates", "access": "read", "scope": "shared" }
          },
          "routes": [
            { "host": "*.suite.example", "path": "/retail", "tenant": "subdomain", "reserved": ["www", "api", "admin"] }
          ],
          "exposes": ["create_order", "get_stock"],
          "sharedAssets": [
            { "bundle": "theme", "path": "/assets" }
          ]
        }
        """;

    public const string PerTenantDbManifest = """
        {
          "databases": {
            "main": { "tenant": true, "access": "write", "scope": "tenant" },
            "catalog": { "name": "shared_catalog", "access": "read", "scope": "shared" }
          }
        }
        """;

    public const string RoutesJson = """
        [
          { "host": "*.suite.example", "path": "/", "projectId": "01J8H71RSDFQBR6N2TSVVJGM95", "app": "shell" },
          { "host": "*.suite.example", "path": "/retail", "projectId": "01J8H71RSDFQBR6N2TSVVJGM95", "app": "retail" },
          { "host": "*.suite.example", "path": "/fiscal", "projectId": "01J8H71RSDFQBR6N2TSVVJGM95", "app": "fiscal" }
        ]
        """;

    public const string FeatureCheckGo = """
        flag, err := ts.Auth.Feature("retail")
        if err != nil {
            return ts.ErrorResponse(err)
        }
        if !flag.Enabled {
            return ts.Text(404, "Not enabled for this tenant")
        }
        """;

    public const string FeatureCheckTypeScript = """
        const flag = c.env.auth.feature("retail");
        if (!flag.ok) return c.json({ error: flag.error.code }, 503);
        if (!flag.data.enabled) return c.text("Not enabled for this tenant", 404);
        """;

    public const string FeatureCheckRust = """
        let flag = auth().feature("retail")?;
        if !flag.enabled {
            return Ok(Response::text(404, "Not enabled for this tenant"));
        }
        """;

    public const string RolloutPolicyJson = """
        {
          "percentage": 10,
          "expectedVersion": "<current-64-char-sha256>",
          "autoRollback": {
            "enabled": true,
            "windowSeconds": 120,
            "minRequests": 50,
            "maxErrorRateDelta": 0.05,
            "monitorMinutes": 30
          }
        }
        """;

    public const string CacheHeaders = """
        Cache-Control: public, s-maxage=60, stale-while-revalidate=300
        Vary: Accept-Encoding, Accept-Language
        X-TS-Cache-Tags: catalog,tenant:acme
        """;
}
