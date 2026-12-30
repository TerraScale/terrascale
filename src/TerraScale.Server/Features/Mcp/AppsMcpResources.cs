using System.Collections.Frozen;
using System.Text.Json;

namespace TerraScale.Server.Features.Mcp;

internal static class AppsMcpResources
{
    public const string AbiUri = "terrascale://apps/abi-v2";
    public const string ManifestStarterUri = "terrascale://apps/starter/manifest";
    public const string GoStarterUri = "terrascale://apps/starter/go";
    public const string TypeScriptStarterUri = "terrascale://apps/starter/ts";
    public const string RustStarterUri = "terrascale://apps/starter/rust";

    private sealed record ResourceEntry(string Uri, string Name, string Description, string MimeType, string Text);

    private static readonly ResourceEntry[] Entries =
    [
        new(
            AbiUri,
            "TerraScale App ABI v2",
            "Host contract, frame format, host calls, directives, manifest schema, and runtime limits for hosted WebAssembly apps.",
            "text/plain",
            AbiContractText),
        new(
            ManifestStarterUri,
            "Starter terrascale.app.json",
            "Minimal valid ABI v2 app manifest with limits, database binding, route, assets, and outbound allowlist.",
            "application/json",
            ManifestStarter),
        new(
            GoStarterUri,
            "Starter app (Go)",
            "Minimal Go ABI v2 starter using github.com/TerraScale/terrascale/sdk/guest-go.",
            "text/plain",
            GoStarter),
        new(
            TypeScriptStarterUri,
            "Starter app (TypeScript)",
            "Minimal TypeScript ABI v2 starter using @terrascale/guest.",
            "text/plain",
            TypeScriptStarter),
        new(
            RustStarterUri,
            "Starter app (Rust)",
            "Minimal Rust ABI v2 starter using the terrascale-app crate.",
            "text/plain",
            RustStarter),
    ];

    public static readonly McpPayload List = McpPayload.Create(new
    {
        resources = Entries.Select(e => new { uri = e.Uri, name = e.Name, description = e.Description, mimeType = e.MimeType }),
    });

    private static readonly FrozenDictionary<string, McpPayload> ByUri = Entries.ToFrozenDictionary(
        e => e.Uri,
        e => McpPayload.Create(new
        {
            contents = new[] { new { uri = e.Uri, mimeType = e.MimeType, text = e.Text } },
        }),
        StringComparer.Ordinal);

    public static McpResult Read(JsonElement args)
    {
        var uri = args.Text("uri");
        if (string.IsNullOrEmpty(uri))
        {
            return new McpInvalid("Supply a resource uri from resources/list.");
        }

        return ByUri.TryGetValue(uri, out var payload)
            ? payload
            : new McpError(-32002, "Resource not found.", 200);
    }

    private const string AbiContractText = """
        TERRASCALE APP ABI v2 CONTRACT
        Guest SDKs: Go, TypeScript, Rust.
        Preview SDKs: Python, Swift, C, C++, Zig, Kotlin, Dart.

        1. MODULE
        - Core WebAssembly module only (header 00 61 73 6d 01 00 00 00). Components are refused.
        - Wasmtime requires exported 32-bit memory "memory". Only terrascale and wasi_snapshot_preview1 imports are allowed.
        - TerraScale WASI has no files, arguments, environment or network. stdout and stderr lines go to the app log (info and error).
        - _initialize or __wasm_call_ctors runs once per instance. _start is refused.
        - Export `handle` is required. Optional exports match ^[a-z][a-z0-9_]{0,63}$.
        - Handlers take no arguments and return i32. All terrascale arguments and results are i32.
        - input_len() returns the frame length. input_read(ptr) copies it. output_write(ptr,len) copies the answer. Return 0.
        - On failure, call error_write(ptr,len) with UTF-8 text (up to 4 KiB) and return nonzero.

        2. FRAME (input and output for every export and host call)
        - byte 0: format (1 = JSON, 2 = MessagePack)
        - bytes 1..3: zero
        - bytes 4..7: unsigned 32-bit little-endian length of meta
        - meta: map (at most 1 MiB), camelCase keys, unknown keys ignored
        - body: raw bytes (may be empty, never base64)
        - Host sends exports in manifest `wire` format ("json" default or "msgpack").
        - Host calls reply in the format of the request.

        3. HOST CALLS (module "terrascale", ts_*(i32 ptr, i32 len) -> i32 response length)
        Call response_read(ptr) once to copy the answer before another service call replaces it.
        Request meta always includes `op`.
        Reply meta: {"ok":true,"result":...} or {"ok":false,"error":{"code","message","retryable"}}.
        Error codes: invalid_request, not_found, conflict, precondition_failed, forbidden,
          limit_exceeded, quota_exceeded, unavailable, wrong_region, timeout, blocked_address,
          upstream_failed, internal.
        Limits per invocation: 1000 host calls, 8 MiB meta+body per call (ts_files 32 MiB), 64 MiB total.
        Never send project ID, engine key, bucket ID, or storage key.

        - ts_db (database = binding name, default "main"; collection):
          get, getMany (<=500), query, insert, update, upsert, delete,
          bulkInsert, bulkUpdate, bulkDelete, transaction, aggregate, search, vectorSearch,
          tenant {externalId?} -> {tenantId, externalId, database:"tenant"}
        - ts_files (bucket = binding name):
          put, get, head, list, delete
        - ts_queues:
          send, receive, ack, retry, deadLetter, extend
        - ts_jobs:
          schedule, cancel, get
        - ts_auth:
          session, feature
        - ts_secrets:
          get {name} -> {value} (text secrets only; pkcs12 and pem return forbidden)
        - ts_http_fetch:
          fetch {url, method?, headers?, timeoutMs?, clientCertificate?, secretHeaders?}
          HTTPS only, host must match manifest fetch.allow, private addresses refused,
          redirects returned (not followed), response cap 16 MiB.
        - ts_crypto:
          signXml (pkcs12), sign, verify, certificate, hash, hmac, random
        - ts_realtime:
          publish {room, event, data?} -> {delivered:"accepted"}
        - ts_log:
          write {level:"debug|info|warn|error", message, fields?} (200 lines per invocation)

        - ts_app_call: call, registry
        - ts_telemetry: captureError, event

        4. handle
        Request meta:
          {id, method, path, query, headers, cookies, host, scheme, mount, ip, app, version,
           tenant, user, uploads, fields, time, instance:{id,calls,startedAt,key?}}
        Body cap: 8 MiB. App session cookie is stripped from headers and cookies.
        Response meta:
          {status, headers, cookies, directive?}
        Body cap: 32 MiB. Hop-by-hop, content-length, set-cookie, and x-ts-* headers are stripped.

        5. DIRECTIVES (status 200 only; one per response)
        - live: {kind:"live", watch?, room?, render, state?, share?, signals?, html?, selector?}
        - proxy: {kind:"proxy", url, method?, headers?, secretHeaders?, transform?, idleTimeoutMs?}
        - socket: {kind:"socket", room?, state?, subprotocol?} (on_ws_connect only; 64 KiB messages)

        6. BACKGROUND EXPORTS
        - on_cron: {name, scheduledAt, attempt}
        - on_queue_message: {queue, id, attempt, payload}
        Delivery is at least once; keep handlers idempotent.

        7. UPLOADS
        Paths in manifest `uploads` stream multipart/form-data to the bound bucket before `handle` runs.
        access: "user" (default) | "public" | "authorize" (calls export before_upload).

        8. MANIFEST (terrascale.app.json)
        abi: 2, name, component, wire ("json"|"msgpack"), instances ("fresh"|"long-lived"),
        limits {memoryMb, timeoutMs, concurrency}, databases, buckets, routes, assets,
        uploads, fetch {allow}, sockets {origins}, crons, queues.

        Long-lived memory is a cache on one server. Save important data in the database.
        Default fresh gives each call a new instance. Long-lived instances handle one call at a time.
        Object form: {mode:"long-lived", key:"none"|"tenant"|"user"|"room", max, warm, idleSeconds, maxAgeSeconds}.
        Required tenancy always partitions by tenant. Missing user or room for the chosen key means a fresh call.
        Optional on_start initializes the cache. on_stop has at most 2 seconds and is skipped after faults.

        9. SECRETS
        Never upload or pass secret values through MCP. Use: ts app secrets set <app> <NAME>
        """;

    private const string ManifestStarter = """
        {
          "abi": 2,
          "name": "my-app",
          "component": "dist/app.wasm",
          "wire": "json",
          "instances": "fresh",
          "limits": {
            "memoryMb": 128,
            "timeoutMs": 30000,
            "concurrency": 16
          },
          "databases": {
            "main": { "name": "app", "access": "write" }
          },
          "buckets": {},
          "routes": [],
          "assets": { "directory": "public", "path": "/assets" },
          "fetch": { "allow": [] },
          "sockets": { "origins": [] },
          "crons": [],
          "queues": []
        }
        """;

    private const string GoStarter = """
        package main

        import (
            "encoding/json"

            ts "github.com/TerraScale/terrascale/sdk/guest-go"
        )

        type requestMeta struct {
            Method string `json:"method"`
            Path   string `json:"path"`
        }

        type responseMeta struct {
            Status  int         `json:"status"`
            Headers [][2]string `json:"headers"`
        }

        func handleFrame(raw []byte) ([]byte, error) {
            frame, err := ts.ReadFrame(raw)
            if err != nil {
                return nil, err
            }
            var req requestMeta
            if err := json.Unmarshal(frame.Meta, &req); err != nil {
                return nil, err
            }
            meta, err := json.Marshal(responseMeta{
                Status:  200,
                Headers: [][2]string{{"content-type", "application/json"}},
            })
            if err != nil {
                return nil, err
            }
            body, err := json.Marshal(map[string]string{
                "app":    "my-app",
                "method": req.Method,
                "path":   req.Path,
            })
            if err != nil {
                return nil, err
            }
            return ts.WriteFrame(frame.Format, meta, body)
        }

        func main() {}
        """;

    private const string TypeScriptStarter = """
        import type { RequestMeta } from "@terrascale/guest";

        export interface AppResponse {
          status: number;
          headers: Array<[string, string]>;
          body: string;
        }

        export function handleRequest(req: RequestMeta): AppResponse {
          if (req.path === "/health") {
            return {
              status: 200,
              headers: [["content-type", "application/json"]],
              body: JSON.stringify({ ok: true }),
            };
          }
          return {
            status: 200,
            headers: [["content-type", "application/json"]],
            body: JSON.stringify({ app: req.app, method: req.method, path: req.path }),
          };
        }
        """;

    private const string RustStarter = """
        use terrascale_app::{export_handle, Request, Response, Result};

        fn handle(req: Request) -> Result<Response> {
            if req.path == "/health" {
                return Response::json(200, &serde_json::json!({ "ok": true }));
            }
            Response::json(
                200,
                &serde_json::json!({
                    "app": req.app,
                    "method": req.method,
                    "path": req.path,
                }),
            )
        }

        export_handle!(handle);
        """;
}
