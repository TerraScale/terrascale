using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;
using SQLitePCL;

namespace TerraScaleCoreBenchMinimal;

internal static class Sql
{
    public const string Pragmas =
        "PRAGMA synchronous = NORMAL; PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000; PRAGMA temp_store = MEMORY; PRAGMA cache_size = -8192; PRAGMA mmap_size = 67108864; PRAGMA wal_autocheckpoint = 4000; PRAGMA journal_size_limit = 67108864;";

    public const string Bootstrap = """
        CREATE TABLE IF NOT EXISTS _ts_collections (
            name TEXT PRIMARY KEY,
            definition TEXT NOT NULL,
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS _ts_oplog (
            seq INTEGER PRIMARY KEY AUTOINCREMENT,
            op_id TEXT NOT NULL UNIQUE,
            origin_node TEXT NOT NULL,
            hlc INTEGER NOT NULL,
            kind TEXT NOT NULL,
            collection TEXT NOT NULL,
            doc_id TEXT,
            payload TEXT NOT NULL,
            created_at TEXT NOT NULL,
            superseded INTEGER NOT NULL DEFAULT 0,
            epoch_hlc INTEGER,
            epoch_origin TEXT
        );
        CREATE INDEX IF NOT EXISTS idx_ts_oplog_origin_hlc ON _ts_oplog (origin_node, hlc);
        CREATE INDEX IF NOT EXISTS idx_ts_oplog_hlc ON _ts_oplog (hlc);
        CREATE INDEX IF NOT EXISTS idx_ts_oplog_collection_kind ON _ts_oplog (collection, kind);
        CREATE INDEX IF NOT EXISTS idx_ts_oplog_collection_seq ON _ts_oplog (collection, seq);
        CREATE INDEX IF NOT EXISTS idx_ts_oplog_doc ON _ts_oplog (collection, doc_id, hlc);
        CREATE TABLE IF NOT EXISTS _ts_doc_versions (
            collection TEXT NOT NULL,
            doc_id TEXT NOT NULL,
            hlc INTEGER NOT NULL,
            origin_node TEXT NOT NULL,
            deleted INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (collection, doc_id)
        );
        CREATE TABLE IF NOT EXISTS _ts_origin_watermarks (
            origin_node TEXT PRIMARY KEY,
            max_seq INTEGER NOT NULL,
            max_hlc INTEGER NOT NULL,
            updated_at TEXT NOT NULL
        );
        """;

    public const string AuthorsDdl = """
        CREATE TABLE IF NOT EXISTS "col_authors" (
            id TEXT PRIMARY KEY,
            _created_at TEXT NOT NULL,
            _updated_at TEXT NOT NULL,
            "f_name" TEXT NOT NULL CHECK(length("f_name") >= 1 AND length("f_name") <= 120),
            "f_email" TEXT NOT NULL UNIQUE,
            "f_region" TEXT NOT NULL
        );
        """;

    public const string ArticlesDdl = """
        CREATE TABLE IF NOT EXISTS "col_articles" (
            id TEXT PRIMARY KEY,
            _created_at TEXT NOT NULL,
            _updated_at TEXT NOT NULL,
            "f_title" TEXT NOT NULL CHECK(length("f_title") <= 200),
            "f_body" TEXT NOT NULL CHECK(length("f_body") <= 2000),
            "f_category" TEXT NOT NULL,
            "f_score" INTEGER NOT NULL CHECK("f_score" >= 0),
            "f_views" INTEGER DEFAULT 0 CHECK("f_views" >= 0),
            "f_published" INTEGER CHECK("f_published" IN (0, 1)),
            "f_rating" REAL CHECK("f_rating" >= 0 AND "f_rating" <= 5),
            "f_author_id" TEXT NOT NULL REFERENCES "col_authors"(id) ON DELETE CASCADE,
            _extra TEXT NOT NULL DEFAULT '{}'
        );
        CREATE INDEX IF NOT EXISTS "idx_articles_by_category_score" ON "col_articles" ("f_category", "f_score");
        CREATE INDEX IF NOT EXISTS "idx_articles_by_author" ON "col_articles" ("f_author_id");
        CREATE VIRTUAL TABLE IF NOT EXISTS "_ts_fts_articles" USING fts5(doc_id UNINDEXED, content);
        """;

    public const string InsertAuthor = """INSERT INTO "col_authors" (id, _created_at, _updated_at, "f_name", "f_email", "f_region") VALUES (?1, ?2, ?3, ?4, ?5, ?6);""";
    public const string InsertArticle = """INSERT INTO "col_articles" (id, _created_at, _updated_at, "f_title", "f_body", "f_category", "f_score", "f_views", "f_published", "f_rating", "f_author_id", _extra) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12) RETURNING rowid;""";
    public const string FtsUpsert = """INSERT OR REPLACE INTO "_ts_fts_articles" (rowid, doc_id, content) VALUES (?1, ?2, ?3);""";
    public const string InsertOpLog = """INSERT INTO _ts_oplog (op_id, origin_node, hlc, kind, collection, doc_id, payload, created_at, epoch_hlc, epoch_origin) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, NULL, NULL);""";
    public const string UpsertDocVer = """INSERT INTO _ts_doc_versions (collection, doc_id, hlc, origin_node, deleted) VALUES (?1, ?2, ?3, ?4, ?5) ON CONFLICT(collection, doc_id) DO UPDATE SET hlc = excluded.hlc, origin_node = excluded.origin_node, deleted = excluded.deleted;""";
    public const string UpsertWatermk = """INSERT INTO _ts_origin_watermarks (origin_node, max_seq, max_hlc, updated_at) VALUES (?1, ?2, ?3, ?4) ON CONFLICT(origin_node) DO UPDATE SET max_seq = MAX(max_seq, excluded.max_seq), max_hlc = MAX(max_hlc, excluded.max_hlc), updated_at = excluded.updated_at;""";
    public const string GetArticle = """SELECT id, _created_at, _updated_at, "f_title", "f_body", "f_category", "f_score", "f_views", "f_published", "f_rating", "f_author_id", _extra FROM "col_articles" WHERE id = ?1 LIMIT 1;""";
    public const string UpdateArticle = """UPDATE "col_articles" SET _updated_at = ?1, "f_score" = ?2, "f_views" = ?3 WHERE id = ?4 RETURNING rowid, _created_at, "f_title", "f_body", "f_category", "f_published", "f_rating", "f_author_id", _extra;""";
    public const string QueryFiltered = """SELECT id, _created_at, _updated_at, "f_title", "f_body", "f_category", "f_score", "f_views", "f_published", "f_rating", "f_author_id", _extra FROM "col_articles" WHERE "f_category" = ?1 AND "f_score" >= ?2 ORDER BY "f_score" DESC LIMIT ?3;""";
    public const string SearchFts = """SELECT t0.id, t0._created_at, t0._updated_at, t0."f_title", t0."f_body", t0."f_category", t0."f_score", t0."f_views", t0."f_published", t0."f_rating", t0."f_author_id", t0._extra FROM "_ts_fts_articles" f INNER JOIN "col_articles" t0 ON t0.rowid = f.rowid AND t0.id = f.doc_id WHERE "_ts_fts_articles" MATCH ?1 ORDER BY bm25("_ts_fts_articles") LIMIT ?2;""";
    public const string AggregateGroup = """SELECT "f_category", COUNT(*), AVG("f_score"), SUM("f_views"), MAX("f_rating") FROM "col_articles" GROUP BY "f_category";""";
}

internal sealed class Hlc
{
    private readonly Lock _lock = new();
    private long _lastMs;
    private long _counter;

    public long Next(long nowMs)
    {
        lock (_lock)
        {
            if (nowMs > _lastMs)
            {
                _lastMs = nowMs;
                _counter = 0;
            }
            else
            {
                _counter++;
            }
            return (_lastMs << 16) | (_counter & 0xFFFF);
        }
    }
}

internal sealed class UlidGen
{
    private const string Crockford = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
    private readonly Lock _lock = new();
    private readonly byte[] _seed = RandomNumberGenerator.GetBytes(10);
    private ulong _seq;

    public string Next(ulong ms)
    {
        ulong s;
        Span<byte> r = stackalloc byte[10];
        lock (_lock)
        {
            _seq++;
            s = _seq;
            _seed.CopyTo(r);
        }

        r[9] ^= (byte)s;
        r[8] ^= (byte)(s >> 8);
        r[7] ^= (byte)(s >> 16);
        r[6] ^= (byte)(s >> 24);
        r[5] ^= (byte)(s >> 32);

        Span<char> buf = stackalloc char[26];
        buf[0] = Crockford[(int)((ms >> 45) & 31)];
        buf[1] = Crockford[(int)((ms >> 40) & 31)];
        buf[2] = Crockford[(int)((ms >> 35) & 31)];
        buf[3] = Crockford[(int)((ms >> 30) & 31)];
        buf[4] = Crockford[(int)((ms >> 25) & 31)];
        buf[5] = Crockford[(int)((ms >> 20) & 31)];
        buf[6] = Crockford[(int)((ms >> 15) & 31)];
        buf[7] = Crockford[(int)((ms >> 10) & 31)];
        buf[8] = Crockford[(int)((ms >> 5) & 31)];
        buf[9] = Crockford[(int)(ms & 31)];
        buf[10] = Crockford[(r[0] & 248) >> 3];
        buf[11] = Crockford[((r[0] & 7) << 2) | ((r[1] & 192) >> 6)];
        buf[12] = Crockford[(r[1] & 62) >> 1];
        buf[13] = Crockford[((r[1] & 1) << 4) | ((r[2] & 240) >> 4)];
        buf[14] = Crockford[((r[2] & 15) << 1) | ((r[3] & 128) >> 7)];
        buf[15] = Crockford[(r[3] & 124) >> 2];
        buf[16] = Crockford[((r[3] & 3) << 3) | ((r[4] & 224) >> 5)];
        buf[17] = Crockford[r[4] & 31];
        buf[18] = Crockford[(r[5] & 248) >> 3];
        buf[19] = Crockford[((r[5] & 7) << 2) | ((r[6] & 192) >> 6)];
        buf[20] = Crockford[(r[6] & 62) >> 1];
        buf[21] = Crockford[((r[6] & 1) << 4) | ((r[7] & 240) >> 4)];
        buf[22] = Crockford[((r[7] & 15) << 1) | ((r[8] & 128) >> 7)];
        buf[23] = Crockford[(r[8] & 124) >> 2];
        buf[24] = Crockford[((r[8] & 3) << 3) | ((r[9] & 224) >> 5)];
        buf[25] = Crockford[r[9] & 31];
        return new string(buf);
    }
}

internal sealed class SqliteConn : IDisposable
{
    public readonly sqlite3 Db;
    private readonly Dictionary<string, sqlite3_stmt> _stmts = new(16, StringComparer.Ordinal);

    private SqliteConn(sqlite3 db) => Db = db;

    public static SqliteConn Open(string path, bool readOnly)
    {
        var flags = readOnly
            ? raw.SQLITE_OPEN_READONLY | raw.SQLITE_OPEN_NOMUTEX
            : raw.SQLITE_OPEN_READWRITE | raw.SQLITE_OPEN_CREATE | raw.SQLITE_OPEN_NOMUTEX;
        var rc = raw.sqlite3_open_v2(path, out var db, flags, null);
        if (rc != raw.SQLITE_OK)
        {
            var msg = db is not null ? raw.sqlite3_errmsg(db).utf8_to_string() : $"rc={rc}";
            db?.Dispose();
            throw new InvalidOperationException($"sqlite3_open_v2: {msg}");
        }

        var conn = new SqliteConn(db);
        try
        {
            if (!readOnly)
            {
                conn.Exec("PRAGMA auto_vacuum = INCREMENTAL; PRAGMA journal_mode = WAL;");
            }
            conn.Exec(Sql.Pragmas);
            return conn;
        }
        catch
        {
            conn.Dispose();
            throw;
        }
    }

    public void Exec(string sql)
    {
        var rc = raw.sqlite3_exec(Db, sql, out var errMsg);
        if (rc != raw.SQLITE_OK)
        {
            throw new InvalidOperationException($"sqlite3_exec({rc}): {errMsg}");
        }
    }

    public sqlite3_stmt Prepare(string sql)
    {
        if (_stmts.TryGetValue(sql, out var cached))
        {
            return cached;
        }
        var rc = raw.sqlite3_prepare_v2(Db, sql, out var stmt);
        if (rc != raw.SQLITE_OK)
        {
            stmt?.Dispose();
            throw new InvalidOperationException($"sqlite3_prepare_v2({rc}): {raw.sqlite3_errmsg(Db).utf8_to_string()}");
        }
        _stmts[sql] = stmt;
        return stmt;
    }

    public void Dispose()
    {
        foreach (var s in _stmts.Values)
        {
            s.Dispose();
        }
        _stmts.Clear();
        Db.Dispose();
    }
}

internal sealed record AuthorInput(string Name, string Email, string Region);

internal sealed record ArticleInput(
    string Title,
    string Body,
    string Category,
    long Score,
    long? Views,
    bool? Published,
    double? Rating,
    [property: JsonPropertyName("author_id")] string AuthorId);

internal sealed record ArticlePatch(long? Score, long? Views);

internal sealed record ArticleData(
    string Title,
    string Body,
    string Category,
    long Score,
    long Views,
    bool Published,
    double? Rating,
    [property: JsonPropertyName("author_id")] string AuthorId);

internal sealed record StoredArticle(string Id, string CreatedAt, string UpdatedAt, ArticleData Data);

internal sealed record QueryResp(List<StoredArticle> Items, long Total, int Limit, int Offset);

internal sealed record AggRow(
    string Category,
    long Count,
    [property: JsonPropertyName("avg_score")] double AvgScore,
    [property: JsonPropertyName("sum_views")] long SumViews,
    [property: JsonPropertyName("max_rating")] double MaxRating);

internal sealed record AggResp(List<AggRow> Rows);

internal sealed record TxResultItem(string Op, string Collection, string Id, StoredArticle Document);

internal sealed record TxResp(List<TxResultItem> Results);

internal sealed class DbHandle : IDisposable
{
    private const int ReaderPoolSize = 12;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly Lock _writeLock = new();
    private readonly SqliteConn _writer;
    private readonly BlockingCollection<SqliteConn> _readers = new(ReaderPoolSize);
    private readonly string _nodeId;
    private readonly Hlc _clock;
    private readonly UlidGen _ulids;
    private readonly TimeProvider _time;

    private DbHandle(SqliteConn writer, string nodeId, Hlc clock, UlidGen ulids, TimeProvider time)
    {
        _writer = writer;
        _nodeId = nodeId;
        _clock = clock;
        _ulids = ulids;
        _time = time;
    }

    public static DbHandle Open(string path, string nodeId, Hlc clock, UlidGen ulids, TimeProvider time)
    {
        var writer = SqliteConn.Open(path, readOnly: false);
        writer.Exec(Sql.Bootstrap);
        writer.Exec(Sql.AuthorsDdl);
        writer.Exec(Sql.ArticlesDdl);
        var handle = new DbHandle(writer, nodeId, clock, ulids, time);
        for (var i = 0; i < ReaderPoolSize; i++)
        {
            handle._readers.Add(SqliteConn.Open(path, readOnly: true));
        }
        return handle;
    }

    public void Dispose()
    {
        _writer.Dispose();
        _readers.CompleteAdding();
        while (_readers.TryTake(out var r))
        {
            r.Dispose();
        }
        _readers.Dispose();
    }

    private static string FormatNow(DateTimeOffset t) =>
        t.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);

    private static void ValidateArticle(ArticleInput input)
    {
        if (string.IsNullOrEmpty(input.Title) || input.Title.Length > 200 || input.Title.Contains('\0'))
        {
            throw new InvalidOperationException("invalid title");
        }
        if (string.IsNullOrEmpty(input.Body) || input.Body.Length > 2000 || input.Body.Contains('\0'))
        {
            throw new InvalidOperationException("invalid body");
        }
        if (string.IsNullOrEmpty(input.Category) || input.Category.Contains('\0'))
        {
            throw new InvalidOperationException("invalid category");
        }
        if (input.Score < 0)
        {
            throw new InvalidOperationException("invalid score");
        }
        if (input.Views is < 0)
        {
            throw new InvalidOperationException("invalid views");
        }
        if (input.Rating is { } r && (!double.IsFinite(r) || r < 0 || r > 5))
        {
            throw new InvalidOperationException("invalid rating");
        }
        if (string.IsNullOrEmpty(input.AuthorId))
        {
            throw new InvalidOperationException("invalid author_id");
        }
    }

    private long AppendOpLog(string collection, string kind, string docId, string payload, string now, ulong nowMs, long hlc)
    {
        var opStmt = _writer.Prepare(Sql.InsertOpLog);
        raw.sqlite3_bind_text(opStmt, 1, _ulids.Next(nowMs));
        raw.sqlite3_bind_text(opStmt, 2, _nodeId);
        raw.sqlite3_bind_int64(opStmt, 3, hlc);
        raw.sqlite3_bind_text(opStmt, 4, kind);
        raw.sqlite3_bind_text(opStmt, 5, collection);
        raw.sqlite3_bind_text(opStmt, 6, docId);
        raw.sqlite3_bind_text(opStmt, 7, payload);
        raw.sqlite3_bind_text(opStmt, 8, now);
        var rc = raw.sqlite3_step(opStmt);
        raw.sqlite3_reset(opStmt);
        if (rc != raw.SQLITE_DONE)
        {
            throw new InvalidOperationException($"oplog insert: {raw.sqlite3_errmsg(_writer.Db).utf8_to_string()}");
        }
        var seq = raw.sqlite3_last_insert_rowid(_writer.Db);

        var verStmt = _writer.Prepare(Sql.UpsertDocVer);
        raw.sqlite3_bind_text(verStmt, 1, collection);
        raw.sqlite3_bind_text(verStmt, 2, docId);
        raw.sqlite3_bind_int64(verStmt, 3, hlc);
        raw.sqlite3_bind_text(verStmt, 4, _nodeId);
        raw.sqlite3_bind_int64(verStmt, 5, 0);
        rc = raw.sqlite3_step(verStmt);
        raw.sqlite3_reset(verStmt);
        if (rc != raw.SQLITE_DONE)
        {
            throw new InvalidOperationException($"doc_versions upsert: {raw.sqlite3_errmsg(_writer.Db).utf8_to_string()}");
        }
        return seq;
    }

    private void UpsertWatermark(long maxSeq, long maxHlc, string now)
    {
        var wmStmt = _writer.Prepare(Sql.UpsertWatermk);
        raw.sqlite3_bind_text(wmStmt, 1, _nodeId);
        raw.sqlite3_bind_int64(wmStmt, 2, maxSeq);
        raw.sqlite3_bind_int64(wmStmt, 3, maxHlc);
        raw.sqlite3_bind_text(wmStmt, 4, now);
        var rc = raw.sqlite3_step(wmStmt);
        raw.sqlite3_reset(wmStmt);
        if (rc != raw.SQLITE_DONE)
        {
            throw new InvalidOperationException($"watermark upsert: {raw.sqlite3_errmsg(_writer.Db).utf8_to_string()}");
        }
    }

    public string InsertAuthor(byte[] payload)
    {
        if (!Utf8.IsValid(payload))
        {
            throw new InvalidOperationException("invalid utf8");
        }
        var input = JsonSerializer.Deserialize<AuthorInput>(payload, JsonOptions)
            ?? throw new InvalidOperationException("null author");

        lock (_writeLock)
        {
            var nowTime = _time.GetUtcNow();
            var now = FormatNow(nowTime);
            var ms = (ulong)nowTime.ToUnixTimeMilliseconds();
            var id = _ulids.Next(ms);
            var hlc = _clock.Next((long)ms);

            _writer.Exec("BEGIN IMMEDIATE;");
            try
            {
                var stmt = _writer.Prepare(Sql.InsertAuthor);
                raw.sqlite3_bind_text(stmt, 1, id);
                raw.sqlite3_bind_text(stmt, 2, now);
                raw.sqlite3_bind_text(stmt, 3, now);
                raw.sqlite3_bind_text(stmt, 4, input.Name);
                raw.sqlite3_bind_text(stmt, 5, input.Email);
                raw.sqlite3_bind_text(stmt, 6, input.Region);
                var rc = raw.sqlite3_step(stmt);
                raw.sqlite3_reset(stmt);
                if (rc != raw.SQLITE_DONE)
                {
                    throw new InvalidOperationException($"insert author: {raw.sqlite3_errmsg(_writer.Db).utf8_to_string()}");
                }
                var seq = AppendOpLog("authors", "doc.insert", id, System.Text.Encoding.UTF8.GetString(payload), now, ms, hlc);
                UpsertWatermark(seq, hlc, now);
                _writer.Exec("COMMIT;");
                return id;
            }
            catch
            {
                _writer.Exec("ROLLBACK;");
                throw;
            }
        }
    }

    public (string Id, int BytesOut) InsertArticle(byte[] payload)
    {
        if (!Utf8.IsValid(payload))
        {
            throw new InvalidOperationException("invalid utf8");
        }
        var input = JsonSerializer.Deserialize<ArticleInput>(payload, JsonOptions)
            ?? throw new InvalidOperationException("null article");
        ValidateArticle(input);
        var views = input.Views ?? 0;
        var pub = input.Published ?? true;
        var pubInt = pub ? 1L : 0L;

        lock (_writeLock)
        {
            var nowTime = _time.GetUtcNow();
            var now = FormatNow(nowTime);
            var ms = (ulong)nowTime.ToUnixTimeMilliseconds();
            var id = _ulids.Next(ms);
            var hlc = _clock.Next((long)ms);

            _writer.Exec("BEGIN IMMEDIATE;");
            try
            {
                var stmt = _writer.Prepare(Sql.InsertArticle);
                raw.sqlite3_bind_text(stmt, 1, id);
                raw.sqlite3_bind_text(stmt, 2, now);
                raw.sqlite3_bind_text(stmt, 3, now);
                raw.sqlite3_bind_text(stmt, 4, input.Title);
                raw.sqlite3_bind_text(stmt, 5, input.Body);
                raw.sqlite3_bind_text(stmt, 6, input.Category);
                raw.sqlite3_bind_int64(stmt, 7, input.Score);
                raw.sqlite3_bind_int64(stmt, 8, views);
                raw.sqlite3_bind_int64(stmt, 9, pubInt);
                if (input.Rating is { } rating)
                {
                    raw.sqlite3_bind_double(stmt, 10, rating);
                }
                else
                {
                    raw.sqlite3_bind_null(stmt, 10);
                }
                raw.sqlite3_bind_text(stmt, 11, input.AuthorId);
                raw.sqlite3_bind_text(stmt, 12, "{}");

                var rc = raw.sqlite3_step(stmt);
                long rowid = 0;
                if (rc == raw.SQLITE_ROW)
                {
                    rowid = raw.sqlite3_column_int64(stmt, 0);
                    rc = raw.sqlite3_step(stmt);
                }
                raw.sqlite3_reset(stmt);
                if (rc != raw.SQLITE_DONE)
                {
                    throw new InvalidOperationException($"insert article: {raw.sqlite3_errmsg(_writer.Db).utf8_to_string()}");
                }

                var ftsStmt = _writer.Prepare(Sql.FtsUpsert);
                raw.sqlite3_bind_int64(ftsStmt, 1, rowid);
                raw.sqlite3_bind_text(ftsStmt, 2, id);
                raw.sqlite3_bind_text(ftsStmt, 3, $"{input.Title}\n{input.Body}");
                rc = raw.sqlite3_step(ftsStmt);
                raw.sqlite3_reset(ftsStmt);
                if (rc != raw.SQLITE_DONE)
                {
                    throw new InvalidOperationException($"fts upsert: {raw.sqlite3_errmsg(_writer.Db).utf8_to_string()}");
                }

                var doc = new StoredArticle(id, now, now, new ArticleData(input.Title, input.Body, input.Category, input.Score, views, pub, input.Rating, input.AuthorId));
                var outJson = JsonSerializer.Serialize(doc, JsonOptions);
                var seq = AppendOpLog("articles", "doc.insert", id, outJson, now, ms, hlc);
                UpsertWatermark(seq, hlc, now);
                _writer.Exec("COMMIT;");
                return (id, System.Text.Encoding.UTF8.GetByteCount(outJson));
            }
            catch
            {
                _writer.Exec("ROLLBACK;");
                throw;
            }
        }
    }

    public (List<string> Ids, int BytesOut) BulkInsertArticles(byte[][] payloads)
    {
        var parsed = new ArticleInput[payloads.Length];
        for (var i = 0; i < payloads.Length; i++)
        {
            if (!Utf8.IsValid(payloads[i]))
            {
                throw new InvalidOperationException("invalid utf8");
            }
            parsed[i] = JsonSerializer.Deserialize<ArticleInput>(payloads[i], JsonOptions)
                ?? throw new InvalidOperationException("null article");
            ValidateArticle(parsed[i]);
        }

        lock (_writeLock)
        {
            var nowTime = _time.GetUtcNow();
            var now = FormatNow(nowTime);
            var ms = (ulong)nowTime.ToUnixTimeMilliseconds();

            _writer.Exec("BEGIN IMMEDIATE;");
            try
            {
                var stmt = _writer.Prepare(Sql.InsertArticle);
                var ftsStmt = _writer.Prepare(Sql.FtsUpsert);
                var ids = new List<string>(parsed.Length);
                var results = new List<TxResultItem>(parsed.Length);
                long maxSeq = 0;
                long maxHlc = 0;

                for (var i = 0; i < parsed.Length; i++)
                {
                    var input = parsed[i];
                    var id = _ulids.Next(ms);
                    var hlc = _clock.Next((long)ms);
                    var views = input.Views ?? 0;
                    var pub = input.Published ?? true;
                    var pubInt = pub ? 1L : 0L;

                    raw.sqlite3_bind_text(stmt, 1, id);
                    raw.sqlite3_bind_text(stmt, 2, now);
                    raw.sqlite3_bind_text(stmt, 3, now);
                    raw.sqlite3_bind_text(stmt, 4, input.Title);
                    raw.sqlite3_bind_text(stmt, 5, input.Body);
                    raw.sqlite3_bind_text(stmt, 6, input.Category);
                    raw.sqlite3_bind_int64(stmt, 7, input.Score);
                    raw.sqlite3_bind_int64(stmt, 8, views);
                    raw.sqlite3_bind_int64(stmt, 9, pubInt);
                    if (input.Rating is { } rating)
                    {
                        raw.sqlite3_bind_double(stmt, 10, rating);
                    }
                    else
                    {
                        raw.sqlite3_bind_null(stmt, 10);
                    }
                    raw.sqlite3_bind_text(stmt, 11, input.AuthorId);
                    raw.sqlite3_bind_text(stmt, 12, "{}");

                    var rc = raw.sqlite3_step(stmt);
                    long rowid = 0;
                    if (rc == raw.SQLITE_ROW)
                    {
                        rowid = raw.sqlite3_column_int64(stmt, 0);
                        rc = raw.sqlite3_step(stmt);
                    }
                    raw.sqlite3_reset(stmt);
                    if (rc != raw.SQLITE_DONE)
                    {
                        throw new InvalidOperationException($"bulk insert: {raw.sqlite3_errmsg(_writer.Db).utf8_to_string()}");
                    }

                    raw.sqlite3_bind_int64(ftsStmt, 1, rowid);
                    raw.sqlite3_bind_text(ftsStmt, 2, id);
                    raw.sqlite3_bind_text(ftsStmt, 3, $"{input.Title}\n{input.Body}");
                    rc = raw.sqlite3_step(ftsStmt);
                    raw.sqlite3_reset(ftsStmt);
                    if (rc != raw.SQLITE_DONE)
                    {
                        throw new InvalidOperationException($"bulk fts: {raw.sqlite3_errmsg(_writer.Db).utf8_to_string()}");
                    }

                    var doc = new StoredArticle(id, now, now, new ArticleData(input.Title, input.Body, input.Category, input.Score, views, pub, input.Rating, input.AuthorId));
                    var docJson = JsonSerializer.Serialize(doc, JsonOptions);
                    var seq = AppendOpLog("articles", "doc.insert", id, docJson, now, ms, hlc);
                    if (seq > maxSeq)
                    {
                        maxSeq = seq;
                    }
                    if (hlc > maxHlc)
                    {
                        maxHlc = hlc;
                    }
                    ids.Add(id);
                    results.Add(new TxResultItem("Create", "articles", id, doc));
                }

                UpsertWatermark(maxSeq, maxHlc, now);
                _writer.Exec("COMMIT;");
                var respBytes = JsonSerializer.SerializeToUtf8Bytes(new TxResp(results), JsonOptions);
                return (ids, respBytes.Length);
            }
            catch
            {
                _writer.Exec("ROLLBACK;");
                throw;
            }
        }
    }

    private static StoredArticle ReadArticleRow(sqlite3_stmt stmt)
    {
        double? rating = raw.sqlite3_column_type(stmt, 9) != raw.SQLITE_NULL
            ? raw.sqlite3_column_double(stmt, 9)
            : null;
        return new StoredArticle(
            raw.sqlite3_column_text(stmt, 0).utf8_to_string(),
            raw.sqlite3_column_text(stmt, 1).utf8_to_string(),
            raw.sqlite3_column_text(stmt, 2).utf8_to_string(),
            new ArticleData(
                raw.sqlite3_column_text(stmt, 3).utf8_to_string(),
                raw.sqlite3_column_text(stmt, 4).utf8_to_string(),
                raw.sqlite3_column_text(stmt, 5).utf8_to_string(),
                raw.sqlite3_column_int64(stmt, 6),
                raw.sqlite3_column_int64(stmt, 7),
                raw.sqlite3_column_int64(stmt, 8) != 0,
                rating,
                raw.sqlite3_column_text(stmt, 10).utf8_to_string()));
    }

    public int GetArticle(string id)
    {
        var r = _readers.Take();
        try
        {
            var stmt = r.Prepare(Sql.GetArticle);
            raw.sqlite3_bind_text(stmt, 1, id);
            var rc = raw.sqlite3_step(stmt);
            if (rc != raw.SQLITE_ROW)
            {
                raw.sqlite3_reset(stmt);
                throw new InvalidOperationException("not found");
            }
            var doc = ReadArticleRow(stmt);
            raw.sqlite3_reset(stmt);
            return JsonSerializer.SerializeToUtf8Bytes(doc, JsonOptions).Length;
        }
        finally
        {
            _readers.Add(r);
        }
    }

    public int UpdateArticlePartial(string id, byte[] payload)
    {
        if (!Utf8.IsValid(payload))
        {
            throw new InvalidOperationException("invalid utf8");
        }
        var patch = JsonSerializer.Deserialize<ArticlePatch>(payload, JsonOptions)
            ?? throw new InvalidOperationException("null patch");
        if (patch.Score is null or < 0 || patch.Views is null or < 0)
        {
            throw new InvalidOperationException("invalid patch");
        }

        lock (_writeLock)
        {
            var nowTime = _time.GetUtcNow();
            var now = FormatNow(nowTime);
            var ms = (ulong)nowTime.ToUnixTimeMilliseconds();
            var hlc = _clock.Next((long)ms);

            _writer.Exec("BEGIN IMMEDIATE;");
            try
            {
                var stmt = _writer.Prepare(Sql.UpdateArticle);
                raw.sqlite3_bind_text(stmt, 1, now);
                raw.sqlite3_bind_int64(stmt, 2, patch.Score.Value);
                raw.sqlite3_bind_int64(stmt, 3, patch.Views.Value);
                raw.sqlite3_bind_text(stmt, 4, id);

                var rc = raw.sqlite3_step(stmt);
                if (rc != raw.SQLITE_ROW)
                {
                    raw.sqlite3_reset(stmt);
                    throw new InvalidOperationException("not found");
                }
                double? rating = raw.sqlite3_column_type(stmt, 6) != raw.SQLITE_NULL
                    ? raw.sqlite3_column_double(stmt, 6)
                    : null;
                var doc = new StoredArticle(
                    id,
                    raw.sqlite3_column_text(stmt, 1).utf8_to_string(),
                    now,
                    new ArticleData(
                        raw.sqlite3_column_text(stmt, 2).utf8_to_string(),
                        raw.sqlite3_column_text(stmt, 3).utf8_to_string(),
                        raw.sqlite3_column_text(stmt, 4).utf8_to_string(),
                        patch.Score.Value,
                        patch.Views.Value,
                        raw.sqlite3_column_int64(stmt, 5) != 0,
                        rating,
                        raw.sqlite3_column_text(stmt, 7).utf8_to_string()));
                rc = raw.sqlite3_step(stmt);
                raw.sqlite3_reset(stmt);
                if (rc != raw.SQLITE_DONE)
                {
                    throw new InvalidOperationException($"update article: {raw.sqlite3_errmsg(_writer.Db).utf8_to_string()}");
                }

                var outJson = JsonSerializer.Serialize(doc, JsonOptions);
                var seq = AppendOpLog("articles", "doc.update", id, outJson, now, ms, hlc);
                UpsertWatermark(seq, hlc, now);
                _writer.Exec("COMMIT;");
                return System.Text.Encoding.UTF8.GetByteCount(outJson);
            }
            catch
            {
                _writer.Exec("ROLLBACK;");
                throw;
            }
        }
    }

    public (int BytesOut, int Count) QueryFilteredSort(string category, long minScore, int limit)
    {
        var r = _readers.Take();
        try
        {
            var stmt = r.Prepare(Sql.QueryFiltered);
            raw.sqlite3_bind_text(stmt, 1, category);
            raw.sqlite3_bind_int64(stmt, 2, minScore);
            raw.sqlite3_bind_int64(stmt, 3, limit);

            var items = new List<StoredArticle>(limit);
            while (true)
            {
                var rc = raw.sqlite3_step(stmt);
                if (rc == raw.SQLITE_ROW)
                {
                    items.Add(ReadArticleRow(stmt));
                    continue;
                }
                raw.sqlite3_reset(stmt);
                if (rc != raw.SQLITE_DONE)
                {
                    throw new InvalidOperationException($"query: {raw.sqlite3_errmsg(r.Db).utf8_to_string()}");
                }
                break;
            }
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new QueryResp(items, -1, limit, 0), JsonOptions);
            return (bytes.Length, items.Count);
        }
        finally
        {
            _readers.Add(r);
        }
    }

    public (int BytesOut, int Count) SearchFts(string query, int limit)
    {
        var r = _readers.Take();
        try
        {
            var stmt = r.Prepare(Sql.SearchFts);
            raw.sqlite3_bind_text(stmt, 1, query);
            raw.sqlite3_bind_int64(stmt, 2, limit);

            var items = new List<StoredArticle>(limit);
            while (true)
            {
                var rc = raw.sqlite3_step(stmt);
                if (rc == raw.SQLITE_ROW)
                {
                    items.Add(ReadArticleRow(stmt));
                    continue;
                }
                raw.sqlite3_reset(stmt);
                if (rc != raw.SQLITE_DONE)
                {
                    throw new InvalidOperationException($"search: {raw.sqlite3_errmsg(r.Db).utf8_to_string()}");
                }
                break;
            }
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new QueryResp(items, -1, limit, 0), JsonOptions);
            return (bytes.Length, items.Count);
        }
        finally
        {
            _readers.Add(r);
        }
    }

    public (int BytesOut, int Count) AggregateGroupBy()
    {
        var r = _readers.Take();
        try
        {
            var stmt = r.Prepare(Sql.AggregateGroup);
            var rows = new List<AggRow>(8);
            while (true)
            {
                var rc = raw.sqlite3_step(stmt);
                if (rc == raw.SQLITE_ROW)
                {
                    rows.Add(new AggRow(
                        raw.sqlite3_column_text(stmt, 0).utf8_to_string(),
                        raw.sqlite3_column_int64(stmt, 1),
                        raw.sqlite3_column_double(stmt, 2),
                        raw.sqlite3_column_int64(stmt, 3),
                        raw.sqlite3_column_double(stmt, 4)));
                    continue;
                }
                raw.sqlite3_reset(stmt);
                if (rc != raw.SQLITE_DONE)
                {
                    throw new InvalidOperationException($"aggregate: {raw.sqlite3_errmsg(r.Db).utf8_to_string()}");
                }
                break;
            }
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new AggResp(rows), JsonOptions);
            return (bytes.Length, rows.Count);
        }
        finally
        {
            _readers.Add(r);
        }
    }
}
