using System.Buffers;
using System.Text;
using SQLitePCL;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private const int MaxChangedVectorRows = 4096;

    private const string VectorSequenceSql = $"""
        SELECT COALESCE((SELECT seq FROM _ts_oplog ORDER BY seq DESC LIMIT 1), 0),
               COALESCE((SELECT CAST(value AS INTEGER) FROM _ts_meta WHERE key = '{CompactedThroughMetaKey}'), 0);
        """;

    private static readonly string ChangedVectorRowsSql =
        $"SELECT doc_id FROM _ts_oplog WHERE collection = ?1 AND seq > ?2 LIMIT {MaxChangedVectorRows + 1};";

    private readonly record struct PreparedVectorQuery(double[] UnitVector, int Limit);

    private readonly record struct VectorCandidate(string Id, double Score);

    private readonly record struct VectorFieldSpec(string ColumnSql, byte[][]? Path, string SelectSql, string WhereSql);

    private readonly union VectorFieldOutcome(VectorFieldSpec, EngineValidationFailure);

    private readonly union VectorSyncOutcome(long, StorageFailure);

    private readonly union VectorRowOutcome(VectorRow, StorageFailure);

    private readonly VectorCache _vectorCache = VectorCache.CreateForMachine(timeProvider);

    public VectorCacheUsage VectorCacheUsage => _vectorCache.Usage;

    private ValueTask<VectorSearchOutcome> VectorSearchCoreAsync(
        string databaseKey, string collectionName, VectorSearchRequest request, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(collectionName)) { return ValueTask.FromResult<VectorSearchOutcome>(new EngineValidationFailure("Collection name is required.")); }
        if (PrepareVectorQuery(request) is not PreparedVectorQuery prepared)
        {
            return ValueTask.FromResult<VectorSearchOutcome>(new EngineValidationFailure(ValidateVectorRequest(request) ?? "Vector search request is invalid."));
        }

        if (!cancellationToken.IsCancellationRequested)
        {
            if (request.Where is null && TryVectorSearchFromCache(databaseKey, collectionName, request.Field, prepared, out var cachedOutcome))
            {
                return ValueTask.FromResult(cachedOutcome);
            }

            if (TryRentFastRawHandle(databaseKey, out var rawHot))
            {
                using (rawHot)
                {
                    var source = VectorSource.Of(rawHot.Slot);
                    if (rawHot.Slot.Catalog is { } fastCatalog && BeginFastDeadline(rawHot.Handle, rawHot.State, SqliteAdapter.ReadCommandTimeout, cancellationToken))
                    {
                        var ended = false;
                        try
                        {
                            var result = ExecuteVectorSearchRaw(databaseKey, source, rawHot.Handle, rawHot.State, fastCatalog, collectionName, request, prepared, cancellationToken);
                            ended = true;
                            if (EndFastDeadline(rawHot.State)) { return ValueTask.FromResult<VectorSearchOutcome>(StorageFailure.TimedOut(SqliteAdapter.ReadCommandTimeout)); }
                            if (result is StorageFailure && cancellationToken.IsCancellationRequested) { return ValueTask.FromCanceled<VectorSearchOutcome>(cancellationToken); }
                            return ValueTask.FromResult(result);
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return ValueTask.FromCanceled<VectorSearchOutcome>(cancellationToken); }
                        finally { if (!ended) { _ = EndFastDeadline(rawHot.State); } }
                    }
                }
            }

            if (TryRentHotConnection(databaseKey, out var hot))
            {
                return VectorSearchWithHotAsync(hot, databaseKey, collectionName, request, prepared, cancellationToken);
            }
        }

        return VectorSearchSlowAsync(databaseKey, collectionName, request, prepared, cancellationToken);
    }

    private bool TryVectorSearchFromCache(
        string databaseKey, string collectionName, string field, PreparedVectorQuery prepared, out VectorSearchOutcome outcome)
    {
        var slot = _hot.TryEnterReader(databaseKey);
        if (slot is null) { outcome = default; return false; }
        try
        {
            var source = VectorSource.Of(slot);
            if (slot.Catalog is not { } catalog) { outcome = default; return false; }
            if (!catalog.TryGetCollection(collectionName, out var compiled))
            {
                outcome = new CollectionNotFound(collectionName);
                return true;
            }

            if (VectorFieldSql(compiled.Schema, field) is EngineValidationFailure fieldFailure)
            {
                outcome = fieldFailure;
                return true;
            }

            if (_vectorCache.Find(new VectorCacheKey(databaseKey, collectionName, field), source, compiled)?.SnapshotAt(GetDatabaseWriteEpoch(databaseKey)) is { } snapshot)
            {
                outcome = ScoreSnapshot(snapshot, prepared);
                return true;
            }

            outcome = default;
            return false;
        }
        finally { slot.ExitReader(); }
    }

    private static VectorSearchResult ScoreSnapshot(VectorSnapshot snapshot, PreparedVectorQuery prepared)
    {
        var top = new List<VectorCandidate>(prepared.Limit + 1);
        foreach (var row in snapshot.Rows)
        {
            OfferRow(top, row, prepared);
        }

        return BuildVectorSearchResult(top, snapshot.Rows.Length);
    }

    private static void OfferRow(List<VectorCandidate> top, VectorRow row, PreparedVectorQuery prepared)
    {
        if (row.Unit is not { } unit || unit.Length != prepared.UnitVector.Length)
        {
            return;
        }

        var score = VectorJson.Dot(prepared.UnitVector, unit);
        if (double.IsFinite(score))
        {
            OfferId(top, prepared.Limit, row.Id, Math.Clamp(score, -1d, 1d) + 0d);
        }
    }

    public static string? ValidateVectorRequest(VectorSearchRequest? request)
    {
        if (request is null) { return "Vector search request body is required."; }
        if (string.IsNullOrWhiteSpace(request.Field)) { return "field is required."; }
        if (!Identifiers.IsValidFieldPath(request.Field)) { return $"Field '{request.Field}' is invalid."; }
        if (request.Field is "id" or "createdAt" or "updatedAt") { return $"Field '{request.Field}' cannot hold a vector."; }
        if (request.Limit is < 1 or > VectorSearchLimits.MaxLimit) { return $"limit must be between 1 and {VectorSearchLimits.MaxLimit}."; }
        if (request.Vector is not { Count: > 0 and <= VectorSearchLimits.MaxDimensions } vector)
        {
            return $"vector must contain between 1 and {VectorSearchLimits.MaxDimensions} numbers.";
        }

        var sum = 0d;
        for (var i = 0; i < vector.Count; i++)
        {
            var value = vector[i];
            if (!double.IsFinite(value)) { return $"vector[{i}] must be a finite number."; }
            sum += value * value;
        }

        if (!double.IsFinite(sum)) { return "vector magnitude exceeds the supported numeric range."; }
        return sum == 0 ? "vector must have a non-zero magnitude." : null;
    }

    public static EngineValidationFailure? ValidateVectorSearch(
        CollectionDefinition schema, VectorSearchRequest request, IReadOnlyDictionary<string, CollectionDefinition> schemas)
    {
        ArgumentNullException.ThrowIfNull(schema);
        if (ValidateVectorRequest(request) is { } invalid) { return new EngineValidationFailure(invalid); }
        if (VectorFieldSql(schema, request.Field) is EngineValidationFailure fieldFailure) { return fieldFailure; }
        return QueryCompiler.CompileWhere(schema, request.Where, schemas, "t0") switch
        {
            QueryCompileError error => new EngineValidationFailure(error.Message),
            CompiledWhere => null,
        };
    }

    private static PreparedVectorQuery? PrepareVectorQuery(VectorSearchRequest? request)
    {
        if (request is null || ValidateVectorRequest(request) is not null) { return null; }
        var source = request.Vector;
        var len = source.Count;
        var sum = 0d;
        for (var i = 0; i < len; i++)
        {
            var v = source[i];
            sum += v * v;
        }

        var invNorm = 1d / Math.Sqrt(sum);
        var unit = new double[len];
        for (var i = 0; i < len; i++) { unit[i] = source[i] * invNorm; }
        return new PreparedVectorQuery(unit, request.Limit);
    }

    private async ValueTask<VectorSearchOutcome> VectorSearchWithHotAsync(
        HotConnLease hot, string databaseKey, string collectionName, VectorSearchRequest request, PreparedVectorQuery prepared, CancellationToken cancellationToken)
    {
        using (hot)
        {
            return await WithinDeadlineAsync<VectorSearchOutcome>(
                hot.Connection, SqliteAdapter.ReadCommandTimeout,
                token => LoadAndVectorSearchAsync(databaseKey, hot.Slot, new ReadScope(hot.Connection, null, token), collectionName, request, prepared, token),
                static budget => StorageFailure.TimedOut(budget), cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask<VectorSearchOutcome> VectorSearchSlowAsync(
        string databaseKey, string collectionName, VectorSearchRequest request, PreparedVectorQuery prepared, CancellationToken cancellationToken)
    {
        if (!IsPlatformDatabaseKey(databaseKey) && !_hot.IsHot(databaseKey)
            && await TryReadColdAsync(databaseKey, new ColdReadRequest(collectionName, new ColdVectorSearch(databaseKey, request), SmallSnapshotOnly: true), cancellationToken).ConfigureAwait(false)
                is { } cold && cold is VectorSearchOutcome result)
        {
            return result;
        }

        var openOutcome = await OpenHotExistingAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            HotConnectionScope connScope => await RunReadAsync<VectorSearchOutcome>(
                connScope, scope => LoadAndVectorSearchAsync(databaseKey, connScope.Slot, scope, collectionName, request, prepared, scope.Token), static failure => failure, cancellationToken).ConfigureAwait(false),
            DatabaseAbsent => new VectorSearchResult(new VectorSearchResponse([]), 0),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private async ValueTask<VectorSearchOutcome> LoadAndVectorSearchAsync(
        string databaseKey, DbLeaseSlot? slot, ReadScope scope, string collectionName, VectorSearchRequest request, PreparedVectorQuery prepared, CancellationToken cancellationToken)
    {
        VectorSource? source = slot is null ? null : VectorSource.Of(slot);
        var loaded = await LoadCatalogAsync(databaseKey, scope.Conn, scope.Tx, cancellationToken).ConfigureAwait(false);
        return loaded switch
        {
            StorageFailure f => f,
            CompiledSchemaCatalog catalog => ExecuteVectorSearchRaw(
                databaseKey, source, SqliteRaw.GetHandle(scope.Conn), SqliteAdapter.GetPooledHandleState(SqliteRaw.GetHandle(scope.Conn)),
                catalog, collectionName, request, prepared, cancellationToken),
        };
    }

    private VectorSearchOutcome ExecuteVectorSearchRaw(
        string databaseKey, VectorSource? source, sqlite3 db, RawHandleState? state, CompiledSchemaCatalog catalog,
        string collectionName, VectorSearchRequest request, PreparedVectorQuery prepared, CancellationToken cancellationToken)
    {
        if (!catalog.TryGetCollection(collectionName, out var compiled)) { return new CollectionNotFound(collectionName); }
        EnsureDictionariesLoadedRaw(db, databaseKey);
        var schema = compiled.Schema;
        return VectorFieldSql(schema, request.Field) switch
        {
            EngineValidationFailure failure => failure,
            VectorFieldSpec fieldSpec => QueryCompiler.CompileWhere(schema, request.Where, catalog.Schemas, "t0", compiled: compiled) switch
            {
                QueryCompileError error => new EngineValidationFailure(error.Message),
                CompiledWhere where => ExecuteCompiledVectorSearch(databaseKey, source, db, state, compiled, fieldSpec, where, request, prepared, cancellationToken),
            },
        };
    }

    private VectorSearchOutcome ExecuteCompiledVectorSearch(
        string databaseKey, VectorSource? source, sqlite3 db, RawHandleState? state, CompiledCollection compiled,
        VectorFieldSpec fieldSpec, CompiledWhere where, VectorSearchRequest request, PreparedVectorQuery prepared, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var writeEpoch = GetDatabaseWriteEpoch(databaseKey);
        var ownsTransaction = raw.sqlite3_get_autocommit(db) != 0;
        var cache = ownsTransaction && source is { } origin
            ? _vectorCache.FindOrPrepare(new VectorCacheKey(databaseKey, compiled.Schema.Name, request.Field), origin, compiled)
            : null;
        if (request.Where is null && cache?.SnapshotAt(writeEpoch) is { } snapshot)
        {
            return ScoreSnapshot(snapshot, prepared);
        }

        VectorFilterKey? captureFilter = null;
        if (cache is not null
            && request.Where is { Op: FilterOperator.Eq, Field: not null, Args: null, Fields: null, Children: null, RelationName: null, RelationFilter: null }
            && where.Sql.Length <= 1024 && where.Parameters.Count == 1
            && where.Parameters[0].Value is (long or int or double or string { Length: <= 256 }) and var value)
        {
            var filter = new VectorFilterKey(where.Sql, value);
            if (cache.FilteredSnapshotAt(filter, writeEpoch, out var capture) is { } filtered)
            {
                return ScoreSnapshot(filtered, prepared);
            }

            if (capture) { captureFilter = filter; }
        }

        if (ownsTransaction && !TryBeginDeferredRaw(db, state, out var beginFailure))
        {
            return beginFailure;
        }

        try
        {
            var scan = new VectorScan(db, state, compiled, fieldSpec, request, prepared, where, cache, writeEpoch, captureFilter);
            return SyncVectorCache(scan, cancellationToken) switch
            {
                StorageFailure failure => failure,
                long sequence => ScanVectors(scan, sequence, cancellationToken),
            };
        }
        finally
        {
            if (ownsTransaction) { SqliteRaw.RollbackQuietlyRaw(db, state); }
        }
    }

    private sealed record VectorScan(
        sqlite3 Db, RawHandleState? State, CompiledCollection Compiled, VectorFieldSpec Field, VectorSearchRequest Request,
        PreparedVectorQuery Prepared, CompiledWhere Where, VectorFieldCache? Cache, long WriteEpoch, VectorFilterKey? CaptureFilter);

    private readonly record struct VectorLogPosition(long Sequence, long CompactedThrough);

    private readonly union VectorLogPositionOutcome(VectorLogPosition, StorageFailure);

    private static VectorSyncOutcome SyncVectorCache(VectorScan scan, CancellationToken cancellationToken)
    {
        if (scan.Cache is not { } cache)
        {
            return 0L;
        }

        return ReadVectorLogPosition(scan, cancellationToken) switch
        {
            StorageFailure failure => failure,
            VectorLogPosition position => DropChangedVectors(scan, cache, position, cancellationToken),
        };
    }

    private static VectorLogPositionOutcome ReadVectorLogPosition(VectorScan scan, CancellationToken cancellationToken)
    {
        var opened = RawStatement.Open(scan.Db, scan.State, VectorSequenceSql);
        if (opened is StorageFailure failure) { return failure; }
        using var statement = opened switch { RawStatement value => value, StorageFailure => null };
        var rc = statement!.Step();
        return rc == raw.SQLITE_ROW
            ? new VectorLogPosition(statement.Int64(0), statement.Int64(1))
            : statement.Error(rc, cancellationToken);
    }

    private static VectorSyncOutcome DropChangedVectors(VectorScan scan, VectorFieldCache cache, VectorLogPosition position, CancellationToken cancellationToken)
    {
        var sequence = position.Sequence;
        var known = cache.Sequence;
        if (sequence <= known)
        {
            return sequence;
        }

        if (cache.IsEmpty || position.CompactedThrough > known)
        {
            cache.Restart(sequence);
            return sequence;
        }

        var opened = RawStatement.Open(scan.Db, scan.State, ChangedVectorRowsSql);
        if (opened is StorageFailure failure) { return failure; }
        using var changes = opened switch { RawStatement value => value, StorageFailure => null };
        changes!.Bind(1, scan.Compiled.Schema.Name);
        changes.Bind(2, known);
        var changedIds = new List<string>();
        int rc;
        while ((rc = changes.Step()) == raw.SQLITE_ROW)
        {
            if (changes.IsNull(0) || changedIds.Count == MaxChangedVectorRows)
            {
                cache.Restart(sequence);
                return sequence;
            }

            changedIds.Add(Encoding.UTF8.GetString(changes.Bytes(0)));
        }

        if (rc != raw.SQLITE_DONE)
        {
            return changes.Error(rc, cancellationToken);
        }

        cache.Advance(sequence, changedIds);
        return sequence;
    }

    private static VectorSearchOutcome ScanVectors(VectorScan scan, long sequence, CancellationToken cancellationToken)
    {
        var readsContent = scan.Cache is null || scan.Cache.IsEmpty;
        var filter = scan.Request.Where is null ? string.Empty : $" WHERE ({scan.Where.Sql})";
        var content = readsContent ? $", {scan.Field.ColumnSql}" : string.Empty;
        var opened = RawStatement.Open(scan.Db, scan.State, $"SELECT t0.id, t0._updated_at{content} FROM {scan.Compiled.QuotedTable} t0{filter};");
        if (opened is StorageFailure failure) { return failure; }
        using var rows = opened switch { RawStatement value => value, StorageFailure => null };
        rows!.Bind(scan.Where.Parameters);
        if (readsContent)
        {
            return ScoreVectorRows(scan, rows, null, sequence, cancellationToken);
        }

        var loaderOpened = RawStatement.Open(scan.Db, scan.State, $"SELECT {scan.Field.ColumnSql} FROM {scan.Compiled.QuotedTable} t0 WHERE t0.id = ?1;");
        if (loaderOpened is StorageFailure loaderFailure) { return loaderFailure; }
        using var loader = loaderOpened switch { RawStatement value => value, StorageFailure => null };
        return ScoreVectorRows(scan, rows, loader, sequence, cancellationToken);
    }

    private static VectorSearchOutcome ScoreVectorRows(
        VectorScan scan, RawStatement rows, RawStatement? loader, long sequence, CancellationToken cancellationToken)
    {
        var cache = scan.Cache;
        var scratch = ArrayPool<double>.Shared.Rent(VectorSearchLimits.MaxDimensions);
        try
        {
            var top = new List<VectorCandidate>(scan.Prepared.Limit + 1);
            var complete = cache is not null && (scan.Request.Where is null || scan.CaptureFilter.HasValue) ? new List<VectorRow>() : null;
            var scanNumber = cache?.NextScan() ?? 0;
            var kept = 0;
            var candidates = 0L;
            var bytes = 0L;
            int rc;
            while ((rc = rows.Step()) == raw.SQLITE_ROW)
            {
                var stamped = RowStamp.TryRead(rows.Bytes(1), out var stamp);
                if (cache is null || !stamped || !cache.TryGet(rows.Bytes(0), stamp, sequence, out var row))
                {
                    var id = Encoding.UTF8.GetString(rows.Bytes(0));
                    var parsed = loader is null
                        ? ParseVectorRow(scan, id, stamp, sequence, rows, 2, scratch, cancellationToken)
                        : LoadVectorRow(scan, loader, id, stamp, sequence, scratch, cancellationToken);
                    if (parsed is StorageFailure failure) { return failure; }
                    row = parsed switch { VectorRow value => value, StorageFailure => null };
                    if (stamped && cache?.TryStore(row!) is true) { kept++; }
                    else if (row!.IsArray) { complete = null; }
                }
                else { kept++; }

                row!.MarkSeen(scanNumber);
                if (!row.IsArray) { continue; }
                candidates++;
                bytes += row.EncodedBytes;
                if (candidates > VectorSearchLimits.MaxCandidates) { return CandidateBudgetExceeded(scan.Request.Field); }
                if (bytes > VectorSearchLimits.MaxScannedBytes) { return ByteBudgetExceeded(scan.Request.Field); }
                if (scan.CaptureFilter.HasValue && candidates > VectorFieldCache.MaxFilteredRows) { complete = null; }
                complete?.Add(row);
                OfferRow(top, row, scan.Prepared);
            }

            if (rc != raw.SQLITE_DONE) { return rows.Error(rc, cancellationToken); }
            if (complete is { Count: > 0 } && scan.CaptureFilter is { } filter && !cancellationToken.IsCancellationRequested)
            {
                cache!.PublishFiltered(filter, sequence, new VectorSnapshot(scan.WriteEpoch, [.. complete]));
            }
            else if (complete is not null && scan.Request.Where is null)
            {
                cache!.DropUnseen(scanNumber, kept);
                cache.Publish(new VectorSnapshot(scan.WriteEpoch, [.. complete]));
            }

            return BuildVectorSearchResult(top, candidates);
        }
        finally { ArrayPool<double>.Shared.Return(scratch); }
    }

    private static VectorRowOutcome LoadVectorRow(
        VectorScan scan, RawStatement loader, string id, RowStamp stamp, long sequence, double[] scratch, CancellationToken cancellationToken)
    {
        loader.Bind(1, id);
        var rc = loader.Step();
        var loaded = rc == raw.SQLITE_ROW
            ? ParseVectorRow(scan, id, stamp, sequence, loader, 0, scratch, cancellationToken)
            : loader.Error(rc, cancellationToken);
        loader.Reset();
        return loaded;
    }

    private static VectorRowOutcome ParseVectorRow(
        VectorScan scan, string id, RowStamp stamp, long sequence, RawStatement source, int column, double[] scratch, CancellationToken cancellationToken)
    {
        if (source.IsNull(column)) { return VectorRow.WithoutArray(id, stamp, sequence); }
        var content = source.Bytes(column);
        if (scan.Field.Path is not { } path)
        {
            if (PayloadCodec.IsBinaryVector(content))
            {
                var ok = PayloadCodec.TryDecodeVectorDoubles(content, out var vec)
                    && vec.Length <= VectorSearchLimits.MaxDimensions
                    && VectorJson.TryNormalizeInPlace(vec);
                return new VectorRow(id, stamp, sequence, isArray: true, content.Length, ok ? vec : null);
            }

            if (PayloadCodec.IsEncodedBlob(content))
            {
                if (TryDecodeVectorBlob(scan.Db, content, out var decoded))
                {
                    content = decoded;
                }
            }

            return VectorJson.StartsArray(content)
                ? BuildVectorRow(id, stamp, sequence, content, content.Length, scratch)
                : VectorRow.WithoutArray(id, stamp, sequence);
        }

        if (PayloadCodec.IsEncodedBlob(content) && TryDecodeVectorBlob(scan.Db, content, out var decodedObj))
        {
            content = decodedObj;
        }

        if (!VectorJson.TryLocate(content, path, out var isArray, out var array))
        {
            return ExtractVectorRow(scan, id, stamp, sequence, scratch, cancellationToken);
        }

        return isArray
            ? BuildVectorRow(id, stamp, sequence, array, VectorJson.MinifiedLength(array), scratch)
            : VectorRow.WithoutArray(id, stamp, sequence);
    }

    private static bool TryDecodeVectorBlob(sqlite3 db, ReadOnlySpan<byte> blob, out byte[] decoded)
    {
        if (PayloadCodec.TryDecodeToUtf8(blob, out decoded))
        {
            return true;
        }

        if (PayloadCodec.IsDictZstd(blob))
        {
            PayloadCodec.LoadDictionariesRaw(db);
            return PayloadCodec.TryDecodeToUtf8(blob, out decoded);
        }

        decoded = [];
        return false;
    }

    private static VectorRowOutcome ExtractVectorRow(
        VectorScan scan, string id, RowStamp stamp, long sequence, double[] scratch, CancellationToken cancellationToken)
    {
        var opened = RawStatement.Open(
            scan.Db, scan.State, $"SELECT {scan.Field.SelectSql} FROM {scan.Compiled.QuotedTable} t0 WHERE t0.id = ?1 AND {scan.Field.WhereSql};");
        if (opened is StorageFailure failure) { return failure; }
        using var statement = opened switch { RawStatement value => value, StorageFailure => null };
        statement!.Bind(1, id);
        var rc = statement.Step();
        if (rc == raw.SQLITE_DONE) { return VectorRow.WithoutArray(id, stamp, sequence); }
        return rc == raw.SQLITE_ROW
            ? BuildVectorRow(id, stamp, sequence, statement.Bytes(0), statement.Bytes(0).Length, scratch)
            : statement.Error(rc, cancellationToken);
    }

    private static VectorRow BuildVectorRow(string id, RowStamp stamp, long sequence, ReadOnlySpan<byte> array, int encodedBytes, double[] scratch) =>
        new(id, stamp, sequence, isArray: true, encodedBytes,
            VectorJson.TryParseUnit(array, scratch.AsSpan(0, VectorSearchLimits.MaxDimensions), out var unit) ? unit : null);

    private static VectorFieldOutcome VectorFieldSql(CollectionDefinition schema, string fieldPath)
    {
        var dotIndex = fieldPath.IndexOf('.', StringComparison.Ordinal);
        var root = dotIndex >= 0 ? fieldPath[..dotIndex] : fieldPath;
        var rest = dotIndex >= 0 ? fieldPath[(dotIndex + 1)..] : null;
        if (schema.Mode == CollectionMode.Schemaless) { return JsonArraySpec("t0._data", fieldPath); }

        for (var i = 0; i < schema.Fields.Count; i++)
        {
            var field = schema.Fields[i];
            if (!string.Equals(field.Name, root, StringComparison.Ordinal)) { continue; }
            if (field.Type != FieldType.Json) { return new EngineValidationFailure($"Field '{root}' must be a Json field to hold a vector."); }
            var column = $"t0.{Identifiers.Quote(Identifiers.FieldColumn(field.Name))}";
            return rest is null
                ? new VectorFieldSpec(column, null, column, $"{column} IS NOT NULL AND (typeof({column}) = 'blob' OR json_type(ts_json({column})) = 'array')")
                : JsonArraySpec(column, rest);
        }

        return schema.Mode == CollectionMode.Schema
            ? new EngineValidationFailure($"Unknown field '{root}' on strict Schema collection '{schema.Name}'.")
            : JsonArraySpec("t0._extra", fieldPath);
    }

    private static VectorFieldSpec JsonArraySpec(string column, string path)
    {
        var decoded = $"ts_json({column})";
        return new(
            column,
            Array.ConvertAll(path.Split('.'), Encoding.UTF8.GetBytes),
            $"CASE WHEN json_valid({decoded}) THEN {decoded} -> '$.{path}' END",
            $"{column} IS NOT NULL AND json_valid({decoded}) AND json_type({decoded}, '$.{path}') = 'array'");
    }

    private static VectorSearchBudgetExceeded CandidateBudgetExceeded(string field) =>
        new($"More than {VectorSearchLimits.MaxCandidates} documents have an array in '{field}' and match the filter. Narrow the filter with where.");

    private static VectorSearchBudgetExceeded ByteBudgetExceeded(string field) =>
        new($"Vectors in '{field}' that match the filter exceed {VectorSearchLimits.MaxScannedBytes / (1024 * 1024)} MiB. Narrow the filter with where.");

    private static VectorSearchResult BuildVectorSearchResult(List<VectorCandidate> top, long rows)
    {
        var items = new VectorSearchHit[top.Count];
        for (var i = 0; i < items.Length; i++) { items[i] = new VectorSearchHit(top[i].Id, top[i].Score); }
        return new VectorSearchResult(new VectorSearchResponse(items), rows);
    }

    private static void OfferId(List<VectorCandidate> top, int limit, string id, double score)
    {
        if (top.Count == limit && score < top[^1].Score) { return; }
        var candidate = new VectorCandidate(id, score);
        var index = top.Count;
        while (index > 0 && Ranks(candidate, top[index - 1])) { index--; }
        if (index >= limit) { return; }
        top.Insert(index, candidate);
        if (top.Count > limit) { top.RemoveAt(top.Count - 1); }
    }

    private static bool Ranks(VectorCandidate candidate, VectorCandidate other) =>
        candidate.Score > other.Score || (candidate.Score == other.Score && string.CompareOrdinal(candidate.Id, other.Id) < 0);
}
