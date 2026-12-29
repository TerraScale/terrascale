namespace TerraScale.Docs.Pages.ViewModels;

internal static class AppsSnippets
{
    public const string Manifest = """
        {
          "abi": 2,
          "name": "hello-app",
          "component": "dist/app.wasm",
          "wire": "json",
          "instances": "fresh"
        }
        """;

    public const string FullManifest = """
        {
          "abi": 2,
          "name": "shop",
          "component": "dist/app.wasm",
          "wire": "json",
          "instances": "reuse",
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

    public const string QuickCli = """
        ts app dev ./hello-app
        ts app deploy ./hello-app --create-only
        ts app status hello-app
        """;

    public const string FirstGo = """
        package main

        import ts "github.com/TerraScale/terrascale/sdk/guest-go"

        func buildRouter() *ts.Router {
            r := ts.NewRouter()
            r.Get("/", func(req *ts.Request) *ts.Response {
                return ts.HTML(200, "<h1>Hello from Go</h1>")
            })
            r.Get("/api/hello/{name}", func(req *ts.Request) *ts.Response {
                return ts.JSON(200, map[string]any{
                    "message": "Hello, " + req.PathValue("name"),
                    "user":    req.User,
                })
            })
            return r
        }

        var router = buildRouter()

        //go:wasmexport handle
        func handle() int32 {
            return ts.HandleRequest(router)
        }

        func main() {}
        """;

    public const string FirstTypeScript = """
        import { createApp } from "@terrascale/guest";

        const app = createApp();

        app.get("/", (c) => c.html("<h1>Hello from TypeScript</h1>"));

        app.get("/api/hello/:name", (c) =>
          c.json({
            message: `Hello, ${c.req.param("name") ?? "world"}`,
            user: c.req.user,
          }),
        );

        export function handle(): Promise<number> {
          return app.handle();
        }
        """;

    public const string FirstRust = """
        use serde_json::json;
        use terrascale_app::error::Result;
        use terrascale_app::router::Router;
        use terrascale_app::types::{Request, Response};
        use terrascale_app::export_handle;

        fn router() -> Router {
            Router::new()
                .get("/", |_req| Response::html(200, "<h1>Hello from Rust</h1>"))
                .get("/api/hello/:name", |req| {
                    let name = req.param("name").unwrap_or("world");
                    Response::json(200, &json!({
                        "message": format!("Hello, {name}"),
                        "user": req.user,
                    }))
                })
        }

        fn handle_request(req: Request) -> Result<Response> {
            router().dispatch(req)
        }

        export_handle!(handle_request);
        """;
}
