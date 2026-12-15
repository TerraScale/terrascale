using System.Text;
using System.Text.Json;
using SQLitePCL;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private readonly record struct PreparedVectorQuery(double[] Vector, double Magnitude, int Limit);

    private readonly record struct VectorCandidate(string Id, double Score);

    public ValueTask<VectorSearchOutcome> VectorSearchAsync(
        string databaseKey, string collectionName, VectorSearchRequest request, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(collectionName)) { return ValueTask.FromResult<VectorSearchOutcome>(new EngineValidationFailure("Collection name is required.")); }
        if (PrepareVectorQuery(request) is not PreparedVectorQuery prepared)
        {
            return ValueTask.FromResult<VectorSearchOutcome>(new EngineValidationFailure(ValidateVectorRequest(request) ?? "Vector search request is invalid."));
        }

        if (!cancellationToken.IsCancellationRequested && TryRentHotConnection(databaseKey, out var hot))
        {
            return VectorSearchWithHotAsync(hot, databaseKey, collectionName, request, prepared, cancellationToken);
        }

        return VectorSearchSlowAsync(databaseKey, collectionName, request, prepared, cancellationToken);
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
        var vector = new double[request.Vector.Count];
        var sum = 0d;
        for (var i = 0; i < vector.Length; i++)
        {
            vector[i] = request.Vector[i];
            sum += vector[i] * vector[i];
        }

        return new PreparedVectorQuery(vector, Math.Sqrt(sum), request.Limit);
    }

    private async ValueTask<VectorSearchOutcome> VectorSearchWithHotAsync(
        HotConnLease hot, string databaseKey, string collectionName, VectorSearchRequest request, PreparedVectorQuery prepared, CancellationToken cancellationToken)
    {
        using (hot)
        {
            return await WithinDeadlineAsync<VectorSearchOutcome>(
                hot.Connection, SqliteAdapter.ReadCommandTimeout,
                token => LoadAndVectorSearchAsync(databaseKey, new ReadScope(hot.Connection, null, token), collectionName, request, prepared, token),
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
                connScope, scope => LoadAndVectorSearchAsync(databaseKey, scope, collectionName, request, prepared, scope.Token), static failure => failure, cancellationToken).ConfigureAwait(false),
            DatabaseAbsent => new VectorSearchResult(new VectorSearchResponse([]), 0),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private async ValueTask<VectorSearchOutcome> LoadAndVectorSearchAsync(
        string databaseKey, ReadScope scope, string collectionName, VectorSearchRequest request, PreparedVectorQuery prepared, CancellationToken cancellationToken)
    {
        var loaded = await LoadCatalogAsync(databaseKey, scope.Conn, scope.Tx, cancellationToken).ConfigureAwait(false);
        return loaded switch
        {
            StorageFailure f => f,
            CompiledSchemaCatalog catalog => ExecuteVectorSearch(scope, collectionName, request, prepared, catalog.Schemas, cancellationToken),
        };
    }

    private static VectorSearchOutcome ExecuteVectorSearch(
        ReadScope scope, string collectionName, VectorSearchRequest request, PreparedVectorQuery prepared,
        Dictionary<string, CollectionDefinition> schemas, CancellationToken cancellationToken)
    {
        if (!schemas.TryGetValue(collectionName, out var schema)) { return new CollectionNotFound(collectionName); }
        return VectorFieldSql(schema, request.Field) switch
        {
            EngineValidationFailure failure => failure,
            FieldExpression expression => QueryCompiler.CompileWhere(schema, request.Where, schemas, "t0") switch
            {
                QueryCompileError error => new EngineValidationFailure(error.Message),
                CompiledWhere where => ScanVectors(scope, schema, expression.Sql, where, request.Field, prepared, cancellationToken),
            },
        };
    }

    private static VectorSearchOutcome ScanVectors(
        ReadScope scope, CollectionDefinition schema, string vectorSql, CompiledWhere where, string field, PreparedVectorQuery prepared, CancellationToken cancellationToken)
    {
        var table = Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
        var sql = $"SELECT t0.id, {vectorSql} FROM {table} t0 WHERE ({where.Sql}) AND {vectorSql} IS NOT NULL LIMIT {VectorSearchLimits.MaxCandidates + 1};";
        var db = SqliteRaw.GetHandle(scope.Conn);
        return ScanVectors(db, SqliteAdapter.GetPooledHandleState(db), sql, where, field, prepared, cancellationToken);
    }

    private readonly union VectorFieldOutcome(FieldExpression, EngineValidationFailure);

    private static VectorFieldOutcome VectorFieldSql(CollectionDefinition schema, string fieldPath)
    {
        var dotIndex = fieldPath.IndexOf('.', StringComparison.Ordinal);
        var root = dotIndex >= 0 ? fieldPath[..dotIndex] : fieldPath;
        var rest = dotIndex >= 0 ? fieldPath[(dotIndex + 1)..] : null;
        if (schema.Mode == CollectionMode.Schemaless) { return new FieldExpression(JsonArrayAt("t0._data", fieldPath)); }

        for (var i = 0; i < schema.Fields.Count; i++)
        {
            var field = schema.Fields[i];
            if (!string.Equals(field.Name, root, StringComparison.Ordinal)) { continue; }
            if (field.Type != FieldType.Json) { return new EngineValidationFailure($"Field '{root}' must be a Json field to hold a vector."); }
            var column = $"t0.{Identifiers.Quote(Identifiers.FieldColumn(field.Name))}";
            return new FieldExpression(rest is null
                ? $"(CASE WHEN json_valid({column}) THEN CASE WHEN json_type({column}) = 'array' THEN {column} END END)"
                : JsonArrayAt(column, rest));
        }

        return schema.Mode == CollectionMode.Schema
            ? new EngineValidationFailure($"Unknown field '{root}' on strict Schema collection '{schema.Name}'.")
            : new FieldExpression(JsonArrayAt("t0._extra", fieldPath));
    }

    private static string JsonArrayAt(string column, string path) =>
        $"(CASE WHEN json_valid({column}) THEN CASE WHEN json_type({column}, '$.{path}') = 'array' THEN json_extract({column}, '$.{path}') END END)";

    private static VectorSearchOutcome ScanVectors(
        sqlite3 db, RawHandleState? state, string sql, CompiledWhere where, string field, PreparedVectorQuery prepared, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (SqliteRaw.RentStatement(db, state, sql, out var lease, skipClearBindings: where.Parameters.Count == 0) is { } prepErr)
        {
            return prepErr is SqliteBusy busy ? StorageFailure.Busy(busy.Detail) : new StorageFailure(SqliteRaw.ExtractErrorDetail(prepErr));
        }

        var healthy = false;
        try
        {
            var stmt = lease.Stmt!;
            SqliteRaw.BindNamedParameters(stmt, where.Parameters);
            var top = new List<VectorCandidate>(prepared.Limit + 1);
            var rows = 0L;
            var bytes = 0L;
            int rc;
            while ((rc = raw.sqlite3_step(stmt)) == raw.SQLITE_ROW)
            {
                rows++;
                if (rows > VectorSearchLimits.MaxCandidates)
                {
                    healthy = true;
                    return new VectorSearchBudgetExceeded(
                        $"More than {VectorSearchLimits.MaxCandidates} documents have an array in '{field}' and match the filter. Narrow the filter with where.");
                }

                var encoded = raw.sqlite3_column_blob(stmt, 1);
                bytes += encoded.Length;
                if (bytes > VectorSearchLimits.MaxScannedBytes)
                {
                    healthy = true;
                    return new VectorSearchBudgetExceeded(
                        $"Vectors in '{field}' that match the filter exceed {VectorSearchLimits.MaxScannedBytes / (1024 * 1024)} MiB. Narrow the filter with where.");
                }

                if (CosineScore(encoded, prepared) is not { } score) { continue; }
                Offer(top, prepared.Limit, stmt, score);
            }

            if (rc != raw.SQLITE_DONE)
            {
                if (rc == raw.SQLITE_INTERRUPT && cancellationToken.IsCancellationRequested) { cancellationToken.ThrowIfCancellationRequested(); }
                var mapped = SqliteRaw.MapError(db, rc);
                return mapped is SqliteBusy b ? StorageFailure.Busy(b.Detail) : new StorageFailure(SqliteRaw.ExtractErrorDetail(mapped));
            }

            healthy = true;
            var items = new VectorSearchHit[top.Count];
            for (var i = 0; i < items.Length; i++) { items[i] = new VectorSearchHit(top[i].Id, top[i].Score); }
            return new VectorSearchResult(new VectorSearchResponse(items), rows);
        }
        finally { lease.Return(healthy, alreadyReset: false); }
    }

    private static void Offer(List<VectorCandidate> top, int limit, sqlite3_stmt stmt, double score)
    {
        if (top.Count == limit && score < top[^1].Score) { return; }
        var id = Encoding.UTF8.GetString(raw.sqlite3_column_blob(stmt, 0));
        var candidate = new VectorCandidate(id, score);
        var index = top.Count;
        while (index > 0 && Ranks(candidate, top[index - 1])) { index--; }
        if (index >= limit) { return; }
        top.Insert(index, candidate);
        if (top.Count > limit) { top.RemoveAt(top.Count - 1); }
    }

    private static bool Ranks(VectorCandidate candidate, VectorCandidate other) =>
        candidate.Score > other.Score || (candidate.Score == other.Score && string.CompareOrdinal(candidate.Id, other.Id) < 0);

    private static double? CosineScore(ReadOnlySpan<byte> encoded, PreparedVectorQuery prepared)
    {
        var query = prepared.Vector;
        var reader = new Utf8JsonReader(encoded);
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray) { return null; }
        var count = 0;
        var dot = 0d;
        var sum = 0d;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray) { break; }
            if (reader.TokenType != JsonTokenType.Number || count >= query.Length) { return null; }
            if (!reader.TryGetDouble(out var value) || !double.IsFinite(value)) { return null; }
            dot += query[count] * value;
            sum += value * value;
            count++;
        }

        if (reader.TokenType != JsonTokenType.EndArray || count != query.Length) { return null; }
        if (!double.IsFinite(dot) || !double.IsFinite(sum) || sum == 0) { return null; }
        var score = dot / (prepared.Magnitude * Math.Sqrt(sum));
        return double.IsFinite(score) ? Math.Clamp(score, -1d, 1d) + 0d : null;
    }
}
