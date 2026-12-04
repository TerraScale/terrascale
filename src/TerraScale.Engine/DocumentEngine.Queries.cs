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
        var orderBy = QueryCompiler.BuildOrderBy(schema, request.Sort, "t0", out var sortError);
        if (sortError is not null || orderBy is null)
        {
            return new EngineValidationFailure(sortError ?? "Invalid sort specification.");
        }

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
        var items = rows;
        if (request.Select is { Count: > 0 } select)
        {
            var projected = new StoredDocument[items.Count];
            for (var i = 0; i < items.Count; i++)
            {
                projected[i] = DocumentCodec.ApplySelect(items[i], select);
            }
            items = projected;
        }

        if (request.Include is { Count: > 0 } includes && items.Count > 0)
        {
            var hydrated = await HydrateIncludesAsync(conn, schema, items, includes, schemas, depth: 0, cancellationToken).ConfigureAwait(false);
            return hydrated switch
            {
                IReadOnlyList<StoredDocument> expanded => new QueryResponse(expanded, total, request.Limit, request.Offset),
                EngineValidationFailure v => v,
                StorageFailure f => f,
            };
        }

        return new QueryResponse(items, total, request.Limit, request.Offset);
    }

    private readonly union HydrateOutcome(
        IReadOnlyList<StoredDocument>,
        EngineValidationFailure,
        StorageFailure);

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
            var relOutcome = QueryCompiler.ResolveRelation(schema, include.Relation, schemas);
            if (relOutcome is QueryCompileError relErr)
            {
                return new EngineValidationFailure(relErr.Message);
            }

            var rel = relOutcome switch
            {
                ResolvedRelation resolved => resolved,
                QueryCompileError err => throw new UnreachableException(err.Message),
            };

            var targetSchema = schemas[rel.TargetCollection];
            var propertyName = include.As is { Length: > 0 } aliasName ? aliasName : include.Relation;

            var localValues = new List<string>();
            var seenKeys = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < documents.Count; i++)
            {
                var key = ExtractKeyString(documents[i], rel.LocalField);
                if (key is not null && seenKeys.Add(key))
                {
                    localValues.Add(key);
                }
            }

            if (localValues.Count == 0)
            {
                for (var i = 0; i < working.Length; i++)
                {
                    working[i][propertyName] = rel.Many ? EmptyArrayElement() : EngineJson.ToElement(null);
                }
                continue;
            }

            var whereOutcome = QueryCompiler.CompileWhere(targetSchema, include.Where, schemas, "t0");
            if (whereOutcome is QueryCompileError whereErr)
            {
                return new EngineValidationFailure(whereErr.Message);
            }
            var compiledWhere = whereOutcome switch
            {
                CompiledWhere ok => ok,
                QueryCompileError err => throw new UnreachableException(err.Message),
            };

            var orderBy = QueryCompiler.BuildOrderBy(targetSchema, include.Sort, "t0", out var sortError);
            if (sortError is not null || orderBy is null)
            {
                return new EngineValidationFailure(sortError ?? "Invalid include sort.");
            }

            var targetTable = Identifiers.Quote(Identifiers.CollectionTable(targetSchema.Name));
            var targetExpr = SchemaCompiler.ResolveFieldExpression(targetSchema, rel.TargetField, "t0");
            var selectCols = DocumentCodec.BuildSelectColumns(targetSchema, "t0");
            var parameters = new List<(string Name, object? Value)>(compiledWhere.Parameters.Count + localValues.Count);
            parameters.AddRange(compiledWhere.Parameters);
            var inPlaceholders = new string[localValues.Count];
            for (var i = 0; i < localValues.Count; i++)
            {
                var pName = $"@_k{i}";
                inPlaceholders[i] = pName;
                parameters.Add((pName, localValues[i]));
            }

            var sql = $"SELECT {selectCols} FROM {targetTable} t0 WHERE {targetExpr} IN ({string.Join(", ", inPlaceholders)}) AND ({compiledWhere.Sql}) ORDER BY {orderBy};";
            var relatedQuery = await SqliteAdapter.QueryAsync(
                conn,
                transaction: null,
                sql,
                parameters,
                reader => DocumentCodec.ReadRow(targetSchema, reader),
                cancellationToken).ConfigureAwait(false);

            var stepOutcome = await AttachRelatedAsync(
                conn,
                targetSchema,
                rel,
                include,
                propertyName,
                documents,
                working,
                relatedQuery,
                schemas,
                depth,
                cancellationToken).ConfigureAwait(false);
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

    private static async ValueTask<HydrateOutcome?> AttachRelatedAsync(
        SqliteConnection conn,
        CollectionDefinition targetSchema,
        ResolvedRelation rel,
        IncludeSpec include,
        string propertyName,
        IReadOnlyList<StoredDocument> documents,
        Dictionary<string, JsonElement>[] working,
        SqliteQueryOutcome<StoredDocument> relatedQuery,
        Dictionary<string, CollectionDefinition> schemas,
        int depth,
        CancellationToken cancellationToken)
    {
        return relatedQuery switch
        {
            SqliteBusy b => (HydrateOutcome)new StorageFailure(b.Detail),
            SqliteStorageFailure f => (HydrateOutcome)new StorageFailure(f.Detail),
            IReadOnlyList<StoredDocument> rows => await HydrateAndMapRelatedAsync(
                conn, targetSchema, rel, include, propertyName, documents, working, rows, schemas, depth, cancellationToken).ConfigureAwait(false),
        };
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

        for (var i = 0; i < groupBy.Count; i++)
        {
            var field = groupBy[i];
            if (!Identifiers.IsValidFieldPath(field))
            {
                return new EngineValidationFailure($"GroupBy field '{field}' is invalid.");
            }
            var expr = SchemaCompiler.ResolveFieldExpression(schema, field, "t0");
            selectParts.Add(expr);
            groupParts.Add(expr);
            outputNames.Add(field);
        }

        for (var i = 0; i < metrics.Count; i++)
        {
            var metric = metrics[i];
            if (!Identifiers.IsValidName(metric.As))
            {
                return new EngineValidationFailure($"Metric alias '{metric.As}' is invalid.");
            }
            string expr;
            if (metric.Function == AggregateFunction.Count && string.IsNullOrEmpty(metric.Field))
            {
                expr = "COUNT(*)";
            }
            else
            {
                if (metric.Field is not { } fPath || !Identifiers.IsValidFieldPath(fPath))
                {
                    return new EngineValidationFailure($"Metric '{metric.As}' requires a valid field.");
                }
                var colExpr = SchemaCompiler.ResolveFieldExpression(schema, fPath, "t0");
                expr = metric.Function switch
                {
                    AggregateFunction.Count => $"COUNT({colExpr})",
                    AggregateFunction.Sum => $"SUM({colExpr})",
                    AggregateFunction.Avg => $"AVG({colExpr})",
                    AggregateFunction.Min => $"MIN({colExpr})",
                    AggregateFunction.Max => $"MAX({colExpr})",
                    _ => throw new UnreachableException(),
                };
            }
            selectParts.Add(expr);
            outputNames.Add(metric.As);
        }

        var whereOutcome = QueryCompiler.CompileWhere(schema, request.Where, schemas, "t0");
        if (whereOutcome is QueryCompileError whereErr)
        {
            return new EngineValidationFailure(whereErr.Message);
        }
        var compiled = whereOutcome switch
        {
            CompiledWhere ok => ok,
            QueryCompileError err => throw new UnreachableException(err.Message),
        };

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
        var selectCols = DocumentCodec.BuildSelectColumns(schema, "t0");

        var countOutcome = await SqliteAdapter.ScalarAsync(
            conn,
            transaction: null,
            $"SELECT COUNT(*) FROM {fts} f WHERE {fts} MATCH @q;",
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
        if (fieldPath == "id")
        {
            return doc.Id;
        }
        if (!doc.Data.TryGetValue(fieldPath, out var val))
        {
            return null;
        }
        return val.ValueKind switch
        {
            JsonValueKind.String => val.GetString(),
            JsonValueKind.Number => val.GetRawText(),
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
