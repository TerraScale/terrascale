using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
    public async ValueTask<GetDocumentOutcome> GetDocumentAsync(
        string databaseKey,
        string collectionName,
        string id,
        IReadOnlyList<IncludeSpec>? include = null,
        CancellationToken cancellationToken = default)
    {
        if (!Identifiers.IsValidDocumentId(id))
        {
            return new EngineValidationFailure("Invalid document id.");
        }

        var openOutcome = await OpenAndBootstrapAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            SqliteConnection conn => await RunGetDocumentAsync(conn, collectionName, id, include, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    public async ValueTask<QueryDocumentsOutcome> QueryAsync(
        string databaseKey,
        string collectionName,
        QueryRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request.Limit is < 1 or > 1000)
        {
            return new EngineValidationFailure("Limit must be between 1 and 1000.");
        }
        if (request.Offset < 0)
        {
            return new EngineValidationFailure("Offset must be non-negative.");
        }

        var openOutcome = await OpenAndBootstrapAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            SqliteConnection conn => await RunQueryAsync(conn, collectionName, request, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    public async ValueTask<AggregateDocumentsOutcome> AggregateAsync(
        string databaseKey,
        string collectionName,
        AggregateRequest request,
        CancellationToken cancellationToken = default)
    {
        var openOutcome = await OpenAndBootstrapAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            SqliteConnection conn => await RunAggregateAsync(conn, collectionName, request, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    public async ValueTask<QueryDocumentsOutcome> SearchAsync(
        string databaseKey,
        string collectionName,
        SearchRequest request,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.Query))
        {
            return new EngineValidationFailure("Search query cannot be empty.");
        }
        if (request.Limit is < 1 or > 200)
        {
            return new EngineValidationFailure("Search limit must be between 1 and 200.");
        }
        if (request.Offset < 0)
        {
            return new EngineValidationFailure("Search offset must be non-negative.");
        }

        var openOutcome = await OpenAndBootstrapAsync(databaseKey, cancellationToken).ConfigureAwait(false);
        return openOutcome switch
        {
            SqliteConnection conn => await RunSearchAsync(conn, collectionName, request, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<GetDocumentOutcome> RunGetDocumentAsync(
        SqliteConnection conn,
        string collectionName,
        string id,
        IReadOnlyList<IncludeSpec>? include,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var loaded = await LoadSchemasAsync(conn, transaction: null, cancellationToken).ConfigureAwait(false);
            return loaded switch
            {
                StorageFailure f => f,
                Dictionary<string, CollectionDefinition> schemas => await ExecuteGetDocumentAsync(conn, collectionName, id, include, schemas, cancellationToken).ConfigureAwait(false),
            };
        }
    }

    private static async ValueTask<GetDocumentOutcome> ExecuteGetDocumentAsync(
        SqliteConnection conn,
        string collectionName,
        string id,
        IReadOnlyList<IncludeSpec>? include,
        Dictionary<string, CollectionDefinition> schemas,
        CancellationToken cancellationToken)
    {
        if (!schemas.TryGetValue(collectionName, out var schema))
        {
            return new CollectionNotFound(collectionName);
        }

        var fetched = await FetchSingleAsync(conn, tx: null, schema, id, cancellationToken).ConfigureAwait(false);
        return fetched switch
        {
            DocumentNotFound nf => nf,
            StorageFailure f => f,
            StoredDocument doc => await HydrateSingleAsync(conn, schema, doc, include, schemas, cancellationToken).ConfigureAwait(false),
        };
    }

    private static async ValueTask<GetDocumentOutcome> HydrateSingleAsync(
        SqliteConnection conn,
        CollectionDefinition schema,
        StoredDocument doc,
        IReadOnlyList<IncludeSpec>? include,
        Dictionary<string, CollectionDefinition> schemas,
        CancellationToken cancellationToken)
    {
        if (include is null || include.Count == 0)
        {
            return doc;
        }
        var expanded = await HydrateIncludesAsync(conn, schema, [doc], include, schemas, depth: 0, cancellationToken).ConfigureAwait(false);
        return expanded switch
        {
            IReadOnlyList<StoredDocument> list => list[0],
            EngineValidationFailure v => v,
            StorageFailure f => f,
        };
    }

    private static async ValueTask<QueryDocumentsOutcome> RunQueryAsync(
        SqliteConnection conn,
        string collectionName,
        QueryRequest request,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var loaded = await LoadSchemasAsync(conn, transaction: null, cancellationToken).ConfigureAwait(false);
            return loaded switch
            {
                StorageFailure f => f,
                Dictionary<string, CollectionDefinition> schemas => await ExecuteQueryAsync(conn, collectionName, request, schemas, cancellationToken).ConfigureAwait(false),
            };
        }
    }

    private static async ValueTask<QueryDocumentsOutcome> ExecuteQueryAsync(
        SqliteConnection conn,
        string collectionName,
        QueryRequest request,
        Dictionary<string, CollectionDefinition> schemas,
        CancellationToken cancellationToken)
    {
        if (!schemas.TryGetValue(collectionName, out var schema))
        {
            return new CollectionNotFound(collectionName);
        }

        var whereOutcome = QueryCompiler.CompileWhere(schema, request.Where, schemas, "t0");
        return whereOutcome switch
        {
            QueryCompileError err => new EngineValidationFailure(err.Message),
            CompiledWhere compiled => await RunCompiledQueryAsync(conn, schema, request, compiled, schemas, cancellationToken).ConfigureAwait(false),
        };
    }

    private static async ValueTask<QueryDocumentsOutcome> RunCompiledQueryAsync(
        SqliteConnection conn,
        CollectionDefinition schema,
        QueryRequest request,
        CompiledWhere compiled,
        Dictionary<string, CollectionDefinition> schemas,
        CancellationToken cancellationToken)
    {
        var orderByOutcome = QueryCompiler.BuildOrderBy(schema, request.Sort, "t0");
        return orderByOutcome switch
        {
            QueryCompileError err => new EngineValidationFailure(err.Message),
            CompiledOrderBy orderBy => await CountAndFetchQueryRowsAsync(conn, schema, request, compiled, orderBy.Sql, schemas, cancellationToken).ConfigureAwait(false),
        };
    }

    private static async ValueTask<QueryDocumentsOutcome> CountAndFetchQueryRowsAsync(
        SqliteConnection conn,
        CollectionDefinition schema,
        QueryRequest request,
        CompiledWhere compiled,
        string orderBy,
        Dictionary<string, CollectionDefinition> schemas,
        CancellationToken cancellationToken)
    {
        var table = Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
        var countOutcome = await SqliteAdapter.ScalarAsync(
            conn,
            transaction: null,
            $"SELECT COUNT(*) FROM {table} t0 WHERE {compiled.Sql};",
            compiled.Parameters,
            cancellationToken).ConfigureAwait(false);

        return countOutcome switch
        {
            SqliteScalarValue sv => await FetchQueryRowsAsync(conn, schema, request, compiled, orderBy, ToInt64(sv.Value), schemas, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
            SqliteUniqueViolation u => new StorageFailure(u.Detail),
            SqliteForeignKeyViolation fk => new StorageFailure(fk.Detail),
            SqliteConstraintViolation c => new StorageFailure(c.Detail),
        };
    }

    private static async ValueTask<QueryDocumentsOutcome> FetchQueryRowsAsync(
        SqliteConnection conn,
        CollectionDefinition schema,
        QueryRequest request,
        CompiledWhere compiled,
        string orderBy,
        long total,
        Dictionary<string, CollectionDefinition> schemas,
        CancellationToken cancellationToken)
    {
        var table = Identifiers.Quote(Identifiers.CollectionTable(schema.Name));

        var queryParams = new List<(string Name, object? Value)>(compiled.Parameters.Count + 2);
        queryParams.AddRange(compiled.Parameters);
        queryParams.Add(("@_limit", request.Limit));
        queryParams.Add(("@_offset", request.Offset));

        var selectCols = DocumentCodec.BuildSelectColumns(schema, "t0");
        var rowsOutcome = await SqliteAdapter.QueryAsync(
            conn,
            transaction: null,
            $"SELECT {selectCols} FROM {table} t0 WHERE {compiled.Sql} ORDER BY {orderBy} LIMIT @_limit OFFSET @_offset;",
            queryParams,
            reader => DocumentCodec.ReadRow(schema, reader),
            cancellationToken).ConfigureAwait(false);

        return rowsOutcome switch
        {
            IReadOnlyList<StoredDocument> rows => await FinalizeQueryRowsAsync(conn, schema, rows, request, total, schemas, cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<QueryDocumentsOutcome> FinalizeQueryRowsAsync(
        SqliteConnection conn,
        CollectionDefinition schema,
        IReadOnlyList<StoredDocument> rows,
        QueryRequest request,
        long total,
        Dictionary<string, CollectionDefinition> schemas,
        CancellationToken cancellationToken)
    {
        if (request.Include is { Count: > 0 } includes && rows.Count > 0)
        {
            var hydrated = await HydrateIncludesAsync(conn, schema, rows, includes, schemas, depth: 0, cancellationToken).ConfigureAwait(false);
            return hydrated switch
            {
                IReadOnlyList<StoredDocument> expanded => new QueryResponse(ProjectSelect(expanded, request.Select, includes), total, request.Limit, request.Offset),
                EngineValidationFailure v => v,
                StorageFailure f => f,
            };
        }

        return new QueryResponse(ProjectSelect(rows, request.Select, request.Include), total, request.Limit, request.Offset);
    }

    private static IReadOnlyList<StoredDocument> ProjectSelect(
        IReadOnlyList<StoredDocument> items,
        IReadOnlyList<string>? select,
        IReadOnlyList<IncludeSpec>? includes)
    {
        if (select is not { Count: > 0 })
        {
            return items;
        }

        var allowed = new List<string>(select.Count + (includes?.Count ?? 0));
        allowed.AddRange(select);
        if (includes is not null)
        {
            for (var i = 0; i < includes.Count; i++)
            {
                allowed.Add(IncludePropertyName(includes[i]));
            }
        }

        var projected = new StoredDocument[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            projected[i] = DocumentCodec.ApplySelect(items[i], allowed);
        }
        return projected;
    }

    private static string IncludePropertyName(IncludeSpec include) =>
        include.As is { Length: > 0 } aliasName ? aliasName : include.Relation;

    private const int IncludeKeyBatchSize = 400;

    private readonly union HydrateOutcome(
        IReadOnlyList<StoredDocument>,
        EngineValidationFailure,
        StorageFailure);

    private readonly record struct IncludePlan(
        ResolvedRelation Relation,
        CollectionDefinition TargetSchema,
        CompiledWhere Where,
        string OrderBy,
        string TargetExpression,
        string PropertyName);

    private readonly union IncludePlanOutcome(IncludePlan, QueryCompileError);

    private readonly union FetchRelatedOutcome(IReadOnlyList<StoredDocument>, StorageFailure);

    private static async ValueTask<HydrateOutcome> HydrateIncludesAsync(
        SqliteConnection conn,
        CollectionDefinition schema,
        IReadOnlyList<StoredDocument> documents,
        IReadOnlyList<IncludeSpec> includes,
        Dictionary<string, CollectionDefinition> schemas,
        int depth,
        CancellationToken cancellationToken)
    {
        if (depth > 4)
        {
            return new EngineValidationFailure("Include nesting depth exceeds limit of 4.");
        }

        var working = new Dictionary<string, JsonElement>[documents.Count];
        for (var i = 0; i < documents.Count; i++)
        {
            working[i] = new Dictionary<string, JsonElement>(documents[i].Data, StringComparer.Ordinal);
        }

        for (var incIdx = 0; incIdx < includes.Count; incIdx++)
        {
            var include = includes[incIdx];
            var planOutcome = PlanInclude(schema, include, schemas);
            var stepOutcome = planOutcome switch
            {
                QueryCompileError err => (HydrateOutcome?)new EngineValidationFailure(err.Message),
                IncludePlan plan => await ApplyIncludeAsync(conn, plan, include, documents, working, schemas, depth, cancellationToken).ConfigureAwait(false),
            };
            if (stepOutcome is { } failed)
            {
                return failed;
            }
        }

        var finalDocs = new StoredDocument[documents.Count];
        for (var i = 0; i < documents.Count; i++)
        {
            finalDocs[i] = documents[i] with { Data = working[i] };
        }
        return finalDocs;
    }

    private static IncludePlanOutcome PlanInclude(
        CollectionDefinition schema,
        IncludeSpec include,
        Dictionary<string, CollectionDefinition> schemas)
    {
        var relOutcome = QueryCompiler.ResolveRelation(schema, include.Relation, schemas);
        return relOutcome switch
        {
            QueryCompileError err => err,
            ResolvedRelation rel => PlanIncludeWhere(schema, rel, include, schemas),
        };
    }

    private static IncludePlanOutcome PlanIncludeWhere(
        CollectionDefinition schema,
        ResolvedRelation rel,
        IncludeSpec include,
        Dictionary<string, CollectionDefinition> schemas)
    {
        var targetSchema = schemas[rel.TargetCollection];
        var whereOutcome = QueryCompiler.CompileWhere(targetSchema, include.Where, schemas, "t0");
        return whereOutcome switch
        {
            QueryCompileError err => err,
            CompiledWhere where => PlanIncludeKeys(schema, rel, targetSchema, include, where),
        };
    }

    private static IncludePlanOutcome PlanIncludeKeys(
        CollectionDefinition schema,
        ResolvedRelation rel,
        CollectionDefinition targetSchema,
        IncludeSpec include,
        CompiledWhere where)
    {
        var orderOutcome = QueryCompiler.BuildOrderBy(targetSchema, include.Sort, "t0");
        var localOutcome = SchemaCompiler.ResolveFieldExpression(schema, rel.LocalField, "t0");
        var targetOutcome = SchemaCompiler.ResolveFieldExpression(targetSchema, rel.TargetField, "t0");
        return orderOutcome switch
        {
            QueryCompileError err => err,
            CompiledOrderBy orderBy => localOutcome switch
            {
                FieldPathError localErr => (IncludePlanOutcome)new QueryCompileError($"Include '{include.Relation}' localField: {localErr.Message}"),
                FieldExpression => targetOutcome switch
                {
                    FieldPathError targetErr => (IncludePlanOutcome)new QueryCompileError($"Include '{include.Relation}' targetField: {targetErr.Message}"),
                    FieldExpression targetExpr => new IncludePlan(rel, targetSchema, where, orderBy.Sql, targetExpr.Sql, IncludePropertyName(include)),
                },
            },
        };
    }

    private static async ValueTask<HydrateOutcome?> ApplyIncludeAsync(
        SqliteConnection conn,
        IncludePlan plan,
        IncludeSpec include,
        IReadOnlyList<StoredDocument> documents,
        Dictionary<string, JsonElement>[] working,
        Dictionary<string, CollectionDefinition> schemas,
        int depth,
        CancellationToken cancellationToken)
    {
        var localValues = new List<string>();
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < documents.Count; i++)
        {
            var key = ExtractKeyString(documents[i], plan.Relation.LocalField);
            if (key is not null && seenKeys.Add(key))
            {
                localValues.Add(key);
            }
        }

        if (localValues.Count == 0)
        {
            for (var i = 0; i < working.Length; i++)
            {
                working[i][plan.PropertyName] = plan.Relation.Many ? EmptyArrayElement() : EngineJson.ToElement(null);
            }
            return null;
        }

        var fetched = await FetchRelatedAsync(conn, plan, localValues, cancellationToken).ConfigureAwait(false);
        return fetched switch
        {
            StorageFailure f => (HydrateOutcome?)f,
            IReadOnlyList<StoredDocument> rows => await HydrateAndMapRelatedAsync(
                conn, plan.TargetSchema, plan.Relation, include, plan.PropertyName, documents, working, rows, schemas, depth, cancellationToken).ConfigureAwait(false),
        };
    }

    private static async ValueTask<FetchRelatedOutcome> FetchRelatedAsync(
        SqliteConnection conn,
        IncludePlan plan,
        List<string> keys,
        CancellationToken cancellationToken)
    {
        var targetTable = Identifiers.Quote(Identifiers.CollectionTable(plan.TargetSchema.Name));
        var selectCols = DocumentCodec.BuildSelectColumns(plan.TargetSchema, "t0");
        var collected = new List<StoredDocument>();

        for (var offset = 0; offset < keys.Count; offset += IncludeKeyBatchSize)
        {
            var count = Math.Min(IncludeKeyBatchSize, keys.Count - offset);
            var parameters = new List<(string Name, object? Value)>(plan.Where.Parameters.Count + count);
            parameters.AddRange(plan.Where.Parameters);
            var placeholders = new string[count];
            for (var i = 0; i < count; i++)
            {
                var pName = $"@_k{i}";
                placeholders[i] = pName;
                parameters.Add((pName, keys[offset + i]));
            }

            var sql = $"SELECT {selectCols} FROM {targetTable} t0 WHERE {plan.TargetExpression} IN ({string.Join(", ", placeholders)}) AND ({plan.Where.Sql}) ORDER BY {plan.OrderBy};";
            var batch = await SqliteAdapter.QueryAsync(
                conn,
                transaction: null,
                sql,
                parameters,
                reader => DocumentCodec.ReadRow(plan.TargetSchema, reader),
                cancellationToken).ConfigureAwait(false);

            var failure = batch switch
            {
                IReadOnlyList<StoredDocument> rows => AppendRelatedRows(collected, rows),
                SqliteBusy b => new StorageFailure(b.Detail),
                SqliteStorageFailure f => new StorageFailure(f.Detail),
            };
            if (failure is { } failed)
            {
                return failed;
            }
        }

        return (IReadOnlyList<StoredDocument>)collected;
    }

    private static StorageFailure? AppendRelatedRows(List<StoredDocument> target, IReadOnlyList<StoredDocument> rows)
    {
        target.AddRange(rows);
        return null;
    }

    private static async ValueTask<HydrateOutcome?> HydrateAndMapRelatedAsync(
        SqliteConnection conn,
        CollectionDefinition targetSchema,
        ResolvedRelation rel,
        IncludeSpec include,
        string propertyName,
        IReadOnlyList<StoredDocument> documents,
        Dictionary<string, JsonElement>[] working,
        IReadOnlyList<StoredDocument> rows,
        Dictionary<string, CollectionDefinition> schemas,
        int depth,
        CancellationToken cancellationToken)
    {
        var relatedDocs = rows;
        if (include.Include is { Count: > 0 } nested && relatedDocs.Count > 0)
        {
            var nestedOutcome = await HydrateIncludesAsync(conn, targetSchema, relatedDocs, nested, schemas, depth + 1, cancellationToken).ConfigureAwait(false);
            var nestedFail = nestedOutcome switch
            {
                IReadOnlyList<StoredDocument> expanded => AssignRelated(out relatedDocs, expanded),
                EngineValidationFailure v => (HydrateOutcome?)v,
                StorageFailure f => (HydrateOutcome?)f,
            };
            if (nestedFail is { } err)
            {
                return err;
            }
        }

        var grouped = new Dictionary<string, List<StoredDocument>>(StringComparer.Ordinal);
        for (var i = 0; i < relatedDocs.Count; i++)
        {
            var rDoc = relatedDocs[i];
            var rKey = ExtractKeyString(rDoc, rel.TargetField);
            if (rKey is null)
            {
                continue;
            }
            if (!grouped.TryGetValue(rKey, out var bucket))
            {
                bucket = [];
                grouped[rKey] = bucket;
            }
            bucket.Add(rDoc);
        }

        for (var i = 0; i < documents.Count; i++)
        {
            var key = ExtractKeyString(documents[i], rel.LocalField);
            if (key is null || !grouped.TryGetValue(key, out var matches) || matches.Count == 0)
            {
                working[i][propertyName] = rel.Many ? EmptyArrayElement() : EngineJson.ToElement(null);
                continue;
            }

            if (rel.Many)
            {
                var limited = include.Limit is int limit and > 0 && matches.Count > limit
                    ? matches.GetRange(0, limit)
                    : matches;
                working[i][propertyName] = SerializeDocListElement(limited);
            }
            else
            {
                working[i][propertyName] = SerializeDocElement(matches[0]);
            }
        }

        return null;
    }

    private static HydrateOutcome? AssignRelated(out IReadOnlyList<StoredDocument> target, IReadOnlyList<StoredDocument> value)
    {
        target = value;
        return null;
    }

    private static async ValueTask<AggregateDocumentsOutcome> RunAggregateAsync(
        SqliteConnection conn,
        string collectionName,
        AggregateRequest request,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var loaded = await LoadSchemasAsync(conn, transaction: null, cancellationToken).ConfigureAwait(false);
            return loaded switch
            {
                StorageFailure f => f,
                Dictionary<string, CollectionDefinition> schemas => await ExecuteAggregateAsync(conn, collectionName, request, schemas, cancellationToken).ConfigureAwait(false),
            };
        }
    }

    private static async ValueTask<AggregateDocumentsOutcome> ExecuteAggregateAsync(
        SqliteConnection conn,
        string collectionName,
        AggregateRequest request,
        Dictionary<string, CollectionDefinition> schemas,
        CancellationToken cancellationToken)
    {
        if (!schemas.TryGetValue(collectionName, out var schema))
        {
            return new CollectionNotFound(collectionName);
        }

        var metrics = request.Metrics is { Count: > 0 } m
            ? m
            : [new AggregateMetric("count", AggregateFunction.Count)];
        var groupBy = request.GroupBy ?? [];

        var selectParts = new List<string>(groupBy.Count + metrics.Count);
        var groupParts = new List<string>(groupBy.Count);
        var outputNames = new List<string>(groupBy.Count + metrics.Count);
        var seenOutputs = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < groupBy.Count; i++)
        {
            var field = groupBy[i];
            if (!seenOutputs.Add(field))
            {
                return new EngineValidationFailure($"GroupBy field '{field}' is duplicated.");
            }
            var resolved = SchemaCompiler.ResolveFieldExpression(schema, field, "t0");
            var groupError = resolved switch
            {
                FieldExpression expr => AddGroupColumn(selectParts, groupParts, outputNames, field, expr.Sql),
                FieldPathError err => new EngineValidationFailure($"GroupBy {err.Message}"),
            };
            if (groupError is { } failedGroup)
            {
                return failedGroup;
            }
        }

        for (var i = 0; i < metrics.Count; i++)
        {
            var metric = metrics[i];
            if (!Identifiers.IsValidName(metric.As))
            {
                return new EngineValidationFailure($"Metric alias '{metric.As}' is invalid.");
            }
            if (!seenOutputs.Add(metric.As))
            {
                return new EngineValidationFailure($"Metric alias '{metric.As}' collides with another output column.");
            }
            if (metric.Function == AggregateFunction.Count && string.IsNullOrEmpty(metric.Field))
            {
                selectParts.Add("COUNT(*)");
                outputNames.Add(metric.As);
                continue;
            }
            if (metric.Field is not { } fPath)
            {
                return new EngineValidationFailure($"Metric '{metric.As}' requires a field.");
            }
            var function = metric.Function switch
            {
                AggregateFunction.Count => "COUNT",
                AggregateFunction.Sum => "SUM",
                AggregateFunction.Avg => "AVG",
                AggregateFunction.Min => "MIN",
                AggregateFunction.Max => "MAX",
                _ => throw new UnreachableException(),
            };
            var resolved = SchemaCompiler.ResolveFieldExpression(schema, fPath, "t0");
            var metricError = resolved switch
            {
                FieldExpression expr => AddMetricColumn(selectParts, outputNames, metric.As, $"{function}({expr.Sql})"),
                FieldPathError err => new EngineValidationFailure($"Metric '{metric.As}': {err.Message}"),
            };
            if (metricError is { } failedMetric)
            {
                return failedMetric;
            }
        }

        var whereOutcome = QueryCompiler.CompileWhere(schema, request.Where, schemas, "t0");
        return whereOutcome switch
        {
            QueryCompileError err => new EngineValidationFailure(err.Message),
            CompiledWhere compiled => await RunAggregateSqlAsync(conn, schema, compiled, selectParts, groupParts, outputNames, cancellationToken).ConfigureAwait(false),
        };
    }

    private static EngineValidationFailure? AddGroupColumn(
        List<string> selectParts,
        List<string> groupParts,
        List<string> outputNames,
        string field,
        string expression)
    {
        selectParts.Add(expression);
        groupParts.Add(expression);
        outputNames.Add(field);
        return null;
    }

    private static EngineValidationFailure? AddMetricColumn(
        List<string> selectParts,
        List<string> outputNames,
        string alias,
        string expression)
    {
        selectParts.Add(expression);
        outputNames.Add(alias);
        return null;
    }

    private static async ValueTask<AggregateDocumentsOutcome> RunAggregateSqlAsync(
        SqliteConnection conn,
        CollectionDefinition schema,
        CompiledWhere compiled,
        List<string> selectParts,
        List<string> groupParts,
        List<string> outputNames,
        CancellationToken cancellationToken)
    {
        var table = Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
        var groupSql = groupParts.Count > 0 ? $" GROUP BY {string.Join(", ", groupParts)}" : string.Empty;
        var sql = $"SELECT {string.Join(", ", selectParts)} FROM {table} t0 WHERE {compiled.Sql}{groupSql};";

        var rowsOutcome = await SqliteAdapter.QueryAsync(
            conn,
            transaction: null,
            sql,
            compiled.Parameters,
            reader =>
            {
                var row = new Dictionary<string, JsonElement>(outputNames.Count, StringComparer.Ordinal);
                for (var i = 0; i < outputNames.Count; i++)
                {
                    row[outputNames[i]] = reader.IsDBNull(i)
                        ? EngineJson.ToElement(null)
                        : EngineJson.ToElement(reader.GetValue(i));
                }
                return (IReadOnlyDictionary<string, JsonElement>)row;
            },
            cancellationToken).ConfigureAwait(false);

        return rowsOutcome switch
        {
            IReadOnlyList<IReadOnlyDictionary<string, JsonElement>> rows => new AggregateResponse(rows),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static async ValueTask<QueryDocumentsOutcome> RunSearchAsync(
        SqliteConnection conn,
        string collectionName,
        SearchRequest request,
        CancellationToken cancellationToken)
    {
        await using (conn)
        {
            var loaded = await LoadSchemasAsync(conn, transaction: null, cancellationToken).ConfigureAwait(false);
            return loaded switch
            {
                StorageFailure f => f,
                Dictionary<string, CollectionDefinition> schemas => await ExecuteSearchAsync(conn, collectionName, request, schemas, cancellationToken).ConfigureAwait(false),
            };
        }
    }

    private static async ValueTask<QueryDocumentsOutcome> ExecuteSearchAsync(
        SqliteConnection conn,
        string collectionName,
        SearchRequest request,
        Dictionary<string, CollectionDefinition> schemas,
        CancellationToken cancellationToken)
    {
        if (!schemas.TryGetValue(collectionName, out var schema))
        {
            return new CollectionNotFound(collectionName);
        }

        var ftsQuery = BuildSafeFtsQuery(request.Query);
        if (ftsQuery.Length == 0)
        {
            return new QueryResponse([], 0, request.Limit, request.Offset);
        }

        var table = Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
        var fts = Identifiers.Quote(Identifiers.FtsTable(schema.Name));

        var countOutcome = await SqliteAdapter.ScalarAsync(
            conn,
            transaction: null,
            $"SELECT COUNT(*) FROM {fts} f INNER JOIN {table} t0 ON t0.id = f.doc_id WHERE {fts} MATCH @q;",
            [("@q", ftsQuery)],
            cancellationToken).ConfigureAwait(false);

        return countOutcome switch
        {
            SqliteScalarValue sv => await FetchSearchRowsAsync(conn, schema, request, ftsQuery, ToInt64(sv.Value), cancellationToken).ConfigureAwait(false),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
            SqliteUniqueViolation u => new StorageFailure(u.Detail),
            SqliteForeignKeyViolation fk => new StorageFailure(fk.Detail),
            SqliteConstraintViolation c => new StorageFailure(c.Detail),
        };
    }

    private static async ValueTask<QueryDocumentsOutcome> FetchSearchRowsAsync(
        SqliteConnection conn,
        CollectionDefinition schema,
        SearchRequest request,
        string ftsQuery,
        long total,
        CancellationToken cancellationToken)
    {
        var table = Identifiers.Quote(Identifiers.CollectionTable(schema.Name));
        var fts = Identifiers.Quote(Identifiers.FtsTable(schema.Name));
        var selectCols = DocumentCodec.BuildSelectColumns(schema, "t0");

        var sql = $"SELECT {selectCols} FROM {fts} f INNER JOIN {table} t0 ON t0.id = f.doc_id WHERE {fts} MATCH @q ORDER BY bm25({fts}) LIMIT @limit OFFSET @offset;";
        var rowsOutcome = await SqliteAdapter.QueryAsync(
            conn,
            transaction: null,
            sql,
            [("@q", ftsQuery), ("@limit", request.Limit), ("@offset", request.Offset)],
            reader => DocumentCodec.ReadRow(schema, reader),
            cancellationToken).ConfigureAwait(false);

        return rowsOutcome switch
        {
            IReadOnlyList<StoredDocument> rows => new QueryResponse(rows, total, request.Limit, request.Offset),
            SqliteBusy b => new StorageFailure(b.Detail),
            SqliteStorageFailure f => new StorageFailure(f.Detail),
        };
    }

    private static long ToInt64(object? value) => value switch
    {
        null => 0L,
        long l => l,
        _ => Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture),
    };

    private static string BuildSafeFtsQuery(string raw)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        for (var i = 0; i < raw.Length; i++)
        {
            var ch = raw[i];
            if (char.IsLetterOrDigit(ch))
            {
                current.Append(ch);
            }
            else if (current.Length > 0)
            {
                tokens.Add($"\"{current}\"*");
                current.Clear();
            }
        }
        if (current.Length > 0)
        {
            tokens.Add($"\"{current}\"*");
        }
        return string.Join(" AND ", tokens);
    }

    private static string? ExtractKeyString(StoredDocument doc, string fieldPath)
    {
        var systemKey = fieldPath switch
        {
            "id" => doc.Id,
            "createdAt" => QueryCompiler.FormatTimestamp(doc.CreatedAt),
            "updatedAt" => QueryCompiler.FormatTimestamp(doc.UpdatedAt),
            _ => null,
        };
        if (systemKey is not null)
        {
            return systemKey;
        }

        var segments = fieldPath.Split('.');
        if (!doc.Data.TryGetValue(segments[0], out var current))
        {
            return null;
        }
        for (var i = 1; i < segments.Length; i++)
        {
            if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(segments[i], out var next))
            {
                return null;
            }
            current = next;
        }

        return current.ValueKind switch
        {
            JsonValueKind.String => current.GetString(),
            JsonValueKind.Number => current.GetRawText(),
            JsonValueKind.True => "1",
            JsonValueKind.False => "0",
            _ => null,
        };
    }

    private static JsonElement EmptyArrayElement()
    {
        using var doc = JsonDocument.Parse("[]");
        return doc.RootElement.Clone();
    }

    private static JsonElement SerializeDocElement(StoredDocument doc)
    {
        var obj = new Dictionary<string, JsonElement>(doc.Data.Count + 3, StringComparer.Ordinal)
        {
            ["id"] = EngineJson.ToElement(doc.Id),
            ["createdAt"] = EngineJson.ToElement(QueryCompiler.FormatTimestamp(doc.CreatedAt)),
            ["updatedAt"] = EngineJson.ToElement(QueryCompiler.FormatTimestamp(doc.UpdatedAt)),
        };
        foreach (var kvp in doc.Data)
        {
            obj[kvp.Key] = kvp.Value;
        }
        var bytes = JsonSerializer.SerializeToUtf8Bytes(obj, EngineJsonContext.Default.DictionaryStringJsonElement);
        using var parsed = JsonDocument.Parse(bytes);
        return parsed.RootElement.Clone();
    }

    private static JsonElement SerializeDocListElement(List<StoredDocument> docs)
    {
        var list = new List<Dictionary<string, JsonElement>>(docs.Count);
        for (var i = 0; i < docs.Count; i++)
        {
            var doc = docs[i];
            var obj = new Dictionary<string, JsonElement>(doc.Data.Count + 3, StringComparer.Ordinal)
            {
                ["id"] = EngineJson.ToElement(doc.Id),
                ["createdAt"] = EngineJson.ToElement(QueryCompiler.FormatTimestamp(doc.CreatedAt)),
                ["updatedAt"] = EngineJson.ToElement(QueryCompiler.FormatTimestamp(doc.UpdatedAt)),
            };
            foreach (var kvp in doc.Data)
            {
                obj[kvp.Key] = kvp.Value;
            }
            list.Add(obj);
        }
        var bytes = JsonSerializer.SerializeToUtf8Bytes(list, EngineJsonContext.Default.ListDictionaryStringJsonElement);
        using var parsed = JsonDocument.Parse(bytes);
        return parsed.RootElement.Clone();
    }
}
