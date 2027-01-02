using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using SQLitePCL;
using TerraScale.Engine;
using TerraScale.Engine.Storage;
using TerraScale.Hosting;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Observe.Traces;

internal sealed partial class AppTraceStore(
    AppTraceConfig config,
    AppTraceRecorder recorder,
    TimeProvider timeProvider,
    DocumentEngine? engine = null) : IAsyncDisposable
{
    public const int PruneBatchRows = 2_000;
    public const int MaxPruneBatches = 200;
    public const int MaxReaders = 4;
    private const int MinTraceCompressBytes = 128;

    private const string InsertSql =
        """
        INSERT OR IGNORE INTO app_traces (
            span_id, trace_id, parent_span_id, project_id, app_name, version,
            trigger, method, route, status, error_code, sample_reason,
            started_at_ms, duration_us, dropped_spans, span_count, spans_json,
            node, region, approx_bytes, tenant_id)
        VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?);
        """;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _readerSlots = new(MaxReaders, MaxReaders);
    private readonly ConcurrentBag<SqliteConnection> _readers = [];
    private SqliteConnection? _connection;
    private long _flushSequence;
    private int _schemaReady;
    private int _disposed;

    public string DatabasePath => config.DatabasePath;

    public async ValueTask<AppTraceFlushOutcome> FlushAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        Interlocked.Increment(ref _flushSequence);
        try
        {
            var totalWritten = 0;
            while (true)
            {
                var batch = recorder.DrainBatch(512);
                if (batch.Count == 0)
                {
                    break;
                }

                AppTraceStorageFailure? failure;
                try
                {
                    failure = await WriteBatchAsync(batch, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    recorder.Restore(batch);
                    throw;
                }

                if (failure is { } writeFailure)
                {
                    recorder.Restore(batch);
                    return writeFailure;
                }

                totalWritten += batch.Count;
            }

            return new AppTraceFlushed(totalWritten, 0);
        }
        finally
        {
            Interlocked.Increment(ref _flushSequence);
            _gate.Release();
        }
    }

    public async ValueTask<AppTraceLocalListOutcome> ListLocalAsync(
        AppKey key,
        AppTraceListQuery query,
        CancellationToken cancellationToken)
    {
        if (await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false) is { } initError)
        {
            return initError;
        }

        await _readerSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
        SqliteConnection? reader = null;
        try
        {
            if (!_readers.TryTake(out reader))
            {
                reader = OpenReadOnly();
                await reader.OpenAsync(cancellationToken).ConfigureAwait(false);
            }

            var outcome = await ReadListConsistentAsync(reader, key, query, cancellationToken).ConfigureAwait(false);
            _readers.Add(reader);
            reader = null;
            return outcome;
        }
        catch (SqliteException)
        {
            return new AppTraceStorageFailure("App trace read failed.");
        }
        catch (IOException)
        {
            return new AppTraceStorageFailure("App trace read I/O failed.");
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

    public async ValueTask<AppTraceLocalGetOutcome> GetLocalAsync(
        string projectId,
        string traceId,
        CancellationToken cancellationToken)
    {
        if (await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false) is { } initError)
        {
            return initError;
        }

        await _readerSlots.WaitAsync(cancellationToken).ConfigureAwait(false);
        SqliteConnection? reader = null;
        try
        {
            if (!_readers.TryTake(out reader))
            {
                reader = OpenReadOnly();
                await reader.OpenAsync(cancellationToken).ConfigureAwait(false);
            }

            var outcome = await ReadGetConsistentAsync(reader, projectId, traceId, cancellationToken).ConfigureAwait(false);
            _readers.Add(reader);
            reader = null;
            return outcome;
        }
        catch (SqliteException)
        {
            return new AppTraceStorageFailure("App trace read failed.");
        }
        catch (IOException)
        {
            return new AppTraceStorageFailure("App trace read I/O failed.");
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

    private async ValueTask<AppTraceStorageFailure?> EnsureSchemaAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _schemaReady) != 0)
        {
            return null;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var ok = await ExecuteAsync(static (_, _) => Task.FromResult(true), static _ => false, cancellationToken).ConfigureAwait(false);
            if (!ok)
            {
                return new AppTraceStorageFailure("App trace store is unavailable.");
            }

            Volatile.Write(ref _schemaReady, 1);
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async ValueTask<AppTraceLocalListOutcome> ReadListConsistentAsync(
        SqliteConnection reader,
        AppKey key,
        AppTraceListQuery query,
        CancellationToken cancellationToken)
    {
        var seq = Volatile.Read(ref _flushSequence);
        if ((seq & 1) == 0)
        {
            var data = await QueryListAsync(reader, key, query, cancellationToken).ConfigureAwait(false);
            if (Volatile.Read(ref _flushSequence) == seq)
            {
                return data;
            }
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await QueryListAsync(reader, key, query, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async ValueTask<AppTraceLocalGetOutcome> ReadGetConsistentAsync(
        SqliteConnection reader,
        string projectId,
        string traceId,
        CancellationToken cancellationToken)
    {
        var seq = Volatile.Read(ref _flushSequence);
        if ((seq & 1) == 0)
        {
            var data = await QueryGetAsync(reader, projectId, traceId, cancellationToken).ConfigureAwait(false);
            if (Volatile.Read(ref _flushSequence) == seq)
            {
                return data;
            }
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await QueryGetAsync(reader, projectId, traceId, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async ValueTask<AppTraceLocalList> QueryListAsync(
        SqliteConnection conn,
        AppKey key,
        AppTraceListQuery query,
        CancellationToken cancellationToken)
    {
        await using var command = conn.CreateCommand();
        var sql =
            """
            SELECT trace_id, span_id, parent_span_id, app_name, version, trigger, method, route,
                   status, error_code, sample_reason, started_at_ms, duration_us, span_count, dropped_spans,
                   node, region, tenant_id
            FROM app_traces
            WHERE project_id = @project AND app_name = @app AND started_at_ms >= @from AND started_at_ms <= @to
            """;
        command.Parameters.AddWithValue("@project", key.ProjectId);
        command.Parameters.AddWithValue("@app", key.Name);
        command.Parameters.AddWithValue("@from", query.FromMs);
        command.Parameters.AddWithValue("@to", query.ToMs);

        if (query.TenantId is not null)
        {
            sql += " AND tenant_id = @tenant";
            command.Parameters.AddWithValue("@tenant", query.TenantId);
        }

        if (!string.IsNullOrEmpty(query.Route))
        {
            if (query.RoutePrefix)
            {
                sql += " AND route >= @routeLo AND route < @routeHi";
                command.Parameters.AddWithValue("@routeLo", query.Route);
                command.Parameters.AddWithValue("@routeHi", query.Route + "\uFFFF");
            }
            else
            {
                sql += " AND route = @route";
                command.Parameters.AddWithValue("@route", query.Route);
            }
        }

        switch (query.Status.Kind)
        {
            case AppTraceStatusFilterKind.Ok:
                sql += " AND status < 400 AND error_code IS NULL";
                break;
            case AppTraceStatusFilterKind.Error:
                sql += " AND (status >= 500 OR error_code IS NOT NULL)";
                break;
            case AppTraceStatusFilterKind.Class2xx:
                sql += " AND status >= 200 AND status < 300";
                break;
            case AppTraceStatusFilterKind.Class4xx:
                sql += " AND status >= 400 AND status < 500";
                break;
            case AppTraceStatusFilterKind.Class5xx:
                sql += " AND status >= 500";
                break;
            case AppTraceStatusFilterKind.Exact:
                sql += " AND status = @status";
                command.Parameters.AddWithValue("@status", query.Status.ExactStatus);
                break;
            case AppTraceStatusFilterKind.Any:
                break;
        }

        if (query.MinDurationUs is { } minUs)
        {
            sql += " AND duration_us >= @minUs";
            command.Parameters.AddWithValue("@minUs", minUs);
        }

        if (query.MaxDurationUs is { } maxUs)
        {
            sql += " AND duration_us <= @maxUs";
            command.Parameters.AddWithValue("@maxUs", maxUs);
        }

        sql += query.Sort == AppTraceSort.Slowest
            ? " ORDER BY duration_us DESC, started_at_ms DESC LIMIT @limit;"
            : " ORDER BY started_at_ms DESC, span_id DESC LIMIT @limit;";
        command.Parameters.AddWithValue("@limit", query.Limit);
        command.CommandText = sql;

        var items = new Dictionary<string, AppTraceSummary>(StringComparer.Ordinal);
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var summary = new AppTraceSummary(
                    TraceId: reader.GetString(0),
                    SpanId: reader.GetString(1),
                    ParentSpanId: reader.IsDBNull(2) ? null : reader.GetString(2),
                    App: reader.GetString(3),
                    Version: reader.GetString(4),
                    Trigger: reader.GetString(5),
                    Method: reader.GetString(6),
                    Route: reader.GetString(7),
                    Status: reader.GetInt32(8),
                    ErrorCode: reader.IsDBNull(9) ? null : reader.GetString(9),
                    SampleReason: reader.GetString(10),
                    StartedAt: DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(11)),
                    DurationMs: AppTraceWaterfall.RoundMs(reader.GetInt64(12)),
                    SpanCount: reader.GetInt32(13),
                    DroppedSpans: reader.GetInt32(14),
                    Node: reader.GetString(15),
                    Region: reader.GetString(16),
                    TenantId: reader.IsDBNull(17) ? null : reader.GetString(17));
                items[summary.SpanId] = summary;
            }
        }

        var live = recorder.SnapshotPendingList(key, query);
        for (var i = 0; i < live.Count; i++)
        {
            items.TryAdd(live[i].SpanId, live[i]);
        }

        var merged = items.Values.ToList();
        SortSummaries(merged, query.Sort);
        if (merged.Count > query.Limit)
        {
            merged.RemoveRange(query.Limit, merged.Count - query.Limit);
        }

        return new AppTraceLocalList(merged);
    }

    private async ValueTask<AppTraceLocalGet> QueryGetAsync(
        SqliteConnection conn,
        string projectId,
        string traceId,
        CancellationToken cancellationToken)
    {
        await using var command = conn.CreateCommand();
        command.CommandText =
            """
            SELECT span_id, trace_id, parent_span_id, project_id, app_name, version,
                   trigger, method, route, status, error_code, sample_reason,
                   started_at_ms, duration_us, dropped_spans, spans_json,
                   node, region, approx_bytes, tenant_id
            FROM app_traces
            WHERE project_id = @project AND trace_id = @traceId
            ORDER BY started_at_ms ASC, span_id ASC
            LIMIT 256;
            """;
        command.Parameters.AddWithValue("@project", projectId);
        command.Parameters.AddWithValue("@traceId", traceId);

        var byId = new Dictionary<string, StoredTraceSegment>(StringComparer.Ordinal);
        await using (var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            var stmt = reader.Handle!;
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                var spansBlob = raw.sqlite3_column_blob(stmt, 15);
                List<StoredTraceSpan> spans;
                try
                {
                    spans = spansBlob.IsEmpty
                        ? []
                        : JsonSerializer.Deserialize<List<StoredTraceSpan>>(PayloadCodec.DecodeUtf8OrRaw(spansBlob), ServerJson.Options) ?? [];
                }
                catch (JsonException)
                {
                    spans = [];
                }

                var seg = new StoredTraceSegment(
                    SpanId: reader.GetString(0),
                    TraceId: reader.GetString(1),
                    ParentSpanId: reader.IsDBNull(2) ? null : reader.GetString(2),
                    ProjectId: reader.GetString(3),
                    App: reader.GetString(4),
                    Version: reader.GetString(5),
                    Trigger: reader.GetString(6),
                    Method: reader.GetString(7),
                    Route: reader.GetString(8),
                    Status: reader.GetInt32(9),
                    ErrorCode: reader.IsDBNull(10) ? null : reader.GetString(10),
                    SampleReason: reader.GetString(11),
                    StartedAtMs: reader.GetInt64(12),
                    DurationUs: reader.GetInt64(13),
                    DroppedSpans: reader.GetInt32(14),
                    Spans: spans,
                    Node: reader.GetString(16),
                    Region: reader.GetString(17),
                    ApproxBytes: reader.GetInt32(18),
                    TenantId: reader.IsDBNull(19) ? null : reader.GetString(19));
                byId[seg.SpanId] = seg;
            }
        }

        var pending = recorder.SnapshotPendingByTraceId(projectId, traceId);
        for (var i = 0; i < pending.Count; i++)
        {
            byId.TryAdd(pending[i].SpanId, pending[i]);
        }

        return new AppTraceLocalGet(byId.Values.ToList());
    }

    private async ValueTask<AppTraceStorageFailure?> WriteBatchAsync(
        List<StoredTraceSegment> batch,
        CancellationToken cancellationToken)
    {
        var compactStorage = engine?.CompactStorageEnabled ?? StorageFormatOptions.ResolveCompactStorage(
            hasPeers: !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TS_PEERS_FILE"))
                || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("TS_PEERS")));
        var outcome = await ExecuteAsync<AppTraceFlushOutcome>(
            async (conn, ct) =>
            {
                await using var tx = (SqliteTransaction)await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
                var db = conn.Handle!;
                using var insert = Prepare(db, InsertSql);
                for (var i = 0; i < batch.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var seg = batch[i];
                    var rawSpansBytes = JsonSerializer.SerializeToUtf8Bytes(seg.Spans, ServerJson.Options);
                    var spansBytes = compactStorage && PayloadCodec.TryCompressStandalone(rawSpansBytes, out var compressed, MinTraceCompressBytes)
                        ? compressed
                        : rawSpansBytes;
                    var approxBytes = 256 + spansBytes.Length;
                    BindSegment(db, insert, seg, spansBytes, approxBytes);
                    var rc = raw.sqlite3_step(insert);
                    if (rc != raw.SQLITE_DONE)
                    {
                        raw.sqlite3_reset(insert);
                        SqliteException.ThrowExceptionForRC(rc, db);
                    }

                    Check(raw.sqlite3_reset(insert), db);
                }

                await tx.CommitAsync(ct).ConfigureAwait(false);
                return new AppTraceFlushed(batch.Count, 0);
            },
            static failure => failure,
            cancellationToken).ConfigureAwait(false);

        return outcome switch
        {
            AppTraceFlushed => null,
            AppTraceStorageFailure failure => failure,
        };
    }

    private static void BindSegment(
        sqlite3 db,
        sqlite3_stmt stmt,
        StoredTraceSegment seg,
        byte[] spansBytes,
        int approxBytes)
    {
        Check(raw.sqlite3_bind_text(stmt, 1, seg.SpanId), db);
        Check(raw.sqlite3_bind_text(stmt, 2, seg.TraceId), db);
        if (seg.ParentSpanId is null)
        {
            Check(raw.sqlite3_bind_null(stmt, 3), db);
        }
        else
        {
            Check(raw.sqlite3_bind_text(stmt, 3, seg.ParentSpanId), db);
        }

        Check(raw.sqlite3_bind_text(stmt, 4, seg.ProjectId), db);
        Check(raw.sqlite3_bind_text(stmt, 5, seg.App), db);
        Check(raw.sqlite3_bind_text(stmt, 6, seg.Version), db);
        Check(raw.sqlite3_bind_text(stmt, 7, seg.Trigger), db);
        Check(raw.sqlite3_bind_text(stmt, 8, seg.Method), db);
        Check(raw.sqlite3_bind_text(stmt, 9, seg.Route), db);
        Check(raw.sqlite3_bind_int(stmt, 10, seg.Status), db);
        if (seg.ErrorCode is null)
        {
            Check(raw.sqlite3_bind_null(stmt, 11), db);
        }
        else
        {
            Check(raw.sqlite3_bind_text(stmt, 11, seg.ErrorCode), db);
        }

        Check(raw.sqlite3_bind_text(stmt, 12, seg.SampleReason), db);
        Check(raw.sqlite3_bind_int64(stmt, 13, seg.StartedAtMs), db);
        Check(raw.sqlite3_bind_int64(stmt, 14, seg.DurationUs), db);
        Check(raw.sqlite3_bind_int(stmt, 15, seg.DroppedSpans), db);
        Check(raw.sqlite3_bind_int(stmt, 16, seg.Spans.Count), db);
        Check(raw.sqlite3_bind_blob(stmt, 17, spansBytes), db);
        Check(raw.sqlite3_bind_text(stmt, 18, seg.Node), db);
        Check(raw.sqlite3_bind_text(stmt, 19, seg.Region), db);
        Check(raw.sqlite3_bind_int(stmt, 20, approxBytes), db);
        Check(seg.TenantId is null ? raw.sqlite3_bind_null(stmt, 21) : raw.sqlite3_bind_text(stmt, 21, seg.TenantId), db);
    }

    internal static void SortSummaries(List<AppTraceSummary> items, AppTraceSort sort)
    {
        if (sort == AppTraceSort.Slowest)
        {
            items.Sort(static (a, b) =>
            {
                var cmp = b.DurationMs.CompareTo(a.DurationMs);
                if (cmp != 0)
                {
                    return cmp;
                }

                cmp = b.StartedAt.CompareTo(a.StartedAt);
                return cmp != 0 ? cmp : string.CompareOrdinal(b.SpanId, a.SpanId);
            });
        }
        else
        {
            items.Sort(static (a, b) =>
            {
                var cmp = b.StartedAt.CompareTo(a.StartedAt);
                return cmp != 0 ? cmp : string.CompareOrdinal(b.SpanId, a.SpanId);
            });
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

    private static void Check(int rc, sqlite3 db)
    {
        if (rc != raw.SQLITE_OK)
        {
            SqliteException.ThrowExceptionForRC(rc, db);
        }
    }
}
