namespace TerraScale.Docs.Pages.ViewModels;

internal static class AppsGuestExamples
{
    public const string Go = """
        package main

        import (
            "strconv"
            ts "github.com/TerraScale/terrascale/sdk/guest-go"
        )

        func main() {}

        //go:wasmexport handle
        func handle() int32 {
            r := ts.NewRouter()
            r.Get("/me", ts.RequireUser(func(req *ts.Request) *ts.Response {
                return ts.Text(200, req.User.ID)
            }))
            r.Post("/start", ts.RequireUser(func(req *ts.Request) *ts.Response {
                if _, err := ts.Queues.Send("inbox", req.User.ID, nil); err != nil {
                    return ts.ErrorResponse(err)
                }
                if _, err := ts.Jobs.ScheduleAfter("on_job", "tick", 60, ""); err != nil {
                    return ts.ErrorResponse(err)
                }
                return ts.Text(202, "scheduled")
            }))
            r.Get("/file", func(*ts.Request) *ts.Response {
                _, body, err := ts.Files("files").Get("hello.txt")
                if err != nil { return ts.ErrorResponse(err) }
                return ts.Text(200, string(body))
            })
            r.Get("/status", func(*ts.Request) *ts.Response {
                reply, err := ts.Fetch.Do(ts.FetchRequest{
                    URL: "https://api.example.com/status",
                    SecretHeaders: []ts.Header{{"Authorization", "Bearer {{TOKEN}}"}},
                })
                if err != nil { return ts.ErrorResponse(err) }
                return ts.Text(200, strconv.Itoa(reply.Status))
            })
            return ts.HandleRequest(r)
        }

        func record(kind string) error {
            notes := ts.CollectionOf[map[string]string]("notes")
            _, err := notes.Insert(map[string]string{"kind": kind})
            return err
        }

        //go:wasmexport on_queue_message
        func consume() int32 {
            return ts.HandleQueue(func(*ts.QueueEvent[string]) error { return record("queue") })
        }

        //go:wasmexport on_job
        func job() int32 {
            return ts.HandleJob(func(*ts.JobEvent[string]) error { return record("job") })
        }

        //go:wasmexport on_cron
        func cron() int32 {
            return ts.HandleCron(func(e *ts.CronEvent) error { return record(e.Name) })
        }

        //go:wasmexport on_ws_connect
        func connect() int32 {
            return ts.HandleSocketConnect(func(*ts.Request) *ts.Response {
                return ts.Socket().Room("notes").Response()
            })
        }
        """;

    public const string TypeScript = """
        import { createApp, ok, requireUser, type GuestEnv } from "@terrascale/guest";

        const app = createApp();
        app.get("/me", requireUser(c => c.text(c.req.user!.id)));
        app.post("/start", requireUser(c => {
          const sent = c.env.queues.queue<string>("inbox").send(c.req.user!.id);
          if (!sent.ok) return c.text(sent.error.code, 502);
          const job = c.env.jobs.schedule("on_job", "tick", { delaySeconds: 60 });
          return job.ok ? c.text("scheduled", 202) : c.text(job.error.code, 502);
        }));

        function record(env: GuestEnv, kind: string) {
          const saved = env.db.collection<{ kind: string }>("notes").insert({ kind });
          return saved.ok ? ok(undefined) : saved;
        }

        app.queue((_, env) => record(env, "queue"));
        app.job("on_job", (_, env) => record(env, "job"));
        app.cron((event, env) => record(env, event.name));
        app.get("/file", c => {
          const file = c.env.files.bucket("files").get("hello.txt");
          return file.ok ? c.bytes(file.data.body) : c.text(file.error.code, 502);
        });
        app.get("/status", c => {
          const reply = c.env.http.fetch("https://api.example.com/status", {
            secretHeaders: { Authorization: "Bearer {{TOKEN}}" }
          });
          return reply.ok ? c.text(String(reply.data.status)) : c.text(reply.error.code, 502);
        });
        app.socket({ connect: c => c.socket({ room: ["notes"] }) });

        export function handle() { return app.handle(); }
        export function on_queue_message() { return app.onQueueMessage(); }
        export function on_job() { return app.runJob("on_job"); }
        export function on_cron() { return app.onCron(); }
        export function on_ws_connect() { return app.onWsConnect(); }
        """;

    public const string Rust = """
        use serde_json::{json, Value};
        use terrascale_app::*;
        use terrascale_app::clients::{FetchRequest, JobSchedule};

        fn handle_request(request: Request) -> Result<Response> {
            Router::new()
                .get("/me", require_user(|r: Request| {
                    Ok(Response::text(200, r.user.map(|u| u.id).unwrap_or_default()))
                }))
                .post("/start", require_user(|r: Request| {
                    queues("inbox").send(&r.user.map(|u| u.id))?;
                    jobs().schedule("on_job", &"tick", JobSchedule::DelaySeconds(60.0), None, None)?;
                    Ok(Response::text(202, "scheduled"))
                }))
                .get("/file", |_| {
                    let (_, bytes) = files("files").get("hello.txt", None)?;
                    Ok(Response::text(200, String::from_utf8_lossy(&bytes).into_owned()))
                })
                .get("/status", |_| {
                    let req = FetchRequest::new("https://api.example.com/status")
                        .secret_header("Authorization", "Bearer {{TOKEN}}");
                    Ok(Response::text(200, http().fetch(&req)?.status.to_string()))
                })
                .dispatch(request)
        }

        fn record(kind: &str) -> Result<()> {
            db_main().collection::<Value>("notes").insert(&json!({"kind": kind}))?;
            Ok(())
        }

        fn consume(_: QueueEvent<String>) -> Result<()> { record("queue") }
        fn job(_: JobEvent<String>) -> Result<()> { record("job") }
        fn cron(e: CronEvent) -> Result<()> { record(&e.name) }
        fn connect(_: Request) -> Result<Response> { Socket::new().room("notes").into_response() }

        export_handle!(handle_request);
        export_queue!(consume);
        export_job!(job);
        export_cron!(cron);
        export_ws_connect!(connect);
        """;

    public const string Python = """
        from terrascale_guest import App, Response, db, files, http_fetch, jobs, queues, socket

        app = App()

        @app.get("/me")
        def me(request):
            return request.require_user()["id"]

        @app.post("/start")
        def start(request):
            queues.send(queue="inbox", payload=request.require_user()["id"])
            jobs.schedule(export="on_job", delay_seconds=60)
            return Response("scheduled", 202)

        @app.on("on_queue_message")
        def consume(request):
            db.insert(collection="notes", data={"kind": "queue"})

        @app.on("on_job")
        def job(request):
            db.insert(collection="notes", data={"kind": "job"})

        @app.on("on_cron")
        def cron(request):
            db.insert(collection="notes", data={"kind": request.meta["name"]})

        @app.get("/file")
        def download(request):
            return files.get(bucket="files", key="hello.txt")[1]

        @app.get("/status")
        def status(request):
            meta, _ = http_fetch.fetch(
                url="https://api.example.com/status",
                secret_headers=[["Authorization", "Bearer {{TOKEN}}"]])
            return str(meta["status"])

        @app.on("on_ws_connect")
        def connect(request):
            return socket("notes")
        """;

    public const string Swift = """
        import FoundationEssentials

        struct Note: Codable { let kind: String }

        func handle(_ request: Request) throws -> Response {
            var router = Router()
            router.route("GET", "/me") { r, _ in .text(try r.requireUser().id) }
            router.route("POST", "/start") { r, _ in
                try Queues.send("inbox", payload: r.requireUser().id)
                try Jobs.schedule(.init(export: "on_job", delaySeconds: 60))
                return .text("scheduled", status: 202)
            }
            router.route("GET", "/file") { _, _ in
                let file = try Files.get(.init(bucket: "files", key: "hello.txt"))
                return .text(String(decoding: file.body, as: UTF8.self))
            }
            router.route("GET", "/status") { _, _ in
                let reply = try HttpFetch.fetch(.init(url: "https://api.example.com/status",
                    secretHeaders: [["Authorization", "Bearer {{TOKEN}}"]]))
                return .text(String(reply.meta.status))
            }
            return try router(request)
        }

        func record(_ kind: String) throws -> Packet<OnJobOutput> {
            _ = try Documents<Note>("notes").insert(Note(kind: kind))
            return Packet(meta: .init())
        }

        func onQueueMessage(_ input: Packet<OnQueueMessageInput>) throws -> Packet<OnQueueMessageOutput> {
            try record("queue")
        }

        func onJob(_ input: Packet<OnJobInput>) throws -> Packet<OnJobOutput> {
            try record("job")
        }

        func onCron(_ input: Packet<OnCronInput>) throws -> Packet<OnCronOutput> {
            try record(input.meta.name)
        }

        func onWsConnect(_ request: Request) -> Response { .socket(rooms: ["notes"]) }
        """;

    public const string C = """
        #include "terrascale.h"

        static ts_response app(ts_request r) {
          if (ts_route(r, TS("GET"), TS("/me"), NULL, 0)) {
            TS_REQUIRE_USER(r);
            return ts_plain(200, ts_text(ts_user(r)));
          }
          if (ts_route(r, TS("POST"), TS("/start"), NULL, 0)) {
            TS_REQUIRE_USER(r);
            ts_queues_send_result q = ts_queues_send((ts_queues_send_args){
                .queue = TS("inbox"), .payload = ts_quote(ts_text(ts_user(r)))});
            if (!q.response.ok) return ts_plain(502, q.response.code);
            ts_jobs_schedule_result j = ts_jobs_schedule((ts_jobs_schedule_args){
                .export_ = TS("on_job"), .delay_seconds = TS("60")});
            if (!j.response.ok) return ts_plain(502, j.response.code);
            return ts_plain(202, TS("scheduled"));
          }
          if (ts_route(r, TS("GET"), TS("/file"), NULL, 0)) {
            ts_files_get_result f = ts_files_get((ts_files_get_args){
                .bucket = TS("files"), .key = TS("hello.txt")});
            if (!f.response.ok) return ts_plain(502, f.response.code);
            return ts_plain(200, f.response.body);
          }
          if (ts_route(r, TS("GET"), TS("/status"), NULL, 0)) {
            ts_http_fetch_fetch_result s = ts_http_fetch_fetch((ts_http_fetch_fetch_args){
                .url = TS("https://api.example.com/status"),
                .secret_headers = TS("[[\"Authorization\",\"Bearer {{TOKEN}}\"]]")});
            if (!s.response.ok) return ts_plain(502, s.response.code);
            return ts_plain(200, ts_integer(s.value.status.value));
          }
          return ts_plain(404, TS("missing"));
        }

        static ts_response record(ts_str kind) {
          ts_field field = {TS("kind"), ts_quote(kind)};
          ts_db_insert_result result = ts_db_insert((ts_db_insert_args){
              .collection = TS("notes"), .data = ts_object(&field, 1)});
          ts_str empty = {NULL, 0};
          return (ts_response){result.response.ok ? TS("{}") : empty, empty};
        }

        static ts_response consume(ts_request r) { (void)r; return record(TS("queue")); }
        static ts_response job(ts_request r) { (void)r; return record(TS("job")); }
        static ts_response cron(ts_request r) { return record(ts_on_cron_input_read(r.meta).name); }
        static ts_response connect_room(ts_request r) {
          (void)r;
          ts_str room = ts_quote(TS("notes"));
          return ts_socket(ts_array(&room, 1), TS("{}"));
        }

        TS_EXPORT(handle, app)
        TS_EXPORT(on_queue_message, consume)
        TS_EXPORT(on_job, job)
        TS_EXPORT(on_cron, cron)
        TS_EXPORT(on_ws_connect, connect_room)
        """;

    public const string Cpp = """
        #include "terrascale.h"

        static ts_response app(ts_request r) {
          if (ts_route(r, TS("GET"), TS("/me"), nullptr, 0)) {
            TS_REQUIRE_USER(r);
            return ts_plain(200, ts_text(ts_user(r)));
          }
          if (ts_route(r, TS("POST"), TS("/start"), nullptr, 0)) {
            TS_REQUIRE_USER(r);
            auto q = terra::queues_send(ts_queues_send_args{
                .queue = TS("inbox"), .payload = ts_quote(ts_text(ts_user(r)))});
            if (!q.response.ok) return ts_plain(502, q.response.code);
            auto j = terra::jobs_schedule(ts_jobs_schedule_args{
                .export_ = TS("on_job"), .delay_seconds = TS("60")});
            if (!j.response.ok) return ts_plain(502, j.response.code);
            return ts_plain(202, TS("scheduled"));
          }
          if (ts_route(r, TS("GET"), TS("/file"), nullptr, 0)) {
            auto f = terra::files_get(ts_files_get_args{
                .bucket = TS("files"), .key = TS("hello.txt")});
            if (!f.response.ok) return ts_plain(502, f.response.code);
            return ts_plain(200, f.response.body);
          }
          if (ts_route(r, TS("GET"), TS("/status"), nullptr, 0)) {
            auto s = terra::http_fetch_fetch(ts_http_fetch_fetch_args{
                .url = TS("https://api.example.com/status"),
                .secret_headers = TS("[[\"Authorization\",\"Bearer {{TOKEN}}\"]]")});
            if (!s.response.ok) return ts_plain(502, s.response.code);
            return ts_plain(200, ts_integer(s.value.status.value));
          }
          return ts_plain(404, TS("missing"));
        }

        static ts_response record(ts_str kind) {
          ts_field field = {TS("kind"), ts_quote(kind)};
          auto result = terra::db_insert(ts_db_insert_args{
              .collection = TS("notes"), .data = ts_object(&field, 1)});
          ts_str empty = {nullptr, 0};
          return ts_response{result.response.ok ? TS("{}") : empty, empty};
        }

        static ts_response consume(ts_request r) { (void)r; return record(TS("queue")); }
        static ts_response job(ts_request r) { (void)r; return record(TS("job")); }
        static ts_response cron(ts_request r) { return record(ts_on_cron_input_read(r.meta).name); }
        static ts_response connect_room(ts_request r) {
          (void)r;
          ts_str room = ts_quote(TS("notes"));
          return ts_socket(ts_array(&room, 1), TS("{}"));
        }

        TS_EXPORT(handle, app)
        TS_EXPORT(on_queue_message, consume)
        TS_EXPORT(on_job, job)
        TS_EXPORT(on_cron, cron)
        TS_EXPORT(on_ws_connect, connect_room)
        """;

    public const string Zig = """
        const ts = @import("vendor/guest-zig/terrascale.zig");
        const api = ts.api;

        fn app(ctx: *ts.Context) !void {
            const req = try ctx.input(ts.Request);
            if (req.route("GET", "/me", &.{})) return ctx.text(200, try req.requireUser());
            if (req.route("POST", "/start", &.{})) {
                const q = try api.queuesSend(ctx, .{
                    .queue = "inbox", .payload = .{ .string = try req.requireUser() },
                });
                if (q == .failure) return ctx.text(502, q.failure.code);
                const j = try api.jobsSchedule(ctx, .{ .@"export" = "on_job", .delaySeconds = 60 });
                if (j == .failure) return ctx.text(502, j.failure.code);
                return ctx.text(202, "scheduled");
            }
            if (req.route("GET", "/file", &.{})) {
                const f = try api.filesGet(ctx, .{ .bucket = "files", .key = "hello.txt" });
                if (f == .failure) return ctx.text(502, f.failure.code);
                return ctx.text(200, f.success.body);
            }
            if (req.route("GET", "/status", &.{})) {
                const s = try api.httpFetchFetch(ctx, .{
                    .url = "https://api.example.com/status",
                    .secretHeaders = &.{&.{ "Authorization", "Bearer {{TOKEN}}" }},
                }, "");
                if (s == .failure) return ctx.text(502, s.failure.code);
                return ctx.text(200, try @import("std").fmt.allocPrint(ctx.allocator, "{d}", .{s.success.value.?.status}));
            }
            return ctx.text(404, "missing");
        }

        fn record(ctx: *ts.Context, kind: []const u8) !void {
            const result = try api.dbInsert(ctx, .{
                .collection = "notes", .data = try ctx.dynamic(.{ .kind = kind }),
            });
            if (result == .failure) return result.failure.asError();
            try ctx.respond(api.OnJobOutput{}, "");
        }

        fn consume(ctx: *ts.Context) !void { try record(ctx, "queue"); }
        fn job(ctx: *ts.Context) !void { try record(ctx, "job"); }
        fn cron(ctx: *ts.Context) !void { try record(ctx, (try ctx.input(api.OnCronInput)).name); }
        fn connect(ctx: *ts.Context) !void { try ctx.socket(&.{"notes"}, null); }

        export fn handle() i32 { return ts.run(app); }
        export fn on_queue_message() i32 { return ts.run(consume); }
        export fn on_job() i32 { return ts.run(job); }
        export fn on_cron() i32 { return ts.run(cron); }
        export fn on_ws_connect() i32 { return ts.run(connect); }
        """;

    public const string Kotlin = """
        import kotlinx.serialization.json.*
        import terrascale.*

        fun record(kind: String): EventResult {
            dbInsert(collection = "notes", data = buildJsonObject { put("kind", kind) })
            return EventResult(ok = true)
        }

        fun main() = app {
            get("/me") { text(it.requireUser().id) }
            post("/start") {
                val user = it.requireUser()
                queuesSend(queue = "inbox", payload = JsonPrimitive(user.id))
                jobsSchedule(export = "on_job", delaySeconds = 60.0)
                text("scheduled", 202)
            }
            onQueueMessage { _, _ -> record("queue") }
            onJob { _, _ -> record("job") }
            onCron { event, _ -> record(event.name) }
            get("/file") {
                text(filesGet("files", "hello.txt").body.decodeToString())
            }
            get("/status") {
                val reply = httpFetchFetch("https://api.example.com/status",
                    secretHeaders = listOf(listOf("Authorization", "Bearer {{TOKEN}}")))
                text(reply.meta.status.toString())
            }
            onWsConnect { _, _ -> HandleOutput(200, directive = socket("notes").directive) }
        }
        """;

    public const string Dart = """
        import 'dart:convert';
        import 'vendor/guest-dart/lib/terrascale.dart';

        EventResult record(String kind) {
          dbInsert(collection: 'notes', data: {'kind': kind});
          return const EventResult(ok: true);
        }

        void main() {
          onQueueMessage((event, _) => record('queue'));
          onJob((event, _) => record('job'));
          onCron((event, _) => record(event.name));
          onWsConnect((_, _) => HandleOutput(
            status: 200, directive: socket(rooms: ['notes']).directive));
          App()
            ..get('/me', (r) => Response.text(r.requireUser().id))
            ..post('/start', (r) {
              queuesSend(queue: 'inbox', payload: r.requireUser().id);
              jobsSchedule(export: 'on_job', delaySeconds: 60);
              return Response.text('scheduled', status: 202);
            })
            ..get('/file', (_) {
              final file = filesGet(bucket: 'files', key: 'hello.txt');
              return Response.text(utf8.decode(file.body));
            })
            ..get('/status', (_) {
              final reply = httpFetchFetch(url: 'https://api.example.com/status',
                secretHeaders: [['Authorization', 'Bearer {{TOKEN}}']]);
              return Response.text(reply.meta.status.toString());
            })
            ..run();
        }
        """;
}
