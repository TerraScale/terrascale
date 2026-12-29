const ts = @import("terrascale.zig");
const std = @import("std");
fn app(ctx: *ts.Context) !void {
    const req = try ctx.input(ts.Request);
    var params: [1][]const u8 = undefined;
    if (req.route("GET", "/ping", &.{})) return ctx.text(200, "pong");
    if (req.route("GET", "/hello/:name", &params)) return ctx.text(200, try ctx.concat(&.{ "Hello ", params[0] }));
    if (req.route("GET", "/auth", &.{})) return ctx.text(200, try req.requireUser());
    if (req.route("GET", "/hash", &.{})) {
        switch (try ts.api.cryptoHash(ctx, .{ .algorithm = "sha256" }, "abc")) {
            .success => |result| return ctx.text(200, try std.fmt.allocPrint(ctx.allocator, "{x}", .{result.body})),
            .failure => |err| return ctx.text(502, err.code),
        }
    }
    if (req.route("GET", "/session", &.{})) {
        const session = try ts.api.authSession(ctx, .{});
        if (session == .failure) return ctx.text(502, session.failure.code);
        const value = session.success.value orelse return error.MissingSession;
        return ctx.text(200, if (value.user == null) "anonymous" else "signed in");
    }
    if (req.route("POST", "/notes", &.{})) {
        const note = try ctx.dynamic(.{ .title = "hello" });
        const write = try ts.api.dbInsert(ctx, .{ .collection = "notes", .data = note });
        if (write == .failure) return ctx.text(502, write.failure.code);
        const where = try ctx.filter(.Eq, "title", "hello");
        const page = try ts.api.dbQuery(ctx, .{ .collection = "notes", .where = where, .limit = 1 });
        if (page == .failure) return ctx.text(502, page.failure.code);
        const items = (page.success.value orelse return error.NoPage).items;
        if (items.len == 0 or items[0].data != .object) return error.MissingNote;
        const title = items[0].data.object.get("title") orelse return error.MissingTitle;
        if (title != .string) return error.InvalidTitle;
        return ctx.text(200, title.string);
    }
    if (req.route("POST", "/files", &.{})) {
        const put = try ts.api.filesPut(ctx, .{ .bucket = "files", .key = "sample", .contentType = "text/plain" }, "abcd");
        if (put == .failure) return ctx.text(502, put.failure.code);
        const slice = try ts.api.filesGet(ctx, .{ .bucket = "files", .key = "sample", .offset = 1, .length = 2 });
        if (slice == .failure) return ctx.text(502, slice.failure.code);
        return ctx.text(200, slice.success.body);
    }
    if (req.route("POST", "/queue", &.{})) {
        const sent = try ts.api.queuesSend(ctx, .{ .queue = "inbox", .payload = .{ .string = "hello" } });
        if (sent == .failure) return ctx.text(502, sent.failure.code);
        const batch = try ts.api.queuesReceive(ctx, .{ .queue = "inbox", .max = 1, .leaseSeconds = 60 });
        if (batch == .failure) return ctx.text(502, batch.failure.code);
        const messages = (batch.success.value orelse return error.NoBatch).messages;
        if (messages.len != 1 or messages[0].payload != .string) return error.InvalidMessage;
        const message = messages[0];
        const ack = try ts.api.queuesAck(ctx, .{ .queue = "inbox", .id = message.id, .lease = message.lease });
        if (ack == .failure) return ctx.text(502, ack.failure.code);
        return ctx.text(200, message.payload.string);
    }
    if (req.route("POST", "/room", &.{})) {
        const sent = try ts.api.realtimePublish(ctx, .{ .room = "lobby", .event = "note", .data = .{ .string = "hello" } }, "");
        if (sent == .failure) return ctx.text(502, sent.failure.code);
        return ctx.text(200, (sent.success.value orelse return error.MissingDelivery).delivered);
    }
    if (req.route("POST", "/purge", &.{})) {
        const purged = try ts.api.realtimePurgeCache(ctx, .{ .tags = &.{"notes"} });
        if (purged == .failure) return ctx.text(502, purged.failure.code);
        return ctx.text(200, (purged.success.value orelse return error.MissingDelivery).delivered);
    }
    return full(ctx, req);
}
export fn handle() i32 {
    return ts.run(app);
}
const Bytes = []const u8;
const api = ts.api;
const Value = std.json.Value;
const equal = std.mem.eql;
var started: [32]u8 = undefined;
var active = false;
fn start(ctx: *ts.Context) !void {
    const event = try ctx.input(api.OnStartInput);
    std.crypto.hash.sha2.Sha256.hash(event.instance.id, &started, .{});
    active = true;
    try ctx.respond(api.OnStartOutput{}, "");
}
fn stop(ctx: *ts.Context) !void {
    active = false;
    try ctx.respond(api.OnStopOutput{}, "");
}
fn permit(ctx: *ts.Context) !void {
    try ctx.text(200, "ok");
}
fn tool(ctx: *ts.Context) !void {
    const input = try ctx.input(api.HandleToolInput);
    try ctx.respond(api.HandleToolOutput{ .result = input.payload }, "");
}
fn connect(ctx: *ts.Context) !void {
    try ctx.socket(&.{"notes"}, null);
}
fn wsMessage(ctx: *ts.Context) !void {
    const event = try ctx.input(api.OnWsMessageInput);
    if (event.rooms.len == 0) return error.NoRoom;
    try ctx.broadcast(event.rooms[0], ctx.request.body, event.binary, true);
}
fn closed(ctx: *ts.Context) !void {
    try ctx.respond(api.OnWsCloseOutput{}, "");
}
fn describe(ctx: *ts.Context) !ts.Description {
    const label = ts.Label{ .@"pt-BR" = "Notas", .en = "Notes" };
    const tools = try ctx.allocator.alloc(std.meta.Elem(@FieldType(ts.Description, "tools")), 1);
    tools[0] = .{ .name = "lookup", .@"export" = "handle_tool", .description = label, .input = try ctx.dynamic(.{ .type = "object" }) };
    return .{ .menu = &.{.{ .id = "notes", .path = "/notes", .label = label }}, .permissions = &.{.{ .id = "read", .label = label }}, .tools = tools };
}
fn manifest(ctx: *ts.Context) !void {
    try ctx.respond(try describe(ctx), "");
}
fn quote(reference: Bytes) api.PaymentQuoteOutput {
    return .{ .reference = reference, .amount = 125, .currency = "usd", .title = "Note" };
}
fn confirm(receipt: Bytes) api.PaymentConfirmOutput {
    return .{ .status = if (receipt.len > 0) 200 else 400 };
}
fn paymentQuote(ctx: *ts.Context) !void {
    try ctx.respond(quote((try ctx.input(api.PaymentQuoteInput)).reference), "");
}
fn paymentConfirm(ctx: *ts.Context) !void {
    try ctx.respond(confirm((try ctx.input(api.PaymentConfirmInput)).receipt), "");
}
fn record(ctx: *ts.Context, kind: Bytes, value: Bytes) !Bytes {
    const result = try api.dbInsert(ctx, .{ .collection = "notes", .data = try ctx.dynamic(.{ .kind = kind, .title = value }) });
    if (result == .failure) return result.failure.asError();
    return value;
}
fn consume(ctx: *ts.Context, payload: Value) !Bytes {
    if (payload != .string) return error.InvalidPayload;
    return record(ctx, "queue", payload.string);
}
fn job(ctx: *ts.Context, payload: Value) !Bytes {
    if (payload != .string) return error.InvalidPayload;
    return record(ctx, "job", payload.string);
}
fn cron(ctx: *ts.Context, name: Bytes) !Bytes {
    return record(ctx, "cron", name);
}
fn queueHandler(ctx: *ts.Context) !void {
    _ = try consume(ctx, (try ctx.input(api.OnQueueMessageInput)).payload);
    try ctx.respond(api.OnQueueMessageOutput{}, "");
}
fn jobHandler(ctx: *ts.Context) !void {
    _ = try job(ctx, (try ctx.input(api.OnJobInput)).payload);
    try ctx.respond(api.OnJobOutput{}, "");
}
fn cronHandler(ctx: *ts.Context) !void {
    _ = try cron(ctx, (try ctx.input(api.OnCronInput)).name);
    try ctx.respond(api.OnCronOutput{}, "");
}
export fn on_start() i32 {
    return ts.run(start);
}
export fn on_stop() i32 {
    return ts.run(stop);
}
export fn before_upload() i32 {
    return ts.run(permit);
}
export fn handle_tool() i32 {
    return ts.run(tool);
}
export fn describe_manifest() i32 {
    return ts.run(manifest);
}
export fn payment_quote() i32 {
    return ts.run(paymentQuote);
}
export fn payment_confirm() i32 {
    return ts.run(paymentConfirm);
}
export fn on_queue_message() i32 {
    return ts.run(queueHandler);
}
export fn on_job() i32 {
    return ts.run(jobHandler);
}
export fn on_cron() i32 {
    return ts.run(cronHandler);
}
export fn on_ws_connect() i32 {
    return ts.run(connect);
}
export fn on_ws_message() i32 {
    return ts.run(wsMessage);
}
export fn on_ws_close() i32 {
    return ts.run(closed);
}
fn number(ctx: *ts.Context, n: anytype) !void {
    return ctx.text(200, try std.fmt.allocPrint(ctx.allocator, "{d}", .{n}));
}
fn failedStep(ctx: *ts.Context) error{Probe}!void {
    var step = ctx.span("failure");
    defer step.end();
    errdefer step.fail();
    return error.Probe;
}
fn full(ctx: *ts.Context, req: ts.Request) !void {
    const body = ctx.request.body;
    var params: [2]Bytes = undefined;
    if (req.route("POST", "/host/:module/:op", &params)) {
        const input = try ctx.parse(Value, body);
        if (input != .object) return error.InvalidOperation;
        const op = input.object.get("op") orelse return error.MissingOperation;
        if (op != .string or !equal(u8, op.string, params[1])) return error.InvalidOperation;
        const response = try api.raw(ctx, params[0], input, req.header("X-Probe-Body") orelse "");
        if (response == .failure) {
            if (response.failure.message.len == 0 or response.failure.asError() == error.UnknownHostError) return error.InvalidFailure;
            return ctx.text(200, try ctx.json(.{ .code = response.failure.code }));
        }
        const value = if (equal(u8, params[0], "ts_secrets")) try ctx.dynamic(.{ .value = "[redacted]" }) else response.success.value orelse Value.null;
        return ctx.text(200, try ctx.json(.{ .result = value, .bytes = response.success.body.len }));
    }
    if (req.route("GET", "/cookie", &.{})) return ctx.text(200, try ctx.field(.cookies, "theme") orelse "");
    if (req.route("POST", "/form", &.{})) return ctx.text(200, try ctx.form("title") orelse "");
    if (req.route("POST", "/escape", &.{})) return ctx.text(200, try ctx.escape(body));
    if (req.route("GET", "/shared", &.{})) return ctx.text(200, try ctx.asset("theme", "theme.css"));
    if (req.route("GET", "/links", &.{})) return ctx.text(200, try ctx.concat(&.{ try ctx.accountLink(try req.signIn(ctx), "/notes"), " ", try ctx.accountLink(try req.signOut(ctx), "/notes") }));
    if (req.route("GET", "/cache", &.{})) return ctx.page("cached", "public, s-maxage=60", "notes");
    if (req.route("GET", "/instance", &.{})) {
        var id: [32]u8 = undefined;
        std.crypto.hash.sha2.Sha256.hash((req.instance orelse return error.MissingInstance).id, &id, .{});
        return ctx.text(200, if (active and equal(u8, &started, &id)) "started" else "missing");
    }
    if (req.route("POST", "/cursor", &.{})) {
        for (0..2) |_| _ = try record(ctx, "page", "cursor");
        var args = api.DbQueryArgs{ .collection = "notes", .where = try ctx.filter(.Eq, "title", "cursor"), .limit = 1 };
        var count: usize = 0;
        while (true) {
            const result = try api.dbQuery(ctx, args);
            if (result == .failure) return result.failure.asError();
            const page = result.success.value orelse return error.NoPage;
            count += page.items.len;
            args.cursor = page.nextCursor orelse break;
        }
        return number(ctx, count);
    }
    if (req.route("POST", "/conflict", &.{})) {
        const inserted = try api.dbInsert(ctx, .{ .collection = "notes", .data = try ctx.dynamic(.{ .title = "first" }) });
        if (inserted == .failure) return inserted.failure.asError();
        const note = inserted.success.value orelse return error.NoNote;
        const updated = try api.dbUpdate(ctx, .{ .collection = "notes", .id = note.id, .data = try ctx.dynamic(.{ .title = "second" }) });
        if (updated == .failure) return updated.failure.asError();
        const last = try api.dbUpdate(ctx, .{ .collection = "notes", .id = note.id, .data = try ctx.dynamic(.{ .title = "third" }), .expectedUpdatedAt = note.updatedAt });
        if (last != .failure or last.failure.asError() != error.PreconditionFailed) return error.ExpectedConflict;
        return ctx.text(200, last.failure.code);
    }
    if (req.route("POST", "/upload", &.{})) return ctx.text(200, if (req.uploads.len > 0) req.uploads[0].fileName else "");
    if (req.route("GET", "/live", &.{})) {
        const d = ts.Live{ .render = "render", .room = "notes" };
        return ctx.text(200, try ctx.concat(&.{ d.kind, ":", d.room }));
    }
    if (req.route("GET", "/socket", &.{})) {
        const d = ts.Socket{ .room = &.{"notes"} };
        return ctx.text(200, try ctx.concat(&.{ d.kind, ":", d.room[0] }));
    }
    if (req.route("GET", "/proxy", &.{})) {
        const d = ts.Proxy{ .url = "https://example.invalid/", .transform = "transform" };
        return ctx.text(200, try ctx.concat(&.{ d.kind, ":", d.transform.? }));
    }
    if (req.route("GET", "/manifest", &.{})) {
        const d = try describe(ctx);
        return ctx.text(200, try ctx.concat(&.{ d.menu[0].id, ":", d.menu[0].path, ":", d.permissions[0].id, ":", d.tools[0].name }));
    }
    if (req.route("POST", "/quote", &.{})) {
        const q = quote(body);
        return ctx.text(200, try std.fmt.allocPrint(ctx.allocator, "{s}:{d}:{s}", .{ q.reference, q.amount, q.currency }));
    }
    if (req.route("POST", "/confirm", &.{})) return number(ctx, confirm(body).status);
    if (req.route("POST", "/consumer", &.{})) return ctx.text(200, try consume(ctx, .{ .string = body }));
    if (req.route("POST", "/job", &.{})) return ctx.text(200, try job(ctx, .{ .string = body }));
    if (req.route("POST", "/cron", &.{})) return ctx.text(200, try cron(ctx, body));
    if (req.route("POST", "/timing-error", &.{})) {
        failedStep(ctx) catch return ctx.text(200, "caught");
        return ctx.text(500, "unexpected");
    }
    if (req.route("POST", "/timing", &.{})) {
        const step = ctx.span("timing");
        defer step.end();
        const text = try ctx.concat(&.{ "time", "d" });
        return ctx.text(200, text);
    }
    if (req.route("POST", "/enqueue", &.{})) {
        const sent = try api.queuesSend(ctx, .{ .queue = "orders", .payload = .{ .string = body } });
        if (sent == .failure) return sent.failure.asError();
        const scheduled = try api.jobsSchedule(ctx, .{ .@"export" = "on_job", .delaySeconds = 1, .payload = .{ .string = body } });
        if (scheduled == .failure) return scheduled.failure.asError();
        return ctx.text(200, "queued");
    }
    if (req.route("GET", "/records", &.{})) {
        const page = try api.dbQuery(ctx, .{ .collection = "notes" });
        if (page == .failure) return page.failure.asError();
        return ctx.text(200, try ctx.json(page.success.value.?.items));
    }
    return ctx.text(404, "not found");
}
