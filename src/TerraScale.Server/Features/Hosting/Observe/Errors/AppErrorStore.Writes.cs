using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using TerraScale.Engine.Storage;
using TerraScale.Hosting;
using TerraScale.Server.Features.StorageMigration;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Observe.Errors;

internal sealed partial class AppErrorStore
{
    private const int MinPayloadCompressBytes = 128;
    private const int MigrationBatchRows = 200;
    private bool _storageMigrated;
    private readonly bool _compactStorageEnabled = StorageFormatOptions.ResolveCompactStorage(
        hasPeers: !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TS_PEERS_FILE"))
            || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TS_PEERS")));

    public async ValueTask<long> MigrateLegacyRowsAsync(CancellationToken cancellationToken)
    {
        if (!_compactStorageEnabled || Volatile.Read(ref _storageMigrated))
        {
            return 0;
        }

        long migrated = 0;
        var after = string.Empty;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (readCount, updatedCount, lastId, ok) = await MigrateLegacyBatchAsync(after, cancellationToken).ConfigureAwait(false);
            if (!ok)
            {
                return migrated;
            }

            migrated += updatedCount;
            if (readCount < MigrationBatchRows || string.IsNullOrEmpty(lastId))
            {
                break;
            }

            after = lastId;
            await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken).ConfigureAwait(false);
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var vacuumOk = await ExecuteAsync(
                (conn, ct) => SqliteVacuumGuard.TryConvertOrVacuumAsync(
                    conn,
                    DatabasePath,
                    runEvenIfIncremental: migrated > 0,
                    restoreTempStoreMemory: false,
                    ct).AsTask(),
                static _ => false,
                cancellationToken).ConfigureAwait(false);
            if (vacuumOk)
            {
                Volatile.Write(ref _storageMigrated, true);
            }
        }
        finally
        {
            _gate.Release();
        }

        return migrated;
    }

    private async ValueTask<(int ReadCount, long UpdatedCount, string LastId, bool Ok)> MigrateLegacyBatchAsync(
        string after, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        Interlocked.Increment(ref _flushSequence);
        try
        {
            return await ExecuteAsync(
                async (conn, ct) =>
                {
                    var db = conn.Handle!;
                    var readCount = 0;
                    var lastId = after;
                    var updates = new List<(string Id, string ProjectId, string App, long DeltaBytes, byte[] Blob, long NewSize)>();

                    using (var sel = Prepare(db, "SELECT event_id, project_id, app_name, size_bytes, payload_json FROM app_error_events WHERE event_id > ? AND typeof(payload_json) = 'text' ORDER BY event_id ASC LIMIT ?;"))
                    {
                        Check(raw.sqlite3_bind_text(sel, 1, after), db);
                        Check(raw.sqlite3_bind_int(sel, 2, MigrationBatchRows), db);
                        while (raw.sqlite3_step(sel) == raw.SQLITE_ROW)
                        {
                            readCount++;
                            var id = raw.sqlite3_column_text(sel, 0).utf8_to_string();
                            lastId = id;
                            var proj = raw.sqlite3_column_text(sel, 1).utf8_to_string();
                            var app = raw.sqlite3_column_text(sel, 2).utf8_to_string();
                            var oldSize = raw.sqlite3_column_int64(sel, 3);
                            var payload = raw.sqlite3_column_text(sel, 4).utf8_to_string();
                            var rawBytes = Encoding.UTF8.GetBytes(payload);
                            if (PayloadCodec.TryCompressStandalone(rawBytes, out var compressed, MinPayloadCompressBytes))
                            {
                                var newSize = Math.Max(0L, oldSize - rawBytes.Length) + compressed.Length;
                                updates.Add((id, proj, app, newSize - oldSize, compressed, newSize));
                            }
                        }
                    }

                    if (updates.Count > 0)
                    {
                        await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
                        using var upd = Prepare(db, "UPDATE app_error_events SET payload_json = ?, size_bytes = ? WHERE event_id = ?;");
                        for (var i = 0; i < updates.Count; i++)
                        {
                            ct.ThrowIfCancellationRequested();
                            var item = updates[i];
                            Check(raw.sqlite3_bind_blob(upd, 1, item.Blob), db);
                            Check(raw.sqlite3_bind_int64(upd, 2, item.NewSize), db);
                            Check(raw.sqlite3_bind_text(upd, 3, item.Id), db);
                            StepDone(upd, db);
                            Check(raw.sqlite3_reset(upd), db);
                        }

                        await tx.CommitAsync(ct).ConfigureAwait(false);
                        for (var i = 0; i < updates.Count; i++)
                        {
                            AdjustEventBytes(updates[i].ProjectId, updates[i].App, updates[i].DeltaBytes);
                        }
                    }

                    return (readCount, (long)updates.Count, lastId, true);
                },
                static _ => (0, 0L, string.Empty, false),
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Increment(ref _flushSequence);
            _gate.Release();
        }
    }

    private void EnsureByteTotalsLoaded(sqlite3 db)
    {
        if (_byteTotalsReady)
        {
            return;
        }

        _appEventBytes.Clear();
        long total = 0;
        using var stmt = Prepare(db, "SELECT project_id, app_name, COALESCE(SUM(size_bytes), 0) FROM app_error_events GROUP BY project_id, app_name;");
        while (raw.sqlite3_step(stmt) == raw.SQLITE_ROW)
        {
            var proj = raw.sqlite3_column_text(stmt, 0).utf8_to_string();
            var app = raw.sqlite3_column_text(stmt, 1).utf8_to_string();
            var bytes = raw.sqlite3_column_int64(stmt, 2);
            if (bytes > 0)
            {
                _appEventBytes[(proj, app)] = bytes;
                total += bytes;
            }
        }

        _totalEventBytes = total;
        _byteTotalsReady = true;
    }

    private void AdjustEventBytes(string projectId, string appName, long delta)
    {
        if (!_byteTotalsReady || delta == 0)
        {
            return;
        }

        _totalEventBytes = Math.Max(0L, _totalEventBytes + delta);
        var key = (projectId, appName);
        var next = _appEventBytes.GetValueOrDefault(key) + delta;
        if (next > 0)
        {
            _appEventBytes[key] = next;
        }
        else
        {
            _appEventBytes.Remove(key);
        }
    }

    private void RemoveAppEventBytes(string projectId, string appName)
    {
        if (!_byteTotalsReady)
        {
            return;
        }

        if (_appEventBytes.Remove((projectId, appName), out var removed))
        {
            _totalEventBytes = Math.Max(0L, _totalEventBytes - removed);
        }
    }

    private void RemoveProjectEventBytes(string projectId)
    {
        if (!_byteTotalsReady)
        {
            return;
        }

        List<(string ProjectId, string App)>? toRemove = null;
        foreach (var key in _appEventBytes.Keys)
        {
            if (string.Equals(key.ProjectId, projectId, StringComparison.Ordinal))
            {
                (toRemove ??= []).Add(key);
            }
        }

        if (toRemove is null)
        {
            return;
        }

        for (var i = 0; i < toRemove.Count; i++)
        {
            if (_appEventBytes.Remove(toRemove[i], out var removed))
            {
                _totalEventBytes = Math.Max(0L, _totalEventBytes - removed);
            }
        }
    }

    private static long SumIssueBytes(sqlite3 db, AppKey key, string fingerprint)
    {
        using var stmt = Prepare(db, "SELECT COALESCE(SUM(size_bytes), 0) FROM app_error_events WHERE project_id = ? AND app_name = ? AND fingerprint = ?;");
        Check(raw.sqlite3_bind_text(stmt, 1, key.ProjectId), db);
        Check(raw.sqlite3_bind_text(stmt, 2, key.Name), db);
        Check(raw.sqlite3_bind_text(stmt, 3, fingerprint), db);
        return raw.sqlite3_step(stmt) == raw.SQLITE_ROW ? raw.sqlite3_column_int64(stmt, 0) : 0L;
    }

    private int PruneEventsBatch(sqlite3 db, long cutoffMs, int limit)
    {
        var ids = new List<string>();
        var freed = new List<(string ProjectId, string App, long Bytes)>();
        using (var sel = Prepare(db, "SELECT event_id, project_id, app_name, size_bytes FROM app_error_events WHERE occurred_at_ms < ? LIMIT ?;"))
        {
            Check(raw.sqlite3_bind_int64(sel, 1, cutoffMs), db);
            Check(raw.sqlite3_bind_int(sel, 2, limit), db);
            while (raw.sqlite3_step(sel) == raw.SQLITE_ROW)
            {
                ids.Add(raw.sqlite3_column_text(sel, 0).utf8_to_string());
                freed.Add((raw.sqlite3_column_text(sel, 1).utf8_to_string(), raw.sqlite3_column_text(sel, 2).utf8_to_string(), raw.sqlite3_column_int64(sel, 3)));
            }
        }

        if (ids.Count == 0)
        {
            return 0;
        }

        DeleteEventIds(db, ids);
        for (var i = 0; i < freed.Count; i++)
        {
            AdjustEventBytes(freed[i].ProjectId, freed[i].App, -freed[i].Bytes);
        }

        return ids.Count;
    }
    private static void UpsertIssueCounts(sqlite3 db, in AppErrorIssueDelta delta)
    {
        byte[] mergedUsers;
        byte[] mergedTenants;
        string mergedReleasesJson;
        var releases = new List<string>(delta.Releases);

        using (var sel = Prepare(db, "SELECT releases_json, user_hll, tenant_hll FROM app_error_counts WHERE project_id = ? AND app_name = ? AND fingerprint = ?;"))
        {
            Check(raw.sqlite3_bind_text(sel, 1, delta.Key.ProjectId), db);
            Check(raw.sqlite3_bind_text(sel, 2, delta.Key.Name), db);
            Check(raw.sqlite3_bind_text(sel, 3, delta.Fingerprint), db);
            var rc = raw.sqlite3_step(sel);
            if (rc == raw.SQLITE_ROW)
            {
                var existingRelJson = raw.sqlite3_column_text(sel, 0).utf8_to_string();
                var existingUsers = raw.sqlite3_column_blob(sel, 1);
                var existingTenants = raw.sqlite3_column_blob(sel, 2);
                mergedUsers = ErrorDistinctSketch.MergeEncoded(existingUsers, delta.UserSketch);
                mergedTenants = ErrorDistinctSketch.MergeEncoded(existingTenants, delta.TenantSketch);
                mergedReleasesJson = MergeReleasesJson(existingRelJson, releases);
            }
            else if (rc == raw.SQLITE_DONE)
            {
                mergedUsers = delta.UserSketch;
                mergedTenants = delta.TenantSketch;
                mergedReleasesJson = JsonSerializer.Serialize(releases, ServerJson.Options);
            }
            else
            {
                SqliteException.ThrowExceptionForRC(rc, db);
                return;
            }
        }

        const string sql =
            """
            INSERT INTO app_error_counts (
                project_id, app_name, fingerprint, total_count, dropped_count,
                first_seen_ms, last_seen_ms, first_release, last_release, releases_json,
                user_hll, tenant_hll, last_type, last_title, last_culprit, last_level, last_source)
            VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
            ON CONFLICT(project_id, app_name, fingerprint) DO UPDATE SET
                total_count = total_count + excluded.total_count,
                dropped_count = dropped_count + excluded.dropped_count,
                first_seen_ms = MIN(first_seen_ms, excluded.first_seen_ms),
                last_seen_ms = MAX(last_seen_ms, excluded.last_seen_ms),
                last_release = CASE WHEN excluded.last_seen_ms >= last_seen_ms THEN excluded.last_release ELSE last_release END,
                releases_json = excluded.releases_json,
                user_hll = excluded.user_hll,
                tenant_hll = excluded.tenant_hll,
                last_type = CASE WHEN excluded.last_seen_ms >= last_seen_ms THEN excluded.last_type ELSE last_type END,
                last_title = CASE WHEN excluded.last_seen_ms >= last_seen_ms THEN excluded.last_title ELSE last_title END,
                last_culprit = CASE WHEN excluded.last_seen_ms >= last_seen_ms THEN excluded.last_culprit ELSE last_culprit END,
                last_level = CASE WHEN excluded.last_seen_ms >= last_seen_ms THEN excluded.last_level ELSE last_level END,
                last_source = CASE WHEN excluded.last_seen_ms >= last_seen_ms THEN excluded.last_source ELSE last_source END;
            """;

        using var up = Prepare(db, sql);
        Check(raw.sqlite3_bind_text(up, 1, delta.Key.ProjectId), db);
        Check(raw.sqlite3_bind_text(up, 2, delta.Key.Name), db);
        Check(raw.sqlite3_bind_text(up, 3, delta.Fingerprint), db);
        Check(raw.sqlite3_bind_int64(up, 4, delta.Count), db);
        Check(raw.sqlite3_bind_int64(up, 5, delta.DroppedCount), db);
        Check(raw.sqlite3_bind_int64(up, 6, delta.FirstSeenMs), db);
        Check(raw.sqlite3_bind_int64(up, 7, delta.LastSeenMs), db);
        Check(raw.sqlite3_bind_text(up, 8, delta.FirstRelease), db);
        Check(raw.sqlite3_bind_text(up, 9, delta.LastRelease), db);
        Check(raw.sqlite3_bind_text(up, 10, mergedReleasesJson), db);
        Check(raw.sqlite3_bind_blob(up, 11, mergedUsers), db);
        Check(raw.sqlite3_bind_blob(up, 12, mergedTenants), db);
        Check(raw.sqlite3_bind_text(up, 13, delta.Type), db);
        Check(raw.sqlite3_bind_text(up, 14, delta.Title), db);
        Check(raw.sqlite3_bind_text(up, 15, delta.Culprit), db);
        Check(raw.sqlite3_bind_text(up, 16, delta.Level), db);
        Check(raw.sqlite3_bind_text(up, 17, delta.Source), db);
        StepDone(up, db);
    }

    private static void UpsertBuckets(sqlite3 db, in AppErrorIssueDelta delta)
    {
        if (delta.MinuteCounts.Count > 0)
        {
            using var stmt = Prepare(db, "INSERT INTO app_error_minutes (bucket_epoch, project_id, app_name, fingerprint, count) VALUES (?, ?, ?, ?, ?) ON CONFLICT(bucket_epoch, project_id, app_name, fingerprint) DO UPDATE SET count = count + excluded.count;");
            foreach (var (ep, cnt) in delta.MinuteCounts)
            {
                Check(raw.sqlite3_bind_int64(stmt, 1, ep), db);
                Check(raw.sqlite3_bind_text(stmt, 2, delta.Key.ProjectId), db);
                Check(raw.sqlite3_bind_text(stmt, 3, delta.Key.Name), db);
                Check(raw.sqlite3_bind_text(stmt, 4, delta.Fingerprint), db);
                Check(raw.sqlite3_bind_int64(stmt, 5, cnt), db);
                StepDone(stmt, db);
                Check(raw.sqlite3_reset(stmt), db);
            }
        }

        if (delta.HourCounts.Count > 0)
        {
            using var stmt = Prepare(db, "INSERT INTO app_error_hours (bucket_epoch, project_id, app_name, fingerprint, count) VALUES (?, ?, ?, ?, ?) ON CONFLICT(bucket_epoch, project_id, app_name, fingerprint) DO UPDATE SET count = count + excluded.count;");
            foreach (var (ep, cnt) in delta.HourCounts)
            {
                Check(raw.sqlite3_bind_int64(stmt, 1, ep), db);
                Check(raw.sqlite3_bind_text(stmt, 2, delta.Key.ProjectId), db);
                Check(raw.sqlite3_bind_text(stmt, 3, delta.Key.Name), db);
                Check(raw.sqlite3_bind_text(stmt, 4, delta.Fingerprint), db);
                Check(raw.sqlite3_bind_int64(stmt, 5, cnt), db);
                StepDone(stmt, db);
                Check(raw.sqlite3_reset(stmt), db);
            }
        }
    }

    private static void UpsertReleases(sqlite3 db, in AppErrorIssueDelta delta)
    {
        if (delta.Releases.Count == 0)
        {
            return;
        }

        using var stmt = Prepare(db, "INSERT INTO app_error_releases (project_id, app_name, release, first_seen_ms) VALUES (?, ?, ?, ?) ON CONFLICT(project_id, app_name, release) DO UPDATE SET first_seen_ms = MIN(first_seen_ms, excluded.first_seen_ms);");
        for (var i = 0; i < delta.Releases.Count; i++)
        {
            Check(raw.sqlite3_bind_text(stmt, 1, delta.Key.ProjectId), db);
            Check(raw.sqlite3_bind_text(stmt, 2, delta.Key.Name), db);
            Check(raw.sqlite3_bind_text(stmt, 3, delta.Releases[i]), db);
            Check(raw.sqlite3_bind_int64(stmt, 4, delta.FirstSeenMs), db);
            StepDone(stmt, db);
            Check(raw.sqlite3_reset(stmt), db);
        }
    }

    private void InsertEvent(sqlite3 db, StoredErrorEvent ev)
    {
        if (_byteTotalsReady)
        {
            using var prev = Prepare(db, "SELECT project_id, app_name, size_bytes FROM app_error_events WHERE event_id = ?;");
            Check(raw.sqlite3_bind_text(prev, 1, ev.EventId), db);
            if (raw.sqlite3_step(prev) == raw.SQLITE_ROW)
            {
                var prevProj = raw.sqlite3_column_text(prev, 0).utf8_to_string();
                var prevApp = raw.sqlite3_column_text(prev, 1).utf8_to_string();
                var prevBytes = raw.sqlite3_column_int64(prev, 2);
                AdjustEventBytes(prevProj, prevApp, -prevBytes);
            }
        }

        var rawPayload = Encoding.UTF8.GetBytes(ev.PayloadJson);
        var useCompressed = false;
        byte[] compressedPayload = [];
        if (_compactStorageEnabled && PayloadCodec.TryCompressStandalone(rawPayload, out var compressed, MinPayloadCompressBytes))
        {
            useCompressed = true;
            compressedPayload = compressed;
        }
        var storedPayloadLen = useCompressed ? compressedPayload.Length : rawPayload.Length;
        var storedSizeBytes = Math.Max(0, ev.SizeBytes - rawPayload.Length) + storedPayloadLen;

        const string sql =
            """
            INSERT OR REPLACE INTO app_error_events (
                event_id, project_id, app_name, fingerprint, occurred_at_ms, release,
                trigger, source, level, type, message, method, route_path, status, error_code,
                tenant_id, user_hash, request_id, trace_id, payload_json, size_bytes)
            VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?);
            """;
        using var stmt = Prepare(db, sql);
        Check(raw.sqlite3_bind_text(stmt, 1, ev.EventId), db);
        Check(raw.sqlite3_bind_text(stmt, 2, ev.Key.ProjectId), db);
        Check(raw.sqlite3_bind_text(stmt, 3, ev.Key.Name), db);
        Check(raw.sqlite3_bind_text(stmt, 4, ev.Fingerprint), db);
        Check(raw.sqlite3_bind_int64(stmt, 5, ev.OccurredAtMs), db);
        Check(raw.sqlite3_bind_text(stmt, 6, ev.Release), db);
        Check(raw.sqlite3_bind_text(stmt, 7, ev.Trigger), db);
        Check(raw.sqlite3_bind_text(stmt, 8, ev.Source), db);
        Check(raw.sqlite3_bind_text(stmt, 9, ev.Level), db);
        Check(raw.sqlite3_bind_text(stmt, 10, ev.Type), db);
        Check(raw.sqlite3_bind_text(stmt, 11, ev.Message), db);
        Check(raw.sqlite3_bind_text(stmt, 12, ev.Method), db);
        Check(raw.sqlite3_bind_text(stmt, 13, ev.RoutePath), db);
        if (ev.Status is { } status)
        {
            Check(raw.sqlite3_bind_int(stmt, 14, status), db);
        }
        else
        {
            Check(raw.sqlite3_bind_null(stmt, 14), db);
        }

        BindNullableText(stmt, 15, ev.ErrorCode, db);
        BindNullableText(stmt, 16, ev.TenantId, db);
        BindNullableText(stmt, 17, ev.UserHash, db);
        BindNullableText(stmt, 18, ev.RequestId, db);
        BindNullableText(stmt, 19, ev.TraceId, db);
        Check(useCompressed ? raw.sqlite3_bind_blob(stmt, 20, compressedPayload) : raw.sqlite3_bind_text(stmt, 20, ev.PayloadJson), db);
        Check(raw.sqlite3_bind_int(stmt, 21, storedSizeBytes), db);
        StepDone(stmt, db);
        AdjustEventBytes(ev.Key.ProjectId, ev.Key.Name, storedSizeBytes);
    }

    private void EnforcePerIssueCap(sqlite3 db, string projectId, string appName, string fingerprint, int maxPerIssue)
    {
        var toDelete = new List<string>();
        long freed = 0;
        using (var sel = Prepare(db,
            """
            SELECT event_id, size_bytes FROM app_error_events
            WHERE project_id = ? AND app_name = ? AND fingerprint = ?
            ORDER BY occurred_at_ms DESC
            LIMIT -1 OFFSET ?;
            """))
        {
            Check(raw.sqlite3_bind_text(sel, 1, projectId), db);
            Check(raw.sqlite3_bind_text(sel, 2, appName), db);
            Check(raw.sqlite3_bind_text(sel, 3, fingerprint), db);
            Check(raw.sqlite3_bind_int(sel, 4, maxPerIssue), db);
            while (raw.sqlite3_step(sel) == raw.SQLITE_ROW)
            {
                toDelete.Add(raw.sqlite3_column_text(sel, 0).utf8_to_string());
                freed += raw.sqlite3_column_int64(sel, 1);
            }
        }

        if (toDelete.Count > 0)
        {
            DeleteEventIds(db, toDelete);
            AdjustEventBytes(projectId, appName, -freed);
        }
    }

    private void EnforcePerAppCaps(sqlite3 db, AppKey key, int maxEventsPerApp, long maxBytesPerApp, int maxIssuesPerApp)
    {
        var overCount = new List<string>();
        long countFreed = 0;
        using (var evSel = Prepare(db,
            """
            SELECT event_id, size_bytes FROM app_error_events
            WHERE project_id = ? AND app_name = ?
            ORDER BY occurred_at_ms DESC
            LIMIT -1 OFFSET ?;
            """))
        {
            Check(raw.sqlite3_bind_text(evSel, 1, key.ProjectId), db);
            Check(raw.sqlite3_bind_text(evSel, 2, key.Name), db);
            Check(raw.sqlite3_bind_int(evSel, 3, maxEventsPerApp), db);
            while (raw.sqlite3_step(evSel) == raw.SQLITE_ROW)
            {
                overCount.Add(raw.sqlite3_column_text(evSel, 0).utf8_to_string());
                countFreed += raw.sqlite3_column_int64(evSel, 1);
            }
        }

        if (overCount.Count > 0)
        {
            DeleteEventIds(db, overCount);
            AdjustEventBytes(key.ProjectId, key.Name, -countFreed);
        }

        var totalBytes = _appEventBytes.GetValueOrDefault((key.ProjectId, key.Name));
        if (totalBytes > maxBytesPerApp)
        {
            var excess = totalBytes - maxBytesPerApp;
            var toDelete = new List<string>();
            using var old = Prepare(db, "SELECT event_id, size_bytes FROM app_error_events WHERE project_id = ? AND app_name = ? ORDER BY occurred_at_ms ASC LIMIT 1000;");
            Check(raw.sqlite3_bind_text(old, 1, key.ProjectId), db);
            Check(raw.sqlite3_bind_text(old, 2, key.Name), db);
            long freed = 0;
            while (freed < excess && raw.sqlite3_step(old) == raw.SQLITE_ROW)
            {
                toDelete.Add(raw.sqlite3_column_text(old, 0).utf8_to_string());
                freed += raw.sqlite3_column_int64(old, 1);
            }

            if (toDelete.Count > 0)
            {
                DeleteEventIds(db, toDelete);
                AdjustEventBytes(key.ProjectId, key.Name, -freed);
            }
        }

        using var issueCap = Prepare(db,
            """
            DELETE FROM app_error_counts
            WHERE (project_id, app_name, fingerprint) IN (
                SELECT project_id, app_name, fingerprint FROM app_error_counts
                WHERE project_id = ? AND app_name = ?
                ORDER BY last_seen_ms DESC
                LIMIT -1 OFFSET ?
            );
            """);
        Check(raw.sqlite3_bind_text(issueCap, 1, key.ProjectId), db);
        Check(raw.sqlite3_bind_text(issueCap, 2, key.Name), db);
        Check(raw.sqlite3_bind_int(issueCap, 3, maxIssuesPerApp), db);
        StepDone(issueCap, db);
    }

    private void EnforceServerByteCap(sqlite3 db, long maxTotalBytes)
    {
        var totalBytes = _totalEventBytes;
        if (totalBytes <= maxTotalBytes)
        {
            return;
        }

        var excess = totalBytes - maxTotalBytes;
        var toDelete = new List<string>();
        var freedRows = new List<(string ProjectId, string App, long Bytes)>();
        using var old = Prepare(db, "SELECT event_id, project_id, app_name, size_bytes FROM app_error_events ORDER BY occurred_at_ms ASC LIMIT 2000;");
        long freed = 0;
        while (freed < excess && raw.sqlite3_step(old) == raw.SQLITE_ROW)
        {
            toDelete.Add(raw.sqlite3_column_text(old, 0).utf8_to_string());
            var bytes = raw.sqlite3_column_int64(old, 3);
            freedRows.Add((raw.sqlite3_column_text(old, 1).utf8_to_string(), raw.sqlite3_column_text(old, 2).utf8_to_string(), bytes));
            freed += bytes;
        }

        if (toDelete.Count > 0)
        {
            DeleteEventIds(db, toDelete);
            for (var i = 0; i < freedRows.Count; i++)
            {
                AdjustEventBytes(freedRows[i].ProjectId, freedRows[i].App, -freedRows[i].Bytes);
            }
        }
    }

    private static void DeleteEventIds(sqlite3 db, List<string> ids)
    {
        if (ids.Count == 0)
        {
            return;
        }

        using var del = Prepare(db, "DELETE FROM app_error_events WHERE event_id = ?;");
        for (var i = 0; i < ids.Count; i++)
        {
            Check(raw.sqlite3_bind_text(del, 1, ids[i]), db);
            StepDone(del, db);
            Check(raw.sqlite3_reset(del), db);
        }
    }

    private static string MergeReleasesJson(string existingJson, List<string> incoming)
    {
        var merged = new List<string>(32);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            var existing = JsonSerializer.Deserialize<List<string>>(existingJson, ServerJson.Options);
            if (existing is not null)
            {
                for (var i = 0; i < existing.Count && merged.Count < 32; i++)
                {
                    if (seen.Add(existing[i]))
                    {
                        merged.Add(existing[i]);
                    }
                }
            }
        }
        catch (JsonException)
        {
        }

        for (var i = 0; i < incoming.Count && merged.Count < 32; i++)
        {
            if (seen.Add(incoming[i]))
            {
                merged.Add(incoming[i]);
            }
        }

        return JsonSerializer.Serialize(merged, ServerJson.Options);
    }

    private static void BindNullableText(sqlite3_stmt stmt, int index, string? value, sqlite3 db)
    {
        if (value is null)
        {
            Check(raw.sqlite3_bind_null(stmt, index), db);
        }
        else
        {
            Check(raw.sqlite3_bind_text(stmt, index, value), db);
        }
    }

    private static sqlite3_stmt Prepare(sqlite3 db, string sql)
    {
        var rc = raw.sqlite3_prepare_v2(db, sql, out var statement);
        if (rc != raw.SQLITE_OK)
        {
            statement?.Dispose();
            SqliteException.ThrowExceptionForRC(rc, db);
        }

        return statement!;
    }

    private static void StepDone(sqlite3_stmt stmt, sqlite3 db)
    {
        var rc = raw.sqlite3_step(stmt);
        if (rc != raw.SQLITE_DONE)
        {
            raw.sqlite3_reset(stmt);
            SqliteException.ThrowExceptionForRC(rc, db);
        }
    }

    private static void Check(int rc, sqlite3 db)
    {
        if (rc != raw.SQLITE_OK)
        {
            SqliteException.ThrowExceptionForRC(rc, db);
        }
    }

    private const string SchemaSql =
        """
        PRAGMA auto_vacuum = INCREMENTAL;
        PRAGMA journal_mode = WAL;
        PRAGMA synchronous = NORMAL;
        PRAGMA busy_timeout = 5000;
        PRAGMA wal_autocheckpoint = 0;

        CREATE TABLE IF NOT EXISTS app_error_counts (
            project_id TEXT NOT NULL,
            app_name TEXT NOT NULL,
            fingerprint TEXT NOT NULL,
            total_count INTEGER NOT NULL DEFAULT 0,
            dropped_count INTEGER NOT NULL DEFAULT 0,
            first_seen_ms INTEGER NOT NULL,
            last_seen_ms INTEGER NOT NULL,
            first_release TEXT NOT NULL,
            last_release TEXT NOT NULL,
            releases_json TEXT NOT NULL,
            user_hll BLOB NOT NULL,
            tenant_hll BLOB NOT NULL,
            last_type TEXT NOT NULL,
            last_title TEXT NOT NULL,
            last_culprit TEXT NOT NULL,
            last_level TEXT NOT NULL,
            last_source TEXT NOT NULL,
            PRIMARY KEY (project_id, app_name, fingerprint)
        ) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS ix_app_error_counts_app ON app_error_counts (project_id, app_name, last_seen_ms);

        CREATE TABLE IF NOT EXISTS app_error_minutes (
            bucket_epoch INTEGER NOT NULL,
            project_id TEXT NOT NULL,
            app_name TEXT NOT NULL,
            fingerprint TEXT NOT NULL,
            count INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (bucket_epoch, project_id, app_name, fingerprint)
        ) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS ix_app_error_minutes_app ON app_error_minutes (project_id, app_name, bucket_epoch);

        CREATE TABLE IF NOT EXISTS app_error_hours (
            bucket_epoch INTEGER NOT NULL,
            project_id TEXT NOT NULL,
            app_name TEXT NOT NULL,
            fingerprint TEXT NOT NULL,
            count INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (bucket_epoch, project_id, app_name, fingerprint)
        ) WITHOUT ROWID;
        CREATE INDEX IF NOT EXISTS ix_app_error_hours_app ON app_error_hours (project_id, app_name, bucket_epoch);

        CREATE TABLE IF NOT EXISTS app_error_events (
            event_id TEXT PRIMARY KEY,
            project_id TEXT NOT NULL,
            app_name TEXT NOT NULL,
            fingerprint TEXT NOT NULL,
            occurred_at_ms INTEGER NOT NULL,
            release TEXT NOT NULL,
            trigger TEXT NOT NULL,
            source TEXT NOT NULL,
            level TEXT NOT NULL,
            type TEXT NOT NULL,
            message TEXT NOT NULL,
            method TEXT NOT NULL,
            route_path TEXT NOT NULL,
            status INTEGER,
            error_code TEXT,
            tenant_id TEXT,
            user_hash TEXT,
            request_id TEXT,
            trace_id TEXT,
            payload_json TEXT NOT NULL,
            size_bytes INTEGER NOT NULL
        );
        CREATE INDEX IF NOT EXISTS ix_app_error_events_issue ON app_error_events (project_id, app_name, fingerprint, occurred_at_ms DESC);
        CREATE INDEX IF NOT EXISTS ix_app_error_events_app_age ON app_error_events (project_id, app_name, occurred_at_ms ASC);
        CREATE INDEX IF NOT EXISTS ix_app_error_events_age ON app_error_events (occurred_at_ms ASC);

        CREATE TABLE IF NOT EXISTS app_error_releases (
            project_id TEXT NOT NULL,
            app_name TEXT NOT NULL,
            release TEXT NOT NULL,
            first_seen_ms INTEGER NOT NULL,
            PRIMARY KEY (project_id, app_name, release)
        ) WITHOUT ROWID;

        CREATE TABLE IF NOT EXISTS app_error_aliases (
            project_id TEXT NOT NULL,
            app_name TEXT NOT NULL,
            raw_fp TEXT NOT NULL,
            canonical_fp TEXT NOT NULL,
            PRIMARY KEY (project_id, app_name, raw_fp)
        ) WITHOUT ROWID;
        """;
}
