using System.Globalization;
using System.Text.Json;
using SQLitePCL;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;

namespace TerraScale.Engine;

public sealed partial class DocumentEngine
{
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
        string PropertyName,
        int PerParentLimit,
        long DocumentCharge,
        long RelationCharge);

    private readonly union IncludePlanOutcome(IncludePlan, QueryCompileError);

    private readonly record struct FetchedRow(StoredDocument Document, long Rank, long Bytes);

    private readonly record struct HydratedLevel(StoredDocument[] Documents, long[] Costs);

    private readonly union LevelOutcome(HydratedLevel, EngineValidationFailure, StorageFailure);

    private readonly union FetchRelatedOutcome(IReadOnlyList<FetchedRow>, EngineValidationFailure, StorageFailure);

    private sealed class IncludeBudget
    {
        public long Fetched { get; set; }
    }

    private static EngineValidationFailure IncludeBudgetExceeded(long measuredBytes, bool atLeast) =>
        new(
            string.Create(
                CultureInfo.InvariantCulture,
                $"Includes would embed {(atLeast ? "at least " : string.Empty)}{measuredBytes / (1024.0 * 1024.0):0.00} MiB ({measuredBytes} bytes) of related documents in this response, above the per-request include budget of {QueryLimits.MaxIncludedBytes / (1024 * 1024)} MiB ({QueryLimits.MaxIncludedBytes} bytes). Each embedded document counts its stored size, the names of its declared fields and {QueryLimits.IncludedDocumentChargeBytes} bytes, once for every place it appears. Lower the page limit or the include limits, or filter the included relations."),
            new ResponseBudgetExceeded(measuredBytes, atLeast, QueryLimits.MaxIncludedBytes));

    private readonly record struct IncludeKey(string Text, object Value);

    private static string? ValidateIncludes(IReadOnlyList<IncludeSpec>? includes)
    {
        var total = 0;
        return ValidateIncludeLevel(includes, 0, ref total);
    }

    private static string? ValidateIncludeLevel(IReadOnlyList<IncludeSpec>? includes, int depth, ref int total)
    {
        if (includes is null || includes.Count == 0)
        {
            return null;
        }
        if (depth >= QueryLimits.MaxRelationDepth)
        {
            return $"Include nesting depth exceeds limit of {QueryLimits.MaxRelationDepth}.";
        }

        for (var i = 0; i < includes.Count; i++)
        {
            if (++total > QueryLimits.MaxIncludes)
            {
                return $"A request may include at most {QueryLimits.MaxIncludes} relations.";
            }
            if (includes[i] is not { } include || string.IsNullOrWhiteSpace(include.Relation))
            {
                return $"Include entry {i} must name a relation.";
            }
            if (include.Limit is < 1 or > QueryLimits.MaxIncludeLimit)
            {
                return $"Include '{include.Relation}' limit must be between 1 and {QueryLimits.MaxIncludeLimit}.";
            }
            if (ValidateIncludeLevel(include.Include, depth + 1, ref total) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }

    private static string IncludePropertyName(IncludeSpec include) =>
        include.As is { Length: > 0 } aliasName ? aliasName : include.Relation;

    private static async ValueTask<HydrateOutcome> HydrateIncludesAsync(
        ReadScope scope,
        CollectionDefinition schema,
        IReadOnlyList<StoredDocument> documents,
        IReadOnlyList<IncludeSpec> includes,
        Dictionary<string, CollectionDefinition> schemas,
        CancellationToken cancellationToken,
        CompiledSchemaCatalog? catalog = null)
    {
        var level = await HydrateIncludeLevelAsync(scope, schema, documents, includes, schemas, 0, new IncludeBudget(), catalog, cancellationToken).ConfigureAwait(false);
        return level switch
        {
            HydratedLevel hydrated => hydrated.Documents,
            EngineValidationFailure v => v,
            StorageFailure f => f,
        };
    }

    private static async ValueTask<LevelOutcome> HydrateIncludeLevelAsync(
        ReadScope scope,
        CollectionDefinition schema,
        IReadOnlyList<StoredDocument> documents,
        IReadOnlyList<IncludeSpec> includes,
        Dictionary<string, CollectionDefinition> schemas,
        int depth,
        IncludeBudget budget,
        CompiledSchemaCatalog? catalog,
        CancellationToken cancellationToken)
    {
        if (depth >= QueryLimits.MaxRelationDepth)
        {
            return new EngineValidationFailure($"Include nesting depth exceeds limit of {QueryLimits.MaxRelationDepth}.");
        }

        var working = new List<IncludedRelation>[documents.Count];
        var costs = new long[documents.Count];
        for (var i = 0; i < documents.Count; i++)
        {
            working[i] = new List<IncludedRelation>(includes.Count);
        }

        for (var incIdx = 0; incIdx < includes.Count; incIdx++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var include = includes[incIdx];
            var planOutcome = PlanInclude(schema, include, schemas);
            var stepOutcome = planOutcome switch
            {
                QueryCompileError err => (LevelOutcome?)new EngineValidationFailure(err.Message),
                IncludePlan plan when IsShadowed(includes, incIdx) => ShadowInclude(plan, include, working, schemas),
                IncludePlan plan => await ApplyIncludeAsync(scope, plan, include, documents, working, costs, schemas, depth, budget, catalog, cancellationToken).ConfigureAwait(false),
            };
            if (stepOutcome is { } failed)
            {
                return failed;
            }
        }

        var levelTotal = 0L;
        for (var i = 0; i < costs.Length; i++)
        {
            levelTotal += costs[i];
        }

        if (levelTotal > QueryLimits.MaxIncludedBytes)
        {
            return IncludeBudgetExceeded(levelTotal, atLeast: depth > 0);
        }

        var finalDocs = new StoredDocument[documents.Count];
        for (var i = 0; i < documents.Count; i++)
        {
            finalDocs[i] = documents[i] with { Data = new IncludedDataDictionary(documents[i].Data, working[i]) };
        }
        return new HydratedLevel(finalDocs, costs);
    }

    private static bool IsShadowed(IReadOnlyList<IncludeSpec> includes, int index)
    {
        var name = IncludePropertyName(includes[index]);
        for (var later = index + 1; later < includes.Count; later++)
        {
            if (string.Equals(IncludePropertyName(includes[later]), name, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static LevelOutcome? ShadowInclude(
        IncludePlan plan,
        IncludeSpec include,
        List<IncludedRelation>[] working,
        Dictionary<string, CollectionDefinition> schemas)
    {
        if (ValidateNestedPlans(plan.TargetSchema, include.Include, schemas) is { } invalid)
        {
            return invalid;
        }

        var hidden = new IncludedRelation(plan.PropertyName, plan.Relation.Many, []);
        for (var i = 0; i < working.Length; i++)
        {
            working[i].Add(hidden);
        }

        return null;
    }

    private static EngineValidationFailure? ValidateNestedPlans(
        CollectionDefinition schema,
        IReadOnlyList<IncludeSpec>? includes,
        Dictionary<string, CollectionDefinition> schemas)
    {
        if (includes is null)
        {
            return null;
        }

        for (var i = 0; i < includes.Count; i++)
        {
            var failure = PlanInclude(schema, includes[i], schemas) switch
            {
                QueryCompileError err => (EngineValidationFailure?)new EngineValidationFailure(err.Message),
                IncludePlan plan => ValidateNestedPlans(plan.TargetSchema, includes[i].Include, schemas),
            };
            if (failure is { } invalid)
            {
                return invalid;
            }
        }

        return null;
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
        var perParent = rel.Many
            ? include.Limit is int limit and > 0 ? limit : QueryLimits.MaxIncludeLimit
            : 1;
        return orderOutcome switch
        {
            QueryCompileError err => err,
            CompiledOrderBy orderBy => localOutcome switch
            {
                FieldPathError localErr => (IncludePlanOutcome)new QueryCompileError($"Include '{include.Relation}' localField: {localErr.Message}"),
                FieldExpression => targetOutcome switch
                {
                    FieldPathError targetErr => (IncludePlanOutcome)new QueryCompileError($"Include '{include.Relation}' targetField: {targetErr.Message}"),
                    FieldExpression targetExpr => new IncludePlan(
                        rel,
                        targetSchema,
                        where,
                        orderBy.Sql,
                        targetExpr.Sql,
                        IncludePropertyName(include),
                        perParent,
                        QueryLimits.IncludedDocumentChargeBytes + DocumentCodec.DeclaredFieldBytes(targetSchema),
                        System.Text.Encoding.UTF8.GetByteCount(IncludePropertyName(include)) + QueryLimits.IncludedFieldChargeBytes),
                },
            },
        };
    }

    private static async ValueTask<LevelOutcome?> ApplyIncludeAsync(
        ReadScope scope,
        IncludePlan plan,
        IncludeSpec include,
        IReadOnlyList<StoredDocument> documents,
        List<IncludedRelation>[] working,
        long[] costs,
        Dictionary<string, CollectionDefinition> schemas,
        int depth,
        IncludeBudget budget,
        CompiledSchemaCatalog? catalog,
        CancellationToken cancellationToken)
    {
        var localValues = new List<IncludeKey>();
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < documents.Count; i++)
        {
            if (ExtractKey(documents[i], plan.Relation.LocalField) is { } key && seenKeys.Add(key.Text))
            {
                localValues.Add(key);
            }
        }

        if (localValues.Count == 0)
        {
            var none = new IncludedRelation(plan.PropertyName, plan.Relation.Many, []);
            for (var i = 0; i < working.Length; i++)
            {
                working[i].Add(none);
                costs[i] += plan.RelationCharge;
            }
            return null;
        }

        var fetched = FetchRelated(scope, plan, localValues, budget, catalog, cancellationToken);
        return fetched switch
        {
            StorageFailure f => (LevelOutcome?)f,
            EngineValidationFailure v => v,
            IReadOnlyList<FetchedRow> rows => await HydrateAndMapRelatedAsync(
                scope, plan, include, documents, working, costs, rows, schemas, depth, budget, catalog, cancellationToken).ConfigureAwait(false),
        };
    }

    private static FetchRelatedOutcome FetchRelated(
        ReadScope scope,
        IncludePlan plan,
        List<IncludeKey> keys,
        IncludeBudget budget,
        CompiledSchemaCatalog? catalog,
        CancellationToken cancellationToken)
    {
        var targetCompiled = catalog is not null && catalog.TryGetCollection(plan.TargetSchema.Name, out var found) ? found : null;
        var targetTable = targetCompiled?.QuotedTable ?? Identifiers.Quote(Identifiers.CollectionTable(plan.TargetSchema.Name));
        var selectCols = targetCompiled?.SelectColumnsT0 ?? DocumentCodec.BuildSelectColumns(plan.TargetSchema, "t0");
        var sizeExpr = DocumentCodec.BuildStoredSizeExpression(plan.TargetSchema, "t0");
        var rankOrdinal = targetCompiled?.SelectColumnCount ?? DocumentCodec.SelectColumnCount(plan.TargetSchema);
        var collected = new List<FetchedRow>();
        var db = SqliteRaw.GetHandle(scope.Conn);
        var state = SqliteAdapter.GetPooledHandleState(db);
        var useFastStep = state is { HasProgressHandler: false };
        var isDirectPkLookup = !plan.Relation.Many && string.Equals(plan.Relation.TargetField, "id", StringComparison.Ordinal);
        var hasWhere = !string.Equals(plan.Where.Sql, "1 = 1", StringComparison.Ordinal);

        for (var offset = 0; offset < keys.Count; offset += IncludeKeyBatchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = Math.Min(IncludeKeyBatchSize, keys.Count - offset);
            var isSingleKeyDirect = !isDirectPkLookup && count == 1;
            var parameters = new List<(string Name, object? Value)>(plan.Where.Parameters.Count + count + (isDirectPkLookup ? 0 : 1));
            parameters.AddRange(plan.Where.Parameters);
            if (!isDirectPkLookup)
            {
                parameters.Add(("@_ilimit", plan.PerParentLimit));
            }
            var placeholders = isSingleKeyDirect ? null : new string[count];
            for (var i = 0; i < count; i++)
            {
                var pName = $"@_k{i}";
                if (placeholders is not null)
                {
                    placeholders[i] = pName;
                }
                parameters.Add((pName, keys[offset + i].Value));
            }

            string sql;
            if (isDirectPkLookup)
            {
                sql = hasWhere
                    ? $"SELECT {selectCols}, 1, {sizeExpr} FROM {targetTable} t0 WHERE t0.id IN ({string.Join(", ", placeholders!)}) AND ({plan.Where.Sql});"
                    : $"SELECT {selectCols}, 1, {sizeExpr} FROM {targetTable} t0 WHERE t0.id IN ({string.Join(", ", placeholders!)});";
            }
            else if (isSingleKeyDirect)
            {
                sql = hasWhere
                    ? $"SELECT {selectCols}, 1, {sizeExpr} FROM {targetTable} t0 WHERE {plan.TargetExpression} = @_k0 AND ({plan.Where.Sql}) ORDER BY {plan.OrderBy} LIMIT @_ilimit;"
                    : $"SELECT {selectCols}, 1, {sizeExpr} FROM {targetTable} t0 WHERE {plan.TargetExpression} = @_k0 ORDER BY {plan.OrderBy} LIMIT @_ilimit;";
            }
            else
            {
                sql = $"""
                    WITH _ts_ranked AS (
                        SELECT t0.id AS _ts_id, ROW_NUMBER() OVER (PARTITION BY {plan.TargetExpression} ORDER BY {plan.OrderBy}) AS _ts_rn
                        FROM {targetTable} t0
                        WHERE {plan.TargetExpression} IN ({string.Join(", ", placeholders!)}) AND ({plan.Where.Sql})
                    )
                    SELECT {selectCols}, r._ts_rn, {sizeExpr}
                    FROM _ts_ranked r CROSS JOIN {targetTable} t0
                    WHERE r._ts_rn <= @_ilimit AND t0.id = r._ts_id;
                    """;
            }

            if (SqliteRaw.RentStatement(db, state, sql, out var lease) is { } prepErr)
            {
                return prepErr is SqliteBusy b ? StorageFailure.Busy(b.Detail) : new StorageFailure(SqliteRaw.ExtractErrorDetail(prepErr));
            }

            var batchRows = isDirectPkLookup || isSingleKeyDirect ? null : new List<FetchedRow>();
            var healthy = false;
            var wasReset = false;
            try
            {
                var stmt = lease.Stmt!;
                var pStmt = lease.StmtPtr;
                var added = false;
                try
                {
                    if (pStmt == 0 && NativeSqlite.IsAvailable)
                    {
                        stmt.DangerousAddRef(ref added);
                        pStmt = stmt.DangerousGetHandle();
                    }

                    SqliteRaw.BindNamedParameters(stmt, pStmt, parameters);
                    int rc;
                    while ((rc = pStmt != 0 ? (useFastStep ? NativeSqlite.StepFast(pStmt) : NativeSqlite.Step(pStmt)) : raw.sqlite3_step(stmt)) == raw.SQLITE_ROW)
                    {
                        var doc = targetCompiled is not null
                            ? DocumentCodec.ReadRowRaw(targetCompiled, stmt, pStmt)
                            : DocumentCodec.ReadRowRaw(plan.TargetSchema, stmt);
                        var rank = pStmt != 0 ? NativeSqlite.ColumnInt64(pStmt, rankOrdinal) : raw.sqlite3_column_int64(stmt, rankOrdinal);
                        var bytes = pStmt != 0 ? NativeSqlite.ColumnInt64(pStmt, rankOrdinal + 1) : raw.sqlite3_column_int64(stmt, rankOrdinal + 1);
                        var row = new FetchedRow(doc, rank, bytes);
                        budget.Fetched += bytes + plan.DocumentCharge;
                        if (budget.Fetched > QueryLimits.MaxIncludedBytes)
                        {
                            if (pStmt != 0)
                            {
                                wasReset = NativeSqlite.Reset(pStmt) == raw.SQLITE_OK;
                            }
                            healthy = true;
                            return IncludeBudgetExceeded(budget.Fetched, atLeast: true);
                        }

                        if (batchRows is not null)
                        {
                            batchRows.Add(row);
                        }
                        else
                        {
                            collected.Add(row);
                        }
                    }

                    if (rc == raw.SQLITE_DONE && pStmt != 0)
                    {
                        wasReset = NativeSqlite.Reset(pStmt) == raw.SQLITE_OK;
                    }

                    if (rc != raw.SQLITE_DONE)
                    {
                        if (rc == raw.SQLITE_INTERRUPT && cancellationToken.IsCancellationRequested)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                        }

                        var mapped = SqliteRaw.MapError(db, rc);
                        return mapped is SqliteBusy b ? StorageFailure.Busy(b.Detail) : new StorageFailure(SqliteRaw.ExtractErrorDetail(mapped));
                    }

                    healthy = true;
                }
                finally
                {
                    if (added)
                    {
                        stmt.DangerousRelease();
                    }
                }
            }
            finally
            {
                lease.Return(healthy, alreadyReset: wasReset);
            }

            if (batchRows is not null)
            {
                batchRows.Sort(static (a, b) => a.Rank.CompareTo(b.Rank));
                collected.AddRange(batchRows);
            }
        }

        return collected;
    }

    private static async ValueTask<LevelOutcome?> HydrateAndMapRelatedAsync(
        ReadScope scope,
        IncludePlan plan,
        IncludeSpec include,
        IReadOnlyList<StoredDocument> documents,
        List<IncludedRelation>[] working,
        long[] costs,
        IReadOnlyList<FetchedRow> rows,
        Dictionary<string, CollectionDefinition> schemas,
        int depth,
        IncludeBudget budget,
        CompiledSchemaCatalog? catalog,
        CancellationToken cancellationToken)
    {
        var rel = plan.Relation;
        var relatedDocs = new StoredDocument[rows.Count];
        var units = new long[rows.Count];
        for (var i = 0; i < rows.Count; i++)
        {
            relatedDocs[i] = rows[i].Document;
            units[i] = rows[i].Bytes + plan.DocumentCharge;
        }

        if (include.Include is { Count: > 0 } nested && relatedDocs.Length > 0)
        {
            var nestedOutcome = await HydrateIncludeLevelAsync(scope, plan.TargetSchema, relatedDocs, nested, schemas, depth + 1, budget, catalog, cancellationToken).ConfigureAwait(false);
            switch (nestedOutcome)
            {
                case HydratedLevel expanded:
                    relatedDocs = expanded.Documents;
                    for (var i = 0; i < units.Length; i++)
                    {
                        units[i] += expanded.Costs[i];
                    }

                    break;
                case EngineValidationFailure v:
                    return v;
                case StorageFailure f:
                    return f;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        var grouped = new Dictionary<string, RelatedBucket>(StringComparer.Ordinal);
        for (var i = 0; i < relatedDocs.Length; i++)
        {
            var rDoc = relatedDocs[i];
            if (ExtractKey(rows[i].Document, rel.TargetField) is not { } rKey)
            {
                continue;
            }
            if (!grouped.TryGetValue(rKey.Text, out var bucket))
            {
                bucket = new RelatedBucket();
                grouped[rKey.Text] = bucket;
            }
            bucket.Add(rDoc, units[i], plan.PerParentLimit);
        }

        var none = new IncludedRelation(plan.PropertyName, rel.Many, []);
        for (var i = 0; i < documents.Count; i++)
        {
            costs[i] += plan.RelationCharge;
            if (ExtractKey(documents[i], rel.LocalField) is not { } key || !grouped.TryGetValue(key.Text, out var matches) || matches.Documents.Count == 0)
            {
                working[i].Add(none);
                continue;
            }

            working[i].Add(new IncludedRelation(plan.PropertyName, rel.Many, matches.Documents));
            costs[i] += matches.EmbeddedBytes;
        }

        return null;
    }

    private sealed class RelatedBucket
    {
        public List<StoredDocument> Documents { get; } = [];

        public long EmbeddedBytes { get; private set; }

        public void Add(StoredDocument document, long bytes, int limit)
        {
            if (Documents.Count >= limit)
            {
                return;
            }

            Documents.Add(document);
            EmbeddedBytes += bytes;
        }
    }

    private static IncludeKey? ExtractKey(StoredDocument doc, string fieldPath)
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
            return new IncludeKey(string.Concat("s:", systemKey), systemKey);
        }

        JsonElement current;
        var dot = fieldPath.IndexOf('.', StringComparison.Ordinal);
        if (dot < 0)
        {
            if (!doc.Data.TryGetValue(fieldPath, out current))
            {
                return null;
            }
        }
        else
        {
            if (!doc.Data.TryGetValue(fieldPath[..dot], out current))
            {
                return null;
            }
            var remaining = fieldPath.AsSpan(dot + 1);
            while (!remaining.IsEmpty)
            {
                var nextDot = remaining.IndexOf('.');
                var seg = nextDot < 0 ? remaining : remaining[..nextDot];
                if (current.ValueKind != JsonValueKind.Object || !current.TryGetProperty(seg, out var next))
                {
                    return null;
                }
                current = next;
                remaining = nextDot < 0 ? default : remaining[(nextDot + 1)..];
            }
        }

        if (current.ValueKind == JsonValueKind.String && current.GetString() is { } text)
        {
            return new IncludeKey(string.Concat("s:", text), text);
        }
        if (current.ValueKind == JsonValueKind.Number)
        {
            if (current.TryGetInt64(out var whole))
            {
                return new IncludeKey(string.Create(CultureInfo.InvariantCulture, $"n:{whole}"), whole);
            }

            var real = current.GetDouble();
            if (!double.IsFinite(real))
            {
                return null;
            }
            if (real == 0d)
            {
                real = 0d;
            }
            if (real >= -9223372036854775808d && real < 9223372036854775808d && Math.Truncate(real) == real)
            {
                var exactWhole = (long)real;
                return new IncludeKey(string.Create(CultureInfo.InvariantCulture, $"n:{exactWhole}"), exactWhole);
            }
            return new IncludeKey(string.Create(CultureInfo.InvariantCulture, $"n:{real:G17}"), real);
        }
        if (current.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            var flag = current.ValueKind == JsonValueKind.True;
            return new IncludeKey(flag ? "b:1" : "b:0", flag ? 1L : 0L);
        }
        return null;
    }
}
