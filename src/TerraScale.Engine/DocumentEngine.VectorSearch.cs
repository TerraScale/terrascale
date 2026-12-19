using System.Buffers;
using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using SQLitePCL;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private const int MaxCachedVectorEntries = 64;
    private const int MaxCachedVectorRows = 4096;
    private const int MaxCachedVectorDoubles = 512 * 1024;

    private readonly record struct PreparedVectorQuery(double[] UnitVector, int Limit);

    private readonly record struct VectorCandidate(string Id, double Score);

    private readonly record struct VectorFieldSpec(string SelectSql, string WhereSql);

    private readonly union VectorFieldOutcome(VectorFieldSpec, EngineValidationFailure);

    private readonly record struct VectorCacheKey(string DatabaseKey, string Collection, string Field);

    private sealed class VectorCacheEntry(
        long epoch, int schemaVersion, long restoreEpoch, long totalArrayRows, int dimension,
        bool allSameDimension, bool allValidSameDimension, string[] ids, double[] vectors,
        int[]? dimensions, int[]? offsets, int[]? encodedBytes, Dictionary<string, int>? idToIndex)
    {
        public readonly long Epoch = epoch;
        public readonly int SchemaVersion = schemaVersion;
        public readonly long RestoreEpoch = restoreEpoch;
        public readonly long TotalArrayRows = totalArrayRows;
        public readonly int Dimension = dimension;
        public readonly bool AllSameDimension = allSameDimension;
        public readonly bool AllValidSameDimension = allValidSameDimension;
        public readonly string[] Ids = ids;
        public readonly double[] Vectors = vectors;
        public readonly int[]? Dimensions = dimensions;
        public readonly int[]? Offsets = offsets;
        public readonly int[]? EncodedBytes = encodedBytes;
        public readonly Dictionary<string, int>? IdToIndex = idToIndex;
    }

    private sealed class VectorCacheBuilder
    {
        public readonly List<string> Ids = new(64);
        public readonly List<int> EncodedBytes = new(64);
        public List<int>? Dimensions;
        public List<int>? Offsets;
        public double[] Vectors = new double[1024];
        public int ValueCount;
        public int FirstDimension;
        public bool AllSameDimension = true;
        public bool Disabled;

        public void Add(string id, ReadOnlySpan<double> normalized, int encodedByteLength)
        {
            if (Disabled) { return; }
            var dim = normalized.Length;
            if (Ids.Count >= MaxCachedVectorRows || ValueCount + dim > MaxCachedVectorDoubles)
            {
                Disabled = true;
                return;
            }

            if (Ids.Count == 0)
            {
                FirstDimension = dim;
            }
            else if (AllSameDimension && dim != FirstDimension)
            {
                AllSameDimension = false;
                Dimensions = new List<int>(Ids.Count + 1);
                Offsets = new List<int>(Ids.Count + 1);
                for (var i = 0; i < Ids.Count; i++)
                {
                    Dimensions.Add(FirstDimension);
                    Offsets.Add(i * FirstDimension);
                }
            }

            var needed = ValueCount + dim;
            if (needed > Vectors.Length)
            {
                var nextSize = Vectors.Length;
                while (nextSize < needed) { nextSize *= 2; }
                Array.Resize(ref Vectors, Math.Min(nextSize, MaxCachedVectorDoubles));
            }

            normalized.CopyTo(Vectors.AsSpan(ValueCount, dim));
            if (!AllSameDimension)
            {
                Dimensions!.Add(dim);
                Offsets!.Add(ValueCount);
            }

            ValueCount += dim;
            Ids.Add(id);
            EncodedBytes.Add(encodedByteLength);
        }

        public VectorCacheEntry Build(long epoch, int schemaVersion, long restoreEpoch, long totalArrayRows)
        {
            var count = Ids.Count;
            var ids = count == 0 ? [] : Ids.ToArray();
            var vectors = ValueCount == 0 ? [] : Vectors.AsSpan(0, ValueCount).ToArray();
            var allValidSame = AllSameDimension && count == totalArrayRows;
            int[]? encoded = null;
            Dictionary<string, int>? idToIndex = null;
            if (allValidSame && count > 0)
            {
                encoded = EncodedBytes.ToArray();
                idToIndex = new Dictionary<string, int>(count, StringComparer.Ordinal);
                for (var i = 0; i < count; i++) { idToIndex[ids[i]] = i; }
            }

            return new VectorCacheEntry(
                epoch, schemaVersion, restoreEpoch, totalArrayRows,
                AllSameDimension ? FirstDimension : 0,
                AllSameDimension, allValidSame, ids, vectors,
                AllSameDimension ? null : Dimensions?.ToArray(),
                AllSameDimension ? null : Offsets?.ToArray(),
                encoded, idToIndex);
        }
    }

    private readonly ConcurrentDictionary<VectorCacheKey, VectorCacheEntry> _vectorCache = new();

    public ValueTask<VectorSearchOutcome> VectorSearchAsync(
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
                    if (rawHot.Slot.Catalog is { } fastCatalog && BeginFastDeadline(rawHot.Handle, rawHot.State, SqliteAdapter.ReadCommandTimeout, cancellationToken))
                    {
                        var ended = false;
                        try
                        {
                            var result = ExecuteVectorSearchRaw(databaseKey, rawHot.Slot, rawHot.Handle, rawHot.State, fastCatalog, collectionName, request, prepared, cancellationToken);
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

            var key = new VectorCacheKey(databaseKey, collectionName, field);
            if (_vectorCache.TryGetValue(key, out var entry)
                && entry.Epoch == GetDatabaseWriteEpoch(databaseKey)
                && entry.SchemaVersion == slot.SchemaVersion
                && entry.RestoreEpoch == slot.RestoreEpoch)
            {
                outcome = ScoreCachedVectors(entry, prepared);
                return true;
            }

            outcome = default;
            return false;
        }
        finally { slot.ExitReader(); }
    }

    private static VectorSearchOutcome ScoreCachedVectors(VectorCacheEntry entry, PreparedVectorQuery prepared)
    {
        var query = prepared.UnitVector;
        var queryDim = query.Length;
        var ids = entry.Ids;
        if (ids.Length == 0 || (entry.AllSameDimension && entry.Dimension != queryDim))
        {
            return new VectorSearchResult(new VectorSearchResponse([]), entry.TotalArrayRows);
        }

        var top = new List<VectorCandidate>(prepared.Limit + 1);
        var vectors = entry.Vectors;
        if (entry.AllSameDimension)
        {
            for (var i = 0; i < ids.Length; i++)
            {
                var rawScore = DotSimd(query, vectors.AsSpan(i * queryDim, queryDim));
                if (!double.IsFinite(rawScore)) { continue; }
                OfferId(top, prepared.Limit, ids[i], Math.Clamp(rawScore, -1d, 1d) + 0d);
            }
        }
        else
        {
            var dims = entry.Dimensions!;
            var offsets = entry.Offsets!;
            for (var i = 0; i < ids.Length; i++)
            {
                if (dims[i] != queryDim) { continue; }
                var rawScore = DotSimd(query, vectors.AsSpan(offsets[i], queryDim));
                if (!double.IsFinite(rawScore)) { continue; }
                OfferId(top, prepared.Limit, ids[i], Math.Clamp(rawScore, -1d, 1d) + 0d);
            }
        }

        return BuildVectorSearchResult(top, entry.TotalArrayRows);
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
        var loaded = await LoadCatalogAsync(databaseKey, scope.Conn, scope.Tx, cancellationToken).ConfigureAwait(false);
        return loaded switch
        {
            StorageFailure f => f,
            CompiledSchemaCatalog catalog => ExecuteVectorSearchRaw(
                databaseKey, slot, SqliteRaw.GetHandle(scope.Conn), SqliteAdapter.GetPooledHandleState(SqliteRaw.GetHandle(scope.Conn)),
                catalog, collectionName, request, prepared, cancellationToken),
        };
    }

    private VectorSearchOutcome ExecuteVectorSearchRaw(
        string databaseKey, DbLeaseSlot? slot, sqlite3 db, RawHandleState? state, CompiledSchemaCatalog catalog,
        string collectionName, VectorSearchRequest request, PreparedVectorQuery prepared, CancellationToken cancellationToken)
    {
        if (!catalog.TryGetCollection(collectionName, out var compiled)) { return new CollectionNotFound(collectionName); }
        var schema = compiled.Schema;
        return VectorFieldSql(schema, request.Field) switch
        {
            EngineValidationFailure failure => failure,
            VectorFieldSpec fieldSpec => QueryCompiler.CompileWhere(schema, request.Where, catalog.Schemas, "t0") switch
            {
                QueryCompileError error => new EngineValidationFailure(error.Message),
                CompiledWhere where => ExecuteCompiledVectorSearch(databaseKey, slot, db, state, compiled, fieldSpec, where, request, prepared, cancellationToken),
            },
        };
    }

    private VectorSearchOutcome ExecuteCompiledVectorSearch(
        string databaseKey, DbLeaseSlot? slot, sqlite3 db, RawHandleState? state, CompiledCollection compiled,
        VectorFieldSpec fieldSpec, CompiledWhere where, VectorSearchRequest request, PreparedVectorQuery prepared, CancellationToken cancellationToken)
    {
        var cacheKey = new VectorCacheKey(databaseKey, compiled.Schema.Name, request.Field);
        if (slot is not null
            && _vectorCache.TryGetValue(cacheKey, out var cached)
            && cached.Epoch == GetDatabaseWriteEpoch(databaseKey)
            && cached.SchemaVersion == slot.SchemaVersion
            && cached.RestoreEpoch == slot.RestoreEpoch)
        {
            if (request.Where is null) { return ScoreCachedVectors(cached, prepared); }
            if (cached.AllValidSameDimension && cached.Dimension == prepared.UnitVector.Length && cached.IdToIndex is not null && cached.EncodedBytes is not null)
            {
                return ScanFilteredCachedVectors(db, state, compiled, fieldSpec, where, request.Field, prepared, cached, cancellationToken);
            }
        }

        var canPopulateCache = request.Where is null && slot is not null;
        var epochBefore = canPopulateCache ? GetDatabaseWriteEpoch(databaseKey) : 0L;
        var schemaVerBefore = canPopulateCache ? slot!.SchemaVersion : 0;
        var restoreEpochBefore = canPopulateCache ? slot!.RestoreEpoch : 0L;
        var cacheBuilder = canPopulateCache ? new VectorCacheBuilder() : null;

        var table = compiled.QuotedTable;
        var sql = request.Where is null
            ? $"SELECT t0.id, {fieldSpec.SelectSql} FROM {table} t0 WHERE {fieldSpec.WhereSql} LIMIT {VectorSearchLimits.MaxCandidates + 1};"
            : $"SELECT t0.id, {fieldSpec.SelectSql} FROM {table} t0 WHERE ({where.Sql}) AND {fieldSpec.WhereSql} LIMIT {VectorSearchLimits.MaxCandidates + 1};";

        var outcome = ScanVectors(db, state, sql, where, request.Field, prepared, cacheBuilder, cancellationToken);
        if (canPopulateCache
            && cacheBuilder is { Disabled: false }
            && outcome is VectorSearchResult res
            && GetDatabaseWriteEpoch(databaseKey) == epochBefore
            && slot!.SchemaVersion == schemaVerBefore
            && slot.RestoreEpoch == restoreEpochBefore)
        {
            StoreVectorCacheEntry(cacheKey, cacheBuilder.Build(epochBefore, schemaVerBefore, restoreEpochBefore, res.RowsRead));
        }

        return outcome;
    }

    private void StoreVectorCacheEntry(VectorCacheKey key, VectorCacheEntry entry)
    {
        if (_vectorCache.Count >= MaxCachedVectorEntries && !_vectorCache.ContainsKey(key))
        {
            _vectorCache.Clear();
        }
        _vectorCache[key] = entry;
    }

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
                ? new VectorFieldSpec(column, $"{column} IS NOT NULL AND substr(ltrim({column}, char(32, 9, 10, 13)), 1, 1) = '['")
                : JsonArraySpec(column, rest);
        }

        return schema.Mode == CollectionMode.Schema
            ? new EngineValidationFailure($"Unknown field '{root}' on strict Schema collection '{schema.Name}'.")
            : JsonArraySpec("t0._extra", fieldPath);
    }

    private static VectorFieldSpec JsonArraySpec(string column, string path) =>
        new(
            $"CASE WHEN json_valid({column}) THEN {column} -> '$.{path}' END",
            $"{column} IS NOT NULL AND json_valid({column}) AND json_type({column}, '$.{path}') = 'array'");

    private static VectorSearchOutcome ScanFilteredCachedVectors(
        sqlite3 db, RawHandleState? state, CompiledCollection compiled, VectorFieldSpec fieldSpec, CompiledWhere where,
        string field, PreparedVectorQuery prepared, VectorCacheEntry cached, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var sql = $"SELECT t0.id FROM {compiled.QuotedTable} t0 WHERE ({where.Sql}) AND {fieldSpec.WhereSql} LIMIT {VectorSearchLimits.MaxCandidates + 1};";
        var skipClear = where.Parameters.Count == 0;
        var useFastStep = state is { HasProgressHandler: false };
        if (SqliteRaw.RentStatement(db, state, sql, out var lease, skipClearBindings: skipClear) is { } prepErr)
        {
            return prepErr is SqliteBusy busy ? StorageFailure.Busy(busy.Detail) : new StorageFailure(SqliteRaw.ExtractErrorDetail(prepErr));
        }

        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            var added = false;
            try
            {
                if (pStmt == 0 && NativeSqlite.IsAvailable) { stmt.DangerousAddRef(ref added); pStmt = stmt.DangerousGetHandle(); }
                if (where.Parameters.Count > 0) { SqliteRaw.BindNamedParameters(stmt, pStmt, where.Parameters); }
                var top = new List<VectorCandidate>(prepared.Limit + 1);
                var query = prepared.UnitVector;
                var dim = query.Length;
                var vectors = cached.Vectors;
                var idToIndex = cached.IdToIndex!;
                var encodedBytes = cached.EncodedBytes!;
                var rows = 0L;
                var bytes = 0L;
                int rc;
                while ((rc = pStmt != 0 ? (useFastStep ? NativeSqlite.StepFast(pStmt) : NativeSqlite.Step(pStmt)) : raw.sqlite3_step(stmt)) == raw.SQLITE_ROW)
                {
                    rows++;
                    if (rows > VectorSearchLimits.MaxCandidates)
                    {
                        if (pStmt != 0) { wasReset = NativeSqlite.Reset(pStmt) == raw.SQLITE_OK; }
                        healthy = true;
                        return CandidateBudgetExceeded(field);
                    }

                    var id = Encoding.UTF8.GetString(pStmt != 0 ? NativeSqlite.ColumnBlobSpan(pStmt, 0) : raw.sqlite3_column_blob(stmt, 0));
                    if (!idToIndex.TryGetValue(id, out var idx)) { continue; }
                    bytes += encodedBytes[idx];
                    if (bytes > VectorSearchLimits.MaxScannedBytes)
                    {
                        if (pStmt != 0) { wasReset = NativeSqlite.Reset(pStmt) == raw.SQLITE_OK; }
                        healthy = true;
                        return ByteBudgetExceeded(field);
                    }

                    var rawScore = DotSimd(query, vectors.AsSpan(idx * dim, dim));
                    if (!double.IsFinite(rawScore)) { continue; }
                    OfferId(top, prepared.Limit, id, Math.Clamp(rawScore, -1d, 1d) + 0d);
                }

                if (rc == raw.SQLITE_DONE && pStmt != 0) { wasReset = NativeSqlite.Reset(pStmt) == raw.SQLITE_OK; }
                if (rc != raw.SQLITE_DONE)
                {
                    if (rc == raw.SQLITE_INTERRUPT && cancellationToken.IsCancellationRequested) { cancellationToken.ThrowIfCancellationRequested(); }
                    var mapped = SqliteRaw.MapError(db, rc);
                    return mapped is SqliteBusy b ? StorageFailure.Busy(b.Detail) : new StorageFailure(SqliteRaw.ExtractErrorDetail(mapped));
                }

                healthy = true;
                return BuildVectorSearchResult(top, rows);
            }
            finally { if (added) { stmt.DangerousRelease(); } }
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private static VectorSearchOutcome ScanVectors(
        sqlite3 db, RawHandleState? state, string sql, CompiledWhere where, string field,
        PreparedVectorQuery prepared, VectorCacheBuilder? cacheBuilder, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var skipClear = where.Parameters.Count == 0;
        var useFastStep = state is { HasProgressHandler: false };
        if (state is { IsExclusiveHot: true } && skipClear)
        {
            if (SqliteRaw.BorrowExclusiveStatement(db, state, sql, out var stmt, out var pStmt, skipClearBindings: true) is { } bErr)
            {
                return bErr is SqliteBusy busy ? StorageFailure.Busy(busy.Detail) : new StorageFailure(SqliteRaw.ExtractErrorDetail(bErr));
            }

            var resetDone = false;
            try
            {
                return ScanVectorsLoop(db, stmt, pStmt, where, field, prepared, cacheBuilder, useFastStep, cancellationToken, out resetDone);
            }
            finally { if (!resetDone) { SqliteRaw.EvictExclusiveStatement(state, sql); } }
        }

        if (SqliteRaw.RentStatement(db, state, sql, out var lease, skipClearBindings: skipClear) is { } prepErr)
        {
            return prepErr is SqliteBusy busy ? StorageFailure.Busy(busy.Detail) : new StorageFailure(SqliteRaw.ExtractErrorDetail(prepErr));
        }

        var healthy = false;
        var wasReset = false;
        try
        {
            var stmt = lease.Stmt!;
            var pStmt = lease.StmtPtr;
            var added = false;
            try
            {
                if (pStmt == 0 && NativeSqlite.IsAvailable) { stmt.DangerousAddRef(ref added); pStmt = stmt.DangerousGetHandle(); }
                var outcome = ScanVectorsLoop(db, stmt, pStmt, where, field, prepared, cacheBuilder, useFastStep, cancellationToken, out wasReset);
                healthy = wasReset;
                return outcome;
            }
            finally { if (added) { stmt.DangerousRelease(); } }
        }
        finally { lease.Return(healthy, alreadyReset: wasReset); }
    }

    private static VectorSearchOutcome ScanVectorsLoop(
        sqlite3 db, sqlite3_stmt stmt, nint pStmt, CompiledWhere where, string field,
        PreparedVectorQuery prepared, VectorCacheBuilder? cacheBuilder, bool useFastStep,
        CancellationToken cancellationToken, out bool resetDone)
    {
        resetDone = false;
        if (where.Parameters.Count > 0) { SqliteRaw.BindNamedParameters(stmt, pStmt, where.Parameters); }

        var query = prepared.UnitVector;
        var queryDim = query.Length;
        var expectedDim = cacheBuilder is null ? queryDim : 0;
        var scratchLen = expectedDim == 0 ? VectorSearchLimits.MaxDimensions : queryDim;
        var doubleScratch = ArrayPool<double>.Shared.Rent(scratchLen);
        var doubleSpan = doubleScratch.AsSpan(0, scratchLen);
        try
        {
            var top = new List<VectorCandidate>(prepared.Limit + 1);
            var rows = 0L;
            var bytes = 0L;
            int rc;
            while ((rc = pStmt != 0 ? (useFastStep ? NativeSqlite.StepFast(pStmt) : NativeSqlite.Step(pStmt)) : raw.sqlite3_step(stmt)) == raw.SQLITE_ROW)
            {
                rows++;
                if (rows > VectorSearchLimits.MaxCandidates)
                {
                    resetDone = (pStmt != 0 ? NativeSqlite.Reset(pStmt) : raw.sqlite3_reset(stmt)) == raw.SQLITE_OK;
                    return CandidateBudgetExceeded(field);
                }

                var encoded = pStmt != 0 ? NativeSqlite.ColumnBlobSpan(pStmt, 1) : raw.sqlite3_column_blob(stmt, 1);
                bytes += encoded.Length;
                if (bytes > VectorSearchLimits.MaxScannedBytes)
                {
                    resetDone = (pStmt != 0 ? NativeSqlite.Reset(pStmt) : raw.sqlite3_reset(stmt)) == raw.SQLITE_OK;
                    return ByteBudgetExceeded(field);
                }

                if (!TryParseJsonVector(encoded, expectedDim, doubleSpan, out var count, out var sumSq, out var maxAbs)) { continue; }
                var normSpan = doubleSpan[..count];
                if (!TryNormalizeInPlace(normSpan, sumSq, maxAbs)) { continue; }

                string? rowId = null;
                if (cacheBuilder is { Disabled: false })
                {
                    rowId = Encoding.UTF8.GetString(pStmt != 0 ? NativeSqlite.ColumnBlobSpan(pStmt, 0) : raw.sqlite3_column_blob(stmt, 0));
                    cacheBuilder.Add(rowId, normSpan, encoded.Length);
                }

                if (count != queryDim) { continue; }
                var rawScore = DotSimd(query, normSpan);
                if (!double.IsFinite(rawScore)) { continue; }
                var score = Math.Clamp(rawScore, -1d, 1d) + 0d;
                if (top.Count == prepared.Limit && score < top[^1].Score) { continue; }
                rowId ??= Encoding.UTF8.GetString(pStmt != 0 ? NativeSqlite.ColumnBlobSpan(pStmt, 0) : raw.sqlite3_column_blob(stmt, 0));
                OfferId(top, prepared.Limit, rowId, score);
            }

            if (rc == raw.SQLITE_DONE)
            {
                resetDone = (pStmt != 0 ? NativeSqlite.Reset(pStmt) : raw.sqlite3_reset(stmt)) == raw.SQLITE_OK;
                return BuildVectorSearchResult(top, rows);
            }

            if (rc == raw.SQLITE_INTERRUPT && cancellationToken.IsCancellationRequested) { cancellationToken.ThrowIfCancellationRequested(); }
            var mapped = SqliteRaw.MapError(db, rc);
            return mapped is SqliteBusy b ? StorageFailure.Busy(b.Detail) : new StorageFailure(SqliteRaw.ExtractErrorDetail(mapped));
        }
        finally
        {
            ArrayPool<double>.Shared.Return(doubleScratch);
        }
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsJsonWhitespace(byte b) => b is (byte)' ' or (byte)'\t' or (byte)'\n' or (byte)'\r';

    private static bool TryParseJsonVector(
        ReadOnlySpan<byte> encoded, int expectedDim, Span<double> dest, out int count, out double sumSq, out double maxAbs)
    {
        count = 0;
        sumSq = 0d;
        maxAbs = 0d;
        var pos = 0;
        var len = encoded.Length;
        while (pos < len && IsJsonWhitespace(encoded[pos])) { pos++; }
        if (pos >= len || encoded[pos] != (byte)'[') { return false; }
        pos++;
        while (pos < len && IsJsonWhitespace(encoded[pos])) { pos++; }
        if (pos >= len || encoded[pos] == (byte)']') { return false; }

        while (true)
        {
            if (pos >= len) { return false; }
            var ch = encoded[pos];
            if ((uint)(ch - (byte)'0') > 9u && ch != (byte)'-') { return false; }
            if (!Utf8Parser.TryParse(encoded.Slice(pos), out double value, out var consumed) || consumed == 0 || !double.IsFinite(value))
            {
                return false;
            }
            if ((expectedDim > 0 && count >= expectedDim) || count >= dest.Length) { return false; }
            dest[count++] = value;
            var abs = Math.Abs(value);
            if (abs > maxAbs) { maxAbs = abs; }
            sumSq += value * value;
            pos += consumed;
            while (pos < len && IsJsonWhitespace(encoded[pos])) { pos++; }
            if (pos >= len) { return false; }
            var sep = encoded[pos++];
            if (sep == (byte)',')
            {
                while (pos < len && IsJsonWhitespace(encoded[pos])) { pos++; }
                continue;
            }
            if (sep == (byte)']')
            {
                while (pos < len && IsJsonWhitespace(encoded[pos])) { pos++; }
                return pos == len && (expectedDim == 0 || count == expectedDim) && maxAbs > 0d;
            }
            return false;
        }
    }

    private static bool TryNormalizeInPlace(Span<double> values, double sumSq, double maxAbs)
    {
        if (maxAbs <= 0d || !double.IsFinite(maxAbs)) { return false; }
        if (sumSq > 0d && double.IsFinite(sumSq))
        {
            var invNorm = 1d / Math.Sqrt(sumSq);
            if (double.IsFinite(invNorm))
            {
                for (var i = 0; i < values.Length; i++) { values[i] *= invNorm; }
                return true;
            }
        }

        var scaledSum = 0d;
        for (var i = 0; i < values.Length; i++)
        {
            var s = values[i] / maxAbs;
            scaledSum += s * s;
        }
        if (scaledSum <= 0d || !double.IsFinite(scaledSum)) { return false; }
        var invSqrtScaled = 1d / Math.Sqrt(scaledSum);
        for (var i = 0; i < values.Length; i++) { values[i] = (values[i] / maxAbs) * invSqrtScaled; }
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double DotSimd(ReadOnlySpan<double> a, ReadOnlySpan<double> b)
    {
        var len = a.Length;
        var i = 0;
        var sum = 0d;
        if (Vector.IsHardwareAccelerated && len >= Vector<double>.Count)
        {
            var va = MemoryMarshal.Cast<double, Vector<double>>(a);
            var vb = MemoryMarshal.Cast<double, Vector<double>>(b)[..va.Length];
            var acc0 = Vector<double>.Zero;
            var acc1 = Vector<double>.Zero;
            var v = 0;
            var limit = va.Length - 1;
            for (; v < limit; v += 2)
            {
                acc0 += va[v] * vb[v];
                acc1 += va[v + 1] * vb[v + 1];
            }
            if (v < va.Length)
            {
                acc0 += va[v] * vb[v];
            }
            sum = Vector.Sum(acc0 + acc1);
            i = va.Length * Vector<double>.Count;
        }
        for (; i < len; i++)
        {
            sum += a[i] * b[i];
        }
        return sum;
    }
}
