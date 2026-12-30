const ts = @import("vendor/guest-zig/terrascale.zig");

fn app(ctx: *ts.Context) !void {
    const req = try ctx.input(ts.Request);
    if (req.route("POST", "/", &.{})) {
        const title = try ctx.form("title") orelse "";
        if (title.len == 0) return ctx.text(400, "Title required");
        const note = try ctx.dynamic(.{ .title = title });
        const write = try ts.api.dbInsert(ctx, .{ .collection = "notes", .data = note });
        if (write == .failure) return ctx.text(502, write.failure.code);
    } else if (!req.route("GET", "/", &.{})) return ctx.text(404, "Not found");

    const page = try ts.api.dbQuery(ctx, .{ .collection = "notes", .limit = 50 });
    if (page == .failure) return ctx.text(502, page.failure.code);
    var body: []const u8 =
        \\<!doctype html><meta charset=utf-8><title>Notes</title><h1>Notes</h1>
        \\<form method=post><label>Title <input name=title required maxlength=120></label>
        \\<button>Add note</button></form><ul>
    ;
    for ((page.success.value orelse return error.NoPage).items) |note| {
        const title = note.data.object.get("title") orelse continue;
        if (title == .string) body = try ctx.concat(&.{ body, "<li>", try ctx.escape(title.string), "</li>" });
    }
    try ctx.respond(.{ .status = 200, .headers = .{.{ "content-type", "text/html; charset=utf-8" }} }, try ctx.concat(&.{ body, "</ul>", try ctx.autoUpdateScript(req, .{}) }));
}

export fn handle() i32 {
    return ts.run(app);
}
