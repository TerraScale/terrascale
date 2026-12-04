namespace TerraScale.Engine.Replication;

internal static class ReplicationSchema
{
    public const string BootstrapSql = """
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
            superseded INTEGER NOT NULL DEFAULT 0
        );
        CREATE INDEX IF NOT EXISTS idx_ts_oplog_origin_hlc ON _ts_oplog (origin_node, hlc);
        CREATE INDEX IF NOT EXISTS idx_ts_oplog_hlc ON _ts_oplog (hlc);
        CREATE INDEX IF NOT EXISTS idx_ts_oplog_collection_kind ON _ts_oplog (collection, kind);
        CREATE INDEX IF NOT EXISTS idx_ts_oplog_collection_seq ON _ts_oplog (collection, seq);
        CREATE TABLE IF NOT EXISTS _ts_meta (
            key TEXT PRIMARY KEY,
            value TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS _ts_db_tombstones (
            database_key TEXT PRIMARY KEY,
            hlc INTEGER NOT NULL,
            origin_node TEXT NOT NULL,
            deleted_at TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS _ts_peer_cursors (
            peer_node TEXT PRIMARY KEY,
            last_seq INTEGER NOT NULL,
            updated_at TEXT NOT NULL
        );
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

    public const string UpsertTombstoneSql = """
        INSERT INTO _ts_db_tombstones (database_key, hlc, origin_node, deleted_at)
        VALUES (@key, @hlc, @origin, @at)
        ON CONFLICT(database_key) DO UPDATE SET hlc = excluded.hlc, origin_node = excluded.origin_node, deleted_at = excluded.deleted_at
        WHERE excluded.hlc > _ts_db_tombstones.hlc
           OR (excluded.hlc = _ts_db_tombstones.hlc AND excluded.origin_node > _ts_db_tombstones.origin_node);
        """;

    public const string SupersededColumnCountSql = "SELECT COUNT(*) FROM pragma_table_info('_ts_oplog') WHERE name = 'superseded';";

    public const string AddSupersededColumnSql = "ALTER TABLE _ts_oplog ADD COLUMN superseded INTEGER NOT NULL DEFAULT 0;";

    public const string MarkSupersededSql = "UPDATE _ts_oplog SET superseded = 1 WHERE seq = @seq;";

    public const string MaxHlcSql = "SELECT COALESCE(MAX(hlc), 0) FROM _ts_oplog;";

    public const string StatsSql = "SELECT COALESCE(MAX(seq), 0), COALESCE(MAX(hlc), 0) FROM _ts_oplog;";
}
