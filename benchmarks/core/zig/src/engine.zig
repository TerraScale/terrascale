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
    \\CREATE INDEX IF NOT EXISTS idx_ts_oplog_collection_kind ON _ts_oplog (collection, kind);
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
    \\CREATE INDEX IF NOT EXISTS "idx_articles_by_category_score" ON "col_articles" ("f_category", "f_score");
    \\CREATE INDEX IF NOT EXISTS "idx_articles_by_author" ON "col_articles" ("f_author_id");
    \\CREATE VIRTUAL TABLE IF NOT EXISTS "_ts_fts_articles" USING fts5(doc_id UNINDEXED, content);
;

const sql_insert_author = "INSERT INTO \"col_authors\" (id, _created_at, _updated_at, \"f_name\", \"f_email\", \"f_region\") VALUES (?1, ?2, ?3, ?4, ?5, ?6);";
const sql_insert_article = "INSERT INTO \"col_articles\" (id, _created_at, _updated_at, \"f_title\", \"f_body\", \"f_category\", \"f_score\", \"f_views\", \"f_published\", \"f_rating\", \"f_author_id\", _extra) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12) RETURNING rowid;";
const sql_fts_upsert = "INSERT OR REPLACE INTO \"_ts_fts_articles\" (rowid, doc_id, content) VALUES (?1, ?2, ?3);";
const sql_insert_oplog = "INSERT INTO _ts_oplog (op_id, origin_node, hlc, kind, collection, doc_id, payload, created_at, epoch_hlc, epoch_origin) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, NULL, NULL);";
const sql_upsert_doc_ver = "INSERT INTO _ts_doc_versions (collection, doc_id, hlc, origin_node, deleted) VALUES (?1, ?2, ?3, ?4, ?5) ON CONFLICT(collection, doc_id) DO UPDATE SET hlc = excluded.hlc, origin_node = excluded.origin_node, deleted = excluded.deleted;";
const sql_upsert_watermark = "INSERT INTO _ts_origin_watermarks (origin_node, max_seq, max_hlc, updated_at) VALUES (?1, ?2, ?3, ?4) ON CONFLICT(origin_node) DO UPDATE SET max_seq = MAX(max_seq, excluded.max_seq), max_hlc = MAX(max_hlc, excluded.max_hlc), updated_at = excluded.updated_at;";
const sql_get_article = "SELECT id, _created_at, _updated_at, \"f_title\", \"f_body\", \"f_category\", \"f_score\", \"f_views\", \"f_published\", \"f_rating\", \"f_author_id\", _extra FROM \"col_articles\" WHERE id = ?1 LIMIT 1;";
const sql_update_article = "UPDATE \"col_articles\" SET _updated_at = ?1, \"f_score\" = ?2, \"f_views\" = ?3 WHERE id = ?4 RETURNING rowid, _created_at, \"f_title\", \"f_body\", \"f_category\", \"f_published\", \"f_rating\", \"f_author_id\", _extra;";
const sql_query_filtered = "SELECT id, _created_at, _updated_at, \"f_title\", \"f_body\", \"f_category\", \"f_score\", \"f_views\", \"f_published\", \"f_rating\", \"f_author_id\", _extra FROM \"col_articles\" WHERE \"f_category\" = ?1 AND \"f_score\" >= ?2 ORDER BY \"f_score\" DESC LIMIT ?3;";
const sql_search_fts = "SELECT t0.id, t0._created_at, t0._updated_at, t0.\"f_title\", t0.\"f_body\", t0.\"f_category\", t0.\"f_score\", t0.\"f_views\", t0.\"f_published\", t0.\"f_rating\", t0.\"f_author_id\", t0._extra FROM \"_ts_fts_articles\" f INNER JOIN \"col_articles\" t0 ON t0.rowid = f.rowid AND t0.id = f.doc_id WHERE \"_ts_fts_articles\" MATCH ?1 ORDER BY bm25(\"_ts_fts_articles\") LIMIT ?2;";
const sql_aggregate_group = "SELECT \"f_category\", COUNT(*), AVG(\"f_score\"), SUM(\"f_views\"), MAX(\"f_rating\") FROM \"col_articles\" GROUP BY \"f_category\";";

const crockford = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
const reader_pool_size = 12;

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

fn formatTimestamp(buf: *[28]u8, epoch_ns: i128) []const u8 {
    const secs_total: u64 = @intCast(@divTrunc(epoch_ns, 1_000_000_000));
    const sub_100ns: u64 = @intCast(@divTrunc(@mod(epoch_ns, 1_000_000_000), 100));
    const es = std.time.epoch.EpochSeconds{ .secs = secs_total };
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

pub const ArticleData = struct {
    title: []const u8,
    body: []const u8,
    category: []const u8,
    score: i64,
    views: i64,
    published: bool,
    rating: ?f64,
    author_id: []const u8,
};

pub const StoredArticle = struct {
    id: []const u8,
    createdAt: []const u8,
    updatedAt: []const u8,
    data: ArticleData,
};

pub const QueryResp = struct {
    items: []const StoredArticle,
    total: i64,
    limit: usize,
    offset: usize,
};

pub const AggRow = struct {
    category: []const u8,
    count: i64,
    avg_score: f64,
    sum_views: i64,
    max_rating: f64,
};

pub const AggResp = struct {
    rows: []const AggRow,
};

pub const TxResultItem = struct {
    op: []const u8,
    collection: []const u8,
    id: []const u8,
    document: StoredArticle,
};

pub const TxResp = struct {
    results: []const TxResultItem,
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

pub const DbHandle = struct {
    allocator: std.mem.Allocator,
    node_id: []const u8,
    write_mu: std.Thread.Mutex = .{},
    writer: *sql.SqliteConn,
    pool_mu: std.Thread.Mutex = .{},
    pool_cond: std.Thread.Condition = .{},
    readers: [reader_pool_size]*sql.SqliteConn,
    reader_count: usize,
    clock: *Hlc,
    ulids: *UlidGen,

    pub fn open(allocator: std.mem.Allocator, path: []const u8, node_id: []const u8, clock: *Hlc, ulids: *UlidGen) !*DbHandle {
        const writer = try sql.SqliteConn.open(allocator, path, false);
        errdefer writer.close();

        try writer.exec(bootstrap_sql);
        try writer.exec(authors_ddl);
        try writer.exec(articles_ddl);

        const h = try allocator.create(DbHandle);
        h.* = .{
            .allocator = allocator,
            .node_id = node_id,
            .writer = writer,
            .readers = undefined,
            .reader_count = 0,
            .clock = clock,
            .ulids = ulids,
        };
        errdefer h.close();

        for (0..reader_pool_size) |i| {
            h.readers[i] = try sql.SqliteConn.open(allocator, path, true);
            h.reader_count = i + 1;
        }
        return h;
    }

    pub fn close(self: *DbHandle) void {
        for (0..self.reader_count) |i| {
            self.readers[i].close();
        }
        self.writer.close();
        self.allocator.destroy(self);
    }

    fn acquireReader(self: *DbHandle) *sql.SqliteConn {
        self.pool_mu.lock();
        defer self.pool_mu.unlock();
        while (self.reader_count == 0) {
            self.pool_cond.wait(&self.pool_mu);
        }
        self.reader_count -= 1;
        return self.readers[self.reader_count];
    }

    fn releaseReader(self: *DbHandle, conn: *sql.SqliteConn) void {
        self.pool_mu.lock();
        self.readers[self.reader_count] = conn;
        self.reader_count += 1;
        self.pool_cond.signal();
        self.pool_mu.unlock();
    }

    fn appendOpLog(self: *DbHandle, collection: []const u8, kind: []const u8, doc_id: []const u8, payload: []const u8, now: []const u8, now_ms: u64, hlc: i64) !i64 {
        const op_stmt = try self.writer.prepare(sql_insert_oplog);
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

        const ver_stmt = try self.writer.prepare(sql_upsert_doc_ver);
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

    fn upsertWatermark(self: *DbHandle, max_seq: i64, max_hlc: i64, now: []const u8) !void {
        const wm_stmt = try self.writer.prepare(sql_upsert_watermark);
        sql.bindText(wm_stmt, 1, self.node_id);
        _ = sql.sqlite3_bind_int64(wm_stmt, 2, max_seq);
        _ = sql.sqlite3_bind_int64(wm_stmt, 3, max_hlc);
        sql.bindText(wm_stmt, 4, now);
        const rc = sql.sqlite3_step(wm_stmt);
        _ = sql.sqlite3_reset(wm_stmt);
        if (rc != sql.SQLITE_DONE) return error.WatermarkUpsertFailed;
    }

    pub fn insertAuthor(self: *DbHandle, raw: []const u8) ![26]u8 {
        if (!std.unicode.utf8ValidateSlice(raw)) return error.InvalidUtf8;
        const parsed = try std.json.parseFromSlice(AuthorInput, self.allocator, raw, .{ .ignore_unknown_fields = true });
        defer parsed.deinit();
        const in = parsed.value;

        self.write_mu.lock();
        defer self.write_mu.unlock();

        const now_ns = std.time.nanoTimestamp();
        const now_ms: i64 = @intCast(@divTrunc(now_ns, 1_000_000));
        var ts_buf: [28]u8 = undefined;
        const now = formatTimestamp(&ts_buf, now_ns);
        const id = self.ulids.next(@intCast(now_ms));
        const hlc = self.clock.next(now_ms);

        try self.writer.exec("BEGIN IMMEDIATE;");
        errdefer self.writer.exec("ROLLBACK;") catch {};

        const stmt = try self.writer.prepare(sql_insert_author);
        sql.bindText(stmt, 1, &id);
        sql.bindText(stmt, 2, now);
        sql.bindText(stmt, 3, now);
        sql.bindText(stmt, 4, in.name);
        sql.bindText(stmt, 5, in.email);
        sql.bindText(stmt, 6, in.region);
        const rc = sql.sqlite3_step(stmt);
        _ = sql.sqlite3_reset(stmt);
        if (rc != sql.SQLITE_DONE) return error.InsertAuthorFailed;

        const seq = try self.appendOpLog("authors", "doc.insert", &id, raw, now, @intCast(now_ms), hlc);
        try self.upsertWatermark(seq, hlc, now);
        try self.writer.exec("COMMIT;");
        return id;
    }

    pub const InsertResult = struct {
        id: [26]u8,
        bytes_len: usize,
    };

    pub fn insertArticle(self: *DbHandle, raw: []const u8) !InsertResult {
        if (!std.unicode.utf8ValidateSlice(raw)) return error.InvalidUtf8;
        var arena = std.heap.ArenaAllocator.init(self.allocator);
        defer arena.deinit();
        const aa = arena.allocator();

        const in = try std.json.parseFromSliceLeaky(ArticleInput, aa, raw, .{ .ignore_unknown_fields = true });
        try validateArticle(in);

        const views = in.views orelse 0;
        const pub_flag = in.published orelse true;
        const pub_int: i64 = if (pub_flag) 1 else 0;

        self.write_mu.lock();
        defer self.write_mu.unlock();

        const now_ns = std.time.nanoTimestamp();
        const now_ms: i64 = @intCast(@divTrunc(now_ns, 1_000_000));
        var ts_buf: [28]u8 = undefined;
        const now = formatTimestamp(&ts_buf, now_ns);
        const id = self.ulids.next(@intCast(now_ms));
        const hlc = self.clock.next(now_ms);

        try self.writer.exec("BEGIN IMMEDIATE;");
        errdefer self.writer.exec("ROLLBACK;") catch {};

        const stmt = try self.writer.prepare(sql_insert_article);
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
        var rowid: i64 = 0;
        if (rc == sql.SQLITE_ROW) {
            rowid = sql.sqlite3_column_int64(stmt, 0);
            rc = sql.sqlite3_step(stmt);
        }
        _ = sql.sqlite3_reset(stmt);
        if (rc != sql.SQLITE_DONE) return error.InsertArticleFailed;

        const fts_text = try std.fmt.allocPrint(aa, "{s}\n{s}", .{ in.title, in.body });
        const fts_stmt = try self.writer.prepare(sql_fts_upsert);
        _ = sql.sqlite3_bind_int64(fts_stmt, 1, rowid);
        sql.bindText(fts_stmt, 2, &id);
        sql.bindText(fts_stmt, 3, fts_text);
        rc = sql.sqlite3_step(fts_stmt);
        _ = sql.sqlite3_reset(fts_stmt);
        if (rc != sql.SQLITE_DONE) return error.FtsUpsertFailed;

        const doc = StoredArticle{
            .id = &id,
            .createdAt = now,
            .updatedAt = now,
            .data = .{
                .title = in.title,
                .body = in.body,
                .category = in.category,
                .score = in.score,
                .views = views,
                .published = pub_flag,
                .rating = in.rating,
                .author_id = in.author_id,
            },
        };
        const out_json = try std.json.Stringify.valueAlloc(aa, doc, .{});
        const seq = try self.appendOpLog("articles", "doc.insert", &id, out_json, now, @intCast(now_ms), hlc);
        try self.upsertWatermark(seq, hlc, now);
        try self.writer.exec("COMMIT;");
        return .{ .id = id, .bytes_len = out_json.len };
    }

    pub fn bulkInsertArticles(self: *DbHandle, payloads: []const []const u8, out_ids: [][26]u8) !usize {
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

        const now_ns = std.time.nanoTimestamp();
        const now_ms: i64 = @intCast(@divTrunc(now_ns, 1_000_000));
        var ts_buf: [28]u8 = undefined;
        const now = formatTimestamp(&ts_buf, now_ns);

        try self.writer.exec("BEGIN IMMEDIATE;");
        errdefer self.writer.exec("ROLLBACK;") catch {};

        const stmt = try self.writer.prepare(sql_insert_article);
        const fts_stmt = try self.writer.prepare(sql_fts_upsert);

        const items = try aa.alloc(TxResultItem, inputs.len);
        var max_seq: i64 = 0;
        var max_hlc: i64 = 0;

        for (inputs, 0..) |in, i| {
            out_ids[i] = self.ulids.next(@intCast(now_ms));
            const id_slice = out_ids[i][0..];
            const hlc = self.clock.next(now_ms);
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
            var rowid: i64 = 0;
            if (rc == sql.SQLITE_ROW) {
                rowid = sql.sqlite3_column_int64(stmt, 0);
                rc = sql.sqlite3_step(stmt);
            }
            _ = sql.sqlite3_reset(stmt);
            if (rc != sql.SQLITE_DONE) return error.BulkInsertFailed;

            const fts_text = try std.fmt.allocPrint(aa, "{s}\n{s}", .{ in.title, in.body });
            _ = sql.sqlite3_bind_int64(fts_stmt, 1, rowid);
            sql.bindText(fts_stmt, 2, id_slice);
            sql.bindText(fts_stmt, 3, fts_text);
            rc = sql.sqlite3_step(fts_stmt);
            _ = sql.sqlite3_reset(fts_stmt);
            if (rc != sql.SQLITE_DONE) return error.BulkFtsFailed;

            const doc = StoredArticle{
                .id = id_slice,
                .createdAt = now,
                .updatedAt = now,
                .data = .{
                    .title = in.title,
                    .body = in.body,
                    .category = in.category,
                    .score = in.score,
                    .views = views,
                    .published = pub_flag,
                    .rating = in.rating,
                    .author_id = in.author_id,
                },
            };
            const doc_json = try std.json.Stringify.valueAlloc(aa, doc, .{});
            const seq = try self.appendOpLog("articles", "doc.insert", id_slice, doc_json, now, @intCast(now_ms), hlc);
            if (seq > max_seq) max_seq = seq;
            if (hlc > max_hlc) max_hlc = hlc;
            items[i] = .{
                .op = "Create",
                .collection = "articles",
                .id = id_slice,
                .document = doc,
            };
        }

        try self.upsertWatermark(max_seq, max_hlc, now);
        try self.writer.exec("COMMIT;");
        const resp = try std.json.Stringify.valueAlloc(aa, TxResp{ .results = items }, .{});
        return resp.len;
    }

    fn readArticleRow(aa: std.mem.Allocator, stmt: *sql.sqlite3_stmt) !StoredArticle {
        const rating: ?f64 = if (sql.sqlite3_column_type(stmt, 9) != sql.SQLITE_NULL)
            sql.sqlite3_column_double(stmt, 9)
        else
            null;
        return .{
            .id = try sql.colDupe(aa, stmt, 0),
            .createdAt = try sql.colDupe(aa, stmt, 1),
            .updatedAt = try sql.colDupe(aa, stmt, 2),
            .data = .{
                .title = try sql.colDupe(aa, stmt, 3),
                .body = try sql.colDupe(aa, stmt, 4),
                .category = try sql.colDupe(aa, stmt, 5),
                .score = sql.sqlite3_column_int64(stmt, 6),
                .views = sql.sqlite3_column_int64(stmt, 7),
                .published = sql.sqlite3_column_int64(stmt, 8) != 0,
                .rating = rating,
                .author_id = try sql.colDupe(aa, stmt, 10),
            },
        };
    }

    pub fn getArticle(self: *DbHandle, id: []const u8) !usize {
        var arena = std.heap.ArenaAllocator.init(self.allocator);
        defer arena.deinit();
        const aa = arena.allocator();

        const r = self.acquireReader();
        defer self.releaseReader(r);

        const stmt = try r.prepare(sql_get_article);
        sql.bindText(stmt, 1, id);
        const rc = sql.sqlite3_step(stmt);
        if (rc != sql.SQLITE_ROW) {
            _ = sql.sqlite3_reset(stmt);
            return error.NotFound;
        }
        const doc = try readArticleRow(aa, stmt);
        _ = sql.sqlite3_reset(stmt);
        const out_json = try std.json.Stringify.valueAlloc(aa, doc, .{});
        return out_json.len;
    }

    pub fn updateArticlePartial(self: *DbHandle, id: []const u8, raw: []const u8) !usize {
        if (!std.unicode.utf8ValidateSlice(raw)) return error.InvalidUtf8;
        var arena = std.heap.ArenaAllocator.init(self.allocator);
        defer arena.deinit();
        const aa = arena.allocator();

        const patch = try std.json.parseFromSliceLeaky(ArticlePatch, aa, raw, .{ .ignore_unknown_fields = true });
        if (patch.score < 0 or patch.views < 0) return error.InvalidPatch;

        self.write_mu.lock();
        defer self.write_mu.unlock();

        const now_ns = std.time.nanoTimestamp();
        const now_ms: i64 = @intCast(@divTrunc(now_ns, 1_000_000));
        var ts_buf: [28]u8 = undefined;
        const now = formatTimestamp(&ts_buf, now_ns);
        const hlc = self.clock.next(now_ms);

        try self.writer.exec("BEGIN IMMEDIATE;");
        errdefer self.writer.exec("ROLLBACK;") catch {};

        const stmt = try self.writer.prepare(sql_update_article);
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
        const doc = StoredArticle{
            .id = id,
            .createdAt = try sql.colDupe(aa, stmt, 1),
            .updatedAt = now,
            .data = .{
                .title = try sql.colDupe(aa, stmt, 2),
                .body = try sql.colDupe(aa, stmt, 3),
                .category = try sql.colDupe(aa, stmt, 4),
                .score = patch.score,
                .views = patch.views,
                .published = sql.sqlite3_column_int64(stmt, 5) != 0,
                .rating = rating,
                .author_id = try sql.colDupe(aa, stmt, 7),
            },
        };
        rc = sql.sqlite3_step(stmt);
        _ = sql.sqlite3_reset(stmt);
        if (rc != sql.SQLITE_DONE) return error.UpdateFailed;

        const out_json = try std.json.Stringify.valueAlloc(aa, doc, .{});
        const seq = try self.appendOpLog("articles", "doc.update", id, out_json, now, @intCast(now_ms), hlc);
        try self.upsertWatermark(seq, hlc, now);
        try self.writer.exec("COMMIT;");
        return out_json.len;
    }

    pub const ListResult = struct {
        bytes_len: usize,
        count: usize,
    };

    pub fn queryFilteredSort(self: *DbHandle, category: []const u8, min_score: i64, limit: usize) !ListResult {
        var arena = std.heap.ArenaAllocator.init(self.allocator);
        defer arena.deinit();
        const aa = arena.allocator();

        const r = self.acquireReader();
        defer self.releaseReader(r);

        const stmt = try r.prepare(sql_query_filtered);
        sql.bindText(stmt, 1, category);
        _ = sql.sqlite3_bind_int64(stmt, 2, min_score);
        _ = sql.sqlite3_bind_int64(stmt, 3, @intCast(limit));

        var items: std.ArrayList(StoredArticle) = .empty;
        while (true) {
            const rc = sql.sqlite3_step(stmt);
            if (rc == sql.SQLITE_ROW) {
                try items.append(aa, try readArticleRow(aa, stmt));
                continue;
            }
            _ = sql.sqlite3_reset(stmt);
            if (rc != sql.SQLITE_DONE) return error.QueryFailed;
            break;
        }
        const out_json = try std.json.Stringify.valueAlloc(aa, QueryResp{
            .items = items.items,
            .total = -1,
            .limit = limit,
            .offset = 0,
        }, .{});
        return .{ .bytes_len = out_json.len, .count = items.items.len };
    }

    pub fn searchFts(self: *DbHandle, query: []const u8, limit: usize) !ListResult {
        var arena = std.heap.ArenaAllocator.init(self.allocator);
        defer arena.deinit();
        const aa = arena.allocator();

        const r = self.acquireReader();
        defer self.releaseReader(r);

        const stmt = try r.prepare(sql_search_fts);
        sql.bindText(stmt, 1, query);
        _ = sql.sqlite3_bind_int64(stmt, 2, @intCast(limit));

        var items: std.ArrayList(StoredArticle) = .empty;
        while (true) {
            const rc = sql.sqlite3_step(stmt);
            if (rc == sql.SQLITE_ROW) {
                try items.append(aa, try readArticleRow(aa, stmt));
                continue;
            }
            _ = sql.sqlite3_reset(stmt);
            if (rc != sql.SQLITE_DONE) return error.SearchFailed;
            break;
        }
        const out_json = try std.json.Stringify.valueAlloc(aa, QueryResp{
            .items = items.items,
            .total = -1,
            .limit = limit,
            .offset = 0,
        }, .{});
        return .{ .bytes_len = out_json.len, .count = items.items.len };
    }

    pub fn aggregateGroupBy(self: *DbHandle) !ListResult {
        var arena = std.heap.ArenaAllocator.init(self.allocator);
        defer arena.deinit();
        const aa = arena.allocator();

        const r = self.acquireReader();
        defer self.releaseReader(r);

        const stmt = try r.prepare(sql_aggregate_group);
        var rows: std.ArrayList(AggRow) = .empty;
        while (true) {
            const rc = sql.sqlite3_step(stmt);
            if (rc == sql.SQLITE_ROW) {
                try rows.append(aa, .{
                    .category = try sql.colDupe(aa, stmt, 0),
                    .count = sql.sqlite3_column_int64(stmt, 1),
                    .avg_score = sql.sqlite3_column_double(stmt, 2),
                    .sum_views = sql.sqlite3_column_int64(stmt, 3),
                    .max_rating = sql.sqlite3_column_double(stmt, 4),
                });
                continue;
            }
            _ = sql.sqlite3_reset(stmt);
            if (rc != sql.SQLITE_DONE) return error.AggregateFailed;
            break;
        }
        const out_json = try std.json.Stringify.valueAlloc(aa, AggResp{ .rows = rows.items }, .{});
        return .{ .bytes_len = out_json.len, .count = rows.items.len };
    }
};
