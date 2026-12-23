using SQLitePCL;
using System.Text.Json;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    private const string ExpressionOverflowMessage =
        "An expression result is outside the 64-bit whole-number range. Use Div for a Real result, or narrow the values.";

    private static bool IsExpressionOverflow(StorageFailure failure) =>
        failure.Detail is "integer overflow";

    public static EngineValidationFailure? AsExpressionOverflow(StorageFailure failure) =>
        failure.Kind is StorageFault && IsExpressionOverflow(failure)
            ? new EngineValidationFailure(ExpressionOverflowMessage, new ExpressionOverflow())
            : null;

    private static QueryDocumentsOutcome ExpressionFailureOr(StorageFailure failure) =>
        IsExpressionOverflow(failure) ? new EngineValidationFailure(ExpressionOverflowMessage, new ExpressionOverflow()) : failure;

    private async ValueTask<QueryDocumentsOutcome> QueryComputedAsync(
        string databaseKey, string collectionName, QueryRequest request, SelectEntries entries, CancellationToken cancellationToken)
    {
        var openOutcome = await OpenHotExistingAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            HotConnectionScope connScope => await RunReadAsync<QueryDocumentsOutcome>(
                connScope, scope => LoadAndQueryComputedAsync(databaseKey, scope, collectionName, request, entries, scope.Token), static failure => failure, cancellationToken).ConfigureAwait(false),
            DatabaseAbsent => new QueryResponse([], request.IncludeTotal ? 0 : -1, request.Limit, request.Offset),
            SqliteBusy b => StorageFailure.Busy(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private async ValueTask<QueryDocumentsOutcome> LoadAndQueryComputedAsync(
        string databaseKey, ReadScope scope, string collectionName, QueryRequest request, SelectEntries entries, CancellationToken cancellationToken)
    {
        var loaded = await LoadCatalogAsync(databaseKey, scope.Conn, scope.Tx, cancellationToken).ConfigureAwait(false);
        if (loaded is not CompiledSchemaCatalog catalog)
        {
            return loaded switch
            {
                StorageFailure f => f,
                CompiledSchemaCatalog => new StorageFailure("Catalog could not be loaded."),
            };
        }
        if (!catalog.TryGetCollection(collectionName, out var compiled))
        {
            return new CollectionNotFound(collectionName);
        }

        var computedOutcome = QueryCompiler.CompileComputed(compiled.Schema, catalog.Schemas, entries.Computed, "t0");
        if (computedOutcome is not CompiledComputed computed)
        {
            return computedOutcome switch
            {
                QueryCompileError err => new EngineValidationFailure(err.Message),
                CompiledComputed => new EngineValidationFailure("Computed select could not be compiled."),
            };
        }

        var star = entries.Contains("*");
        var names = new List<string>(entries.Count);
        foreach (var name in entries)
        {
            if (name != "*")
            {
                names.Add(name);
            }
        }
        var inner = request with { Select = star || names.Count == 0 ? null : names };
        var queried = await ExecuteQueryCatalogAsync(scope, collectionName, inner, catalog, cancellationToken).ConfigureAwait(false);
        if (queried is not QueryResponse response)
        {
            return queried;
        }

        if (!star && names.Count == 0)
        {
            response = response with { Items = KeepIncludesOnly(response.Items, request.Include) };
        }
        if (response.Items.Count == 0)
        {
            return response;
        }

        var merged = ReadComputedValues(scope, compiled.QuotedTable, computed, response.Items);
        return merged switch
        {
            IReadOnlyList<StoredDocument> items => response with { Items = items },
            EngineValidationFailure tooLarge => tooLarge,
            StorageFailure f => ExpressionFailureOr(f),
        };
    }

    private static EngineValidationFailure ComputedBudgetExceeded(long measuredBytes) =>
        new(
            $"Computed select entries hold more than {QueryLimits.MaxIncludedBytes / (1024 * 1024)} MiB of text in this response. Lower the page limit or compute shorter values.",
            new ResponseBudgetExceeded(measuredBytes, AtLeast: true, QueryLimits.MaxIncludedBytes));

    private static StoredDocument[] KeepIncludesOnly(IReadOnlyList<StoredDocument> items, IReadOnlyList<IncludeSpec>? includes)
    {
        var allowed = new HashSet<string>(StringComparer.Ordinal);
        if (includes is not null)
        {
            for (var i = 0; i < includes.Count; i++)
            {
                allowed.Add(IncludePropertyName(includes[i]));
            }
        }
        var kept = new StoredDocument[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            kept[i] = DocumentCodec.ApplySelect(items[i], allowed);
        }
        return kept;
    }

    private readonly union ComputedRowsOutcome(IReadOnlyList<StoredDocument>, EngineValidationFailure, StorageFailure);

    private static ComputedRowsOutcome ReadComputedValues(
        ReadScope scope, string quotedTable, CompiledComputed computed, IReadOnlyList<StoredDocument> items)
    {
        var ids = JsonSerializer.Serialize(items.Select(static d => d.Id), EngineJson.Options);
        var sql = $"SELECT id, {computed.ColumnsSql} FROM {quotedTable} t0 WHERE id IN (SELECT value FROM json_each(@_ids));";
        var parameters = new List<(string Name, object? Value)>(computed.Parameters.Count + 1);
        parameters.AddRange(computed.Parameters);
        parameters.Add(("@_ids", ids));

        var db = SqliteRaw.GetHandle(scope.Conn);
        var state = SqliteAdapter.GetPooledHandleState(db);
        if (SqliteRaw.RentStatement(db, state, sql, out var lease) is { } prepErr)
        {
            return new StorageFailure(SqliteRaw.ExtractErrorDetail(prepErr));
        }

        var values = new Dictionary<string, Dictionary<string, JsonElement>>(items.Count, StringComparer.Ordinal);
        var textBytes = 0L;
        var healthy = false;
        try
        {
            var stmt = lease.Stmt!;
            SqliteRaw.BindNamedParameters(stmt, parameters);
            while (true)
            {
                scope.Token.ThrowIfCancellationRequested();
                var rc = raw.sqlite3_step(stmt);
                if (rc == raw.SQLITE_DONE)
                {
                    break;
                }
                if (rc != raw.SQLITE_ROW)
                {
                    return new StorageFailure(SqliteRaw.ExtractErrorDetail(SqliteRaw.MapError(db, rc)));
                }

                var row = new Dictionary<string, JsonElement>(computed.Names.Count, StringComparer.Ordinal);
                for (var i = 0; i < computed.Names.Count; i++)
                {
                    var column = 1 + (i * 2);
                    if (raw.sqlite3_column_type(stmt, column) == raw.SQLITE_TEXT)
                    {
                        textBytes += raw.sqlite3_column_bytes(stmt, column);
                        if (textBytes > QueryLimits.MaxIncludedBytes)
                        {
                            return ComputedBudgetExceeded(textBytes);
                        }
                    }
                    var jsonType = computed.Kinds[i] == ComputedKind.Untyped ? raw.sqlite3_column_text(stmt, column + 1).utf8_to_string() : null;
                    row[computed.Names[i]] = QueryCompiler.ComputedValue(computed.Kinds[i], ReadColumn(stmt, column), jsonType);
                }
                values[raw.sqlite3_column_text(stmt, 0).utf8_to_string()] = row;
            }
            healthy = true;
        }
        finally
        {
            lease.Return(healthy);
        }

        var result = new StoredDocument[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            var doc = items[i];
            var data = new Dictionary<string, JsonElement>(doc.Data.Count + computed.Names.Count, StringComparer.Ordinal);
            foreach (var pair in doc.Data)
            {
                data[pair.Key] = pair.Value;
            }
            if (values.TryGetValue(doc.Id, out var row))
            {
                foreach (var pair in row)
                {
                    data[pair.Key] = pair.Value;
                }
            }
            result[i] = doc with { Data = data };
        }
        return result;
    }

    private static object? ReadColumn(sqlite3_stmt stmt, int column) => raw.sqlite3_column_type(stmt, column) switch
    {
        raw.SQLITE_INTEGER => raw.sqlite3_column_int64(stmt, column),
        raw.SQLITE_FLOAT => raw.sqlite3_column_double(stmt, column),
        raw.SQLITE_TEXT => raw.sqlite3_column_text(stmt, column).utf8_to_string(),
        _ => null,
    };
}
