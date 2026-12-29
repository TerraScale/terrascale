namespace TerraScale.Docs.Pages.ViewModels;

internal static class AppsAbiSnippets
{
    public const string HostCallRequest = """
        {
          "op": "get",
          "database": "main",
          "collection": "orders",
          "id": "ord_123"
        }
        """;

    public const string HostCallAnswer = """
        {
          "ok": true,
          "result": {
            "id": "ord_123",
            "createdAt": "2026-12-29T12:00:00Z",
            "updatedAt": "2026-12-29T12:00:00Z",
            "data": { "total": 2500 }
          }
        }
        """;

    public const string HostCallError = """
        {
          "ok": false,
          "error": {
            "code": "not_found",
            "message": "Document not found.",
            "retryable": false
          }
        }
        """;

    public const string HandleRequest = """
        {
          "id": "01J8H71RSDFQBR6N2TSVVJGM95",
          "method": "POST",
          "path": "/orders",
          "query": "draft=1",
          "headers": [["content-type", "application/json"]],
          "cookies": { "lang": "en" },
          "host": "shop.example.app",
          "scheme": "https",
          "mount": "/retail",
          "ip": "203.0.113.10",
          "app": "shop",
          "version": "9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08",
          "tenant": { "id": "t_1", "externalId": "acme", "slug": "acme" },
          "user": { "id": "u_42", "email": "alice@example.com" },
          "uploads": [],
          "fields": {},
          "sharedAssets": { "theme": "/assets/v/ab12cd34ef567890" },
          "time": "2026-12-29T12:00:00Z"
        }
        """;

    public const string HandleResponse = """
        {
          "status": 200,
          "headers": [["content-type", "application/json"]],
          "cookies": [
            {
              "name": "lang",
              "value": "en",
              "path": "/",
              "httpOnly": true,
              "secure": true,
              "sameSite": "Lax"
            }
          ]
        }
        """;

    public const string DirectiveLive = """
        {
          "status": 200,
          "directive": {
            "kind": "live",
            "watch": [{ "database": "main", "collection": "orders" }],
            "room": "orders",
            "render": "render_orders",
            "state": { "filter": "open" },
            "signals": { "count": 3 },
            "html": "<ul id=\"orders\"></ul>",
            "selector": "#orders"
          }
        }
        """;

    public const string DirectiveLiveRender = """
        {
          "events": [
            { "type": "elements", "html": "<ul id=\"orders\"><li>ord_1</li></ul>", "selector": "#orders" },
            { "type": "signals", "signals": { "count": 1 } }
          ],
          "state": { "filter": "open" }
        }
        """;

    public const string DirectiveProxy = """
        {
          "status": 200,
          "directive": {
            "kind": "proxy",
            "url": "https://api.example.com/events",
            "method": "POST",
            "headers": [["accept", "text/event-stream"]],
            "secretHeaders": [["authorization", "Bearer {{API_KEY}}"]],
            "transform": "transform_event",
            "idleTimeoutMs": 30000
          }
        }
        """;

    public const string DirectiveSocket = """
        {
          "status": 200,
          "directive": {
            "kind": "socket",
            "room": ["chat:general"],
            "state": { "nick": "alice" },
            "subprotocol": "chat.v1"
          }
        }
        """;

    public const string DirectiveSocketOutput = """
        {
          "actions": [
            { "type": "broadcast", "room": "chat:general", "exceptSelf": true, "data": "joined" },
            { "type": "send", "dataIndex": 0 }
          ],
          "state": { "nick": "alice" }
        }
        """;

    public const string BackgroundInput = """
        { "name": "nightly", "scheduledAt": "2026-12-29T03:00:00-03:00", "attempt": 1 }
        { "queue": "orders", "id": "q_1", "attempt": 1, "payload": { "orderId": "ord_123" } }
        """;

    public const string AppCallRequest = """
        {
          "op": "call",
          "app": "inventory",
          "export": "reserve_stock",
          "payload": { "sku": "A-1", "qty": 2 }
        }
        """;

    public const string AppCallAnswer = """
        {
          "ok": true,
          "result": {
            "result": { "reserved": true }
          }
        }
        """;

    public const string AppRegistryAnswer = """
        {
          "ok": true,
          "result": {
            "apps": [
              {
                "app": "inventory",
                "mount": "/inventory",
                "version": "9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08",
                "menu": [],
                "permissions": [],
                "tools": []
              }
            ]
          }
        }
        """;

    public const string DescribeManifest = """
        {
          "menu": [
            {
              "id": "orders",
              "path": "/orders",
              "icon": "package",
              "order": 10,
              "label": { "pt-BR": "Pedidos", "en": "Orders" },
              "permission": "orders:read"
            }
          ],
          "permissions": [
            { "id": "orders:read", "label": "Read orders" }
          ],
          "tools": [
            {
              "name": "get_order",
              "export": "tool_get_order",
              "description": { "pt-BR": "Busca um pedido", "en": "Fetch an order" },
              "input": { "type": "object", "properties": { "id": { "type": "string" } }, "required": ["id"] },
              "permission": "orders:read"
            }
          ]
        }
        """;

    public const string Manifest = """
        {
          "abi": 2,
          "name": "shop",
          "component": "dist/app.wasm",
          "wire": "json",
          "instances": "fresh",
          "tenancy": { "required": true, "feature": "retail" },
          "limits": { "memoryMb": 128, "timeoutMs": 30000, "concurrency": 16 },
          "databases": {
            "main": { "name": "shop", "access": "write", "scope": "tenant", "tenantField": "tenant_id" },
            "tenant": { "tenant": true, "access": "write", "scope": "tenant" },
            "catalog": { "name": "global_catalog", "access": "read", "scope": "shared" }
          },
          "buckets": {
            "files": { "name": "uploads", "access": "write", "scope": "tenant" }
          },
          "routes": [{ "host": "*.example.app", "path": "/retail", "tenant": "subdomain", "reserved": ["www"] }],
          "assets": { "directory": "public", "path": "/assets" },
          "sharedAssets": [{ "bundle": "theme", "path": "/assets" }],
          "uploads": [{ "path": "/upload", "bucket": "files", "prefix": "in/", "maxBytes": 104857600, "access": "user" }],
          "fetch": { "allow": ["api.example.com", "*.sefaz.gov.br"] },
          "sockets": { "origins": [] },
          "exposes": ["tool_get_order"],
          "crons": [{ "name": "nightly", "schedule": "0 3 * * *", "timezone": "America/Sao_Paulo", "export": "on_cron" }],
          "queues": [{ "name": "orders", "database": "main", "export": "on_queue_message", "maxAttempts": 5, "concurrency": 2 }]
        }
        """;

    public const string WatGuest = """
        (module
          (import "terrascale" "ts_db" (func $ts_db (param i32 i32) (result i32)))
          (import "terrascale" "response_read" (func $response_read (param i32)))
          (import "terrascale" "output_write" (func $output_write (param i32 i32)))
          (memory (export "memory") 1)
          (data (i32.const 0) "\01\00\00\00\2d\00\00\00{\"op\":\"get\",\"collection\":\"items\",\"id\":\"home\"}")
          (data (i32.const 64) "\01\00\00\00\37\00\00\00{\"status\":200,\"headers\":[[\"content-type\",\"text/html\"]]}<h1>ok</h1>")
          (func (export "handle") (result i32)
            (local $len i32)
            (local.set $len (call $ts_db (i32.const 0) (i32.const 53)))
            (if (i32.lt_u (i32.sub (local.get $len) (i32.const 1)) (i32.const 65280))
              (then (call $response_read (i32.const 256))))
            (call $output_write (i32.const 64) (i32.const 74))
            (i32.const 0)))
        """;

    public const string WatBuild = """
        wat2wasm guest.wat -o guest.wasm
        xxd -l 8 guest.wasm
        """;

    public const string WatOutput = """
        00000000: 0061 736d 0100 0000                      .asm....
        ts_db {"op":"get","collection":"items","id":"home"}
        {"status":200,"headers":[["content-type","text/html"]]}<h1>ok</h1>
        """;
}
