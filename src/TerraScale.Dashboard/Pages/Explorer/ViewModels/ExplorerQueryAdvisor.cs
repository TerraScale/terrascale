using TerraScale.Dashboard.Pages.Explorer.Models;

namespace TerraScale.Dashboard.Pages.Explorer.ViewModels;

public static partial class ExplorerQueryAdvisor
{
    private const int DeepOffsetThreshold = 100;
    private const int IncludeHighLimitThreshold = 100;
    private const double SlowSortDurationMs = 50d;

    public static ExplorerQueryAdvice Analyze(
        ExplorerState state,
        ExplorerQuerySpec spec,
        CollectionDefinition definition,
        IReadOnlyList<CollectionDefinition> collections,
        IReadOnlyList<IndexInfo>? liveIndexes,
        QueryResponse? page,
        TimeSpan? observedDuration)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(definition);
        ArgumentNullException.ThrowIfNull(collections);

        var effectiveIndexes = BuildEffectiveIndexes(definition, liveIndexes);
        var existingNames = CollectIndexNames(definition, liveIndexes);
        var recommendations = new List<ExplorerRecommendation>();
        var matchedTotal = page?.Total;
        var returnedItems = page?.Items.Count ?? 0;
        var shapeSummary = BuildShapeSummary(state, spec);

        string pathLabel;
        string pathTone;
        string planSummary;
        string? matchedIndex = null;

        if (state.IsSearch)
        {
            AnalyzeSearch(
                state,
                spec,
                definition,
                effectiveIndexes,
                existingNames,
                recommendations,
                out pathLabel,
                out pathTone,
                out planSummary,
                out matchedIndex);
        }
        else if (state.FilterField.Length == 0 || state.IsFieldComparison)
        {
            AnalyzeBrowse(
                spec,
                definition,
                effectiveIndexes,
                existingNames,
                recommendations,
                out pathLabel,
                out pathTone,
                out planSummary,
                out matchedIndex);
        }
        else
        {
            AnalyzeFiltered(
                state,
                spec,
                definition,
                effectiveIndexes,
                existingNames,
                matchedTotal,
                observedDuration,
                recommendations,
                out pathLabel,
                out pathTone,
                out planSummary,
                out matchedIndex);
        }

        if (!state.IsSearch && state.IsFieldComparison)
        {
            planSummary = $"Comparing '{state.FilterField}' with '{state.FilterValue}' checks each row in sort order; an index cannot narrow a comparison between two fields of the same document. {planSummary}";
        }

        AnalyzeIncludes(spec, definition, collections, recommendations);
        AnalyzePagination(state, spec, definition, recommendations);
        AnalyzeHybridExtras(state, spec, definition, recommendations);

        if (recommendations.Any(static r => string.Equals(r.Tone, DashboardTones.Warn, StringComparison.Ordinal))
            && string.Equals(pathTone, DashboardTones.Ok, StringComparison.Ordinal))
        {
            pathTone = DashboardTones.Warn;
        }

        var fastPathEligible = IsSimpleFastPathEligible(state, spec, definition, effectiveIndexes);

        return new ExplorerQueryAdvice(
            pathLabel,
            pathTone,
            planSummary,
            shapeSummary,
            matchedIndex,
            fastPathEligible,
            observedDuration,
            matchedTotal,
            returnedItems,
            liveIndexes is not null,
            effectiveIndexes,
            recommendations);
    }

    private static void AnalyzeSearch(
        ExplorerState state,
        ExplorerQuerySpec spec,
        CollectionDefinition definition,
        IReadOnlyList<ExplorerEffectiveIndex> effectiveIndexes,
        HashSet<string> existingNames,
        List<ExplorerRecommendation> recommendations,
        out string pathLabel,
        out string pathTone,
        out string planSummary,
        out string? matchedIndex)
    {
        var hasSearchable = HasSearchableFields(definition);
        if (!hasSearchable)
        {
            pathLabel = "Full-text search (no searchable fields)";
            pathTone = DashboardTones.Warn;
            matchedIndex = null;
            planSummary = $"Full-text search queries the full-text search index on '{definition.Name}', but no Text fields are marked Searchable on this Schema-full collection.";
            recommendations.Add(new ExplorerRecommendation(
                ExplorerRecommendationKind.Search,
                DashboardTones.Warn,
                "Mark at least one Text field as Searchable",
                "Strict Schema collections only populate the full-text search index for fields explicitly marked Searchable, so search queries match zero documents until a field is marked.",
                "Open Databases → Schema and add or recreate a Text field with Searchable enabled, or filter directly on an indexed field instead.",
                TargetCollection: definition.Name));
        }
        else
        {
            pathLabel = "Full-text search";
            pathTone = DashboardTones.Ok;
            matchedIndex = $"full-text index on {definition.Name}";
            planSummary = state.FilterField.Length > 0
                ? $"Full-text search index resolves tokenized matches first, then filters candidates on '{state.FilterField}' ({state.FilterOp})."
                : $"Full-text search index resolves tokenized matches and ranks results by relevance on '{definition.Name}'.";
        }

        if (!string.Equals(state.Sort, ExplorerState.DefaultSort, StringComparison.Ordinal))
        {
            recommendations.Add(new ExplorerRecommendation(
                ExplorerRecommendationKind.Search,
                DashboardTones.Info,
                $"Sort by '{spec.Sort.Field}' is ignored during full-text search",
                "Full-text search always orders matches by relevance ranking rather than a field sort.",
                "Clear the full-text search input to sort by a field, or omit custom sort parameters when running full-text search."));
        }

        if (state.FilterField.Length > 0
            && !state.IsFieldComparison
            && IsSargableOp(state.FilterOp)
            && !IsRootJsonField(definition, state.FilterField)
            && FindLeadingIndex(effectiveIndexes, state.FilterField) is null)
        {
            var suggestion = BuildIndexSuggestion(definition.Name, [state.FilterField], existingNames);
            recommendations.Add(new ExplorerRecommendation(
                ExplorerRecommendationKind.Index,
                DashboardTones.Info,
                $"Consider indexing '{state.FilterField}' for non-search filters",
                $"The full-text search index narrows candidates during search, but '{state.FilterField}' has no field index if this same '{state.FilterOp}' filter runs without full-text search.",
                $"Create index '{suggestion.IndexName}' on ({suggestion.FieldsText}) in Schema if applications also run filtered queries on '{state.FilterField}'.",
                suggestion,
                BuildCreateIndexSnippet(suggestion),
                definition.Name));
        }
    }

    private static void AnalyzeBrowse(
        ExplorerQuerySpec spec,
        CollectionDefinition definition,
        IReadOnlyList<ExplorerEffectiveIndex> effectiveIndexes,
        HashSet<string> existingNames,
        List<ExplorerRecommendation> recommendations,
        out string pathLabel,
        out string pathTone,
        out string planSummary,
        out string? matchedIndex)
    {
        var sortField = spec.Sort.Field;
        var sortIndex = FindLeadingIndex(effectiveIndexes, sortField);
        if (sortIndex is not null)
        {
            pathLabel = "Index-ordered scan";
            pathTone = DashboardTones.Ok;
            matchedIndex = DescribeIndex(sortIndex);
            planSummary = $"Reads '{definition.Name}' directly in '{sortField}' order using {DescribeIndex(sortIndex)} without a temporary sort.";
            return;
        }

        pathLabel = "Scan + temp sort";
        pathTone = DashboardTones.Warn;
        matchedIndex = null;

        if (IsRootJsonField(definition, sortField))
        {
            planSummary = $"Sorting by root JSON field '{sortField}' scans '{definition.Name}' and runs a temporary sort.";
            recommendations.Add(new ExplorerRecommendation(
                ExplorerRecommendationKind.Schema,
                DashboardTones.Warn,
                $"Avoid sorting on root JSON field '{sortField}'",
                $"'{sortField}' is stored as a JSON object field, so sorting on the whole field forces a full scan and temporary sort.",
                $"Sort by a typed scalar field or a nested path such as '{sortField}.key' and create an index on that path.",
                TargetCollection: definition.Name));
            return;
        }

        planSummary = $"No index leads with '{sortField}', so the database scans '{definition.Name}' and runs a temporary sort.";
        var suggestion = BuildIndexSuggestion(definition.Name, [sortField], existingNames);
        var defaultNote = string.Equals(sortField, "updatedAt", StringComparison.Ordinal)
            ? "TerraScale creates default indexes on createdAt and Ref fields, but updatedAt is not indexed automatically."
            : $"No declared or default index on '{definition.Name}' leads with '{sortField}', so ordering scans every document.";
        recommendations.Add(new ExplorerRecommendation(
            ExplorerRecommendationKind.Index,
            DashboardTones.Warn,
            $"Add index on '{sortField}' to eliminate temp sort",
            defaultNote,
            $"Create index '{suggestion.IndexName}' on ({suggestion.FieldsText}) in Schema so the database can stream rows in '{sortField}' order (ascending or descending).",
            suggestion,
            BuildCreateIndexSnippet(suggestion),
            definition.Name));
    }

    private static void AnalyzeFiltered(
        ExplorerState state,
        ExplorerQuerySpec spec,
        CollectionDefinition definition,
        IReadOnlyList<ExplorerEffectiveIndex> effectiveIndexes,
        HashSet<string> existingNames,
        long? matchedTotal,
        TimeSpan? observedDuration,
        List<ExplorerRecommendation> recommendations,
        out string pathLabel,
        out string pathTone,
        out string planSummary,
        out string? matchedIndex)
    {
        var filterField = state.FilterField;
        var op = state.FilterOp;
        var sortField = spec.Sort.Field;
        var filterIndex = FindLeadingIndex(effectiveIndexes, filterField);
        var sortIndex = FindLeadingIndex(effectiveIndexes, sortField);
        var sameField = string.Equals(filterField, sortField, StringComparison.Ordinal);
        var sortById = string.Equals(sortField, "id", StringComparison.Ordinal);
        var filterIsRootJson = IsRootJsonField(definition, filterField);
        var sortIsRootJson = IsRootJsonField(definition, sortField);

        if (op is "eq" or "isNull")
        {
            var uniqueIndex = op == "eq" ? FindExactUniqueIndex(effectiveIndexes, filterField) : null;
            if (uniqueIndex is not null)
            {
                pathLabel = "Unique index lookup";
                pathTone = DashboardTones.Ok;
                matchedIndex = DescribeIndex(uniqueIndex);
                planSummary = $"Point lookup via {DescribeIndex(uniqueIndex)} returns at most one document; no composite sort index is needed.";
                return;
            }

            if (sameField || sortById)
            {
                if (filterIndex is not null)
                {
                    pathLabel = "Indexed lookup";
                    pathTone = DashboardTones.Ok;
                    matchedIndex = DescribeIndex(filterIndex);
                    planSummary = $"Seeks '{filterField}' via {DescribeIndex(filterIndex)} already ordered by '{sortField}'.";
                    return;
                }

                pathLabel = "Full scan";
                pathTone = DashboardTones.Warn;
                matchedIndex = null;
                if (filterIsRootJson)
                {
                    planSummary = $"Filtering root JSON column '{filterField}' scans '{definition.Name}'.";
                    recommendations.Add(RootJsonFilterRecommendation(definition.Name, filterField));
                    return;
                }

                planSummary = $"No index leads with '{filterField}', so the '{op}' filter scans '{definition.Name}'.";
                var single = BuildIndexSuggestion(definition.Name, [filterField], existingNames);
                recommendations.Add(new ExplorerRecommendation(
                    ExplorerRecommendationKind.Index,
                    DashboardTones.Warn,
                    $"Add index on '{filterField}'",
                    $"Equality filter '{filterField} ({op})' has no leading index on '{definition.Name}', causing a full collection scan.",
                    $"Create index '{single.IndexName}' on ({single.FieldsText}). TerraScale appends 'id' automatically to non-unique indexes.",
                    single,
                    BuildCreateIndexSnippet(single),
                    definition.Name));
                return;
            }

            var composite = FindCompositeIndex(effectiveIndexes, filterField, sortField);
            if (composite is not null)
            {
                pathLabel = "Composite index lookup";
                pathTone = DashboardTones.Ok;
                matchedIndex = DescribeIndex(composite);
                planSummary = $"Composite index {DescribeIndex(composite)} satisfies both '{filterField}' ({op}) and '{sortField}' ordering without a temporary sort.";
                return;
            }

            if (filterIndex is not null)
            {
                var largeSort = (matchedTotal ?? 0) > spec.Limit || (observedDuration is { TotalMilliseconds: >= SlowSortDurationMs });
                pathLabel = "Index seek + sort";
                pathTone = largeSort ? DashboardTones.Warn : DashboardTones.Info;
                matchedIndex = DescribeIndex(filterIndex);
                planSummary = $"{DescribeIndex(filterIndex)} accelerates filtering on '{filterField}', but ordering by '{sortField}' requires sorting matched rows.";
                if (!filterIsRootJson && !sortIsRootJson)
                {
                    var comp = BuildIndexSuggestion(definition.Name, [filterField, sortField], existingNames);
                    recommendations.Add(new ExplorerRecommendation(
                        ExplorerRecommendationKind.CompositeIndex,
                        largeSort ? DashboardTones.Warn : DashboardTones.Info,
                        $"Add composite index ({filterField}, {sortField}) to avoid sorting",
                        $"Existing index {DescribeIndex(filterIndex)} filters '{filterField}', while the database still sorts matched rows by '{sortField}'{(matchedTotal is > 0 ? $" ({DashboardFormat.Count(matchedTotal.Value)} matching)" : string.Empty)}.",
                        $"Create composite index '{comp.IndexName}' with equality field '{filterField}' first and sort field '{sortField}' second.",
                        comp,
                        BuildCreateIndexSnippet(comp),
                        definition.Name));
                }

                return;
            }

            pathLabel = sortIndex is not null ? "Full scan (sort-ordered)" : "Scan + temp sort";
            pathTone = DashboardTones.Warn;
            matchedIndex = sortIndex is not null ? DescribeIndex(sortIndex) : null;
            planSummary = sortIndex is not null
                ? $"No index leads with '{filterField}'. The database scans '{definition.Name}' or walks {DescribeIndex(sortIndex)} checking every row."
                : $"Neither '{filterField}' nor '{sortField}' is indexed, causing a full scan and temporary sort.";

            if (filterIsRootJson)
            {
                recommendations.Add(RootJsonFilterRecommendation(definition.Name, filterField));
                return;
            }

            if (!sortIsRootJson)
            {
                var comp = BuildIndexSuggestion(definition.Name, [filterField, sortField], existingNames);
                recommendations.Add(new ExplorerRecommendation(
                    ExplorerRecommendationKind.CompositeIndex,
                    DashboardTones.Warn,
                    $"Add composite index ({filterField}, {sortField})",
                    $"No index leads with '{filterField}'. Putting equality filter '{filterField}' before sort field '{sortField}' lets the database seek directly and avoid a temporary sort.",
                    $"Create index '{comp.IndexName}' on ({comp.FieldsText}) in Schema.",
                    comp,
                    BuildCreateIndexSnippet(comp),
                    definition.Name));
            }
            else
            {
                var single = BuildIndexSuggestion(definition.Name, [filterField], existingNames);
                recommendations.Add(new ExplorerRecommendation(
                    ExplorerRecommendationKind.Index,
                    DashboardTones.Warn,
                    $"Add index on '{filterField}'",
                    $"No index leads with '{filterField}', forcing a full collection scan.",
                    $"Create index '{single.IndexName}' on ({single.FieldsText}) in Schema.",
                    single,
                    BuildCreateIndexSnippet(single),
                    definition.Name));
            }

            return;
        }

        if (op == "in")
        {
            if (filterIndex is not null)
            {
                var composite = !sameField && !sortById ? FindCompositeIndex(effectiveIndexes, filterField, sortField) : null;
                pathLabel = sameField || sortById || composite is not null ? "Indexed IN lookup" : "Index IN seek + sort";
                pathTone = DashboardTones.Ok;
                matchedIndex = DescribeIndex(composite ?? filterIndex);
                planSummary = $"Uses {DescribeIndex(composite ?? filterIndex)} to seek each value in the 'in' list instead of scanning '{definition.Name}'.";
                if (!sameField && !sortById && composite is null && (matchedTotal ?? 0) > spec.Limit && !filterIsRootJson && !sortIsRootJson)
                {
                    var comp = BuildIndexSuggestion(definition.Name, [filterField, sortField], existingNames);
                    recommendations.Add(new ExplorerRecommendation(
                        ExplorerRecommendationKind.CompositeIndex,
                        DashboardTones.Info,
                        $"Consider composite index ({filterField}, {sortField}) for ordered IN pages",
                        $"Index {DescribeIndex(filterIndex)} seeks each IN value, while ordering across matches by '{sortField}' can require a sort step.",
                        $"Create composite index '{comp.IndexName}' on ({comp.FieldsText}) if this IN + sort shape runs on large match sets.",
                        comp,
                        BuildCreateIndexSnippet(comp),
                        definition.Name));
                }

                return;
            }

            pathLabel = sortIndex is not null ? "Full scan (sort-ordered)" : "Scan + temp sort";
            pathTone = DashboardTones.Warn;
            matchedIndex = sortIndex is not null ? DescribeIndex(sortIndex) : null;
            planSummary = $"No index leads with '{filterField}', so the 'in' filter scans '{definition.Name}'.";
            if (filterIsRootJson)
            {
                recommendations.Add(RootJsonFilterRecommendation(definition.Name, filterField));
                return;
            }

            var fields = !sameField && !sortById && !sortIsRootJson
                ? (IReadOnlyList<string>)[filterField, sortField]
                : [filterField];
            var suggested = BuildIndexSuggestion(definition.Name, fields, existingNames);
            recommendations.Add(new ExplorerRecommendation(
                fields.Count > 1 ? ExplorerRecommendationKind.CompositeIndex : ExplorerRecommendationKind.Index,
                DashboardTones.Warn,
                fields.Count > 1 ? $"Add index ({filterField}, {sortField}) for IN filter" : $"Add index on '{filterField}' for IN filter",
                $"Membership filter '{filterField} (in)' scans '{definition.Name}' without a leading index on '{filterField}'.",
                $"Create index '{suggested.IndexName}' on ({suggested.FieldsText}) so each value in the list uses an index lookup.",
                suggested,
                BuildCreateIndexSnippet(suggested),
                definition.Name));
            return;
        }

        if (op is "gt" or "gte" or "lt" or "lte")
        {
            if (filterIndex is not null)
            {
                if (sameField || sortById)
                {
                    pathLabel = "Indexed range scan";
                    pathTone = DashboardTones.Ok;
                    matchedIndex = DescribeIndex(filterIndex);
                    planSummary = $"Index range scan on {DescribeIndex(filterIndex)} satisfies both '{filterField} ({op})' and '{sortField}' ordering.";
                    return;
                }

                var largeSort = (matchedTotal ?? 0) > spec.Limit || (observedDuration is { TotalMilliseconds: >= SlowSortDurationMs });
                pathLabel = "Range scan + sort";
                pathTone = largeSort ? DashboardTones.Info : DashboardTones.Ok;
                matchedIndex = DescribeIndex(filterIndex);
                planSummary = $"Index range scan on {DescribeIndex(filterIndex)} narrows rows, then the database sorts matched rows by '{sortField}'.";
                if (largeSort)
                {
                    recommendations.Add(new ExplorerRecommendation(
                        ExplorerRecommendationKind.Schema,
                        DashboardTones.Info,
                        $"Range filter on '{filterField}' cannot share index order with sort on '{sortField}'",
                        $"An index range scan ({op}) stops prefix sort elimination for a second field, so the database sorts the matched subset by '{sortField}'.",
                        $"If ordering by '{filterField}' fits the use case, sort by '{filterField}' to eliminate the temporary sort step."));
                }

                return;
            }

            pathLabel = sortIndex is not null ? "Full scan (sort-ordered)" : "Scan + temp sort";
            pathTone = DashboardTones.Warn;
            matchedIndex = sortIndex is not null ? DescribeIndex(sortIndex) : null;
            planSummary = $"No index leads with '{filterField}', so the range filter ({op}) scans '{definition.Name}'.";
            if (filterIsRootJson)
            {
                recommendations.Add(RootJsonFilterRecommendation(definition.Name, filterField));
                return;
            }

            var rangeIndex = BuildIndexSuggestion(definition.Name, [filterField], existingNames);
            recommendations.Add(new ExplorerRecommendation(
                ExplorerRecommendationKind.Index,
                DashboardTones.Warn,
                $"Add index on '{filterField}' for range queries",
                $"Range filter '{filterField} ({op})' currently scans '{definition.Name}'.{(sameField ? " Indexing it also eliminates the temporary sort." : $" Note: a range predicate on '{filterField}' still requires sorting matched rows by '{sortField}'.")}",
                $"Create index '{rangeIndex.IndexName}' on ({rangeIndex.FieldsText}) in Schema.",
                rangeIndex,
                BuildCreateIndexSnippet(rangeIndex),
                definition.Name));
            return;
        }

        if (op is "contains" or "iContains" or "startsWith")
        {
            pathLabel = sortIndex is not null ? "Full scan (sort-ordered)" : "Scan + temp sort";
            pathTone = DashboardTones.Warn;
            matchedIndex = sortIndex is not null ? DescribeIndex(sortIndex) : null;
            var scanKind = op switch
            {
                "contains" => "a case-sensitive substring scan",
                "iContains" => "a case-insensitive substring scan",
                _ => "a prefix scan",
            };
            planSummary = $"Operator '{op}' runs {scanKind} on '{filterField}', which cannot use a standard index seek.";
            var fieldDef = definition.Fields.FirstOrDefault(f => string.Equals(f.Name, filterField, StringComparison.Ordinal));
            var needsSearchableFlag = definition.Mode == CollectionMode.Schema && fieldDef is { Type: FieldType.Text, Searchable: false };
            var action = needsSearchableFlag
                ? $"Enable Searchable on '{filterField}' (in Schema) and use full-text search for tokenized text matching. Do not add a standard field index for '{op}'."
                : $"Use full-text search backed by the full-text search index for tokenized text queries instead of scanning every row with '{op}'. Adding a standard field index will not accelerate '{op}'.";
            recommendations.Add(new ExplorerRecommendation(
                ExplorerRecommendationKind.Search,
                DashboardTones.Warn,
                $"'{op}' on '{filterField}' scans rows — use full-text search for text matching",
                $"Operator '{op}' performs {scanKind}, which prevents the database from using an index on '{filterField}'.",
                action,
                SdkSnippet: BuildSearchSnippet(definition.Name, spec.Limit),
                TargetCollection: needsSearchableFlag ? definition.Name : null));

            if (sortIndex is null && !sortIsRootJson)
            {
                var sortSuggestion = BuildIndexSuggestion(definition.Name, [sortField], existingNames);
                recommendations.Add(new ExplorerRecommendation(
                    ExplorerRecommendationKind.Index,
                    DashboardTones.Info,
                    $"Index sort field '{sortField}' for early-exit scans",
                    $"Because '{op}' scans rows, an index on '{sortField}' lets the database read in sort order and stop as soon as {spec.Limit} matches are found.",
                    $"Create index '{sortSuggestion.IndexName}' on ({sortSuggestion.FieldsText}) if you keep this filter with a small Limit.",
                    sortSuggestion,
                    BuildCreateIndexSnippet(sortSuggestion),
                    definition.Name));
            }

            return;
        }

        pathLabel = sortIndex is not null ? "Full scan (sort-ordered)" : "Scan + temp sort";
        pathTone = DashboardTones.Info;
        matchedIndex = sortIndex is not null ? DescribeIndex(sortIndex) : null;
        planSummary = $"Operator '{op}' on '{filterField}' does not narrow to a bounded index range, so the database scans rows{(sortIndex is not null ? $" in {DescribeIndex(sortIndex)} order" : string.Empty)}.";
        recommendations.Add(new ExplorerRecommendation(
            ExplorerRecommendationKind.Schema,
            DashboardTones.Info,
            $"'{op}' on '{filterField}' cannot use an index seek",
            $"Negation and non-null checks ('{op}') typically match a large portion of the collection and cannot seek via an index prefix.",
            "Prefer positive 'eq' or 'in' predicates on an indexed field when possible, or pair with an indexed sort field and small Limit for early exit."));
    }

    private static void AnalyzeIncludes(
        ExplorerQuerySpec spec,
        CollectionDefinition definition,
        IReadOnlyList<CollectionDefinition> collections,
        List<ExplorerRecommendation> recommendations)
    {
        if (spec.Include.Count == 0)
        {
            return;
        }

        var byName = collections.ToDictionary(static c => c.Name, StringComparer.Ordinal);
        var checkedTargets = new HashSet<string>(StringComparer.Ordinal);
        foreach (var includeName in spec.Include)
        {
            if (ResolveRelation(definition, includeName, byName) is not { } resolved)
            {
                continue;
            }

            if (!byName.TryGetValue(resolved.TargetCollection, out var targetSchema))
            {
                continue;
            }

            var targetIndexes = BuildEffectiveIndexes(targetSchema, liveIndexes: null);
            if (FindLeadingIndex(targetIndexes, resolved.TargetField) is not null)
            {
                continue;
            }

            var dedupeKey = $"{targetSchema.Name}\u001f{resolved.TargetField}";
            if (!checkedTargets.Add(dedupeKey))
            {
                continue;
            }

            var targetNames = CollectIndexNames(targetSchema, liveIndexes: null);
            var suggestion = BuildIndexSuggestion(targetSchema.Name, [resolved.TargetField], targetNames);
            recommendations.Add(new ExplorerRecommendation(
                ExplorerRecommendationKind.RelationIndex,
                DashboardTones.Warn,
                $"Index '{targetSchema.Name}.{resolved.TargetField}' for included relation '{includeName}'",
                $"Hydrating include '{includeName}' queries '{targetSchema.Name}' with '{resolved.TargetField} IN (...)', which currently scans '{targetSchema.Name}'.",
                $"Create index '{suggestion.IndexName}' on '{targetSchema.Name}' ({suggestion.FieldsText}) in Schema.",
                suggestion,
                BuildCreateIndexSnippet(suggestion),
                targetSchema.Name));
        }

        if (spec.Limit >= IncludeHighLimitThreshold)
        {
            recommendations.Add(new ExplorerRecommendation(
                ExplorerRecommendationKind.Pagination,
                DashboardTones.Info,
                $"Keep Limit bounded when hydrating {spec.Include.Count} included {(spec.Include.Count == 1 ? "relation" : "relations")}",
                $"Hydrating relations across {spec.Limit} parent documents per page multiplies embedded document work toward TerraScale's 64 MiB per-request include budget.",
                "Use smaller page limits (for example 25–50) and per-include limits in production API queries."));
        }
    }

    private static void AnalyzePagination(
        ExplorerState state,
        ExplorerQuerySpec spec,
        CollectionDefinition definition,
        List<ExplorerRecommendation> recommendations)
    {
        if (spec.Offset <= 0)
        {
            return;
        }

        if (state.IsSearch)
        {
            if (spec.Offset >= DeepOffsetThreshold)
            {
                recommendations.Add(new ExplorerRecommendation(
                    ExplorerRecommendationKind.Pagination,
                    DashboardTones.Warn,
                    $"Deep search offset ({DashboardFormat.Count(spec.Offset)}) scans and discards prior matches",
                    $"Offset {DashboardFormat.Count(spec.Offset)} evaluates and skips {DashboardFormat.Count(spec.Offset)} ranked rows before returning {spec.Limit} items.",
                    "Tighten the search terms or add a selective filter instead of paging deep into full-text results."));
            }

            return;
        }

        var isDeep = spec.Offset >= DeepOffsetThreshold;
        recommendations.Add(new ExplorerRecommendation(
            ExplorerRecommendationKind.Pagination,
            isDeep ? DashboardTones.Warn : DashboardTones.Info,
            isDeep
                ? $"Deep OFFSET ({DashboardFormat.Count(spec.Offset)}) slows down pagination"
                : $"Use cursor pagination instead of OFFSET {DashboardFormat.Count(spec.Offset)} in production",
            $"OFFSET {DashboardFormat.Count(spec.Offset)} walks and discards {DashboardFormat.Count(spec.Offset)} rows on every request and disables the zero-offset fast path.",
            "Pass page.NextCursor to Query().After(cursor) for O(log N) keyset pagination, and set IncludeTotal(false) when exact total counts are not needed.",
            SdkSnippet: BuildCursorSnippet(definition.Name, spec)));
    }

    private static void AnalyzeHybridExtras(
        ExplorerState state,
        ExplorerQuerySpec spec,
        CollectionDefinition definition,
        List<ExplorerRecommendation> recommendations)
    {
        if (definition.Mode != CollectionMode.Hybrid)
        {
            return;
        }

        var candidates = new List<string>(2);
        if (state.FilterField.Length > 0 && IsHybridExtraField(definition, state.FilterField))
        {
            candidates.Add(state.FilterField);
        }

        if (!state.IsSearch
            && IsHybridExtraField(definition, spec.Sort.Field)
            && !candidates.Contains(spec.Sort.Field, StringComparer.Ordinal))
        {
            candidates.Add(spec.Sort.Field);
        }

        foreach (var field in candidates)
        {
            if (field.Contains('.', StringComparison.Ordinal))
            {
                continue;
            }

            recommendations.Add(new ExplorerRecommendation(
                ExplorerRecommendationKind.Schema,
                DashboardTones.Info,
                $"Promote unindexed field '{field}' to a typed schema field",
                $"'{field}' is an unindexed field on Hybrid collection '{definition.Name}', so queries extract it from dynamic JSON storage and cannot use the compiled simple-query fast path.",
                $"Add '{field}' as a typed field in Databases → Schema (Hybrid backfills existing values) and index it if queried frequently.",
                TargetCollection: definition.Name));
        }
    }
}
