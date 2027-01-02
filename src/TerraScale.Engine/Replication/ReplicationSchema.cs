namespace TerraScale.Engine.Replication;

internal static class ReplicationSchema
{
    public const string BootstrapSql = $"""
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
        CREATE INDEX IF NOT EXISTS idx_ts_oplog_doc ON _ts_oplog (collection, doc_id, hlc);
        CREATE INDEX IF NOT EXISTS idx_ts_oplog_superseded ON _ts_oplog (seq) WHERE superseded = 1;
        CREATE INDEX IF NOT EXISTS idx_ts_oplog_collection_ddl ON _ts_oplog (collection, kind, {OpLogApplier.MarkedDdlSql}, hlc, origin_node) WHERE {OpLogApplier.DdlKindsSql};
        CREATE TABLE IF NOT EXISTS _ts_delete_effects (
            parent_collection TEXT NOT NULL,
            parent_id TEXT NOT NULL,
            delete_hlc INTEGER NOT NULL,
            delete_origin TEXT NOT NULL,
            child_collection TEXT NOT NULL,
            child_id TEXT NOT NULL,
            field TEXT NOT NULL,
            depth INTEGER NOT NULL,
            ref_id TEXT,
            snapshot TEXT,
            child_hlc INTEGER NOT NULL,
            child_origin TEXT NOT NULL,
            mark_hlc INTEGER NOT NULL,
            mark_origin TEXT NOT NULL,
            stamp TEXT,
            PRIMARY KEY (parent_collection, parent_id, delete_hlc, delete_origin, child_collection, child_id, field)
        ) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS idx_ts_delete_effects_child ON _ts_delete_effects (child_collection, child_id) WHERE field = '' AND child_id <> '';
        CREATE TABLE IF NOT EXISTS _ts_meta (
            key TEXT PRIMARY KEY,
            value TEXT NOT NULL
        ) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS _ts_peer_cursors (
            peer_node TEXT PRIMARY KEY,
            last_seq INTEGER NOT NULL,
            updated_at TEXT NOT NULL
        ) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS _ts_doc_versions (
            collection TEXT NOT NULL,
            doc_id TEXT NOT NULL,
            hlc INTEGER NOT NULL,
            origin_node TEXT NOT NULL,
            deleted INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (collection, doc_id)
        ) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS idx_ts_doc_versions_deleted ON _ts_doc_versions (origin_node) WHERE deleted = 1;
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
            last_attempt_at TEXT NOT NULL,
            next_attempt_at TEXT NOT NULL DEFAULT '',
            wait_key TEXT NOT NULL DEFAULT '',
            retries INTEGER NOT NULL DEFAULT 0,
            epoch_hlc INTEGER,
            epoch_origin TEXT
        );
        CREATE INDEX IF NOT EXISTS idx_ts_deferred_ops_hlc ON _ts_deferred_ops (hlc, origin_node);
        CREATE TABLE IF NOT EXISTS _ts_dead_letters (
            letter_id TEXT PRIMARY KEY,
            op_id TEXT NOT NULL,
            source_peer TEXT NOT NULL,
            source_seq INTEGER NOT NULL,
            origin_node TEXT,
            hlc INTEGER NOT NULL,
            kind TEXT,
            collection TEXT,
            doc_id TEXT,
            payload TEXT,
            created_at TEXT,
            reason_code TEXT NOT NULL,
            reason TEXT NOT NULL,
            attempts INTEGER NOT NULL,
            first_attempt_at TEXT NOT NULL,
            last_attempt_at TEXT NOT NULL,
            epoch_hlc INTEGER,
            epoch_origin TEXT
        );
        CREATE INDEX IF NOT EXISTS idx_ts_dead_letters_redrive ON _ts_dead_letters (reason_code, hlc, letter_id);
        CREATE TABLE IF NOT EXISTS _ts_origin_watermarks (
            origin_node TEXT PRIMARY KEY,
            max_seq INTEGER NOT NULL,
            max_hlc INTEGER NOT NULL,
            updated_at TEXT NOT NULL
        ) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS _ts_superseded_bookmarks (
            origin_node TEXT NOT NULL,
            hlc INTEGER NOT NULL,
            PRIMARY KEY (origin_node, hlc)
        ) WITHOUT ROWID;
        CREATE TRIGGER IF NOT EXISTS _ts_oplog_compact_bookmark AFTER DELETE ON _ts_oplog
        BEGIN
            INSERT OR IGNORE INTO _ts_superseded_bookmarks (origin_node, hlc) VALUES (OLD.origin_node, OLD.hlc);
        END;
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
        CREATE TABLE IF NOT EXISTS _ts_index_versions (
            collection TEXT NOT NULL,
            epoch_hlc INTEGER NOT NULL DEFAULT 0,
            epoch_origin TEXT NOT NULL DEFAULT '',
            index_name TEXT NOT NULL,
            hlc INTEGER NOT NULL,
            origin_node TEXT NOT NULL,
            dropped INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (collection, epoch_hlc, epoch_origin, index_name)
        ) WITHOUT ROWID;
        CREATE TRIGGER IF NOT EXISTS _ts_oplog_index_create_version AFTER INSERT ON _ts_oplog
        WHEN NEW.kind = 'idx_create' AND json_valid(NEW.payload) AND json_type(NEW.payload, '$.index.name') = 'text'
        BEGIN
            INSERT INTO _ts_index_versions (collection, epoch_hlc, epoch_origin, index_name, hlc, origin_node, dropped)
            VALUES (NEW.collection, COALESCE(NEW.epoch_hlc, 0), COALESCE(NEW.epoch_origin, ''), json_extract(NEW.payload, '$.index.name'), NEW.hlc, NEW.origin_node, 0)
            ON CONFLICT(collection, epoch_hlc, epoch_origin, index_name) DO UPDATE SET
                hlc = excluded.hlc,
                origin_node = excluded.origin_node,
                dropped = excluded.dropped
            WHERE excluded.hlc > _ts_index_versions.hlc
               OR (excluded.hlc = _ts_index_versions.hlc AND excluded.origin_node > _ts_index_versions.origin_node);
        END;
        CREATE TRIGGER IF NOT EXISTS _ts_oplog_index_drop_version AFTER INSERT ON _ts_oplog
        WHEN NEW.kind = 'idx_drop' AND json_valid(NEW.payload) AND json_type(NEW.payload, '$.indexName') = 'text'
        BEGIN
            INSERT INTO _ts_index_versions (collection, epoch_hlc, epoch_origin, index_name, hlc, origin_node, dropped)
            VALUES (NEW.collection, COALESCE(NEW.epoch_hlc, 0), COALESCE(NEW.epoch_origin, ''), json_extract(NEW.payload, '$.indexName'), NEW.hlc, NEW.origin_node, 1)
            ON CONFLICT(collection, epoch_hlc, epoch_origin, index_name) DO UPDATE SET
                hlc = excluded.hlc,
                origin_node = excluded.origin_node,
                dropped = excluded.dropped
            WHERE excluded.hlc > _ts_index_versions.hlc
               OR (excluded.hlc = _ts_index_versions.hlc AND excluded.origin_node > _ts_index_versions.origin_node);
        END;
        """;

    public const string PlatformBootstrapSql = """
        CREATE TABLE IF NOT EXISTS _ts_db_tombstones (
            database_key TEXT PRIMARY KEY,
            hlc INTEGER NOT NULL,
            origin_node TEXT NOT NULL,
            deleted_at TEXT NOT NULL,
            queued_hlc INTEGER NOT NULL DEFAULT 0
        ) WITHOUT ROWID;
        CREATE TABLE IF NOT EXISTS _ts_pending_db_deletes (
            database_key TEXT PRIMARY KEY,
            op_id TEXT NOT NULL,
            hlc INTEGER NOT NULL,
            origin_node TEXT NOT NULL,
            reason TEXT NOT NULL,
            attempts INTEGER NOT NULL,
            first_attempt_at TEXT NOT NULL,
            last_attempt_at TEXT NOT NULL,
            next_attempt_at TEXT NOT NULL,
            seeded INTEGER NOT NULL DEFAULT 0
        ) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS idx_ts_pending_db_deletes_due ON _ts_pending_db_deletes (next_attempt_at);
        CREATE TABLE IF NOT EXISTS _ts_replication_backlogs (
            database_key TEXT PRIMARY KEY,
            parked INTEGER NOT NULL,
            dead_letters INTEGER NOT NULL,
            updated_at TEXT NOT NULL
        ) WITHOUT ROWID;
        """;

    public const string UpsertTombstoneSql = """
        INSERT INTO _ts_db_tombstones (database_key, hlc, origin_node, deleted_at, queued_hlc)
        VALUES (@key, @hlc, @origin, @at, @hlc)
        ON CONFLICT(database_key) DO UPDATE SET hlc = excluded.hlc, origin_node = excluded.origin_node, deleted_at = excluded.deleted_at, queued_hlc = excluded.hlc
        WHERE excluded.hlc > _ts_db_tombstones.hlc
           OR (excluded.hlc = _ts_db_tombstones.hlc AND excluded.origin_node > _ts_db_tombstones.origin_node);
        """;

    public const string UpsertPendingDatabaseDeleteSql = """
        INSERT INTO _ts_pending_db_deletes (database_key, op_id, hlc, origin_node, reason, attempts, first_attempt_at, last_attempt_at, next_attempt_at, seeded)
        VALUES (@key, @opId, @hlc, @origin, @reason, @attempts, @at, @at, '', @seeded)
        ON CONFLICT(database_key) DO UPDATE SET
            op_id = CASE WHEN excluded.hlc > _ts_pending_db_deletes.hlc THEN excluded.op_id ELSE _ts_pending_db_deletes.op_id END,
            origin_node = CASE WHEN excluded.hlc > _ts_pending_db_deletes.hlc THEN excluded.origin_node ELSE _ts_pending_db_deletes.origin_node END,
            seeded = CASE WHEN excluded.hlc > _ts_pending_db_deletes.hlc THEN excluded.seeded ELSE _ts_pending_db_deletes.seeded END,
            hlc = MAX(_ts_pending_db_deletes.hlc, excluded.hlc),
            reason = excluded.reason,
            next_attempt_at = '';
        """;

    public const string UnqueuedRemoteTombstonesSql = """
        SELECT t.database_key, t.hlc, t.origin_node,
               COALESCE((SELECT o.op_id FROM _ts_oplog o WHERE o.kind = 'db_delete' AND o.hlc = t.hlc AND o.origin_node = t.origin_node LIMIT 1), '')
        FROM _ts_db_tombstones t WHERE t.origin_node <> @self AND t.hlc > t.queued_hlc;
        """;

    public const string SeedPendingDatabaseDeleteSql = """
        INSERT INTO _ts_pending_db_deletes (database_key, op_id, hlc, origin_node, reason, attempts, first_attempt_at, last_attempt_at, next_attempt_at, seeded)
        VALUES (@key, @opId, @hlc, @origin, 'Recorded at upgrade from a tombstone that no pending delete covered yet.', 0, @now, @now, '', 1)
        ON CONFLICT(database_key) DO UPDATE SET
            op_id = CASE WHEN excluded.hlc > _ts_pending_db_deletes.hlc THEN excluded.op_id ELSE _ts_pending_db_deletes.op_id END,
            origin_node = CASE WHEN excluded.hlc > _ts_pending_db_deletes.hlc THEN excluded.origin_node ELSE _ts_pending_db_deletes.origin_node END,
            hlc = MAX(_ts_pending_db_deletes.hlc, excluded.hlc),
            next_attempt_at = '';
        """;

    public const string MarkRemoteTombstonesQueuedSql = "UPDATE _ts_db_tombstones SET queued_hlc = hlc WHERE origin_node <> @self AND hlc > queued_hlc;";

    public const string DeferredNextAttemptColumnCountSql = "SELECT COUNT(*) FROM pragma_table_info('_ts_deferred_ops') WHERE name = 'next_attempt_at';";

    public const string AddDeferredNextAttemptColumnSql = "ALTER TABLE _ts_deferred_ops ADD COLUMN next_attempt_at TEXT NOT NULL DEFAULT '';";

    public const string DeferredWaitKeyColumnCountSql = "SELECT COUNT(*) FROM pragma_table_info('_ts_deferred_ops') WHERE name = 'wait_key';";

    public const string AddDeferredWaitKeyColumnSql = "ALTER TABLE _ts_deferred_ops ADD COLUMN wait_key TEXT NOT NULL DEFAULT '';";

    public const string DeferredRetriesColumnCountSql = "SELECT COUNT(*) FROM pragma_table_info('_ts_deferred_ops') WHERE name = 'retries';";

    public const string AddDeferredRetriesColumnSql = "ALTER TABLE _ts_deferred_ops ADD COLUMN retries INTEGER NOT NULL DEFAULT 0;";

    public const string TombstoneQueuedColumnCountSql = "SELECT COUNT(*) FROM pragma_table_info('_ts_db_tombstones') WHERE name = 'queued_hlc';";

    public const string AddTombstoneQueuedColumnSql = "ALTER TABLE _ts_db_tombstones ADD COLUMN queued_hlc INTEGER NOT NULL DEFAULT 0;";

    public const string DeferredIndexesSql = """
        CREATE INDEX IF NOT EXISTS idx_ts_deferred_ops_due ON _ts_deferred_ops (next_attempt_at);
        CREATE INDEX IF NOT EXISTS idx_ts_deferred_ops_wait ON _ts_deferred_ops (wait_key);
        CREATE INDEX IF NOT EXISTS idx_ts_deferred_ops_collection ON _ts_deferred_ops (collection, kind);
        CREATE INDEX IF NOT EXISTS idx_ts_dead_letters_collection ON _ts_dead_letters (collection, kind);
        """;

    public const string RollbackSafeParkedAttemptsSql = "UPDATE _ts_deferred_ops SET attempts = @attempts WHERE attempts >= 0;";

    public static string EpochColumnCountSql(string table, string column) =>
        $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = '{column}';";

    public static string AddEpochColumnSql(string table, string column, string type) =>
        $"ALTER TABLE {table} ADD COLUMN {column} {type};";

    public const string SupersededColumnCountSql = "SELECT COUNT(*) FROM pragma_table_info('_ts_oplog') WHERE name = 'superseded';";

    public const string AddSupersededColumnSql = "ALTER TABLE _ts_oplog ADD COLUMN superseded INTEGER NOT NULL DEFAULT 0;";

    public const string MarkSupersededSql = "UPDATE _ts_oplog SET superseded = 1 WHERE seq = @seq;";

    private const string CompactionLiveVersionSql = """
        FROM _ts_oplog n
        WHERE n.collection = o.collection AND n.doc_id = o.doc_id AND n.superseded = 0
          AND COALESCE(n.epoch_hlc, -1) = COALESCE(o.epoch_hlc, -1)
          AND COALESCE(n.epoch_origin, '') = COALESCE(o.epoch_origin, '')
          AND n.kind IN (@insert, @update, @upsert)
        """;

    public const string CompactionDominatedSql = $"""
        o.kind IN (@insert, @update, @upsert)
        AND (o.hlc < (SELECT n.hlc {CompactionLiveVersionSql} ORDER BY n.hlc DESC LIMIT 1)
            OR EXISTS (SELECT 1 {CompactionLiveVersionSql} AND n.hlc = o.hlc AND n.origin_node > o.origin_node))
        """;

    public const string CompactionRemovableSql = $"""
        (({CompactionDominatedSql})
        OR (o.kind IN (@insert, @update, @upsert) AND EXISTS (
            SELECT 1 FROM _ts_doc_versions v
            JOIN _ts_oplog d ON d.origin_node = v.origin_node AND d.hlc = v.hlc
            WHERE v.collection = o.collection AND v.doc_id = o.doc_id AND v.deleted = 1
              AND (v.hlc > o.hlc OR (v.hlc = o.hlc AND v.origin_node > o.origin_node))
              AND d.kind = '{OpLogKinds.DocumentDelete}' AND d.superseded = 0
              AND d.seq <= @horizon AND d.created_at < @deletedCutoff))
        OR (o.kind IN (@insert, @update, @upsert) AND o.epoch_hlc IS NOT NULL AND EXISTS (
            SELECT 1 FROM _ts_oplog x
            WHERE x.collection = o.collection AND x.kind = '{OpLogKinds.CollectionDrop}'
              AND x.kind IN ('{OpLogKinds.CollectionCreate}', '{OpLogKinds.CollectionDrop}')
              AND (instr(x.payload, '{OpLogApplier.EpochedMarker}') > 0) = 1
              AND (x.hlc, x.origin_node) > (o.epoch_hlc, COALESCE(o.epoch_origin, ''))
              AND x.seq <= @horizon AND x.created_at < @deletedCutoff))
        OR (o.collection <> 'databases'
            AND o.seq <= @settledHorizon
            AND o.seq < (SELECT MAX(m.seq) FROM _ts_oplog m)
            AND (SELECT MAX(m.seq) FROM _ts_oplog m) > @settledMinLastSeq
            AND o.created_at < @settledCutoff
            AND (o.kind IN (@insert, @update, @upsert)
                OR (o.kind = '{OpLogKinds.DocumentDelete}'
                    AND NOT EXISTS (
                        SELECT 1 FROM _ts_delete_effects e
                        WHERE e.parent_collection = o.collection AND e.parent_id = o.doc_id
                          AND e.delete_hlc = o.hlc AND e.delete_origin = o.origin_node)))
            AND NOT EXISTS (
                SELECT 1 FROM _ts_deferred_ops d
                WHERE d.collection = o.collection AND d.doc_id = o.doc_id)
            AND NOT EXISTS (
                SELECT 1 FROM _ts_dead_letters l
                WHERE l.collection = o.collection AND l.doc_id = o.doc_id)))
        """;

    public const string CompactionRemovableWithLiveSql = $"""
        ({CompactionRemovableSql}
        OR (@compactLive = 1
            AND o.kind IN (@insert, @update, @upsert)
            AND o.created_at < @liveCutoff
            AND (@standalone = 1 OR NOT EXISTS (
                SELECT 1 FROM _ts_delete_effects e
                WHERE e.child_collection = o.collection AND e.child_id = o.doc_id AND e.field = ''
                  AND o.created_at >= @deletedCutoff))))
        """;

    public const string CollectionVersionColumnCountSql = "SELECT COUNT(*) FROM pragma_table_info('_ts_collections') WHERE name = 'hlc';";

    public const string AddCollectionVersionColumnsSql =
        "ALTER TABLE _ts_collections ADD COLUMN hlc INTEGER NOT NULL DEFAULT 0; ALTER TABLE _ts_collections ADD COLUMN origin_node TEXT NOT NULL DEFAULT '';";

    public const string SelectIndexVersionSql = """
        SELECT hlc, origin_node, dropped FROM _ts_index_versions
        WHERE collection = @collection AND epoch_hlc = @epochHlc AND epoch_origin = @epochOrigin AND index_name = @indexName
        LIMIT 1;
        """;

    public const string UpsertIndexVersionSql = """
        INSERT INTO _ts_index_versions (collection, epoch_hlc, epoch_origin, index_name, hlc, origin_node, dropped)
        VALUES (@collection, @epochHlc, @epochOrigin, @indexName, @hlc, @origin, @dropped)
        ON CONFLICT(collection, epoch_hlc, epoch_origin, index_name) DO UPDATE SET
            hlc = excluded.hlc,
            origin_node = excluded.origin_node,
            dropped = excluded.dropped
        WHERE excluded.hlc > _ts_index_versions.hlc
           OR (excluded.hlc = _ts_index_versions.hlc AND excluded.origin_node > _ts_index_versions.origin_node);
        """;

    public const string MaxHlcSql = "SELECT COALESCE(MAX(hlc), 0) FROM _ts_oplog;";

    public const string StatsSql = "SELECT COALESCE(MAX(seq), 0), COALESCE(MAX(hlc), 0) FROM _ts_oplog;";
}
