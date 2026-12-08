using System.Text.Json;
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
        int PerParentLimit);

    private readonly union IncludePlanOutcome(IncludePlan, QueryCompileError);

    private readonly union FetchRelatedOutcome(IReadOnlyList<StoredDocument>, EngineValidationFailure, StorageFailure);

    private sealed class IncludeBudget(int remaining)
    {
        public int Remaining { get; set; } = remaining;
    }

    private static readonly string IncludeBudgetExceededMessage =
        $"Includes would load more than {QueryLimits.MaxIncludedDocuments} related documents for this request (the per-request include budget). Lower the page limit or the include limits, or filter the included relation.";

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
            if (include.Limit is < 0 or > QueryLimits.MaxIncludeLimit)
            {
                return $"Include '{include.Relation}' limit must be between 0 and {QueryLimits.MaxIncludeLimit}.";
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

    private static ValueTask<HydrateOutcome> HydrateIncludesAsync(
        ReadScope scope,
        CollectionDefinition schema,
        IReadOnlyList<StoredDocument> documents,
        IReadOnlyList<IncludeSpec> includes,
        Dictionary<string, CollectionDefinition> schemas,
        CancellationToken cancellationToken) =>
        HydrateIncludeLevelAsync(scope, schema, documents, includes, schemas, 0, new IncludeBudget(QueryLimits.MaxIncludedDocuments), cancellationToken);

    private static async ValueTask<HydrateOutcome> HydrateIncludeLevelAsync(
        ReadScope scope,
        CollectionDefinition schema,
        IReadOnlyList<StoredDocument> documents,
        IReadOnlyList<IncludeSpec> includes,
        Dictionary<string, CollectionDefinition> schemas,
        int depth,
        IncludeBudget budget,
        CancellationToken cancellationToken)
    {
        if (depth >= QueryLimits.MaxRelationDepth)
        {
            return new EngineValidationFailure($"Include nesting depth exceeds limit of {QueryLimits.MaxRelationDepth}.");
        }

        var working = new List<IncludedRelation>[documents.Count];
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
                QueryCompileError err => (HydrateOutcome?)new EngineValidationFailure(err.Message),
                IncludePlan plan => await ApplyIncludeAsync(scope, plan, include, documents, working, schemas, depth, budget, cancellationToken).ConfigureAwait(false),
            };
            if (stepOutcome is { } failed)
            {
                return failed;
            }
        }

        var finalDocs = new StoredDocument[documents.Count];
        for (var i = 0; i < documents.Count; i++)
        {
            finalDocs[i] = documents[i] with { Data = new IncludedDataDictionary(documents[i].Data, working[i]) };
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
        var perParent = rel.Many
            ? include.Limit is int limit and > 0 ? limit : QueryLimits.DefaultIncludeLimit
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
                    FieldExpression targetExpr => new IncludePlan(rel, targetSchema, where, orderBy.Sql, targetExpr.Sql, IncludePropertyName(include), perParent),
                },
            },
        };
    }

    private static async ValueTask<HydrateOutcome?> ApplyIncludeAsync(
        ReadScope scope,
        IncludePlan plan,
        IncludeSpec include,
        IReadOnlyList<StoredDocument> documents,
        List<IncludedRelation>[] working,
        Dictionary<string, CollectionDefinition> schemas,
        int depth,
        IncludeBudget budget,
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
            }
            return null;
        }

        var fetched = await FetchRelatedAsync(scope, plan, localValues, budget, cancellationToken).ConfigureAwait(false);
        return fetched switch
        {
            StorageFailure f => (HydrateOutcome?)f,
            EngineValidationFailure v => v,
            IReadOnlyList<StoredDocument> rows => await HydrateAndMapRelatedAsync(
                scope, plan, include, documents, working, rows, schemas, depth, budget, cancellationToken).ConfigureAwait(false),
        };
    }

    private static async ValueTask<FetchRelatedOutcome> FetchRelatedAsync(
        ReadScope scope,
        IncludePlan plan,
        List<IncludeKey> keys,
        IncludeBudget budget,
        CancellationToken cancellationToken)
    {
        var targetTable = Identifiers.Quote(Identifiers.CollectionTable(plan.TargetSchema.Name));
        var selectCols = DocumentCodec.BuildSelectColumns(plan.TargetSchema, "t0");
        var collected = new List<StoredDocument>();

        for (var offset = 0; offset < keys.Count; offset += IncludeKeyBatchSize)
        {
            var count = Math.Min(IncludeKeyBatchSize, keys.Count - offset);
            var parameters = new List<(string Name, object? Value)>(plan.Where.Parameters.Count + count + 2);
            parameters.AddRange(plan.Where.Parameters);
            parameters.Add(("@_ilimit", plan.PerParentLimit));
            parameters.Add(("@_icap", budget.Remaining - collected.Count + 1));
            var placeholders = new string[count];
            for (var i = 0; i < count; i++)
            {
                var pName = $"@_k{i}";
                placeholders[i] = pName;
                parameters.Add((pName, keys[offset + i].Value));
            }

            var sql = $"""
                SELECT * FROM (
                    SELECT {selectCols}, ROW_NUMBER() OVER (PARTITION BY {plan.TargetExpression} ORDER BY {plan.OrderBy}) AS _ts_rn
                    FROM {targetTable} t0
                    WHERE {plan.TargetExpression} IN ({string.Join(", ", placeholders)}) AND ({plan.Where.Sql})
                ) WHERE _ts_rn <= @_ilimit ORDER BY _ts_rn ASC LIMIT @_icap;
                """;
            var batch = await SqliteAdapter.QueryAsync(
                scope.Conn,
                scope.Tx,
                sql,
                parameters,
                reader => DocumentCodec.ReadRow(plan.TargetSchema, reader),
                cancellationToken).ConfigureAwait(false);

            switch (batch)
            {
                case IReadOnlyList<StoredDocument> rows:
                    collected.AddRange(rows);
                    if (collected.Count > budget.Remaining)
                    {
                        return new EngineValidationFailure(IncludeBudgetExceededMessage);
                    }

                    break;
                case SqliteBusy b:
                    return StorageFailure.Busy(b.Detail);
                case SqliteStorageFailure f:
                    return new StorageFailure(f.Detail);
            }
        }

        budget.Remaining -= collected.Count;
        return (IReadOnlyList<StoredDocument>)collected;
    }

    private static async ValueTask<HydrateOutcome?> HydrateAndMapRelatedAsync(
        ReadScope scope,
        IncludePlan plan,
        IncludeSpec include,
        IReadOnlyList<StoredDocument> documents,
        List<IncludedRelation>[] working,
        IReadOnlyList<StoredDocument> rows,
        Dictionary<string, CollectionDefinition> schemas,
        int depth,
        IncludeBudget budget,
        CancellationToken cancellationToken)
    {
        var rel = plan.Relation;
        var relatedDocs = rows;
        if (include.Include is { Count: > 0 } nested && relatedDocs.Count > 0)
        {
            var nestedOutcome = await HydrateIncludeLevelAsync(scope, plan.TargetSchema, relatedDocs, nested, schemas, depth + 1, budget, cancellationToken).ConfigureAwait(false);
            switch (nestedOutcome)
            {
                case IReadOnlyList<StoredDocument> expanded:
                    relatedDocs = expanded;
                    break;
                case EngineValidationFailure v:
                    return v;
                case StorageFailure f:
                    return f;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        var grouped = new Dictionary<string, List<StoredDocument>>(StringComparer.Ordinal);
        for (var i = 0; i < relatedDocs.Count; i++)
        {
            var rDoc = relatedDocs[i];
            if (ExtractKey(rDoc, rel.TargetField) is not { } rKey)
            {
                continue;
            }
            if (!grouped.TryGetValue(rKey.Text, out var bucket))
            {
                bucket = [];
                grouped[rKey.Text] = bucket;
            }
            bucket.Add(rDoc);
        }

        var none = new IncludedRelation(plan.PropertyName, rel.Many, []);
        for (var i = 0; i < documents.Count; i++)
        {
            if (ExtractKey(documents[i], rel.LocalField) is not { } key || !grouped.TryGetValue(key.Text, out var matches) || matches.Count == 0)
            {
                working[i].Add(none);
                continue;
            }

            working[i].Add(new IncludedRelation(
                plan.PropertyName,
                rel.Many,
                rel.Many && matches.Count > plan.PerParentLimit ? matches.GetRange(0, plan.PerParentLimit) : matches));
        }

        return null;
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
            return new IncludeKey(systemKey, systemKey);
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

        if (current.ValueKind == JsonValueKind.String && current.GetString() is { } text)
        {
            return new IncludeKey(text, text);
        }
        if (current.ValueKind == JsonValueKind.Number)
        {
            return current.TryGetInt64(out var whole)
                ? new IncludeKey(current.GetRawText(), whole)
                : new IncludeKey(current.GetRawText(), current.GetDouble());
        }
        if (current.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            var flag = current.ValueKind == JsonValueKind.True;
            return new IncludeKey(flag ? "1" : "0", flag ? 1L : 0L);
        }
        return null;
    }
}
