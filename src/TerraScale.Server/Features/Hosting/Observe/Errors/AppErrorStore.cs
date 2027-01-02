using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Observe.Errors;

internal sealed partial class AppErrorStore(
    AppErrorConfig config,
    ErrorSink sink,
    TimeProvider timeProvider) : IAsyncDisposable
{
    public const int MaxReaders = 4;
    private const int PruneBatchRows = 5_000;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _readerSlots = new(MaxReaders, MaxReaders);
    private readonly ConcurrentBag<SqliteConnection> _readers = [];
    private SqliteConnection? _connection;
    private long _flushSequence;
    private int _schemaReady;
    private int _disposed;
    private bool _byteTotalsReady;
    private long _totalEventBytes;
    private readonly Dictionary<(string ProjectId, string App), long> _appEventBytes = [];

    public string DatabasePath => config.DatabasePath;

    public async ValueTask<AppErrorFlushOutcome> FlushAsync(
        IReadOnlyList<AppErrorIssueDelta> deltas,
        IReadOnlyList<StoredErrorEvent> events,
        CancellationToken cancellationToken)
    {
        if (deltas.Count == 0 && events.Count == 0)
        {
            return new AppErrorFlushed(0, 0);
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        Interlocked.Increment(ref _flushSequence);
        try
        {
            return await ExecuteAsync<AppErrorFlushOutcome>(
                async (conn, ct) =>
                {
                    await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
                    var committed = false;
                    try
                    {
                        var db = conn.Handle!;
                        EnsureByteTotalsLoaded(db);
                        var touchedApps = new HashSet<AppKey>();
                        var touchedIssues = new HashSet<(string ProjectId, string App, string Fingerprint)>();

                        for (var i = 0; i < deltas.Count; i++)
                        {
                            ct.ThrowIfCancellationRequested();
                            var delta = deltas[i];
                            touchedApps.Add(delta.Key);
                            UpsertIssueCounts(db, delta);
                            UpsertBuckets(db, delta);
                            UpsertReleases(db, delta);
                        }

                        for (var i = 0; i < events.Count; i++)
                        {
                            ct.ThrowIfCancellationRequested();
                            var ev = events[i];
                            touchedApps.Add(ev.Key);
                            touchedIssues.Add((ev.Key.ProjectId, ev.Key.Name, ev.Fingerprint));
                            InsertEvent(db, ev);
                        }

                        foreach (var (projectId, app, fp) in touchedIssues)
                        {
                            EnforcePerIssueCap(db, projectId, app, fp, config.MaxEventsPerIssue);
                        }

                        foreach (var appKey in touchedApps)
                        {
                            EnforcePerAppCaps(db, appKey, config.MaxEventsPerApp, config.MaxBytesPerApp, config.MaxIssuesPerApp);
                        }

                        EnforceServerByteCap(db, config.MaxTotalBytes);
                        await tx.CommitAsync(ct).ConfigureAwait(false);
                        committed = true;
                        return new AppErrorFlushed(deltas.Count, events.Count);
                    }
                    finally
                    {
                        if (!committed)
                        {
                            _byteTotalsReady = false;
                        }
                    }
                },
                static failure => failure,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Increment(ref _flushSequence);
            _gate.Release();
        }
    }

    public ValueTask<AppErrorLocalSummaryOutcome> ReadLocalSummaryAsync(
        AppKey key, ErrorTrendWindow window, string? tenantId, CancellationToken cancellationToken) =>
        ReadWithReaderAsync<AppErrorLocalSummaryOutcome>(
            (conn, ct) => ReadSummaryFromConnectionAsync(conn, key, window, tenantId, ct),
            static failure => failure,
            cancellationToken);

    public ValueTask<AppErrorLocalDetailOutcome> ReadLocalDetailAsync(
        AppKey key, string fingerprint, ErrorTrendWindow window, int limit, CancellationToken cancellationToken) =>
        ReadWithReaderAsync<AppErrorLocalDetailOutcome>(
            (conn, ct) => ReadDetailFromConnectionAsync(conn, key, fingerprint, window, limit, ct),
            static failure => failure,
            cancellationToken);

    public ValueTask<AppErrorLocalSpikeOutcome> ReadLocalSpikeAsync(
        AppKey key, long recentSinceEpoch, long baselineSinceEpoch, long baselineEndEpoch, CancellationToken cancellationToken) =>
        ReadWithReaderAsync<AppErrorLocalSpikeOutcome>(
            (conn, ct) => ReadSpikeFromConnectionAsync(conn, key, recentSinceEpoch, baselineSinceEpoch, baselineEndEpoch, ct),
            static failure => failure,
            cancellationToken);

    public async ValueTask<DateTimeOffset?> GetReleaseFirstSeenAsync(
        AppKey key, string release, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(release) || Volatile.Read(ref _schemaReady) == 0)
        {
            return null;
        }

        await _readerSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
        SqliteConnection? reader = null;
        try
        {
            reader = await RentReaderAsync(cancellationToken).ConfigureAwait(false);
            await using var cmd = reader.CreateCommand();
            cmd.CommandText = "SELECT first_seen_ms FROM app_error_releases WHERE project_id = @p AND app_name = @a AND release = @r;";
            cmd.Parameters.AddWithValue("@p", key.ProjectId);
            cmd.Parameters.AddWithValue("@a", key.Name);
            cmd.Parameters.AddWithValue("@r", release);
            var obj = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            _readers.Add(reader);
            reader = null;
            return obj is long ms ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null;
        }
        catch (SqliteException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        finally
        {
            if (reader is not null)
            {
                await reader.DisposeAsync().ConfigureAwait(false);
            }

            _readerSlots.Release();
        }
    }

    public async ValueTask<string?> TryResolveAliasAsync(
        AppKey key, string rawFingerprint, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(rawFingerprint) || Volatile.Read(ref _schemaReady) == 0)
        {
            return null;
        }

        await _readerSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
        SqliteConnection? reader = null;
        try
        {
            reader = await RentReaderAsync(cancellationToken).ConfigureAwait(false);
            await using var cmd = reader.CreateCommand();
            cmd.CommandText = "SELECT canonical_fp FROM app_error_aliases WHERE project_id = @p AND app_name = @a AND raw_fp = @f;";
            cmd.Parameters.AddWithValue("@p", key.ProjectId);
            cmd.Parameters.AddWithValue("@a", key.Name);
            cmd.Parameters.AddWithValue("@f", rawFingerprint);
            var obj = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            _readers.Add(reader);
            reader = null;
            return obj is string canonical && canonical.Length == 32 ? canonical : null;
        }
        catch (SqliteException)
        {
            return null;
        }
        catch (IOException)
        {
            return null;
        }
        finally
        {
            if (reader is not null)
            {
                await reader.DisposeAsync().ConfigureAwait(false);
            }

            _readerSlots.Release();
        }
    }

    public async ValueTask SaveAliasAsync(
        AppKey key, string rawFingerprint, string canonicalFingerprint, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(rawFingerprint)
            || string.IsNullOrEmpty(canonicalFingerprint)
            || string.Equals(rawFingerprint, canonicalFingerprint, StringComparison.Ordinal))
        {
            return;
        }

        sink.RegisterAlias(key, rawFingerprint, canonicalFingerprint);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _ = await ExecuteAsync(
                async (conn, ct) =>
                {
                    await using var cmd = conn.CreateCommand();
                    cmd.CommandText =
                        """
                        INSERT INTO app_error_aliases (project_id, app_name, raw_fp, canonical_fp)
                        VALUES (@p, @a, @r, @c)
                        ON CONFLICT(project_id, app_name, raw_fp) DO UPDATE SET canonical_fp = excluded.canonical_fp;
                        """;
                    cmd.Parameters.AddWithValue("@p", key.ProjectId);
                    cmd.Parameters.AddWithValue("@a", key.Name);
                    cmd.Parameters.AddWithValue("@r", rawFingerprint);
                    cmd.Parameters.AddWithValue("@c", canonicalFingerprint);
                    await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    return true;
                },
                static _ => false,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask MergeIssueLocalAsync(
        AppKey key, string fromFingerprint, string intoFingerprint, CancellationToken cancellationToken)
    {
        if (string.Equals(fromFingerprint, intoFingerprint, StringComparison.Ordinal))
        {
            return;
        }

        sink.RegisterAlias(key, fromFingerprint, intoFingerprint);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        Interlocked.Increment(ref _flushSequence);
        try
        {
            _ = await ExecuteAsync(
                async (conn, ct) =>
                {
                    await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
                    var committed = false;
                    try
                    {
                        await MergeCountsRowsAsync(conn, key, fromFingerprint, intoFingerprint, ct).ConfigureAwait(false);
                        await MergeBucketTableAsync(conn, "app_error_minutes", key, fromFingerprint, intoFingerprint, ct).ConfigureAwait(false);
                        await MergeBucketTableAsync(conn, "app_error_hours", key, fromFingerprint, intoFingerprint, ct).ConfigureAwait(false);

                        await using (var evCmd = conn.CreateCommand())
                        {
                            evCmd.CommandText = "UPDATE app_error_events SET fingerprint = @to WHERE project_id = @p AND app_name = @a AND fingerprint = @from;";
                            evCmd.Parameters.AddWithValue("@to", intoFingerprint);
                            evCmd.Parameters.AddWithValue("@p", key.ProjectId);
                            evCmd.Parameters.AddWithValue("@a", key.Name);
                            evCmd.Parameters.AddWithValue("@from", fromFingerprint);
                            await evCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                        }

                        await using (var aliasCmd = conn.CreateCommand())
                        {
                            aliasCmd.CommandText =
                                """
                                INSERT INTO app_error_aliases (project_id, app_name, raw_fp, canonical_fp)
                                VALUES (@p, @a, @from, @to)
                                ON CONFLICT(project_id, app_name, raw_fp) DO UPDATE SET canonical_fp = excluded.canonical_fp;
                                UPDATE app_error_aliases SET canonical_fp = @to WHERE project_id = @p AND app_name = @a AND canonical_fp = @from;
                                """;
                            aliasCmd.Parameters.AddWithValue("@p", key.ProjectId);
                            aliasCmd.Parameters.AddWithValue("@a", key.Name);
                            aliasCmd.Parameters.AddWithValue("@from", fromFingerprint);
                            aliasCmd.Parameters.AddWithValue("@to", intoFingerprint);
                            await aliasCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                        }

                        EnforcePerIssueCap(conn.Handle!, key.ProjectId, key.Name, intoFingerprint, config.MaxEventsPerIssue);
                        await tx.CommitAsync(ct).ConfigureAwait(false);
                        committed = true;
                        return true;
                    }
                    finally
                    {
                        if (!committed)
                        {
                            _byteTotalsReady = false;
                        }
                    }
                },
                static _ => false,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Increment(ref _flushSequence);
            _gate.Release();
        }
    }

    public async ValueTask<AppErrorEventDetail?> ReadLatestEventAsync(
        AppKey key, string fingerprint, CancellationToken cancellationToken)
    {
        var window = new ErrorTrendWindow("24h", false, 0, ErrorTrendWindow.HourStep, ErrorTrendWindow.HourStep);
        var detail = await ReadLocalDetailAsync(key, fingerprint, window, 1, cancellationToken).ConfigureAwait(false);
        return detail is AppErrorLocalDetail found && found.Events.Count > 0 ? found.Events[0] : null;
    }

    public async ValueTask<int> DeleteIssueAsync(AppKey key, string fingerprint, CancellationToken cancellationToken)
    {
        sink.ClearIssue(key, fingerprint);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ExecuteAsync(
                async (conn, ct) =>
                {
                    await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
                    var issueBytes = _byteTotalsReady ? SumIssueBytes(conn.Handle!, key, fingerprint) : 0L;
                    var deletedEvents = await ExecDeleteAsync(conn, "DELETE FROM app_error_events WHERE project_id = @p AND app_name = @a AND fingerprint = @f;", key.ProjectId, key.Name, fingerprint, ct).ConfigureAwait(false);
                    await ExecDeleteAsync(conn, "DELETE FROM app_error_counts WHERE project_id = @p AND app_name = @a AND fingerprint = @f;", key.ProjectId, key.Name, fingerprint, ct).ConfigureAwait(false);
                    await ExecDeleteAsync(conn, "DELETE FROM app_error_minutes WHERE project_id = @p AND app_name = @a AND fingerprint = @f;", key.ProjectId, key.Name, fingerprint, ct).ConfigureAwait(false);
                    await ExecDeleteAsync(conn, "DELETE FROM app_error_hours WHERE project_id = @p AND app_name = @a AND fingerprint = @f;", key.ProjectId, key.Name, fingerprint, ct).ConfigureAwait(false);
                    await ExecDeleteAsync(conn, "DELETE FROM app_error_aliases WHERE project_id = @p AND app_name = @a AND (raw_fp = @f OR canonical_fp = @f);", key.ProjectId, key.Name, fingerprint, ct).ConfigureAwait(false);
                    await tx.CommitAsync(ct).ConfigureAwait(false);
                    if (deletedEvents > 0 && issueBytes > 0)
                    {
                        AdjustEventBytes(key.ProjectId, key.Name, -issueBytes);
                    }

                    return deletedEvents;
                },
                static _ => 0,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask<int> DeleteAppAsync(AppKey key, CancellationToken cancellationToken)
    {
        sink.ClearApp(key);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ExecuteAsync(
                async (conn, ct) =>
                {
                    await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
                    var deleted = await ExecDeleteAppAsync(conn, "DELETE FROM app_error_events WHERE project_id = @p AND app_name = @a;", key, ct).ConfigureAwait(false);
                    await ExecDeleteAppAsync(conn, "DELETE FROM app_error_counts WHERE project_id = @p AND app_name = @a;", key, ct).ConfigureAwait(false);
                    await ExecDeleteAppAsync(conn, "DELETE FROM app_error_minutes WHERE project_id = @p AND app_name = @a;", key, ct).ConfigureAwait(false);
                    await ExecDeleteAppAsync(conn, "DELETE FROM app_error_hours WHERE project_id = @p AND app_name = @a;", key, ct).ConfigureAwait(false);
                    await ExecDeleteAppAsync(conn, "DELETE FROM app_error_releases WHERE project_id = @p AND app_name = @a;", key, ct).ConfigureAwait(false);
                    await ExecDeleteAppAsync(conn, "DELETE FROM app_error_aliases WHERE project_id = @p AND app_name = @a;", key, ct).ConfigureAwait(false);
                    await tx.CommitAsync(ct).ConfigureAwait(false);
                    RemoveAppEventBytes(key.ProjectId, key.Name);
                    return deleted;
                },
                static _ => 0,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask<int> DeleteProjectAsync(string projectId, CancellationToken cancellationToken)
    {
        sink.ClearProject(projectId);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ExecuteAsync(
                async (conn, ct) =>
                {
                    await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
                    var deleted = await ExecDeleteProjectAsync(conn, "DELETE FROM app_error_events WHERE project_id = @p;", projectId, ct).ConfigureAwait(false);
                    await ExecDeleteProjectAsync(conn, "DELETE FROM app_error_counts WHERE project_id = @p;", projectId, ct).ConfigureAwait(false);
                    await ExecDeleteProjectAsync(conn, "DELETE FROM app_error_minutes WHERE project_id = @p;", projectId, ct).ConfigureAwait(false);
                    await ExecDeleteProjectAsync(conn, "DELETE FROM app_error_hours WHERE project_id = @p;", projectId, ct).ConfigureAwait(false);
                    await ExecDeleteProjectAsync(conn, "DELETE FROM app_error_releases WHERE project_id = @p;", projectId, ct).ConfigureAwait(false);
                    await ExecDeleteProjectAsync(conn, "DELETE FROM app_error_aliases WHERE project_id = @p;", projectId, ct).ConfigureAwait(false);
                    await tx.CommitAsync(ct).ConfigureAwait(false);
                    RemoveProjectEventBytes(projectId);
                    return deleted;
                },
                static _ => 0,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask<AppErrorFlushOutcome> PruneAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var retentionCutoffMs = (now - config.Retention).ToUnixTimeMilliseconds();
        var retentionCutoffSec = (now - config.Retention).ToUnixTimeSeconds();
        var minuteCutoffSec = (now - config.MinuteRetention).ToUnixTimeSeconds();

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await ExecuteAsync<AppErrorFlushOutcome>(
                async (conn, ct) =>
                {
                    var removed = 0;
                    removed += PruneEventsBatch(conn.Handle!, retentionCutoffMs, PruneBatchRows);
                    removed += await PruneBySqlAsync(conn, $"DELETE FROM app_error_minutes WHERE (bucket_epoch, project_id, app_name, fingerprint) IN (SELECT bucket_epoch, project_id, app_name, fingerprint FROM app_error_minutes WHERE bucket_epoch < @c LIMIT {PruneBatchRows});", minuteCutoffSec, ct).ConfigureAwait(false);
                    removed += await PruneBySqlAsync(conn, $"DELETE FROM app_error_hours WHERE (bucket_epoch, project_id, app_name, fingerprint) IN (SELECT bucket_epoch, project_id, app_name, fingerprint FROM app_error_hours WHERE bucket_epoch < @c LIMIT {PruneBatchRows});", retentionCutoffSec, ct).ConfigureAwait(false);
                    removed += await PruneBySqlAsync(conn, $"DELETE FROM app_error_counts WHERE (project_id, app_name, fingerprint) IN (SELECT project_id, app_name, fingerprint FROM app_error_counts WHERE last_seen_ms < @c LIMIT {PruneBatchRows});", retentionCutoffMs, ct).ConfigureAwait(false);

                    await using var maint = conn.CreateCommand();
                    maint.CommandText = removed > 0
                        ? "PRAGMA incremental_vacuum(2000); PRAGMA wal_checkpoint(PASSIVE);"
                        : "PRAGMA wal_checkpoint(PASSIVE);";
                    await maint.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    return new AppErrorFlushed(0, removed);
                },
                static failure => failure,
                cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await ResetConnectionAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }

        while (_readers.TryTake(out var reader))
        {
            await reader.DisposeAsync().ConfigureAwait(false);
        }

        _readerSlots.Dispose();
        _gate.Dispose();
    }

    private async ValueTask<T> ReadWithReaderAsync<T>(
        Func<SqliteConnection, CancellationToken, Task<T>> read,
        Func<AppErrorStorageFailure, T> fail,
        CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _schemaReady) == 0)
        {
            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var ready = await ExecuteAsync(static (_, _) => Task.FromResult(true), static _ => false, cancellationToken).ConfigureAwait(false);
                if (!ready)
                {
                    return fail(new AppErrorStorageFailure("Error tracker storage is unavailable."));
                }

                Volatile.Write(ref _schemaReady, 1);
            }
            finally
            {
                _gate.Release();
            }
        }

        await _readerSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
        SqliteConnection? reader = null;
        try
        {
            reader = await RentReaderAsync(cancellationToken).ConfigureAwait(false);
            var seq = Volatile.Read(ref _flushSequence);
            if ((seq & 1) == 0)
            {
                var result = await read(reader, cancellationToken).ConfigureAwait(false);
                if (Volatile.Read(ref _flushSequence) == seq)
                {
                    _readers.Add(reader);
                    reader = null;
                    return result;
                }
            }

            await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var result = await read(reader, cancellationToken).ConfigureAwait(false);
                _readers.Add(reader);
                reader = null;
                return result;
            }
            finally
            {
                _gate.Release();
            }
        }
        catch (SqliteException)
        {
            return fail(new AppErrorStorageFailure("Error tracker read failed."));
        }
        catch (IOException)
        {
            return fail(new AppErrorStorageFailure("Error tracker read I/O failed."));
        }
        finally
        {
            if (reader is not null)
            {
                await reader.DisposeAsync().ConfigureAwait(false);
            }

            _readerSlots.Release();
        }
    }

    private async ValueTask<SqliteConnection> RentReaderAsync(CancellationToken cancellationToken)
    {
        if (_readers.TryTake(out var reader))
        {
            return reader;
        }

        reader = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = config.DatabasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        }.ToString());
        await reader.OpenAsync(cancellationToken).ConfigureAwait(false);
        return reader;
    }

    private async ValueTask<T> ExecuteAsync<T>(
        Func<SqliteConnection, CancellationToken, Task<T>> operation,
        Func<AppErrorStorageFailure, T> fail,
        CancellationToken cancellationToken)
    {
        try
        {
            var conn = await EnsureOpenAsync(cancellationToken).ConfigureAwait(false);
            return await operation(conn, cancellationToken).ConfigureAwait(false);
        }
        catch (SqliteException)
        {
            await ResetConnectionAsync().ConfigureAwait(false);
            return fail(new AppErrorStorageFailure("Error tracker storage failed."));
        }
        catch (IOException)
        {
            await ResetConnectionAsync().ConfigureAwait(false);
            return fail(new AppErrorStorageFailure("Error tracker storage I/O failed."));
        }
    }

    private async ValueTask<SqliteConnection> EnsureOpenAsync(CancellationToken cancellationToken)
    {
        if (_connection is { } open)
        {
            return open;
        }

        var directory = Path.GetDirectoryName(config.DatabasePath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var conn = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = config.DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        }.ToString());
        try
        {
            await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = SchemaSql;
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await conn.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        _connection = conn;
        Volatile.Write(ref _schemaReady, 1);
        return conn;
    }

    private async ValueTask ResetConnectionAsync()
    {
        _byteTotalsReady = false;
        _totalEventBytes = 0;
        _appEventBytes.Clear();
        if (_connection is { } conn)
        {
            _connection = null;
            await conn.DisposeAsync().ConfigureAwait(false);
        }
    }

    private static async Task MergeCountsRowsAsync(
        SqliteConnection conn, AppKey key, string fromFp, string intoFp, CancellationToken ct)
    {
        long totalCount;
        long droppedCount;
        long firstSeenMs;
        long lastSeenMs;
        string firstRelease;
        string lastRelease;
        string releasesJson;
        byte[] userHll;
        byte[] tenantHll;
        string lastType;
        string lastTitle;
        string lastCulprit;
        string lastLevel;
        string lastSource;

        await using (var sel = conn.CreateCommand())
        {
            sel.CommandText =
                """
                SELECT total_count, dropped_count, first_seen_ms, last_seen_ms, first_release, last_release,
                       releases_json, user_hll, tenant_hll, last_type, last_title, last_culprit, last_level, last_source
                FROM app_error_counts
                WHERE project_id = @p AND app_name = @a AND fingerprint = @from;
                """;
            sel.Parameters.AddWithValue("@p", key.ProjectId);
            sel.Parameters.AddWithValue("@a", key.Name);
            sel.Parameters.AddWithValue("@from", fromFp);
            await using var reader = await sel.ExecuteReaderAsync(ct).ConfigureAwait(false);
            if (!await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                return;
            }

            totalCount = reader.GetInt64(0);
            droppedCount = reader.GetInt64(1);
            firstSeenMs = reader.GetInt64(2);
            lastSeenMs = reader.GetInt64(3);
            firstRelease = reader.GetString(4);
            lastRelease = reader.GetString(5);
            releasesJson = reader.GetString(6);
            userHll = reader.IsDBNull(7) ? [] : (byte[])reader.GetValue(7);
            tenantHll = reader.IsDBNull(8) ? [] : (byte[])reader.GetValue(8);
            lastType = reader.GetString(9);
            lastTitle = reader.GetString(10);
            lastCulprit = reader.GetString(11);
            lastLevel = reader.GetString(12);
            lastSource = reader.GetString(13);
        }

        var incomingReleases = new List<string>();
        try
        {
            var parsed = System.Text.Json.JsonSerializer.Deserialize<List<string>>(releasesJson, TerraScale.Server.Infrastructure.ServerJson.Options);
            if (parsed is not null)
            {
                incomingReleases.AddRange(parsed);
            }
        }
        catch (System.Text.Json.JsonException)
        {
        }

        var delta = new AppErrorIssueDelta(
            key, intoFp, totalCount, droppedCount, firstSeenMs, lastSeenMs,
            firstRelease, lastRelease, incomingReleases,
            userHll, tenantHll, lastType, lastTitle, lastCulprit, lastLevel, lastSource,
            new Dictionary<long, long>(), new Dictionary<long, long>());
        UpsertIssueCounts(conn.Handle!, delta);
        await ExecDeleteAsync(conn, "DELETE FROM app_error_counts WHERE project_id = @p AND app_name = @a AND fingerprint = @f;", key.ProjectId, key.Name, fromFp, ct).ConfigureAwait(false);
    }

    private static async Task MergeBucketTableAsync(
        SqliteConnection conn, string table, AppKey key, string fromFp, string intoFp, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            $"""
            INSERT INTO {table} (bucket_epoch, project_id, app_name, fingerprint, count)
            SELECT bucket_epoch, project_id, app_name, @to, count
            FROM {table}
            WHERE project_id = @p AND app_name = @a AND fingerprint = @from
            ON CONFLICT(bucket_epoch, project_id, app_name, fingerprint) DO UPDATE SET count = count + excluded.count;
            DELETE FROM {table} WHERE project_id = @p AND app_name = @a AND fingerprint = @from;
            """;
        cmd.Parameters.AddWithValue("@to", intoFp);
        cmd.Parameters.AddWithValue("@p", key.ProjectId);
        cmd.Parameters.AddWithValue("@a", key.Name);
        cmd.Parameters.AddWithValue("@from", fromFp);
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task<int> ExecDeleteAsync(SqliteConnection conn, string sql, string projectId, string appName, string fingerprint, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("@p", projectId);
        cmd.Parameters.AddWithValue("@a", appName);
        cmd.Parameters.AddWithValue("@f", fingerprint);
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task<int> ExecDeleteAppAsync(SqliteConnection conn, string sql, AppKey key, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("@p", key.ProjectId);
        cmd.Parameters.AddWithValue("@a", key.Name);
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task<int> ExecDeleteProjectAsync(SqliteConnection conn, string sql, string projectId, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("@p", projectId);
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task<int> PruneBySqlAsync(SqliteConnection conn, string sql, long cutoff, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.Parameters.AddWithValue("@c", cutoff);
        return await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    internal sealed record StoredEventPayload(
        string? Stack,
        IReadOnlyList<ErrorStackFrame> Frames,
        IReadOnlyList<ErrorBreadcrumbLog> Logs,
        IReadOnlyList<ErrorHostCall> HostCalls,
        IReadOnlyDictionary<string, string> Tags,
        IReadOnlyDictionary<string, string> Extra);

    private static readonly IReadOnlyDictionary<string, string> EmptyMap = new Dictionary<string, string>(0, StringComparer.Ordinal);
}
