using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Unicode;
using SQLitePCL;

namespace TerraScaleCoreBenchMinimal;

internal static class Sql
{
    public const string WriterOpenPragmas =
        "PRAGMA auto_vacuum = NONE; PRAGMA journal_mode = WAL;";

    public const string Pragmas =
        "PRAGMA synchronous = NORMAL; PRAGMA foreign_keys = ON; PRAGMA busy_timeout = 5000; PRAGMA temp_store = MEMORY; PRAGMA cache_size = -8192; PRAGMA mmap_size = 67108864; PRAGMA wal_autocheckpoint = 4000; PRAGMA journal_size_limit = 67108864;";

    public const string BeginImmediate = "BEGIN IMMEDIATE;";
    public const string Commit = "COMMIT;";
    public const string Rollback = "ROLLBACK;";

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
        CREATE INDEX IF NOT EXISTS idx_ts_oplog_collection_kind ON _ts_oplog (collection, kind) WHERE kind NOT IN ('doc_insert', 'doc_update', 'doc_upsert', 'doc_delete');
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
        CREATE INDEX IF NOT EXISTS "idx_articles_by_category_score" ON "col_articles" ("f_category", "f_score", id);
        CREATE INDEX IF NOT EXISTS "idx_articles_by_author" ON "col_articles" ("f_author_id", id);
        CREATE INDEX IF NOT EXISTS "idx_articles_created" ON "col_articles" (_created_at, id);
        CREATE VIRTUAL TABLE IF NOT EXISTS "_ts_fts_articles" USING fts5(doc_id UNINDEXED, content);
        """;

    public const string InsertAuthor = """INSERT INTO "col_authors" (id, _created_at, _updated_at, "f_name", "f_email", "f_region") VALUES (?1, ?2, ?3, ?4, ?5, ?6);""";
    public const string InsertArticle = """INSERT INTO "col_articles" (id, _created_at, _updated_at, "f_title", "f_body", "f_category", "f_score", "f_views", "f_published", "f_rating", "f_author_id", _extra) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, ?9, ?10, ?11, ?12);""";
    public const string FtsUpsert = """INSERT OR REPLACE INTO "_ts_fts_articles" (rowid, doc_id, content) VALUES (?1, ?2, ?3);""";
    public const string InsertOpLog = """INSERT INTO _ts_oplog (op_id, origin_node, hlc, kind, collection, doc_id, payload, created_at, epoch_hlc, epoch_origin) VALUES (?1, ?2, ?3, ?4, ?5, ?6, ?7, ?8, NULL, NULL);""";
    public const string UpsertDocVer = """INSERT INTO _ts_doc_versions (collection, doc_id, hlc, origin_node, deleted) VALUES (?1, ?2, ?3, ?4, ?5) ON CONFLICT(collection, doc_id) DO UPDATE SET hlc = excluded.hlc, origin_node = excluded.origin_node, deleted = excluded.deleted;""";
    public const string GetArticle = """SELECT id, _created_at, _updated_at, "f_title", "f_body", "f_category", "f_score", "f_views", "f_published", "f_rating", "f_author_id", _extra FROM "col_articles" WHERE id = ?1 LIMIT 1;""";
    public const string UpdateArticle = """UPDATE "col_articles" SET _updated_at = ?1, "f_score" = ?2, "f_views" = ?3 WHERE id = ?4 RETURNING rowid, _created_at, "f_title", "f_body", "f_category", "f_published", "f_rating", "f_author_id", _extra;""";
    public const string QueryFiltered = """SELECT id, _created_at, _updated_at, "f_title", "f_body", "f_category", "f_score", "f_views", "f_published", "f_rating", "f_author_id", _extra FROM "col_articles" WHERE "f_category" = ?1 AND "f_score" >= ?2 ORDER BY "f_score" DESC, id DESC LIMIT ?3;""";
    public const string SearchFts = """SELECT t0.id, t0._created_at, t0._updated_at, t0."f_title", t0."f_body", t0."f_category", t0."f_score", t0."f_views", t0."f_published", t0."f_rating", t0."f_author_id", t0._extra FROM "_ts_fts_articles" f INNER JOIN "col_articles" t0 ON t0.rowid = f.rowid AND t0.id = f.doc_id WHERE "_ts_fts_articles" MATCH ?1 ORDER BY f.rank ASC LIMIT ?2;""";
    public const string AggregateGroup = """SELECT "f_category", COUNT(*), AVG("f_score"), SUM("f_views"), MAX("f_rating") FROM "col_articles" GROUP BY "f_category" ORDER BY "f_category";""";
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
                conn.Exec(Sql.WriterOpenPragmas);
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

    public void StepDone(sqlite3_stmt stmt, string op)
    {
        var rc = raw.sqlite3_step(stmt);
        raw.sqlite3_reset(stmt);
        if (rc != raw.SQLITE_DONE)
        {
            throw new InvalidOperationException($"{op}: {raw.sqlite3_errmsg(Db).utf8_to_string()}");
        }
    }

    public static void TryStepDone(sqlite3_stmt stmt)
    {
        _ = raw.sqlite3_step(stmt);
        raw.sqlite3_reset(stmt);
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

internal readonly record struct AuthorInput(string Name, string Email, string Region);

internal readonly record struct ArticleInput(
    string Title,
    string Body,
    string Category,
    long Score,
    long? Views,
    bool? Published,
    double? Rating,
    string AuthorId);

internal readonly record struct ArticlePatch(long Score, long Views);

internal sealed class DbHandle : IDisposable
{
    private const int ReaderPoolSize = 8;

    private readonly Lock _writeLock = new();
    private readonly SqliteConn _writer;
    private readonly sqlite3_stmt _beginStmt;
    private readonly sqlite3_stmt _commitStmt;
    private readonly sqlite3_stmt _rollbackStmt;
    private readonly ArrayBufferWriter<byte> _oplogBuf = new(1024);
    private readonly Utf8JsonWriter _oplogWriter;
    private readonly object _readerLock = new();
    private readonly Stack<SqliteConn> _readers = new(ReaderPoolSize);
    private int _readerWaiters;
    private readonly string _nodeId;
    private readonly Hlc _clock;
    private readonly UlidGen _ulids;
    private readonly TimeProvider _time;
    private long _watermarkSeq;
    private long _watermarkHlc;

    public long WatermarkSeq => Volatile.Read(ref _watermarkSeq);
    public long WatermarkHlc => Volatile.Read(ref _watermarkHlc);

    private DbHandle(SqliteConn writer, string nodeId, Hlc clock, UlidGen ulids, TimeProvider time)
    {
        _writer = writer;
        _beginStmt = writer.Prepare(Sql.BeginImmediate);
        _commitStmt = writer.Prepare(Sql.Commit);
        _rollbackStmt = writer.Prepare(Sql.Rollback);
        _oplogWriter = new Utf8JsonWriter(_oplogBuf);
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
            handle._readers.Push(SqliteConn.Open(path, readOnly: true));
        }
        return handle;
    }

    public void Dispose()
    {
        _oplogWriter.Dispose();
        _writer.Dispose();
        lock (_readerLock)
        {
            while (_readers.Count > 0)
            {
                _readers.Pop().Dispose();
            }
        }
    }

    private SqliteConn RentReader()
    {
        lock (_readerLock)
        {
            while (_readers.Count == 0)
            {
                _readerWaiters++;
                try
                {
                    Monitor.Wait(_readerLock);
                }
                finally
                {
                    _readerWaiters--;
                }
            }
            return _readers.Pop();
        }
    }

    private void ReturnReader(SqliteConn conn)
    {
        lock (_readerLock)
        {
            _readers.Push(conn);
            if (_readerWaiters > 0)
            {
                Monitor.Pulse(_readerLock);
            }
        }
    }

    private void UpdateWatermark(long seq, long hlc)
    {
        UpdateAtomicMax(ref _watermarkSeq, seq);
        UpdateAtomicMax(ref _watermarkHlc, hlc);
    }

    private static void UpdateAtomicMax(ref long target, long value)
    {
        var current = Volatile.Read(ref target);
        while (value > current)
        {
            var prev = Interlocked.CompareExchange(ref target, value, current);
            if (prev == current)
            {
                return;
            }
            current = prev;
        }
    }

    private static string FormatNow(DateTimeOffset t) =>
        t.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);

    private static AuthorInput ParseAuthorInput(ReadOnlySpan<byte> payload)
    {
        if (!Utf8.IsValid(payload))
        {
            throw new InvalidOperationException("invalid utf8");
        }
        var reader = new Utf8JsonReader(payload);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            throw new InvalidOperationException("null author");
        }
        string? name = null;
        string? email = null;
        string? region = null;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                break;
            }
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                throw new InvalidOperationException("invalid author json");
            }
            if (reader.ValueTextEquals("name"u8))
            {
                reader.Read();
                name = reader.TokenType == JsonTokenType.Null ? null : reader.GetString();
            }
            else if (reader.ValueTextEquals("email"u8))
            {
                reader.Read();
                email = reader.TokenType == JsonTokenType.Null ? null : reader.GetString();
            }
            else if (reader.ValueTextEquals("region"u8))
            {
                reader.Read();
                region = reader.TokenType == JsonTokenType.Null ? null : reader.GetString();
            }
            else
            {
                reader.Read();
                reader.Skip();
            }
        }
        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(email) || string.IsNullOrEmpty(region))
        {
            throw new InvalidOperationException("invalid author");
        }
        return new AuthorInput(name, email, region);
    }

    private static ArticleInput ParseArticleInput(ReadOnlySpan<byte> payload)
    {
        if (!Utf8.IsValid(payload))
        {
            throw new InvalidOperationException("invalid utf8");
        }
        var reader = new Utf8JsonReader(payload);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            throw new InvalidOperationException("null article");
        }
        string? title = null;
        string? body = null;
        string? category = null;
        long score = 0;
        var hasScore = false;
        long? views = null;
        bool? published = null;
        double? rating = null;
        string? authorId = null;

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                break;
            }
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                throw new InvalidOperationException("invalid article json");
            }
            if (reader.ValueTextEquals("title"u8))
            {
                reader.Read();
                title = reader.TokenType == JsonTokenType.Null ? null : reader.GetString();
            }
            else if (reader.ValueTextEquals("body"u8))
            {
                reader.Read();
                body = reader.TokenType == JsonTokenType.Null ? null : reader.GetString();
            }
            else if (reader.ValueTextEquals("category"u8))
            {
                reader.Read();
                category = reader.TokenType == JsonTokenType.Null ? null : reader.GetString();
            }
            else if (reader.ValueTextEquals("score"u8))
            {
                reader.Read();
                score = reader.GetInt64();
                hasScore = true;
            }
            else if (reader.ValueTextEquals("views"u8))
            {
                reader.Read();
                views = reader.TokenType == JsonTokenType.Null ? null : reader.GetInt64();
            }
            else if (reader.ValueTextEquals("published"u8))
            {
                reader.Read();
                published = reader.TokenType == JsonTokenType.Null ? null : reader.GetBoolean();
            }
            else if (reader.ValueTextEquals("rating"u8))
            {
                reader.Read();
                rating = reader.TokenType == JsonTokenType.Null ? null : reader.GetDouble();
            }
            else if (reader.ValueTextEquals("author_id"u8))
            {
                reader.Read();
                authorId = reader.TokenType == JsonTokenType.Null ? null : reader.GetString();
            }
            else
            {
                reader.Read();
                reader.Skip();
            }
        }

        if (!hasScore)
        {
            throw new InvalidOperationException("missing score");
        }
        var input = new ArticleInput(
            title ?? string.Empty,
            body ?? string.Empty,
            category ?? string.Empty,
            score,
            views,
            published,
            rating,
            authorId ?? string.Empty);
        ValidateArticle(in input);
        return input;
    }

    private static ArticlePatch ParseArticlePatch(ReadOnlySpan<byte> payload)
    {
        if (!Utf8.IsValid(payload))
        {
            throw new InvalidOperationException("invalid utf8");
        }
        var reader = new Utf8JsonReader(payload);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
        {
            throw new InvalidOperationException("null patch");
        }
        long? score = null;
        long? views = null;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject)
            {
                break;
            }
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                throw new InvalidOperationException("invalid patch json");
            }
            if (reader.ValueTextEquals("score"u8))
            {
                reader.Read();
                score = reader.TokenType == JsonTokenType.Null ? null : reader.GetInt64();
            }
            else if (reader.ValueTextEquals("views"u8))
            {
                reader.Read();
                views = reader.TokenType == JsonTokenType.Null ? null : reader.GetInt64();
            }
            else
            {
                reader.Read();
                reader.Skip();
            }
        }
        if (score is null or < 0 || views is null or < 0)
        {
            throw new InvalidOperationException("invalid patch");
        }
        return new ArticlePatch(score.Value, views.Value);
    }

    private static void ValidateArticle(in ArticleInput input)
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

    private static void WriteArticleDoc(
        Utf8JsonWriter writer,
        string id,
        string createdAt,
        string updatedAt,
        in ArticleInput input,
        long views,
        bool published)
    {
        writer.WriteStartObject();
        writer.WriteString("id"u8, id);
        writer.WriteString("createdAt"u8, createdAt);
        writer.WriteString("updatedAt"u8, updatedAt);
        writer.WriteStartObject("data"u8);
        writer.WriteString("title"u8, input.Title);
        writer.WriteString("body"u8, input.Body);
        writer.WriteString("category"u8, input.Category);
        writer.WriteNumber("score"u8, input.Score);
        writer.WriteNumber("views"u8, views);
        writer.WriteBoolean("published"u8, published);
        if (input.Rating is { } rating)
        {
            writer.WriteNumber("rating"u8, rating);
        }
        writer.WriteString("author_id"u8, input.AuthorId);
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static void WriteArticleRow(Utf8JsonWriter writer, sqlite3_stmt stmt)
    {
        writer.WriteStartObject();
        writer.WriteString("id"u8, raw.sqlite3_column_blob(stmt, 0));
        writer.WriteString("createdAt"u8, raw.sqlite3_column_blob(stmt, 1));
        writer.WriteString("updatedAt"u8, raw.sqlite3_column_blob(stmt, 2));
        writer.WriteStartObject("data"u8);
        writer.WriteString("title"u8, raw.sqlite3_column_blob(stmt, 3));
        writer.WriteString("body"u8, raw.sqlite3_column_blob(stmt, 4));
        writer.WriteString("category"u8, raw.sqlite3_column_blob(stmt, 5));
        writer.WriteNumber("score"u8, raw.sqlite3_column_int64(stmt, 6));
        writer.WriteNumber("views"u8, raw.sqlite3_column_int64(stmt, 7));
        writer.WriteBoolean("published"u8, raw.sqlite3_column_int64(stmt, 8) != 0);
        if (raw.sqlite3_column_type(stmt, 9) != raw.SQLITE_NULL)
        {
            writer.WriteNumber("rating"u8, raw.sqlite3_column_double(stmt, 9));
        }
        writer.WriteString("author_id"u8, raw.sqlite3_column_blob(stmt, 10));
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static void WriteUpdatedArticleRow(
        Utf8JsonWriter writer,
        sqlite3_stmt stmt,
        string id,
        string updatedAt,
        long score,
        long views)
    {
        writer.WriteStartObject();
        writer.WriteString("id"u8, id);
        writer.WriteString("createdAt"u8, raw.sqlite3_column_blob(stmt, 1));
        writer.WriteString("updatedAt"u8, updatedAt);
        writer.WriteStartObject("data"u8);
        writer.WriteString("title"u8, raw.sqlite3_column_blob(stmt, 2));
        writer.WriteString("body"u8, raw.sqlite3_column_blob(stmt, 3));
        writer.WriteString("category"u8, raw.sqlite3_column_blob(stmt, 4));
        writer.WriteNumber("score"u8, score);
        writer.WriteNumber("views"u8, views);
        writer.WriteBoolean("published"u8, raw.sqlite3_column_int64(stmt, 5) != 0);
        if (raw.sqlite3_column_type(stmt, 6) != raw.SQLITE_NULL)
        {
            writer.WriteNumber("rating"u8, raw.sqlite3_column_double(stmt, 6));
        }
        writer.WriteString("author_id"u8, raw.sqlite3_column_blob(stmt, 7));
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private long AppendOpLog(string collection, string kind, string docId, ReadOnlySpan<byte> payload, string now, ulong nowMs, long hlc)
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
        _writer.StepDone(opStmt, "oplog insert");
        var seq = raw.sqlite3_last_insert_rowid(_writer.Db);

        var verStmt = _writer.Prepare(Sql.UpsertDocVer);
        raw.sqlite3_bind_text(verStmt, 1, collection);
        raw.sqlite3_bind_text(verStmt, 2, docId);
        raw.sqlite3_bind_int64(verStmt, 3, hlc);
        raw.sqlite3_bind_text(verStmt, 4, _nodeId);
        raw.sqlite3_bind_int64(verStmt, 5, 0);
        _writer.StepDone(verStmt, "doc_versions upsert");
        return seq;
    }

    public string InsertAuthor(ReadOnlySpan<byte> payload)
    {
        var input = ParseAuthorInput(payload);

        lock (_writeLock)
        {
            var nowTime = _time.GetUtcNow();
            var now = FormatNow(nowTime);
            var ms = (ulong)nowTime.ToUnixTimeMilliseconds();
            var id = _ulids.Next(ms);
            var hlc = _clock.Next((long)ms);

            _writer.StepDone(_beginStmt, "begin");
            try
            {
                var stmt = _writer.Prepare(Sql.InsertAuthor);
                raw.sqlite3_bind_text(stmt, 1, id);
                raw.sqlite3_bind_text(stmt, 2, now);
                raw.sqlite3_bind_text(stmt, 3, now);
                raw.sqlite3_bind_text(stmt, 4, input.Name);
                raw.sqlite3_bind_text(stmt, 5, input.Email);
                raw.sqlite3_bind_text(stmt, 6, input.Region);
                _writer.StepDone(stmt, "insert author");

                var seq = AppendOpLog("authors", "doc_insert", id, payload, now, ms, hlc);
                UpdateWatermark(seq, hlc);
                _writer.StepDone(_commitStmt, "commit");
                return id;
            }
            catch
            {
                SqliteConn.TryStepDone(_rollbackStmt);
                throw;
            }
        }
    }

    public (string Id, int BytesOut) InsertArticle(ReadOnlySpan<byte> payload, ArrayBufferWriter<byte> output, Utf8JsonWriter writer)
    {
        var input = ParseArticleInput(payload);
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

            _writer.StepDone(_beginStmt, "begin");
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
                _writer.StepDone(stmt, "insert article");
                var rowid = raw.sqlite3_last_insert_rowid(_writer.Db);

                var ftsStmt = _writer.Prepare(Sql.FtsUpsert);
                raw.sqlite3_bind_int64(ftsStmt, 1, rowid);
                raw.sqlite3_bind_text(ftsStmt, 2, id);
                raw.sqlite3_bind_text(ftsStmt, 3, $"{input.Title}\n{input.Body}");
                _writer.StepDone(ftsStmt, "fts upsert");

                output.ResetWrittenCount();
                writer.Reset(output);
                WriteArticleDoc(writer, id, now, now, in input, views, pub);
                writer.Flush();

                var seq = AppendOpLog("articles", "doc_insert", id, output.WrittenSpan, now, ms, hlc);
                UpdateWatermark(seq, hlc);
                _writer.StepDone(_commitStmt, "commit");
                return (id, output.WrittenCount);
            }
            catch
            {
                SqliteConn.TryStepDone(_rollbackStmt);
                throw;
            }
        }
    }

    public (string[] Ids, int BytesOut) BulkInsertArticles(byte[][] payloads, ArrayBufferWriter<byte> output, Utf8JsonWriter writer)
    {
        var parsed = new ArticleInput[payloads.Length];
        for (var i = 0; i < payloads.Length; i++)
        {
            parsed[i] = ParseArticleInput(payloads[i]);
        }

        lock (_writeLock)
        {
            var nowTime = _time.GetUtcNow();
            var now = FormatNow(nowTime);
            var ms = (ulong)nowTime.ToUnixTimeMilliseconds();

            _writer.StepDone(_beginStmt, "begin");
            try
            {
                var stmt = _writer.Prepare(Sql.InsertArticle);
                var ftsStmt = _writer.Prepare(Sql.FtsUpsert);
                var ids = new string[parsed.Length];
                long maxSeq = 0;
                long maxHlc = 0;

                output.ResetWrittenCount();
                writer.Reset(output);
                writer.WriteStartObject();
                writer.WriteStartArray("results"u8);

                for (var i = 0; i < parsed.Length; i++)
                {
                    ref readonly var input = ref parsed[i];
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
                    _writer.StepDone(stmt, "bulk insert");
                    var rowid = raw.sqlite3_last_insert_rowid(_writer.Db);

                    raw.sqlite3_bind_int64(ftsStmt, 1, rowid);
                    raw.sqlite3_bind_text(ftsStmt, 2, id);
                    raw.sqlite3_bind_text(ftsStmt, 3, $"{input.Title}\n{input.Body}");
                    _writer.StepDone(ftsStmt, "bulk fts");

                    _oplogBuf.ResetWrittenCount();
                    _oplogWriter.Reset(_oplogBuf);
                    WriteArticleDoc(_oplogWriter, id, now, now, in input, views, pub);
                    _oplogWriter.Flush();

                    var seq = AppendOpLog("articles", "doc_insert", id, _oplogBuf.WrittenSpan, now, ms, hlc);
                    if (seq > maxSeq)
                    {
                        maxSeq = seq;
                    }
                    if (hlc > maxHlc)
                    {
                        maxHlc = hlc;
                    }

                    ids[i] = id;
                    writer.WriteStartObject();
                    writer.WriteString("op"u8, "Create"u8);
                    writer.WriteString("collection"u8, "articles"u8);
                    writer.WriteString("id"u8, id);
                    writer.WritePropertyName("document"u8);
                    writer.WriteRawValue(_oplogBuf.WrittenSpan, skipInputValidation: true);
                    writer.WriteEndObject();
                }

                UpdateWatermark(maxSeq, maxHlc);
                _writer.StepDone(_commitStmt, "commit");

                writer.WriteEndArray();
                writer.WriteEndObject();
                writer.Flush();
                return (ids, output.WrittenCount);
            }
            catch
            {
                SqliteConn.TryStepDone(_rollbackStmt);
                throw;
            }
        }
    }

    public int GetArticle(string id, ArrayBufferWriter<byte> output, Utf8JsonWriter writer)
    {
        var r = RentReader();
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
            output.ResetWrittenCount();
            writer.Reset(output);
            WriteArticleRow(writer, stmt);
            writer.Flush();
            raw.sqlite3_reset(stmt);
            return output.WrittenCount;
        }
        finally
        {
            ReturnReader(r);
        }
    }

    public int UpdateArticlePartial(string id, ReadOnlySpan<byte> payload, ArrayBufferWriter<byte> output, Utf8JsonWriter writer)
    {
        var patch = ParseArticlePatch(payload);

        lock (_writeLock)
        {
            var nowTime = _time.GetUtcNow();
            var now = FormatNow(nowTime);
            var ms = (ulong)nowTime.ToUnixTimeMilliseconds();
            var hlc = _clock.Next((long)ms);

            _writer.StepDone(_beginStmt, "begin");
            try
            {
                var stmt = _writer.Prepare(Sql.UpdateArticle);
                raw.sqlite3_bind_text(stmt, 1, now);
                raw.sqlite3_bind_int64(stmt, 2, patch.Score);
                raw.sqlite3_bind_int64(stmt, 3, patch.Views);
                raw.sqlite3_bind_text(stmt, 4, id);

                var rc = raw.sqlite3_step(stmt);
                if (rc != raw.SQLITE_ROW)
                {
                    raw.sqlite3_reset(stmt);
                    throw new InvalidOperationException("not found");
                }

                output.ResetWrittenCount();
                writer.Reset(output);
                WriteUpdatedArticleRow(writer, stmt, id, now, patch.Score, patch.Views);
                writer.Flush();

                rc = raw.sqlite3_step(stmt);
                raw.sqlite3_reset(stmt);
                if (rc != raw.SQLITE_DONE)
                {
                    throw new InvalidOperationException($"update article: {raw.sqlite3_errmsg(_writer.Db).utf8_to_string()}");
                }

                var seq = AppendOpLog("articles", "doc_update", id, output.WrittenSpan, now, ms, hlc);
                UpdateWatermark(seq, hlc);
                _writer.StepDone(_commitStmt, "commit");
                return output.WrittenCount;
            }
            catch
            {
                SqliteConn.TryStepDone(_rollbackStmt);
                throw;
            }
        }
    }

    public (int BytesOut, int Count) QueryFilteredSort(string category, long minScore, int limit, ArrayBufferWriter<byte> output, Utf8JsonWriter writer)
    {
        var r = RentReader();
        try
        {
            var stmt = r.Prepare(Sql.QueryFiltered);
            raw.sqlite3_bind_text(stmt, 1, category);
            raw.sqlite3_bind_int64(stmt, 2, minScore);
            raw.sqlite3_bind_int64(stmt, 3, limit);

            output.ResetWrittenCount();
            writer.Reset(output);
            writer.WriteStartObject();
            writer.WriteStartArray("items"u8);
            var count = 0;
            while (true)
            {
                var rc = raw.sqlite3_step(stmt);
                if (rc == raw.SQLITE_ROW)
                {
                    WriteArticleRow(writer, stmt);
                    count++;
                    continue;
                }
                raw.sqlite3_reset(stmt);
                if (rc != raw.SQLITE_DONE)
                {
                    throw new InvalidOperationException($"query: {raw.sqlite3_errmsg(r.Db).utf8_to_string()}");
                }
                break;
            }
            writer.WriteEndArray();
            writer.WriteNumber("total"u8, -1);
            writer.WriteNumber("limit"u8, limit);
            writer.WriteNumber("offset"u8, 0);
            writer.WriteEndObject();
            writer.Flush();
            return (output.WrittenCount, count);
        }
        finally
        {
            ReturnReader(r);
        }
    }

    public (int BytesOut, int Count) SearchFts(string term, int limit, ArrayBufferWriter<byte> output, Utf8JsonWriter writer)
    {
        var ftsQuery = term.Contains('"', StringComparison.Ordinal)
            ? $"\"{term.Replace("\"", "\"\"", StringComparison.Ordinal)}\"*"
            : $"\"{term}\"*";

        var r = RentReader();
        try
        {
            var stmt = r.Prepare(Sql.SearchFts);
            raw.sqlite3_bind_text(stmt, 1, ftsQuery);
            raw.sqlite3_bind_int64(stmt, 2, limit);

            output.ResetWrittenCount();
            writer.Reset(output);
            writer.WriteStartObject();
            writer.WriteStartArray("items"u8);
            var count = 0;
            while (true)
            {
                var rc = raw.sqlite3_step(stmt);
                if (rc == raw.SQLITE_ROW)
                {
                    WriteArticleRow(writer, stmt);
                    count++;
                    continue;
                }
                raw.sqlite3_reset(stmt);
                if (rc != raw.SQLITE_DONE)
                {
                    throw new InvalidOperationException($"search: {raw.sqlite3_errmsg(r.Db).utf8_to_string()}");
                }
                break;
            }
            writer.WriteEndArray();
            writer.WriteNumber("total"u8, -1);
            writer.WriteNumber("limit"u8, limit);
            writer.WriteNumber("offset"u8, 0);
            writer.WriteEndObject();
            writer.Flush();
            return (output.WrittenCount, count);
        }
        finally
        {
            ReturnReader(r);
        }
    }

    public (int BytesOut, int Count) AggregateGroupBy(ArrayBufferWriter<byte> output, Utf8JsonWriter writer)
    {
        var r = RentReader();
        try
        {
            var stmt = r.Prepare(Sql.AggregateGroup);
            output.ResetWrittenCount();
            writer.Reset(output);
            writer.WriteStartObject();
            writer.WriteStartArray("rows"u8);
            var count = 0;
            while (true)
            {
                var rc = raw.sqlite3_step(stmt);
                if (rc == raw.SQLITE_ROW)
                {
                    writer.WriteStartObject();
                    writer.WriteString("category"u8, raw.sqlite3_column_blob(stmt, 0));
                    writer.WriteNumber("count"u8, raw.sqlite3_column_int64(stmt, 1));
                    writer.WriteNumber("avg_score"u8, raw.sqlite3_column_double(stmt, 2));
                    writer.WriteNumber("sum_views"u8, raw.sqlite3_column_int64(stmt, 3));
                    writer.WriteNumber("max_rating"u8, raw.sqlite3_column_double(stmt, 4));
                    writer.WriteEndObject();
                    count++;
                    continue;
                }
                raw.sqlite3_reset(stmt);
                if (rc != raw.SQLITE_DONE)
                {
                    throw new InvalidOperationException($"aggregate: {raw.sqlite3_errmsg(r.Db).utf8_to_string()}");
                }
                break;
            }
            writer.WriteEndArray();
            writer.WriteEndObject();
            writer.Flush();
            return (output.WrittenCount, count);
        }
        finally
        {
            ReturnReader(r);
        }
    }
}
