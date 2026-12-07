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
        CREATE INDEX IF NOT EXISTS idx_ts_oplog_doc ON _ts_oplog (collection, doc_id, hlc);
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
        CREATE TABLE IF NOT EXISTS _ts_deferred_ops (
            op_id TEXT PRIMARY KEY,
            source_peer TEXT NOT NULL,
            source_seq INTEGER NOT NULL,
            origin_node TEXT NOT NULL,
            hlc INTEGER NOT NULL,
            kind TEXT NOT NULL,
            collection TEXT NOT NULL,
            doc_id TEXT,
            payload TEXT NOT NULL,
            created_at TEXT NOT NULL,
            attempts INTEGER NOT NULL DEFAULT 0,
            reason TEXT NOT NULL,
            first_deferred_at TEXT NOT NULL,
            last_attempt_at TEXT NOT NULL
        );
        CREATE INDEX IF NOT EXISTS idx_ts_deferred_ops_hlc ON _ts_deferred_ops (hlc, origin_node);
        CREATE TABLE IF NOT EXISTS _ts_origin_watermarks (
            origin_node TEXT PRIMARY KEY,
            max_seq INTEGER NOT NULL,
            max_hlc INTEGER NOT NULL,
            updated_at TEXT NOT NULL
        );
        CREATE TABLE IF NOT EXISTS _ts_local_consumers (
            consumer TEXT NOT NULL,
            node_id TEXT NOT NULL,
            seq INTEGER NOT NULL,
            restore_epoch INTEGER NOT NULL,
            state TEXT NOT NULL,
            started_at TEXT NOT NULL,
            updated_at TEXT NOT NULL,
            PRIMARY KEY (consumer, node_id)
        ) WITHOUT ROWID;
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

    public const string CompactOpLogSql = """
        DELETE FROM _ts_oplog WHERE seq IN (
            SELECT o.seq FROM _ts_oplog o
            WHERE o.seq <= @minSeq
              AND o.created_at < @cutoff
              AND o.seq < (SELECT MAX(m.seq) FROM _ts_oplog m)
              AND o.kind IN (@insert, @update, @upsert, @delete)
              AND o.doc_id IS NOT NULL
              AND (o.superseded = 1 OR EXISTS (
                  SELECT 1 FROM _ts_oplog n
                  WHERE n.collection = o.collection AND n.doc_id = o.doc_id AND n.superseded = 0
                    AND (n.hlc > o.hlc OR (n.hlc = o.hlc AND n.origin_node > o.origin_node))))
            ORDER BY o.seq ASC
            LIMIT @batch);
        """;

    public const string CollectionVersionColumnCountSql = "SELECT COUNT(*) FROM pragma_table_info('_ts_collections') WHERE name = 'hlc';";

    public const string AddCollectionVersionColumnsSql =
        "ALTER TABLE _ts_collections ADD COLUMN hlc INTEGER NOT NULL DEFAULT 0; ALTER TABLE _ts_collections ADD COLUMN origin_node TEXT NOT NULL DEFAULT '';";

    public const string MaxHlcSql = "SELECT COALESCE(MAX(hlc), 0) FROM _ts_oplog;";

    public const string StatsSql = "SELECT COALESCE(MAX(seq), 0), COALESCE(MAX(hlc), 0) FROM _ts_oplog;";
}
