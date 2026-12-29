using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using TerraScale.Storage;

namespace TerraScale.Server.Features.Files.Catalog;

public sealed partial class FileCatalogStore
{
    private const string CatalogIdMetaKey = "catalog_id";
    private const int MaxSnapshotBatchLimit = 1000;
    private const int MaxReconcileDeletesPerPage = 1000;

    private string _catalogId = string.Empty;

    public string CatalogId => Volatile.Read(ref _catalogId);

    private int LocalBlobState =>
        _objectStore.IsEnabled && _objectStore.Mode == StorageBackendMode.RemoteS3 ? BlobStateRemote : BlobStateLocal;

    public static string BucketIdFor(string projectId, string name)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"bucket:{projectId}/{name}"));
        return Convert.ToHexStringLower(hash.AsSpan(0, 16));
    }

    public ValueTask<CatalogSnapshotPageOutcome> ListSnapshotPageAsync(
        FileSnapshotCursor cursor,
        int limit,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(cursor);
        var effectiveLimit = Math.Clamp(limit, 1, MaxSnapshotBatchLimit);
        var catalogId = CatalogId;
        return _db.ReadAsync<CatalogSnapshotPageOutcome>(
            async (conn, ct) =>
            {
                if (cursor.Phase == FileSnapshotPhase.Done)
                {
                    return new FileSnapshotPage(catalogId, 0, [], cursor);
                }

                await using var tx = conn.BeginTransaction(deferred: true);
                var horizon = await ReadMetaLongAsync(conn, tx, TombstoneHorizonMetaKey, ct);
                var items = await ReadSnapshotPhaseAsync(conn, tx, cursor, effectiveLimit, ct);
                var next = items.Count == effectiveLimit
                    ? new FileSnapshotCursor(cursor.Phase, SnapshotKeyOf(cursor.Phase, items[^1]), items[^1].ObjectKey ?? string.Empty)
                    : new FileSnapshotCursor(cursor.Phase + 1, string.Empty, string.Empty);
                return new FileSnapshotPage(catalogId, horizon, items, next);
            },
            msg => new FileCatalogStorageError(msg),
            cancellationToken);
    }

    public ValueTask<CatalogRemoteApplyOutcome> ApplySnapshotPageAsync(
        FileSnapshotPageApply page,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(page);
        return _db.WriteAsync<CatalogRemoteApplyOutcome>(
            async (conn, tx, ct) =>
            {
                ClearPendingCacheFileDeletes();
                try
                {
                    var nowMs = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
                    var relayed = await ApplyAndRelayLockedAsync(conn, tx, page.Items, nowMs, ct);
                    var verdict = RelayVerdict(relayed);
                    if (verdict is not bool)
                    {
                        await tx.RollbackAsync(ct);
                        return verdict;
                    }

                    var reconciled = page.From.Phase switch
                    {
                        FileSnapshotPhase.Buckets => await ReconcileBucketsLockedAsync(conn, tx, page, nowMs, ct),
                        FileSnapshotPhase.Objects => await ReconcileObjectsLockedAsync(conn, tx, page, nowMs, ct),
                        _ => new ReconcileResult(0, []),
                    };
                    var persisted = await PersistHoldsLockedAsync(conn, tx, reconciled.Held, ct);
                    NoteSnapshotCopying(page.PeerNode);
                    await tx.CommitAsync(ct);
                    DeletePendingCacheFiles(TakePendingCacheFileDeletes());
                    if (page.Items.Count > 0 || reconciled.Removed > 0)
                    {
                        ClearCatalogCachesLocked();
                    }

                    NoteHolds(persisted.Stored, persisted.Fresh);
                    if (reconciled.Removed > 0)
                    {
                        LogReconcileDeleted(_logger, page.From.Phase.ToString(), reconciled.Removed, page.Horizon);
                    }

                    return true;
                }
                finally
                {
                    ClearPendingCacheFileDeletes();
                }
            },
            ex => new FileCatalogStorageError($"Failed to apply file catalog snapshot page: {ex.Message}"),
            msg => new FileCatalogStorageError(msg),
            cancellationToken);
    }

    public ValueTask<CatalogUnitOutcome> CompleteSnapshotAsync(
        FilePeerCursorAdvance advance,
        long adoptedHorizon,
        CancellationToken cancellationToken) =>
        _db.WriteAsync<CatalogUnitOutcome>(
            async (conn, tx, ct) =>
            {
                var nowMs = _timeProvider.GetUtcNow().ToUnixTimeMilliseconds();
                await WritePeerCursorLockedAsync(conn, tx, advance, nowMs, ct);
                var tracked = SnapshotBucketsOf(advance.PeerNode, restart: false, nowMs);
                if (tracked is not null)
                {
                    await ClearHoldsBeforeLockedAsync(conn, tx, advance.PeerNode, tracked.StartedAtMs, ct);
                }

                var raised = adoptedHorizon > _tombstoneHorizon;
                if (raised)
                {
                    await WriteMetaLockedAsync(conn, tx, TombstoneHorizonMetaKey, adoptedHorizon.ToString(System.Globalization.CultureInfo.InvariantCulture), ct);
                }

                await tx.CommitAsync(ct);
                ForgetSnapshotBuckets(advance.PeerNode);
                if (tracked is not null)
                {
                    NoteHoldsClearedBefore(advance.PeerNode, tracked.StartedAtMs);
                }

                NotePeerSynced(advance.PeerNode);
                if (raised)
                {
                    _tombstoneHorizon = adoptedHorizon;
                }

                NotifyRemoteApplied();
                return true;
            },
            ex => new FileCatalogStorageError($"Failed to complete the file catalog snapshot from '{advance.PeerNode}': {ex.Message}"),
            msg => new FileCatalogStorageError(msg),
            cancellationToken);

    public ValueTask<CatalogPeerCursorOutcome> GetPeerCursorAsync(string peerNode, CancellationToken cancellationToken) =>
        _db.ReadAsync<CatalogPeerCursorOutcome>(
            async (conn, ct) =>
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT catalog_id, last_seq, last_hlc, caught_up_at_ms FROM file_peer_cursors WHERE peer_node = @peerNode LIMIT 1;";
                cmd.Parameters.AddWithValue("@peerNode", peerNode);
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                return await reader.ReadAsync(ct)
                    ? new FilePeerCursor(reader.GetString(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3))
                    : new FileCatalogNotFound($"No file catalog cursor for peer '{peerNode}'.");
            },
            msg => new FileCatalogStorageError(msg),
            cancellationToken);

    public ValueTask<CatalogUnitOutcome> SavePeerCursorAsync(FilePeerCursorAdvance advance, CancellationToken cancellationToken) =>
        _db.WriteAsync<CatalogUnitOutcome>(
            async (conn, tx, ct) =>
            {
                await WritePeerCursorLockedAsync(conn, tx, advance, _timeProvider.GetUtcNow().ToUnixTimeMilliseconds(), ct);
                await tx.CommitAsync(ct);
                NotePeerSynced(advance.PeerNode);
                NotifyRemoteApplied();
                return true;
            },
            ex => new FileCatalogStorageError($"Failed to save file catalog cursor for peer '{advance.PeerNode}': {ex.Message}"),
            msg => new FileCatalogStorageError(msg),
            cancellationToken);

    private ValueTask<CatalogIdOutcome> EnsureCatalogIdAsync(CancellationToken cancellationToken)
    {
        var candidate = Ulid.NewUlid(_timeProvider.GetUtcNow()).ToString();
        return _db.WriteAsync<CatalogIdOutcome>(
            async (conn, tx, ct) =>
            {
                await using (var insertCmd = conn.CreateCommand())
                {
                    insertCmd.Transaction = tx;
                    insertCmd.CommandText = "INSERT OR IGNORE INTO catalog_meta (key, value) VALUES (@key, @value);";
                    insertCmd.Parameters.AddWithValue("@key", CatalogIdMetaKey);
                    insertCmd.Parameters.AddWithValue("@value", candidate);
                    await insertCmd.ExecuteNonQueryAsync(ct);
                }

                await using var readCmd = conn.CreateCommand();
                readCmd.Transaction = tx;
                readCmd.CommandText = "SELECT value FROM catalog_meta WHERE key = @key LIMIT 1;";
                readCmd.Parameters.AddWithValue("@key", CatalogIdMetaKey);
                var value = await readCmd.ExecuteScalarAsync(ct) as string;
                _tombstoneHorizon = await ReadMetaLongAsync(conn, tx, TombstoneHorizonMetaKey, ct);
                await tx.CommitAsync(ct);
                return value is { Length: > 0 } ? value : new FileCatalogStorageError("File catalog id is missing.");
            },
            ex => new FileCatalogStorageError($"Failed to initialize file catalog id: {ex.Message}"),
            msg => new FileCatalogStorageError(msg),
            cancellationToken);
    }

    private static async ValueTask<long> ReadMetaLongAsync(
        SqliteConnection conn,
        SqliteTransaction? tx,
        string key,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT value FROM catalog_meta WHERE key = @key LIMIT 1;";
        cmd.Parameters.AddWithValue("@key", key);
        return await cmd.ExecuteScalarAsync(cancellationToken) is string value
            && long.TryParse(value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : 0L;
    }

    private static async ValueTask WritePeerCursorLockedAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        FilePeerCursorAdvance advance,
        long nowMs,
        CancellationToken cancellationToken)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText =
            """
            INSERT INTO file_peer_cursors (peer_node, catalog_id, last_seq, updated_at_ms, last_hlc, caught_up_hlc, caught_up_at_ms)
            VALUES (@peerNode, @catalogId, @lastSeq, @nowMs, @lastHlc, COALESCE(@caughtUpHlc, 0), CASE WHEN @caughtUpHlc IS NULL THEN 0 ELSE @nowMs END)
            ON CONFLICT(peer_node) DO UPDATE SET
                catalog_id = excluded.catalog_id,
                last_seq = excluded.last_seq,
                updated_at_ms = excluded.updated_at_ms,
                last_hlc = excluded.last_hlc,
                caught_up_hlc = CASE WHEN @caughtUpHlc IS NULL THEN caught_up_hlc ELSE excluded.caught_up_hlc END,
                caught_up_at_ms = CASE WHEN @caughtUpHlc IS NULL THEN caught_up_at_ms ELSE excluded.caught_up_at_ms END;
            """;
        cmd.Parameters.AddWithValue("@peerNode", advance.PeerNode);
        cmd.Parameters.AddWithValue("@catalogId", advance.CatalogId);
        cmd.Parameters.AddWithValue("@lastSeq", advance.Seq);
        cmd.Parameters.AddWithValue("@nowMs", nowMs);
        cmd.Parameters.AddWithValue("@lastHlc", advance.LastHlc);
        cmd.Parameters.AddWithValue("@caughtUpHlc", advance.CaughtUpHlc is { } caughtUp ? caughtUp : DBNull.Value);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private static string SnapshotKeyOf(FileSnapshotPhase phase, FileOpLogRecord item) =>
        phase == FileSnapshotPhase.ProjectTombstones ? item.ProjectId : item.BucketId;

    [LoggerMessage(EventId = 4190, Level = LogLevel.Warning, Message = "File catalog snapshot reconcile removed {Count} local {Phase} rows at or below the source horizon {Horizon}")]
    private static partial void LogReconcileDeleted(ILogger logger, string phase, int count, long horizon);
}
