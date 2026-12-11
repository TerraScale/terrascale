const std = @import("std");

pub const sqlite3 = opaque {};
pub const sqlite3_stmt = opaque {};

pub const SQLITE_OK: c_int = 0;
pub const SQLITE_ROW: c_int = 100;
pub const SQLITE_DONE: c_int = 101;
pub const SQLITE_NULL: c_int = 5;
pub const SQLITE_OPEN_READONLY: c_int = 0x00000001;
pub const SQLITE_OPEN_READWRITE: c_int = 0x00000002;
pub const SQLITE_OPEN_CREATE: c_int = 0x00000004;
pub const SQLITE_OPEN_NOMUTEX: c_int = 0x00008000;

pub const Destructor = ?*const fn (?*anyopaque) callconv(.c) void;
pub const SQLITE_TRANSIENT: Destructor = @ptrFromInt(@as(usize, @bitCast(@as(isize, -1))));

pub extern "c" fn sinh(x: f64) f64;
pub extern "c" fn sqlite3_libversion() [*:0]const u8;
pub extern "c" fn sqlite3_open_v2(filename: [*:0]const u8, ppDb: *?*sqlite3, flags: c_int, zVfs: ?[*:0]const u8) c_int;
pub extern "c" fn sqlite3_close_v2(db: *sqlite3) c_int;
pub extern "c" fn sqlite3_exec(db: *sqlite3, sql: [*:0]const u8, cb: ?*anyopaque, arg: ?*anyopaque, errmsg: *?[*:0]u8) c_int;
pub extern "c" fn sqlite3_free(ptr: ?*anyopaque) void;
pub extern "c" fn sqlite3_prepare_v2(db: *sqlite3, zSql: [*]const u8, nByte: c_int, ppStmt: *?*sqlite3_stmt, pzTail: ?*?[*:0]const u8) c_int;
pub extern "c" fn sqlite3_step(stmt: *sqlite3_stmt) c_int;
pub extern "c" fn sqlite3_reset(stmt: *sqlite3_stmt) c_int;
pub extern "c" fn sqlite3_clear_bindings(stmt: *sqlite3_stmt) c_int;
pub extern "c" fn sqlite3_finalize(stmt: *sqlite3_stmt) c_int;
pub extern "c" fn sqlite3_bind_int64(stmt: *sqlite3_stmt, idx: c_int, val: i64) c_int;
pub extern "c" fn sqlite3_bind_double(stmt: *sqlite3_stmt, idx: c_int, val: f64) c_int;
pub extern "c" fn sqlite3_bind_null(stmt: *sqlite3_stmt, idx: c_int) c_int;
pub extern "c" fn sqlite3_bind_text(stmt: *sqlite3_stmt, idx: c_int, val: ?[*]const u8, n: c_int, destructor: Destructor) c_int;
pub extern "c" fn sqlite3_column_int64(stmt: *sqlite3_stmt, col: c_int) i64;
pub extern "c" fn sqlite3_column_double(stmt: *sqlite3_stmt, col: c_int) f64;
pub extern "c" fn sqlite3_column_type(stmt: *sqlite3_stmt, col: c_int) c_int;
pub extern "c" fn sqlite3_column_text(stmt: *sqlite3_stmt, col: c_int) ?[*]const u8;
pub extern "c" fn sqlite3_column_bytes(stmt: *sqlite3_stmt, col: c_int) c_int;
pub extern "c" fn sqlite3_last_insert_rowid(db: *sqlite3) i64;
pub extern "c" fn sqlite3_errmsg(db: *sqlite3) [*:0]const u8;

pub const sqlite_pragmas: [:0]const u8 =
    "PRAGMA synchronous = NORMAL; PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000; PRAGMA temp_store = MEMORY; PRAGMA cache_size = -8192; PRAGMA mmap_size = 67108864; PRAGMA wal_autocheckpoint = 4000; PRAGMA journal_size_limit = 67108864;";

pub const SqliteConn = struct {
    allocator: std.mem.Allocator,
    db: *sqlite3,
    stmts: std.StringHashMap(*sqlite3_stmt),

    pub fn open(allocator: std.mem.Allocator, path: []const u8, read_only: bool) !*SqliteConn {
        const path_z = try allocator.dupeZ(u8, path);
        defer allocator.free(path_z);

        const flags: c_int = if (read_only)
            SQLITE_OPEN_READONLY | SQLITE_OPEN_NOMUTEX
        else
            SQLITE_OPEN_READWRITE | SQLITE_OPEN_CREATE | SQLITE_OPEN_NOMUTEX;

        var db_ptr: ?*sqlite3 = null;
        if (sqlite3_open_v2(path_z.ptr, &db_ptr, flags, null) != SQLITE_OK) {
            if (db_ptr) |d| {
                _ = sqlite3_close_v2(d);
            }
            return error.SqliteOpenFailed;
        }

        const conn = try allocator.create(SqliteConn);
        conn.* = .{
            .allocator = allocator,
            .db = db_ptr.?,
            .stmts = std.StringHashMap(*sqlite3_stmt).init(allocator),
        };
        errdefer conn.close();

        if (!read_only) {
            try conn.exec("PRAGMA auto_vacuum = INCREMENTAL; PRAGMA journal_mode = WAL;");
        }
        try conn.exec(sqlite_pragmas);
        return conn;
    }

    pub fn exec(self: *SqliteConn, sql: [:0]const u8) !void {
        var err_msg: ?[*:0]u8 = null;
        const rc = sqlite3_exec(self.db, sql.ptr, null, null, &err_msg);
        if (rc != SQLITE_OK) {
            if (err_msg) |m| {
                sqlite3_free(m);
            }
            return error.SqliteExecFailed;
        }
    }

    pub fn prepare(self: *SqliteConn, sql: []const u8) !*sqlite3_stmt {
        if (self.stmts.get(sql)) |existing| {
            return existing;
        }
        var stmt: ?*sqlite3_stmt = null;
        const rc = sqlite3_prepare_v2(self.db, sql.ptr, @intCast(sql.len), &stmt, null);
        if (rc != SQLITE_OK or stmt == null) {
            return error.SqlitePrepareFailed;
        }
        try self.stmts.put(sql, stmt.?);
        return stmt.?;
    }

    pub fn close(self: *SqliteConn) void {
        var it = self.stmts.valueIterator();
        while (it.next()) |stmt| {
            _ = sqlite3_finalize(stmt.*);
        }
        self.stmts.deinit();
        _ = sqlite3_close_v2(self.db);
        self.allocator.destroy(self);
    }
};

pub fn bindText(stmt: *sqlite3_stmt, idx: c_int, s: []const u8) void {
    const ptr: ?[*]const u8 = if (s.len == 0) null else s.ptr;
    _ = sqlite3_bind_text(stmt, idx, ptr, @intCast(s.len), SQLITE_TRANSIENT);
}

pub fn colSlice(stmt: *sqlite3_stmt, col: c_int) []const u8 {
    const n = sqlite3_column_bytes(stmt, col);
    if (n <= 0) return "";
    const ptr = sqlite3_column_text(stmt, col) orelse return "";
    return ptr[0..@intCast(n)];
}

pub fn colDupe(allocator: std.mem.Allocator, stmt: *sqlite3_stmt, col: c_int) ![]u8 {
    return allocator.dupe(u8, colSlice(stmt, col));
}

pub fn libVersion() []const u8 {
    var x: f64 = 0.0;
    const p: *volatile f64 = &x;
    std.mem.doNotOptimizeAway(sinh(p.*));
    return std.mem.span(sqlite3_libversion());
}
