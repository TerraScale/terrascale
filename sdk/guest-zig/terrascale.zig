const std = @import("std");
pub const api = @import("clients.zig");
const Bytes = []const u8;
const mem = std.mem;
extern "terrascale" fn input_len() usize;
extern "terrascale" fn input_read(ptr: [*]u8) void;
extern "terrascale" fn output_write(ptr: [*]const u8, len: usize) void;
extern "terrascale" fn error_write(ptr: [*]const u8, len: usize) void;
extern "terrascale" fn response_read(ptr: [*]u8) void;
pub const Frame = struct { meta: Bytes, body: Bytes };
pub const Failure = struct {
    code: Bytes,
    message: Bytes,
    retryable: bool = false,
    pub fn asError(self: Failure) api.HostError {
        return api.hostError(self.code);
    }
};
pub fn Result(comptime T: type) type {
    return union(enum) { success: struct { value: ?T, body: Bytes }, failure: Failure };
}
pub fn Document(comptime T: type) type {
    return struct { id: Bytes, createdAt: Bytes, updatedAt: Bytes, data: T };
}
pub const Operator = enum { Eq, Neq, Gt, Gte, Lt, Lte, In, NotIn, Contains, IContains, StartsWith, EndsWith, ArrayContains, IsNull, Exists, And, Or, Not };
pub fn decode(data: Bytes) !Frame {
    if (data.len < 8 or mem.readInt(u32, data[0..4], .little) != 1) return error.InvalidFrame;
    const n = mem.readInt(u32, data[4..8], .little);
    if (n == 0 or n > 1048576 or n > data.len - 8) return error.InvalidMetadataLength;
    return .{ .meta = data[8..][0..n], .body = data[8 + n ..] };
}
pub const Context = struct {
    allocator: mem.Allocator,
    request: Frame,
    pub fn form(self: *Context, key: Bytes) !?Bytes {
        var fields = mem.splitScalar(u8, self.request.body, '&');
        while (fields.next()) |pair| {
            const pos = mem.indexOfScalar(u8, pair, '=') orelse pair.len;
            if (mem.eql(u8, try self.unescape(pair[0..pos]), key)) return try self.unescape(pair[@min(pos + 1, pair.len)..]);
        }
        return self.field(.fields, key);
    }
    fn unescape(self: *Context, data: Bytes) !Bytes {
        const out = try self.allocator.alloc(u8, data.len);
        var i: usize = 0;
        var n: usize = 0;
        while (i < data.len) : (i += 1) {
            out[n] = switch (data[i]) {
                '+' => ' ',
                '%' => blk: {
                    if (data.len - i < 3) return error.InvalidEscape;
                    const hi = try std.fmt.charToDigit(data[i + 1], 16);
                    const lo = try std.fmt.charToDigit(data[i + 2], 16);
                    i += 2;
                    break :blk hi * 16 + lo;
                },
                else => data[i],
            };
            n += 1;
        }
        return out[0..n];
    }
    pub fn accountLink(self: *Context, base: Bytes, target: Bytes) !Bytes {
        var out: std.ArrayList(u8) = .empty;
        try out.appendSlice(self.allocator, base);
        try out.appendSlice(self.allocator, "?page=");
        const hex = "0123456789ABCDEF";
        for (target) |c| {
            if (std.ascii.isAlphanumeric(c) or mem.indexOfScalar(u8, "-._~", c) != null) try out.append(self.allocator, c) else try out.appendSlice(self.allocator, &.{ '%', hex[c >> 4], hex[c & 15] });
        }
        return out.items;
    }
    pub const Span = struct {
        context: *Context,
        name: Bytes,
        start: ?u64,
        failed: bool = false,

        pub fn fail(self: *Span) void {
            self.failed = true;
        }

        pub fn end(self: Span) void {
            const start = self.start orelse return;
            const us: i64 = @intCast(((now() catch return) -| start) / 1000);
            const attributes = if (self.failed)
                self.context.parse(std.json.Value, "{\"error\":\"true\"}") catch return
            else
                null;
            _ = api.telemetrySpan(self.context, .{
                .name = self.name,
                .startAgoUs = us,
                .durationUs = us,
                .attributes = attributes,
            }) catch return;
        }
    };

    pub fn span(self: *Context, name: Bytes) Span {
        return .{ .context = self, .name = name, .start = now() catch null };
    }

    pub fn duration(self: *Context, name: Bytes, start: u64) !Result(api.TelemetryMetricValue) {
        const elapsed = (try now()) -| start;
        return api.telemetryMetric(self, .{ .name = name, .kind = "distribution", .value = @as(f64, @floatFromInt(elapsed)) / 1e6 });
    }
    pub fn field(self: *Context, comptime group: enum { cookies, fields, sharedAssets }, key: Bytes) !?Bytes {
        const meta = try self.input(std.json.Value);
        if (meta != .object) return error.InvalidRequest;
        const map = meta.object.get(@tagName(group)) orelse return null;
        if (map != .object) return null;
        const item = map.object.get(key) orelse return null;
        return if (item == .string) item.string else null;
    }
    pub fn asset(self: *Context, bundle: ?Bytes, file: Bytes) !Bytes {
        const base = if (bundle) |b| try self.field(.sharedAssets, b) orelse return error.UnknownAssetBundle else (try self.input(Request)).mount;
        return self.concat(&.{ mem.trimEnd(u8, base, "/"), "/", mem.trimStart(u8, file, "/") });
    }
    pub fn page(self: *Context, html: Bytes, cache: Bytes, tags: Bytes) !void {
        return self.respond(.{ .status = 200, .headers = [_][2]Bytes{ .{ "content-type", "text/html; charset=utf-8" }, .{ "cache-control", cache }, .{ "x-ts-cache-tags", tags } } }, html);
    }
    pub fn live(self: *Context, render: Bytes, room: Bytes, initial: anytype, html: Bytes) !void {
        return self.directive(.{ .kind = "live", .render = render, .room = room, .signals = initial, .html = html }, "");
    }
    pub fn proxy(self: *Context, url: Bytes, method: Bytes, secret_headers: []const [2]Bytes, body: Bytes) !void {
        return self.directive(.{ .kind = "proxy", .url = url, .method = method, .secretHeaders = secret_headers }, body);
    }
    pub fn socket(self: *Context, rooms: []const Bytes, state: anytype) !void {
        return self.directive(.{ .kind = "socket", .room = rooms, .state = state }, "");
    }
    pub fn elements(self: *Context, html: Bytes, selector: Bytes) !void {
        return self.respond(.{ .events = .{.{ .type = "elements", .html = html, .selector = selector }} }, "");
    }
    pub fn signals(self: *Context, data: anytype) !void {
        return self.respond(.{ .events = .{.{ .type = "signals", .signals = data }} }, "");
    }
    pub fn broadcast(self: *Context, room: Bytes, data: Bytes, binary: bool, except_self: bool) !void {
        if (binary) {
            const action = try self.dynamic(.{ .type = "broadcast", .room = room, .exceptSelf = except_self, .dataIndex = 0 });
            return self.respond(api.OnWsMessageOutput{ .actions = &.{action}, .parts = &.{@intCast(data.len)} }, data);
        }
        const action = try self.dynamic(.{ .type = "broadcast", .room = room, .exceptSelf = except_self, .data = data });
        return self.respond(api.OnWsMessageOutput{ .actions = &.{action} }, "");
    }
    pub fn check(self: *Context, ok: bool, comptime loc: std.builtin.SourceLocation) !void {
        if (ok) return;
        const msg = std.fmt.comptimePrint("{s}:{d} assertion failed", .{ loc.file, loc.line });
        _ = api.telemetryCaptureError(self, .{ .message = msg, .type = "AssertionError", .stack = msg }) catch {};
        _ = fail(msg);
        return error.AssertionFailed;
    }
    pub fn parse(self: *Context, comptime T: type, data: Bytes) !T {
        return std.json.parseFromSliceLeaky(T, self.allocator, data, .{ .ignore_unknown_fields = true });
    }
    pub fn input(self: *Context, comptime T: type) !T {
        return self.parse(T, self.request.meta);
    }
    pub fn json(self: *Context, v: anytype) !Bytes {
        return std.json.Stringify.valueAlloc(self.allocator, v, .{ .emit_null_optional_fields = false });
    }
    pub fn dynamic(self: *Context, v: anytype) !std.json.Value {
        return self.parse(std.json.Value, try self.json(v));
    }
    pub fn filter(self: *Context, op: Operator, column: Bytes, v: anytype) !std.json.Value {
        return self.dynamic(.{ .op = @tagName(op), .field = column, .value = v });
    }
    pub fn get(self: *Context, comptime T: type, collection: Bytes, id: Bytes) !Result(Document(T)) {
        return self.call(Document(T), db, .{ .op = "get", .collection = collection, .id = id }, "");
    }
    fn frame(self: *Context, meta: anytype, body: Bytes) !Bytes {
        const header = try self.json(meta);
        if (header.len > 1048576 or body.len > 33554432) return error.FrameTooLarge;
        const data = try self.allocator.alloc(u8, 8 + header.len + body.len);
        mem.writeInt(u32, data[0..4], 1, .little);
        mem.writeInt(u32, data[4..8], @intCast(header.len), .little);
        @memcpy(data[8..][0..header.len], header);
        @memcpy(data[8 + header.len ..], body);
        return data;
    }
    pub fn call(self: *Context, comptime T: type, comptime host: anytype, args: anytype, body: Bytes) !Result(T) {
        const data = try self.frame(args, body);
        const answer = try self.allocator.alloc(u8, host(data.ptr, data.len));
        response_read(answer.ptr);
        const result = try decode(answer);
        const envelope = try self.parse(struct { ok: bool, result: ?T = null, @"error": ?Failure = null }, result.meta);
        if (!envelope.ok) return .{ .failure = envelope.@"error" orelse return error.MissingHostError };
        return .{ .success = .{ .value = envelope.result, .body = result.body } };
    }
    pub fn respond(self: *Context, meta: anytype, body: Bytes) !void {
        const data = try self.frame(meta, body);
        output_write(data.ptr, data.len);
    }
    pub fn text(self: *Context, status: u16, body: Bytes) !void {
        return self.respond(.{ .status = status, .headers = [_][2]Bytes{.{ "content-type", "text/plain; charset=utf-8" }} }, body);
    }
    pub fn directive(self: *Context, d: anytype, body: Bytes) !void {
        return self.respond(.{ .status = 200, .directive = d }, body);
    }
    pub const AutoUpdateOptions = struct {
        idle: ?u32 = null,
        every: ?u32 = null,
        nonce: ?Bytes = null,
    };

    pub fn autoUpdateScript(self: *Context, request: Request, options: AutoUpdateOptions) !Bytes {
        const mount = try self.escape(mem.trimEnd(u8, request.mount, "/"));
        const idle = if (options.idle) |n| try std.fmt.allocPrint(self.allocator, " data-idle=\"{d}\"", .{n}) else "";
        const every = if (options.every) |n| try std.fmt.allocPrint(self.allocator, " data-every=\"{d}\"", .{n}) else "";
        const nonce = if (options.nonce) |n| try self.concat(&.{ " nonce=\"", try self.escape(n), "\"" }) else "";
        return self.concat(&.{ "<script defer src=\"", mount, "/_ts/u.js\"", idle, every, nonce, "></script>" });
    }

    pub fn escape(self: *Context, html: Bytes) !Bytes {
        var out: std.ArrayList(u8) = .empty;
        for (html) |c| switch (c) {
            '<' => try out.appendSlice(self.allocator, "&lt;"),
            '>' => try out.appendSlice(self.allocator, "&gt;"),
            '&' => try out.appendSlice(self.allocator, "&amp;"),
            '"' => try out.appendSlice(self.allocator, "&quot;"),
            39 => try out.appendSlice(self.allocator, "&#39;"),
            else => try out.append(self.allocator, c),
        };
        return out.items;
    }
    pub fn concat(self: *Context, parts: []const Bytes) !Bytes {
        return mem.concat(self.allocator, u8, parts);
    }
};
extern "terrascale" fn ts_db(ptr: [*]const u8, len: usize) usize;
const db = ts_db;
pub const Request = struct {
    method: Bytes,
    path: Bytes,
    mount: Bytes = "",
    headers: []const []const Bytes = &.{},
    uploads: []const struct { fileName: Bytes } = &.{},
    instance: ?struct { id: Bytes } = null,
    user: ?struct { id: Bytes, email: ?Bytes = null } = null,
    pub fn header(self: Request, key: Bytes) ?Bytes {
        for (self.headers) |pair| if (pair.len == 2 and std.ascii.eqlIgnoreCase(pair[0], key)) return pair[1];
        return null;
    }
    pub fn route(self: Request, method: Bytes, pattern: Bytes, params: []Bytes) bool {
        if (!mem.eql(u8, self.method, method)) return false;
        var actual = mem.splitScalar(u8, self.path, '/');
        var parts = mem.splitScalar(u8, pattern, '/');
        var i: usize = 0;
        while (parts.next()) |part| {
            const v = actual.next() orelse return false;
            if (mem.startsWith(u8, part, ":")) {
                if (i >= params.len or v.len == 0) return false;
                params[i] = v;
                i += 1;
            } else if (!mem.eql(u8, v, part)) return false;
        }
        return actual.next() == null and i == params.len;
    }
    pub fn requireUser(self: Request) !Bytes {
        return (self.user orelse return error.Unauthorized).id;
    }
    pub fn signIn(self: Request, ctx: *Context) !Bytes {
        return ctx.concat(&.{ self.mount, "/_auth/login" });
    }
    pub fn signOut(self: Request, ctx: *Context) !Bytes {
        return ctx.concat(&.{ self.mount, "/_auth/logout" });
    }
};
pub fn fail(message: Bytes) i32 {
    error_write(message.ptr, message.len);
    return 1;
}
pub fn run(comptime handler: fn (*Context) anyerror!void) i32 {
    return runWithAllocator(std.heap.wasm_allocator, handler);
}
pub fn runWithAllocator(backing: mem.Allocator, comptime handler: fn (*Context) anyerror!void) i32 {
    var arena = std.heap.ArenaAllocator.init(backing);
    defer arena.deinit();
    const bytes = arena.allocator().alloc(u8, input_len()) catch return fail("Insufficient request memory");
    input_read(bytes.ptr);
    var context = Context{ .allocator = arena.allocator(), .request = decode(bytes) catch return fail("Invalid JSON frame") };
    handler(&context) catch |err| switch (err) {
        error.AssertionFailed => return 1,
        error.Unauthorized => context.text(401, "unauthorized") catch return fail("Cannot send unauthorized response"),
        else => return fail(@errorName(err)),
    };
    return 0;
}
pub fn println(line: Bytes) !void {
    const v = [_]std.os.wasi.ciovec_t{ .{ .base = line.ptr, .len = line.len }, .{ .base = "\n", .len = 1 } };
    var written: usize = 0;
    if (std.os.wasi.fd_write(1, &v, v.len, &written) != .SUCCESS or written != line.len + 1) return error.LogWriteFailed;
}
pub fn panicAt(ctx: *Context, comptime loc: std.builtin.SourceLocation) noreturn {
    ctx.check(false, loc) catch @trap();
    @trap();
}
pub fn now() !u64 {
    var t: u64 = 0;
    if (std.os.wasi.clock_time_get(.MONOTONIC, 1, &t) != .SUCCESS) return error.ClockUnavailable;
    return t;
}
pub const Live = struct { kind: Bytes = "live", render: Bytes, room: Bytes, signals: ?std.json.Value = null, html: ?Bytes = null };
pub const Socket = struct { kind: Bytes = "socket", room: []const Bytes, state: ?std.json.Value = null };
pub const Proxy = struct { kind: Bytes = "proxy", url: Bytes, method: Bytes = "POST", secretHeaders: []const [2]Bytes = &.{}, transform: ?Bytes = null };
pub const Label = struct { @"pt-BR": Bytes, en: Bytes };
pub const Description = struct {
    menu: []const struct { id: Bytes, path: Bytes, label: Label },
    permissions: []const struct { id: Bytes, label: Label },
    tools: []const struct { name: Bytes, @"export": Bytes, description: Label, input: std.json.Value },
};
