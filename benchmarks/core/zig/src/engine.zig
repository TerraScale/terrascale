const std = @import("std");
const sql = @import("sqlite3.zig");

const bootstrap_sql: [:0]const u8 =
    \\CREATE TABLE IF NOT EXISTS _ts_collections (
    \\    name TEXT PRIMARY KEY,
    \\    definition TEXT NOT NULL,
    \\    created_at TEXT NOT NULL,
    \\    updated_at TEXT NOT NULL
    \\);
    \\CREATE TABLE IF NOT EXISTS _ts_oplog (
    \\    seq INTEGER PRIMARY KEY AUTOINCREMENT,
    \\    op_id TEXT NOT NULL UNIQUE,
    \\    origin_node TEXT NOT NULL,
    \\    hlc INTEGER NOT NULL,
    \\    kind TEXT NOT NULL,
    \\    collection TEXT NOT NULL,
    \\    doc_id TEXT,
    \\    payload TEXT NOT NULL,
    \\    created_at TEXT NOT NULL,
    \\    superseded INTEGER NOT NULL DEFAULT 0,
    \\    epoch_hlc INTEGER,
    \\    epoch_origin TEXT
    \\);
    \\CREATE INDEX IF NOT EXISTS idx_ts_oplog_origin_hlc ON _ts_oplog (origin_node, hlc);
    \\CREATE INDEX IF NOT EXISTS idx_ts_oplog_hlc ON _ts_oplog (hlc);
    \\CREATE INDEX IF NOT EXISTS idx_ts_oplog_collection_kind ON _ts_oplog (collection, kind) WHERE kind NOT IN ('doc_insert', 'doc_update', 'doc_upsert', 'doc_delete');
    \\CREATE INDEX IF NOT EXISTS idx_ts_oplog_collection_seq ON _ts_oplog (collection, seq);
    \\CREATE INDEX IF NOT EXISTS idx_ts_oplog_doc ON _ts_oplog (collection, doc_id, hlc);
    \\CREATE TABLE IF NOT EXISTS _ts_doc_versions (
    \\    collection TEXT NOT NULL,
    \\    doc_id TEXT NOT NULL,
    \\    hlc INTEGER NOT NULL,
    \\    origin_node TEXT NOT NULL,
    \\    deleted INTEGER NOT NULL DEFAULT 0,
    \\    PRIMARY KEY (collection, doc_id)
    \\);
    \\CREATE TABLE IF NOT EXISTS _ts_origin_watermarks (
    \\    origin_node TEXT PRIMARY KEY,
    \\    max_seq INTEGER NOT NULL,
    \\    max_hlc INTEGER NOT NULL,
    \\    updated_at TEXT NOT NULL
    \\);
;

const authors_ddl: [:0]const u8 =
    \\CREATE TABLE IF NOT EXISTS "col_authors" (
    \\    id TEXT PRIMARY KEY,
    \\    _created_at TEXT NOT NULL,
    \\    _updated_at TEXT NOT NULL,
    \\    "f_name" TEXT NOT NULL CHECK(length("f_name") >= 1 AND length("f_name") <= 120),
    \\    "f_email" TEXT NOT NULL UNIQUE,
    \\    "f_region" TEXT NOT NULL
    \\);
;

const articles_ddl: [:0]const u8 =
    \\CREATE TABLE IF NOT EXISTS "col_articles" (
    \\    id TEXT PRIMARY KEY,
    \\    _created_at TEXT NOT NULL,
    \\    _updated_at TEXT NOT NULL,
    \\    "f_title" TEXT NOT NULL CHECK(length("f_title") <= 200),
    \\    "f_body" TEXT NOT NULL CHECK(length("f_body") <= 2000),
    \\    "f_category" TEXT NOT NULL,
    \\    "f_score" INTEGER NOT NULL CHECK("f_score" >= 0),
    \\    "f_views" INTEGER DEFAULT 0 CHECK("f_views" >= 0),
    \\    "f_published" INTEGER CHECK("f_published" IN (0, 1)),
    \\    "f_rating" REAL CHECK("f_rating" >= 0 AND "f_rating" <= 5),
    \\    "f_author_id" TEXT NOT NULL REFERENCES "col_authors"(id) ON DELETE CASCADE,
    \\    _extra TEXT NOT NULL DEFAULT '{}'
    \\);
    \\CREATE INDEX IF NOT EXISTS "idx_articles_by_category_score" ON "col_articles" ("f_category", "f_score", id);
    \\CREATE INDEX IF NOT EXISTS "idx_articles_by_author" ON "col_articles" ("f_author_id", id);
    \\CREATE INDEX IF NOT EXISTS "idx_articles_created" ON "col_articles" (_created_at, id);
    \\CREATE VIRTUAL TABLE IF NOT EXISTS "_ts_fts_articles" USING fts5(doc_id UNINDEXED, content);
;

const sql_begin = "BEGIN IMMEDIATE;";
const sql_commit = "COMMIT;";
const sql_rollback = "ROLLBACK;";
const sql_insert_author = "INSERT INTO \"col_authors\" (id, _created_at, _updated_at, \"f_name\", \"f_email\", \"f_region\") VALUES (?1, ?2, ?3, ?4, ?5, ?6);";
const sql_insert_article = "INSERT INTO \"col_articles\" (id, _created_at, _updated_at, \"f_title\", \"f_body\", \"f_category\", \"f_score\", \"f_views\", \"f_published\", \"f_rating\", \"f_author_id\", _extra) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12);";
const sql_fts_upsert = "INSERT OR REPLACE INTO \"_ts_fts_articles\" (rowid, doc_id, content) VALUES (?1, ?2, ?3);";
const sql_insert_oplog = "INSERT INTO _ts_oplog (op_id, origin_node, hlc, kind, collection, doc_id, payload, created_at, epoch_hlc, epoch_origin) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, NULL, NULL);";
const sql_upsert_doc_ver = "INSERT INTO _ts_doc_versions (collection, doc_id, hlc, origin_node, deleted) VALUES (?1, ?2, ?3, ?4, ?5) ON CONFLICT(collection, doc_id) DO UPDATE SET hlc = excluded.hlc, origin_node = excluded.origin_node, deleted = excluded.deleted;";
const sql_get_article = "SELECT id, _created_at, _updated_at, \"f_title\", \"f_body\", \"f_category\", \"f_score\", \"f_views\", \"f_published\", \"f_rating\", \"f_author_id\", _extra FROM \"col_articles\" WHERE id = ?1 LIMIT 1;";
const sql_update_article = "UPDATE \"col_articles\" SET _updated_at = ?1, \"f_score\" = ?2, \"f_views\" = ?3 WHERE id = ?4 RETURNING rowid, _created_at, \"f_title\", \"f_body\", \"f_category\", \"f_published\", \"f_rating\", \"f_author_id\", _extra;";
const sql_query_filtered = "SELECT id, _created_at, _updated_at, \"f_title\", \"f_body\", \"f_category\", \"f_score\", \"f_views\", \"f_published\", \"f_rating\", \"f_author_id\", _extra FROM \"col_articles\" WHERE \"f_category\" = ?1 AND \"f_score\" >= ?2 ORDER BY \"f_score\" DESC, id DESC LIMIT ?3;";
const sql_search_fts = "SELECT t0.id, t0._created_at, t0._updated_at, t0.\"f_title\", t0.\"f_body\", t0.\"f_category\", t0.\"f_score\", t0.\"f_views\", t0.\"f_published\", t0.\"f_rating\", t0.\"f_author_id\", t0._extra FROM \"_ts_fts_articles\" f INNER JOIN \"col_articles\" t0 ON t0.rowid = f.rowid AND t0.id = f.doc_id WHERE \"_ts_fts_articles\" MATCH ?1 ORDER BY f.rank ASC LIMIT ?2;";
const sql_aggregate_group = "SELECT \"f_category\", COUNT(*), AVG(\"f_score\"), SUM(\"f_views\"), MAX(\"f_rating\") FROM \"col_articles\" GROUP BY \"f_category\" ORDER BY \"f_category\";";

const crockford = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
const reader_pool_size = 8;

pub const Hlc = struct {
    mu: std.Thread.Mutex = .{},
    last_ms: i64 = 0,
    counter: i64 = 0,

    pub fn next(self: *Hlc, now_ms: i64) i64 {
        self.mu.lock();
        defer self.mu.unlock();
        if (now_ms > self.last_ms) {
            self.last_ms = now_ms;
            self.counter = 0;
        } else {
            self.counter += 1;
        }
        return (self.last_ms << 16) | (self.counter & 0xFFFF);
    }
};

pub const UlidGen = struct {
    mu: std.Thread.Mutex = .{},
    seed: [10]u8,
    seq: u64 = 0,

    pub fn init() UlidGen {
        var seed: [10]u8 = undefined;
        std.crypto.random.bytes(&seed);
        return .{ .seed = seed };
    }

    pub fn next(self: *UlidGen, ms: u64) [26]u8 {
        var buf: [26]u8 = undefined;
        buf[0] = crockford[@intCast((ms >> 45) & 31)];
        buf[1] = crockford[@intCast((ms >> 40) & 31)];
        buf[2] = crockford[@intCast((ms >> 35) & 31)];
        buf[3] = crockford[@intCast((ms >> 30) & 31)];
        buf[4] = crockford[@intCast((ms >> 25) & 31)];
        buf[5] = crockford[@intCast((ms >> 20) & 31)];
        buf[6] = crockford[@intCast((ms >> 15) & 31)];
        buf[7] = crockford[@intCast((ms >> 10) & 31)];
        buf[8] = crockford[@intCast((ms >> 5) & 31)];
        buf[9] = crockford[@intCast(ms & 31)];

        self.mu.lock();
        self.seq += 1;
        const s = self.seq;
        var r = self.seed;
        self.mu.unlock();

        r[9] ^= @truncate(s);
        r[8] ^= @truncate(s >> 8);
        r[7] ^= @truncate(s >> 16);
        r[6] ^= @truncate(s >> 24);
        r[5] ^= @truncate(s >> 32);

        buf[10] = crockford[(r[0] & 248) >> 3];
        buf[11] = crockford[((r[0] & 7) << 2) | ((r[1] & 192) >> 6)];
        buf[12] = crockford[(r[1] & 62) >> 1];
        buf[13] = crockford[((r[1] & 1) << 4) | ((r[2] & 240) >> 4)];
        buf[14] = crockford[((r[2] & 15) << 1) | ((r[3] & 128) >> 7)];
        buf[15] = crockford[(r[3] & 124) >> 2];
        buf[16] = crockford[((r[3] & 3) << 3) | ((r[4] & 224) >> 5)];
        buf[17] = crockford[r[4] & 31];
        buf[18] = crockford[(r[5] & 248) >> 3];
        buf[19] = crockford[((r[5] & 7) << 2) | ((r[6] & 192) >> 6)];
        buf[20] = crockford[(r[6] & 62) >> 1];
        buf[21] = crockford[((r[6] & 1) << 4) | ((r[7] & 240) >> 4)];
        buf[22] = crockford[((r[7] & 15) << 1) | ((r[8] & 128) >> 7)];
        buf[23] = crockford[(r[8] & 124) >> 2];
        buf[24] = crockford[((r[8] & 3) << 3) | ((r[9] & 224) >> 5)];
        buf[25] = crockford[r[9] & 31];
        return buf;
    }
};

const WallTime = struct {
    secs: u64,
    nsec: u64,
    ms: i64,
};

fn wallClock() WallTime {
    const ts = std.posix.clock_gettime(.REALTIME) catch unreachable;
    const secs: u64 = @intCast(ts.sec);
    const nsec: u64 = @intCast(ts.nsec);
    const ms: i64 = @as(i64, @intCast(secs)) * 1000 + @as(i64, @intCast(nsec / 1_000_000));
    return .{ .secs = secs, .nsec = nsec, .ms = ms };
}

fn formatTimestamp(buf: *[28]u8, wt: WallTime) []const u8 {
    const sub_100ns: u64 = wt.nsec / 100;
    const es = std.time.epoch.EpochSeconds{ .secs = wt.secs };
    const day = es.getEpochDay().calculateYearDay();
    const md = day.calculateMonthDay();
    const ds = es.getDaySeconds();
    return std.fmt.bufPrint(buf, "{d:0>4}-{d:0>2}-{d:0>2}T{d:0>2}:{d:0>2}:{d:0>2}.{d:0>7}Z", .{
        day.year,
        md.month.numeric(),
        md.day_index + 1,
        ds.getHoursIntoDay(),
        ds.getMinutesIntoHour(),
        ds.getSecondsIntoMinute(),
        sub_100ns,
    }) catch unreachable;
}

pub const AuthorInput = struct {
    name: []const u8,
    email: []const u8,
    region: []const u8,
};

pub const ArticleInput = struct {
    title: []const u8,
    body: []const u8,
    category: []const u8,
    score: i64,
    views: ?i64 = null,
    published: ?bool = null,
    rating: ?f64 = null,
    author_id: []const u8,
};

pub const ArticlePatch = struct {
    score: i64,
    views: i64,
};

fn validateArticle(in: ArticleInput) !void {
    if (in.title.len == 0 or in.title.len > 200 or std.mem.indexOfScalar(u8, in.title, 0) != null) return error.InvalidArticle;
    if (in.body.len == 0 or in.body.len > 2000 or std.mem.indexOfScalar(u8, in.body, 0) != null) return error.InvalidArticle;
    if (in.category.len == 0 or std.mem.indexOfScalar(u8, in.category, 0) != null) return error.InvalidArticle;
    if (in.score < 0) return error.InvalidArticle;
    if (in.views) |v| {
        if (v < 0) return error.InvalidArticle;
    }
    if (in.rating) |r| {
        if (std.math.isNan(r) or std.math.isInf(r) or r < 0 or r > 5) return error.InvalidArticle;
    }
    if (in.author_id.len == 0) return error.InvalidArticle;
}

fn writeJsonString(buf: *std.ArrayList(u8), allocator: std.mem.Allocator, s: []const u8) !void {
    try buf.append(allocator, '"');
    var start: usize = 0;
    for (s, 0..) |c, i| {
        if (c < 0x20 or c == '"' or c == '\\') {
            if (i > start) {
                try buf.appendSlice(allocator, s[start..i]);
            }
            switch (c) {
                '"' => try buf.appendSlice(allocator, "\\\""),
                '\\' => try buf.appendSlice(allocator, "\\\\"),
                0x08 => try buf.appendSlice(allocator, "\\b"),
                0x0c => try buf.appendSlice(allocator, "\\f"),
                '\n' => try buf.appendSlice(allocator, "\\n"),
                '\r' => try buf.appendSlice(allocator, "\\r"),
                '\t' => try buf.appendSlice(allocator, "\\t"),
                else => {
                    const hex = "0123456789abcdef";
                    const esc = [6]u8{ '\\', 'u', '0', '0', hex[c >> 4], hex[c & 0x0f] };
                    try buf.appendSlice(allocator, &esc);
                },
            }
            start = i + 1;
        }
    }
    if (start < s.len) {
        try buf.appendSlice(allocator, s[start..]);
    }
    try buf.append(allocator, '"');
}

fn writeJsonInt(buf: *std.ArrayList(u8), allocator: std.mem.Allocator, v: i64) !void {
    var num_buf: [32]u8 = undefined;
    const s = std.fmt.bufPrint(&num_buf, "{d}", .{v}) catch unreachable;
    try buf.appendSlice(allocator, s);
}

fn writeJsonUsize(buf: *std.ArrayList(u8), allocator: std.mem.Allocator, v: usize) !void {
    var num_buf: [32]u8 = undefined;
    const s = std.fmt.bufPrint(&num_buf, "{d}", .{v}) catch unreachable;
    try buf.appendSlice(allocator, s);
}

fn writeJsonFloat(buf: *std.ArrayList(u8), allocator: std.mem.Allocator, v: f64) !void {
    if (std.math.isNan(v) or std.math.isInf(v)) {
        try buf.appendSlice(allocator, "null");
        return;
    }
    var num_buf: [64]u8 = undefined;
    const s = std.fmt.bufPrint(&num_buf, "{d}", .{v}) catch unreachable;
    try buf.appendSlice(allocator, s);
}

fn writeArticleJson(
    buf: *std.ArrayList(u8),
    allocator: std.mem.Allocator,
    id: []const u8,
    created_at: []const u8,
    updated_at: []const u8,
    title: []const u8,
    body: []const u8,
    category: []const u8,
    score: i64,
    views: i64,
    published: bool,
    rating: ?f64,
    author_id: []const u8,
) !void {
    try buf.appendSlice(allocator, "{\"id\":");
    try writeJsonString(buf, allocator, id);
    try buf.appendSlice(allocator, ",\"createdAt\":");
    try writeJsonString(buf, allocator, created_at);
    try buf.appendSlice(allocator, ",\"updatedAt\":");
    try writeJsonString(buf, allocator, updated_at);
    try buf.appendSlice(allocator, ",\"data\":{\"title\":");
    try writeJsonString(buf, allocator, title);
    try buf.appendSlice(allocator, ",\"body\":");
    try writeJsonString(buf, allocator, body);
    try buf.appendSlice(allocator, ",\"category\":");
    try writeJsonString(buf, allocator, category);
    try buf.appendSlice(allocator, ",\"score\":");
    try writeJsonInt(buf, allocator, score);
    try buf.appendSlice(allocator, ",\"views\":");
    try writeJsonInt(buf, allocator, views);
    try buf.appendSlice(allocator, if (published) ",\"published\":true,\"rating\":" else ",\"published\":false,\"rating\":");
    if (rating) |r| {
        try writeJsonFloat(buf, allocator, r);
    } else {
        try buf.appendSlice(allocator, "null");
    }
    try buf.appendSlice(allocator, ",\"author_id\":");
    try writeJsonString(buf, allocator, author_id);
    try buf.appendSlice(allocator, "}}");
}

fn writeArticleRowJson(buf: *std.ArrayList(u8), allocator: std.mem.Allocator, stmt: *sql.sqlite3_stmt) !void {
    const rating: ?f64 = if (sql.sqlite3_column_type(stmt, 9) != sql.SQLITE_NULL)
        sql.sqlite3_column_double(stmt, 9)
    else
        null;
    try writeArticleJson(
        buf,
        allocator,
        sql.colSlice(stmt, 0),
        sql.colSlice(stmt, 1),
        sql.colSlice(stmt, 2),
        sql.colSlice(stmt, 3),
        sql.colSlice(stmt, 4),
        sql.colSlice(stmt, 5),
        sql.sqlite3_column_int64(stmt, 6),
        sql.sqlite3_column_int64(stmt, 7),
        sql.sqlite3_column_int64(stmt, 8) != 0,
        rating,
        sql.colSlice(stmt, 10),
    );
}

fn buildFtsPrefixQuery(buf: []u8, raw: []const u8) ![]const u8 {
    var pos: usize = 0;
    var tokens = std.mem.tokenizeAny(u8, raw, " \t\r\n");
    var count: usize = 0;
    while (tokens.next()) |tok| {
        if (count > 0) {
            if (pos + 5 > buf.len) return error.QueryTooLong;
            @memcpy(buf[pos .. pos + 5], " AND ");
            pos += 5;
        }
        if (pos + 1 > buf.len) return error.QueryTooLong;
        buf[pos] = '"';
        pos += 1;
        for (tok) |c| {
            if (c == '"') {
                if (pos + 2 > buf.len) return error.QueryTooLong;
                buf[pos] = '"';
                buf[pos + 1] = '"';
                pos += 2;
            } else {
                if (pos + 1 > buf.len) return error.QueryTooLong;
                buf[pos] = c;
                pos += 1;
            }
        }
        if (pos + 2 > buf.len) return error.QueryTooLong;
        buf[pos] = '"';
        buf[pos + 1] = '*';
        pos += 2;
        count += 1;
    }
    if (count == 0) return error.EmptySearchQuery;
    return buf[0..pos];
}

const ReaderConn = struct {
    conn: *sql.SqliteConn,
    stmt_get_article: *sql.sqlite3_stmt,
    stmt_query_filtered: *sql.sqlite3_stmt,
    stmt_search_fts: *sql.sqlite3_stmt,
    stmt_aggregate_group: *sql.sqlite3_stmt,
};

pub const DbHandle = struct {
    allocator: std.mem.Allocator,
    node_id: []const u8,
    write_mu: std.Thread.Mutex = .{},
    writer: *sql.SqliteConn,
    stmt_begin: *sql.sqlite3_stmt,
    stmt_commit: *sql.sqlite3_stmt,
    stmt_rollback: *sql.sqlite3_stmt,
    stmt_insert_author: *sql.sqlite3_stmt,
    stmt_insert_article: *sql.sqlite3_stmt,
    stmt_fts_upsert: *sql.sqlite3_stmt,
    stmt_insert_oplog: *sql.sqlite3_stmt,
    stmt_upsert_doc_ver: *sql.sqlite3_stmt,
    stmt_update_article: *sql.sqlite3_stmt,
    pool_mu: std.Thread.Mutex = .{},
    pool_cond: std.Thread.Condition = .{},
    readers: [reader_pool_size]ReaderConn,
    reader_count: usize,
    local_max_seq: std.atomic.Value(i64) = std.atomic.Value(i64).init(0),
    local_max_hlc: std.atomic.Value(i64) = std.atomic.Value(i64).init(0),
    clock: *Hlc,
    ulids: *UlidGen,

    pub fn open(allocator: std.mem.Allocator, path: []const u8, node_id: []const u8, clock: *Hlc, ulids: *UlidGen) !*DbHandle {
        const writer = try sql.SqliteConn.open(allocator, path, false);
        errdefer writer.close();

        try writer.exec(bootstrap_sql);
        try writer.exec(authors_ddl);
        try writer.exec(articles_ddl);

        const stmt_begin = try writer.prepare(sql_begin);
        const stmt_commit = try writer.prepare(sql_commit);
        const stmt_rollback = try writer.prepare(sql_rollback);
        const stmt_insert_author = try writer.prepare(sql_insert_author);
        const stmt_insert_article = try writer.prepare(sql_insert_article);
        const stmt_fts_upsert = try writer.prepare(sql_fts_upsert);
        const stmt_insert_oplog = try writer.prepare(sql_insert_oplog);
        const stmt_upsert_doc_ver = try writer.prepare(sql_upsert_doc_ver);
        const stmt_update_article = try writer.prepare(sql_update_article);

        const h = try allocator.create(DbHandle);
        h.* = .{
            .allocator = allocator,
            .node_id = node_id,
            .writer = writer,
            .stmt_begin = stmt_begin,
            .stmt_commit = stmt_commit,
            .stmt_rollback = stmt_rollback,
            .stmt_insert_author = stmt_insert_author,
            .stmt_insert_article = stmt_insert_article,
            .stmt_fts_upsert = stmt_fts_upsert,
            .stmt_insert_oplog = stmt_insert_oplog,
            .stmt_upsert_doc_ver = stmt_upsert_doc_ver,
            .stmt_update_article = stmt_update_article,
            .readers = undefined,
            .reader_count = 0,
            .clock = clock,
            .ulids = ulids,
        };
        errdefer {
            for (0..h.reader_count) |i| {
                h.readers[i].conn.close();
            }
            allocator.destroy(h);
        }

        for (0..reader_pool_size) |i| {
            const rconn = try sql.SqliteConn.open(allocator, path, true);
            errdefer rconn.close();
            const stmt_get = try rconn.prepare(sql_get_article);
            const stmt_query = try rconn.prepare(sql_query_filtered);
            const stmt_search = try rconn.prepare(sql_search_fts);
            const stmt_agg = try rconn.prepare(sql_aggregate_group);
            h.readers[i] = .{
                .conn = rconn,
                .stmt_get_article = stmt_get,
                .stmt_query_filtered = stmt_query,
                .stmt_search_fts = stmt_search,
                .stmt_aggregate_group = stmt_agg,
            };
            h.reader_count = i + 1;
        }
        return h;
    }

    pub fn close(self: *DbHandle) void {
        for (0..self.reader_count) |i| {
            self.readers[i].conn.close();
        }
        self.writer.close();
        self.allocator.destroy(self);
    }

    fn acquireReader(self: *DbHandle) ReaderConn {
        self.pool_mu.lock();
        defer self.pool_mu.unlock();
        while (self.reader_count == 0) {
            self.pool_cond.wait(&self.pool_mu);
        }
        self.reader_count -= 1;
        return self.readers[self.reader_count];
    }

    fn releaseReader(self: *DbHandle, r: ReaderConn) void {
        self.pool_mu.lock();
        self.readers[self.reader_count] = r;
        self.reader_count += 1;
        self.pool_cond.signal();
        self.pool_mu.unlock();
    }

    fn beginTx(self: *DbHandle) !void {
        const rc = sql.sqlite3_step(self.stmt_begin);
        _ = sql.sqlite3_reset(self.stmt_begin);
        if (rc != sql.SQLITE_DONE) return error.BeginTxFailed;
    }

    fn commitTx(self: *DbHandle) !void {
        const rc = sql.sqlite3_step(self.stmt_commit);
        _ = sql.sqlite3_reset(self.stmt_commit);
        if (rc != sql.SQLITE_DONE) return error.CommitTxFailed;
    }

    fn rollbackTx(self: *DbHandle) void {
        _ = sql.sqlite3_step(self.stmt_rollback);
        _ = sql.sqlite3_reset(self.stmt_rollback);
    }

    fn trackWatermark(self: *DbHandle, seq: i64, hlc: i64) void {
        _ = self.local_max_seq.fetchMax(seq, .release);
        _ = self.local_max_hlc.fetchMax(hlc, .release);
    }

    fn appendOpLog(self: *DbHandle, collection: []const u8, kind: []const u8, doc_id: []const u8, payload: []const u8, now: []const u8, now_ms: u64, hlc: i64) !i64 {
        const op_stmt = self.stmt_insert_oplog;
        const op_id = self.ulids.next(now_ms);
        sql.bindText(op_stmt, 1, &op_id);
        sql.bindText(op_stmt, 2, self.node_id);
        _ = sql.sqlite3_bind_int64(op_stmt, 3, hlc);
        sql.bindText(op_stmt, 4, kind);
        sql.bindText(op_stmt, 5, collection);
        sql.bindText(op_stmt, 6, doc_id);
        sql.bindText(op_stmt, 7, payload);
        sql.bindText(op_stmt, 8, now);
        const rc = sql.sqlite3_step(op_stmt);
        _ = sql.sqlite3_reset(op_stmt);
        if (rc != sql.SQLITE_DONE) return error.OpLogInsertFailed;
        const seq = sql.sqlite3_last_insert_rowid(self.writer.db);

        const ver_stmt = self.stmt_upsert_doc_ver;
        sql.bindText(ver_stmt, 1, collection);
        sql.bindText(ver_stmt, 2, doc_id);
        _ = sql.sqlite3_bind_int64(ver_stmt, 3, hlc);
        sql.bindText(ver_stmt, 4, self.node_id);
        _ = sql.sqlite3_bind_int64(ver_stmt, 5, 0);
        const vrc = sql.sqlite3_step(ver_stmt);
        _ = sql.sqlite3_reset(ver_stmt);
        if (vrc != sql.SQLITE_DONE) return error.DocVersionUpsertFailed;
        return seq;
    }

    pub fn insertAuthor(self: *DbHandle, raw: []const u8) ![26]u8 {
        if (!std.unicode.utf8ValidateSlice(raw)) return error.InvalidUtf8;
        var stack_fb = std.heap.stackFallback(1024, self.allocator);
        var arena = std.heap.ArenaAllocator.init(stack_fb.get());
        defer arena.deinit();
        const in = try std.json.parseFromSliceLeaky(AuthorInput, arena.allocator(), raw, .{ .ignore_unknown_fields = true });

        self.write_mu.lock();
        defer self.write_mu.unlock();

        const wt = wallClock();
        var ts_buf: [28]u8 = undefined;
        const now = formatTimestamp(&ts_buf, wt);
        const id = self.ulids.next(@intCast(wt.ms));
        const hlc = self.clock.next(wt.ms);

        try self.beginTx();
        errdefer self.rollbackTx();

        const stmt = self.stmt_insert_author;
        sql.bindText(stmt, 1, &id);
        sql.bindText(stmt, 2, now);
        sql.bindText(stmt, 3, now);
        sql.bindText(stmt, 4, in.name);
        sql.bindText(stmt, 5, in.email);
        sql.bindText(stmt, 6, in.region);
        const rc = sql.sqlite3_step(stmt);
        _ = sql.sqlite3_reset(stmt);
        if (rc != sql.SQLITE_DONE) return error.InsertAuthorFailed;

        const seq = try self.appendOpLog("authors", "doc_insert", &id, raw, now, @intCast(wt.ms), hlc);
        self.trackWatermark(seq, hlc);
        try self.commitTx();
        return id;
    }

    pub const InsertResult = struct {
        id: [26]u8,
        bytes_len: usize,
    };

    pub fn insertArticle(self: *DbHandle, raw: []const u8, out_buf: *std.ArrayList(u8)) !InsertResult {
        if (!std.unicode.utf8ValidateSlice(raw)) return error.InvalidUtf8;
        var stack_fb = std.heap.stackFallback(4096, self.allocator);
        var arena = std.heap.ArenaAllocator.init(stack_fb.get());
        defer arena.deinit();

        const in = try std.json.parseFromSliceLeaky(ArticleInput, arena.allocator(), raw, .{ .ignore_unknown_fields = true });
        try validateArticle(in);

        const views = in.views orelse 0;
        const pub_flag = in.published orelse true;
        const pub_int: i64 = if (pub_flag) 1 else 0;

        var fts_stack: [2560]u8 = undefined;
        @memcpy(fts_stack[0..in.title.len], in.title);
        fts_stack[in.title.len] = '\n';
        @memcpy(fts_stack[in.title.len + 1 .. in.title.len + 1 + in.body.len], in.body);
        const fts_text = fts_stack[0 .. in.title.len + 1 + in.body.len];

        self.write_mu.lock();
        defer self.write_mu.unlock();

        const wt = wallClock();
        var ts_buf: [28]u8 = undefined;
        const now = formatTimestamp(&ts_buf, wt);
        const id = self.ulids.next(@intCast(wt.ms));
        const hlc = self.clock.next(wt.ms);

        try self.beginTx();
        errdefer self.rollbackTx();

        const stmt = self.stmt_insert_article;
        sql.bindText(stmt, 1, &id);
        sql.bindText(stmt, 2, now);
        sql.bindText(stmt, 3, now);
        sql.bindText(stmt, 4, in.title);
        sql.bindText(stmt, 5, in.body);
        sql.bindText(stmt, 6, in.category);
        _ = sql.sqlite3_bind_int64(stmt, 7, in.score);
        _ = sql.sqlite3_bind_int64(stmt, 8, views);
        _ = sql.sqlite3_bind_int64(stmt, 9, pub_int);
        if (in.rating) |r| {
            _ = sql.sqlite3_bind_double(stmt, 10, r);
        } else {
            _ = sql.sqlite3_bind_null(stmt, 10);
        }
        sql.bindText(stmt, 11, in.author_id);
        sql.bindText(stmt, 12, "{}");

        var rc = sql.sqlite3_step(stmt);
        _ = sql.sqlite3_reset(stmt);
        if (rc != sql.SQLITE_DONE) return error.InsertArticleFailed;
        const rowid = sql.sqlite3_last_insert_rowid(self.writer.db);

        const fts_stmt = self.stmt_fts_upsert;
        _ = sql.sqlite3_bind_int64(fts_stmt, 1, rowid);
        sql.bindText(fts_stmt, 2, &id);
        sql.bindText(fts_stmt, 3, fts_text);
        rc = sql.sqlite3_step(fts_stmt);
        _ = sql.sqlite3_reset(fts_stmt);
        if (rc != sql.SQLITE_DONE) return error.FtsUpsertFailed;

        out_buf.clearRetainingCapacity();
        try writeArticleJson(
            out_buf,
            self.allocator,
            &id,
            now,
            now,
            in.title,
            in.body,
            in.category,
            in.score,
            views,
            pub_flag,
            in.rating,
            in.author_id,
        );
        const seq = try self.appendOpLog("articles", "doc_insert", &id, out_buf.items, now, @intCast(wt.ms), hlc);
        self.trackWatermark(seq, hlc);
        try self.commitTx();
        return .{ .id = id, .bytes_len = out_buf.items.len };
    }

    pub fn bulkInsertArticles(self: *DbHandle, payloads: []const []const u8, out_ids: [][26]u8, out_buf: *std.ArrayList(u8)) !usize {
        var arena = std.heap.ArenaAllocator.init(self.allocator);
        defer arena.deinit();
        const aa = arena.allocator();

        const inputs = try aa.alloc(ArticleInput, payloads.len);
        for (payloads, 0..) |raw, i| {
            if (!std.unicode.utf8ValidateSlice(raw)) return error.InvalidUtf8;
            inputs[i] = try std.json.parseFromSliceLeaky(ArticleInput, aa, raw, .{ .ignore_unknown_fields = true });
            try validateArticle(inputs[i]);
        }

        self.write_mu.lock();
        defer self.write_mu.unlock();

        const wt = wallClock();
        var ts_buf: [28]u8 = undefined;
        const now = formatTimestamp(&ts_buf, wt);

        out_buf.clearRetainingCapacity();
        try out_buf.appendSlice(self.allocator, "{\"results\":[");

        try self.beginTx();
        errdefer self.rollbackTx();

        const stmt = self.stmt_insert_article;
        const fts_stmt = self.stmt_fts_upsert;

        var fts_stack: [2560]u8 = undefined;
        var max_seq: i64 = 0;
        var max_hlc: i64 = 0;

        for (inputs, 0..) |in, i| {
            out_ids[i] = self.ulids.next(@intCast(wt.ms));
            const id_slice = out_ids[i][0..];
            const hlc = self.clock.next(wt.ms);
            const views = in.views orelse 0;
            const pub_flag = in.published orelse true;
            const pub_int: i64 = if (pub_flag) 1 else 0;

            sql.bindText(stmt, 1, id_slice);
            sql.bindText(stmt, 2, now);
            sql.bindText(stmt, 3, now);
            sql.bindText(stmt, 4, in.title);
            sql.bindText(stmt, 5, in.body);
            sql.bindText(stmt, 6, in.category);
            _ = sql.sqlite3_bind_int64(stmt, 7, in.score);
            _ = sql.sqlite3_bind_int64(stmt, 8, views);
            _ = sql.sqlite3_bind_int64(stmt, 9, pub_int);
            if (in.rating) |r| {
                _ = sql.sqlite3_bind_double(stmt, 10, r);
            } else {
                _ = sql.sqlite3_bind_null(stmt, 10);
            }
            sql.bindText(stmt, 11, in.author_id);
            sql.bindText(stmt, 12, "{}");

            var rc = sql.sqlite3_step(stmt);
            _ = sql.sqlite3_reset(stmt);
            if (rc != sql.SQLITE_DONE) return error.BulkInsertFailed;
            const rowid = sql.sqlite3_last_insert_rowid(self.writer.db);

            @memcpy(fts_stack[0..in.title.len], in.title);
            fts_stack[in.title.len] = '\n';
            @memcpy(fts_stack[in.title.len + 1 .. in.title.len + 1 + in.body.len], in.body);
            const fts_text = fts_stack[0 .. in.title.len + 1 + in.body.len];

            _ = sql.sqlite3_bind_int64(fts_stmt, 1, rowid);
            sql.bindText(fts_stmt, 2, id_slice);
            sql.bindText(fts_stmt, 3, fts_text);
            rc = sql.sqlite3_step(fts_stmt);
            _ = sql.sqlite3_reset(fts_stmt);
            if (rc != sql.SQLITE_DONE) return error.BulkFtsFailed;

            if (i > 0) {
                try out_buf.append(self.allocator, ',');
            }
            try out_buf.appendSlice(self.allocator, "{\"op\":\"Create\",\"collection\":\"articles\",\"id\":");
            try writeJsonString(out_buf, self.allocator, id_slice);
            try out_buf.appendSlice(self.allocator, ",\"document\":");
            const doc_start = out_buf.items.len;
            try writeArticleJson(
                out_buf,
                self.allocator,
                id_slice,
                now,
                now,
                in.title,
                in.body,
                in.category,
                in.score,
                views,
                pub_flag,
                in.rating,
                in.author_id,
            );
            const doc_json = out_buf.items[doc_start..];
            const seq = try self.appendOpLog("articles", "doc_insert", id_slice, doc_json, now, @intCast(wt.ms), hlc);
            try out_buf.append(self.allocator, '}');
            if (seq > max_seq) max_seq = seq;
            if (hlc > max_hlc) max_hlc = hlc;
        }

        try out_buf.appendSlice(self.allocator, "]}");
        self.trackWatermark(max_seq, max_hlc);
        try self.commitTx();
        return out_buf.items.len;
    }

    pub fn getArticle(self: *DbHandle, id: []const u8, out_buf: *std.ArrayList(u8)) !usize {
        const r = self.acquireReader();
        defer self.releaseReader(r);

        const stmt = r.stmt_get_article;
        sql.bindText(stmt, 1, id);
        const rc = sql.sqlite3_step(stmt);
        if (rc != sql.SQLITE_ROW) {
            _ = sql.sqlite3_reset(stmt);
            return error.NotFound;
        }
        out_buf.clearRetainingCapacity();
        writeArticleRowJson(out_buf, self.allocator, stmt) catch |err| {
            _ = sql.sqlite3_reset(stmt);
            return err;
        };
        _ = sql.sqlite3_reset(stmt);
        return out_buf.items.len;
    }

    pub fn updateArticlePartial(self: *DbHandle, id: []const u8, raw: []const u8, out_buf: *std.ArrayList(u8)) !usize {
        if (!std.unicode.utf8ValidateSlice(raw)) return error.InvalidUtf8;
        var stack_fb = std.heap.stackFallback(1024, self.allocator);
        var arena = std.heap.ArenaAllocator.init(stack_fb.get());
        defer arena.deinit();

        const patch = try std.json.parseFromSliceLeaky(ArticlePatch, arena.allocator(), raw, .{ .ignore_unknown_fields = true });
        if (patch.score < 0 or patch.views < 0) return error.InvalidPatch;

        self.write_mu.lock();
        defer self.write_mu.unlock();

        const wt = wallClock();
        var ts_buf: [28]u8 = undefined;
        const now = formatTimestamp(&ts_buf, wt);
        const hlc = self.clock.next(wt.ms);

        try self.beginTx();
        errdefer self.rollbackTx();

        const stmt = self.stmt_update_article;
        sql.bindText(stmt, 1, now);
        _ = sql.sqlite3_bind_int64(stmt, 2, patch.score);
        _ = sql.sqlite3_bind_int64(stmt, 3, patch.views);
        sql.bindText(stmt, 4, id);

        var rc = sql.sqlite3_step(stmt);
        if (rc != sql.SQLITE_ROW) {
            _ = sql.sqlite3_reset(stmt);
            return error.NotFound;
        }
        const rating: ?f64 = if (sql.sqlite3_column_type(stmt, 6) != sql.SQLITE_NULL)
            sql.sqlite3_column_double(stmt, 6)
        else
            null;
        out_buf.clearRetainingCapacity();
        writeArticleJson(
            out_buf,
            self.allocator,
            id,
            sql.colSlice(stmt, 1),
            now,
            sql.colSlice(stmt, 2),
            sql.colSlice(stmt, 3),
            sql.colSlice(stmt, 4),
            patch.score,
            patch.views,
            sql.sqlite3_column_int64(stmt, 5) != 0,
            rating,
            sql.colSlice(stmt, 7),
        ) catch |err| {
            _ = sql.sqlite3_reset(stmt);
            return err;
        };
        rc = sql.sqlite3_step(stmt);
        _ = sql.sqlite3_reset(stmt);
        if (rc != sql.SQLITE_DONE) return error.UpdateFailed;

        const seq = try self.appendOpLog("articles", "doc_update", id, out_buf.items, now, @intCast(wt.ms), hlc);
        self.trackWatermark(seq, hlc);
        try self.commitTx();
        return out_buf.items.len;
    }

    pub const ListResult = struct {
        bytes_len: usize,
        count: usize,
    };

    pub fn queryFilteredSort(self: *DbHandle, category: []const u8, min_score: i64, limit: usize, out_buf: *std.ArrayList(u8)) !ListResult {
        const r = self.acquireReader();
        defer self.releaseReader(r);

        const stmt = r.stmt_query_filtered;
        sql.bindText(stmt, 1, category);
        _ = sql.sqlite3_bind_int64(stmt, 2, min_score);
        _ = sql.sqlite3_bind_int64(stmt, 3, @intCast(limit));

        out_buf.clearRetainingCapacity();
        try out_buf.appendSlice(self.allocator, "{\"items\":[");

        var count: usize = 0;
        while (true) {
            const rc = sql.sqlite3_step(stmt);
            if (rc == sql.SQLITE_ROW) {
                if (count > 0) {
                    out_buf.append(self.allocator, ',') catch |err| {
                        _ = sql.sqlite3_reset(stmt);
                        return err;
                    };
                }
                writeArticleRowJson(out_buf, self.allocator, stmt) catch |err| {
                    _ = sql.sqlite3_reset(stmt);
                    return err;
                };
                count += 1;
                continue;
            }
            _ = sql.sqlite3_reset(stmt);
            if (rc != sql.SQLITE_DONE) return error.QueryFailed;
            break;
        }
        try out_buf.appendSlice(self.allocator, "],\"total\":-1,\"limit\":");
        try writeJsonUsize(out_buf, self.allocator, limit);
        try out_buf.appendSlice(self.allocator, ",\"offset\":0}");
        return .{ .bytes_len = out_buf.items.len, .count = count };
    }

    pub fn searchFts(self: *DbHandle, query: []const u8, limit: usize, out_buf: *std.ArrayList(u8)) !ListResult {
        var fts_q_buf: [256]u8 = undefined;
        const fts_query = try buildFtsPrefixQuery(&fts_q_buf, query);

        const r = self.acquireReader();
        defer self.releaseReader(r);

        const stmt = r.stmt_search_fts;
        sql.bindText(stmt, 1, fts_query);
        _ = sql.sqlite3_bind_int64(stmt, 2, @intCast(limit));

        out_buf.clearRetainingCapacity();
        try out_buf.appendSlice(self.allocator, "{\"items\":[");

        var count: usize = 0;
        while (true) {
            const rc = sql.sqlite3_step(stmt);
            if (rc == sql.SQLITE_ROW) {
                if (count > 0) {
                    out_buf.append(self.allocator, ',') catch |err| {
                        _ = sql.sqlite3_reset(stmt);
                        return err;
                    };
                }
                writeArticleRowJson(out_buf, self.allocator, stmt) catch |err| {
                    _ = sql.sqlite3_reset(stmt);
                    return err;
                };
                count += 1;
                continue;
            }
            _ = sql.sqlite3_reset(stmt);
            if (rc != sql.SQLITE_DONE) return error.SearchFailed;
            break;
        }
        try out_buf.appendSlice(self.allocator, "],\"total\":-1,\"limit\":");
        try writeJsonUsize(out_buf, self.allocator, limit);
        try out_buf.appendSlice(self.allocator, ",\"offset\":0}");
        return .{ .bytes_len = out_buf.items.len, .count = count };
    }

    pub fn aggregateGroupBy(self: *DbHandle, out_buf: *std.ArrayList(u8)) !ListResult {
        const r = self.acquireReader();
        defer self.releaseReader(r);

        const stmt = r.stmt_aggregate_group;

        out_buf.clearRetainingCapacity();
        try out_buf.appendSlice(self.allocator, "{\"rows\":[");

        var count: usize = 0;
        while (true) {
            const rc = sql.sqlite3_step(stmt);
            if (rc == sql.SQLITE_ROW) {
                if (count > 0) {
                    out_buf.append(self.allocator, ',') catch |err| {
                        _ = sql.sqlite3_reset(stmt);
                        return err;
                    };
                }
                writeAggRowJson(out_buf, self.allocator, stmt) catch |err| {
                    _ = sql.sqlite3_reset(stmt);
                    return err;
                };
                count += 1;
                continue;
            }
            _ = sql.sqlite3_reset(stmt);
            if (rc != sql.SQLITE_DONE) return error.AggregateFailed;
            break;
        }
        try out_buf.appendSlice(self.allocator, "]}");
        return .{ .bytes_len = out_buf.items.len, .count = count };
    }
};

fn writeAggRowJson(buf: *std.ArrayList(u8), allocator: std.mem.Allocator, stmt: *sql.sqlite3_stmt) !void {
    try buf.appendSlice(allocator, "{\"category\":");
    try writeJsonString(buf, allocator, sql.colSlice(stmt, 0));
    try buf.appendSlice(allocator, ",\"count\":");
    try writeJsonInt(buf, allocator, sql.sqlite3_column_int64(stmt, 1));
    try buf.appendSlice(allocator, ",\"avg_score\":");
    try writeJsonFloat(buf, allocator, sql.sqlite3_column_double(stmt, 2));
    try buf.appendSlice(allocator, ",\"sum_views\":");
    try writeJsonInt(buf, allocator, sql.sqlite3_column_int64(stmt, 3));
    try buf.appendSlice(allocator, ",\"max_rating\":");
    try writeJsonFloat(buf, allocator, sql.sqlite3_column_double(stmt, 4));
    try buf.append(allocator, '}');
}
