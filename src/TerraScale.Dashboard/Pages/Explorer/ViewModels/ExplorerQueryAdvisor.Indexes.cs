using System.Globalization;
using System.Text;
using TerraScale.Dashboard.Pages.Explorer.Models;

namespace TerraScale.Dashboard.Pages.Explorer.ViewModels;

public static partial class ExplorerQueryAdvisor
{
    private const int MaxIndexNameLength = 63;

    public static IReadOnlyList<ExplorerEffectiveIndex> BuildEffectiveIndexes(
        CollectionDefinition definition,
        IReadOnlyList<IndexInfo>? liveIndexes)
    {
        ArgumentNullException.ThrowIfNull(definition);
        var list = new List<ExplorerEffectiveIndex>(definition.Indexes.Count + definition.Fields.Count + 2)
        {
            new("id", ["id"], Unique: true, ExplorerIndexKind.PrimaryKey),
        };

        if (liveIndexes is not null)
        {
            foreach (var info in liveIndexes)
            {
                list.Add(new ExplorerEffectiveIndex(
                    info.Name,
                    info.Fields,
                    info.Unique,
                    info.Implicit ? ExplorerIndexKind.ImplicitUnique : ExplorerIndexKind.Declared));
            }
        }
        else
        {
            foreach (var field in definition.Fields)
            {
                if (field.Unique)
                {
                    list.Add(new ExplorerEffectiveIndex($"{field.Name}_unique", [field.Name], Unique: true, ExplorerIndexKind.ImplicitUnique));
                }
            }

            foreach (var index in definition.Indexes)
            {
                list.Add(new ExplorerEffectiveIndex(index.Name, index.Fields, index.Unique, ExplorerIndexKind.Declared));
            }
        }

        if (!LeadsDeclaredIndex(definition, "createdAt"))
        {
            list.Add(new ExplorerEffectiveIndex($"ts_auto.{definition.Name}.created", ["createdAt", "id"], Unique: false, ExplorerIndexKind.ImplicitDefault));
        }

        foreach (var field in definition.Fields)
        {
            if (field.Type == FieldType.Ref && !field.Unique && !LeadsDeclaredIndex(definition, field.Name))
            {
                list.Add(new ExplorerEffectiveIndex($"ts_auto.{definition.Name}.ref.{field.Name}", [field.Name], Unique: false, ExplorerIndexKind.ImplicitDefault));
            }
        }

        return list;
    }

    private static bool LeadsDeclaredIndex(CollectionDefinition definition, string field) =>
        definition.Indexes.Any(index => index.Fields is [var first, ..] && string.Equals(first, field, StringComparison.Ordinal));

    private static ExplorerEffectiveIndex? FindLeadingIndex(IReadOnlyList<ExplorerEffectiveIndex> indexes, string field)
    {
        ExplorerEffectiveIndex? best = null;
        foreach (var index in indexes)
        {
            if (index.Fields is not [var first, ..] || !string.Equals(first, field, StringComparison.Ordinal))
            {
                continue;
            }

            if (best is null || IndexRank(index) < IndexRank(best))
            {
                best = index;
            }
        }

        return best;
    }

    private static ExplorerEffectiveIndex? FindExactUniqueIndex(IReadOnlyList<ExplorerEffectiveIndex> indexes, string field) =>
        indexes.FirstOrDefault(index =>
            index.Unique
            && index.Fields.Count == 1
            && string.Equals(index.Fields[0], field, StringComparison.Ordinal));

    private static ExplorerEffectiveIndex? FindCompositeIndex(IReadOnlyList<ExplorerEffectiveIndex> indexes, string firstField, string secondField)
    {
        foreach (var index in indexes)
        {
            if (index.Fields.Count >= 2
                && string.Equals(index.Fields[0], firstField, StringComparison.Ordinal)
                && string.Equals(index.Fields[1], secondField, StringComparison.Ordinal))
            {
                return index;
            }
        }

        return null;
    }

    private static int IndexRank(ExplorerEffectiveIndex index) => index.Kind switch
    {
        ExplorerIndexKind.PrimaryKey => 0,
        ExplorerIndexKind.ImplicitUnique => 1,
        ExplorerIndexKind.Declared => index.Unique ? 2 : 3,
        ExplorerIndexKind.ImplicitDefault => 4,
        _ => 5,
    };

    private static bool IsSargableOp(string op) => op is "eq" or "in" or "gt" or "gte" or "lt" or "lte" or "isNull";

    private static bool HasSearchableFields(CollectionDefinition definition) =>
        definition.Mode != CollectionMode.Schema || definition.Fields.Any(static field => field.Searchable);

    private static bool IsRootJsonField(CollectionDefinition definition, string fieldPath) =>
        !fieldPath.Contains('.', StringComparison.Ordinal)
        && definition.Fields.Any(field => string.Equals(field.Name, fieldPath, StringComparison.Ordinal) && field.Type == FieldType.Json);

    private static bool IsHybridExtraField(CollectionDefinition definition, string fieldPath)
    {
        if (definition.Mode != CollectionMode.Hybrid || fieldPath is "id" or "createdAt" or "updatedAt")
        {
            return false;
        }

        var dot = fieldPath.IndexOf('.', StringComparison.Ordinal);
        var root = dot >= 0 ? fieldPath[..dot] : fieldPath;
        return !definition.Fields.Any(field => string.Equals(field.Name, root, StringComparison.Ordinal));
    }

    private static bool IsSimpleFastPathEligible(
        ExplorerState state,
        ExplorerQuerySpec spec,
        CollectionDefinition definition,
        IReadOnlyList<ExplorerEffectiveIndex> effectiveIndexes)
    {
        if (definition.Mode == CollectionMode.Schemaless || state.IsSearch || spec.Include.Count > 0 || spec.Offset != 0)
        {
            return false;
        }

        var sortOk = spec.Sort.Field is "id" or "createdAt" or "updatedAt"
            || definition.Fields.Any(f => string.Equals(f.Name, spec.Sort.Field, StringComparison.Ordinal) && f.Type != FieldType.Json);
        if (!sortOk)
        {
            return false;
        }

        if (state.FilterField.Length == 0)
        {
            return true;
        }

        if (state.FilterOp != "eq")
        {
            return false;
        }

        var filterOk = string.Equals(state.FilterField, "id", StringComparison.Ordinal)
            || definition.Fields.Any(f => string.Equals(f.Name, state.FilterField, StringComparison.Ordinal) && f.Type != FieldType.Json);
        return filterOk && FindLeadingIndex(effectiveIndexes, state.FilterField) is not null;
    }

    private static ResolvedRelationTarget? ResolveRelation(
        CollectionDefinition source,
        string relationName,
        IReadOnlyDictionary<string, CollectionDefinition> allCollections)
    {
        foreach (var rel in source.Relations)
        {
            if (string.Equals(rel.Name, relationName, StringComparison.Ordinal) && allCollections.ContainsKey(rel.TargetCollection))
            {
                return new ResolvedRelationTarget(rel.TargetCollection, rel.TargetField);
            }
        }

        foreach (var field in source.Fields)
        {
            if (field.Type != FieldType.Ref || field.RefCollection is not { } target || !allCollections.ContainsKey(target))
            {
                continue;
            }

            var inferred = field.Name.EndsWith("Id", StringComparison.Ordinal) && field.Name.Length > 2
                ? field.Name[..^2]
                : field.Name.EndsWith("_id", StringComparison.Ordinal) && field.Name.Length > 3
                    ? field.Name[..^3]
                    : field.Name;
            if (string.Equals(field.Name, relationName, StringComparison.Ordinal) || string.Equals(inferred, relationName, StringComparison.Ordinal))
            {
                return new ResolvedRelationTarget(target, "id");
            }
        }

        foreach (var candidate in allCollections.Values)
        {
            if (!string.Equals(candidate.Name, relationName, StringComparison.Ordinal))
            {
                continue;
            }

            foreach (var field in candidate.Fields)
            {
                if (field.Type == FieldType.Ref && string.Equals(field.RefCollection, source.Name, StringComparison.Ordinal))
                {
                    return new ResolvedRelationTarget(candidate.Name, field.Name);
                }
            }
        }

        return null;
    }

    private static HashSet<string> CollectIndexNames(CollectionDefinition definition, IReadOnlyList<IndexInfo>? liveIndexes)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var index in definition.Indexes)
        {
            names.Add(index.Name);
        }

        if (liveIndexes is not null)
        {
            foreach (var info in liveIndexes)
            {
                names.Add(info.Name);
            }
        }

        return names;
    }

    private static ExplorerIndexSuggestion BuildIndexSuggestion(
        string collection,
        IReadOnlyList<string> fields,
        HashSet<string> existingNames)
    {
        var name = SuggestIndexName(fields, existingNames);
        return new ExplorerIndexSuggestion(collection, name, fields);
    }

    private static string SuggestIndexName(IReadOnlyList<string> fields, HashSet<string> existingNames)
    {
        var sb = new StringBuilder("by");
        foreach (var field in fields)
        {
            sb.Append('_');
            AppendSnakeCase(sb, field);
        }

        var baseName = sb.ToString();
        if (baseName.Length > MaxIndexNameLength)
        {
            baseName = baseName[..MaxIndexNameLength].TrimEnd('_');
        }

        if (baseName.Length < 3)
        {
            baseName = "by_query";
        }

        if (existingNames.Add(baseName))
        {
            return baseName;
        }

        for (var suffix = 2; suffix < 1000; suffix++)
        {
            var tail = $"_{suffix.ToString(CultureInfo.InvariantCulture)}";
            var maxPrefix = MaxIndexNameLength - tail.Length;
            var candidate = (baseName.Length > maxPrefix ? baseName[..maxPrefix].TrimEnd('_') : baseName) + tail;
            if (existingNames.Add(candidate))
            {
                return candidate;
            }
        }

        return baseName;
    }

    private static void AppendSnakeCase(StringBuilder sb, string value)
    {
        var lastUnderscore = sb.Length > 0 && sb[^1] == '_';
        foreach (var ch in value)
        {
            if (char.IsAsciiLetterUpper(ch))
            {
                if (!lastUnderscore)
                {
                    sb.Append('_');
                }

                sb.Append(char.ToLowerInvariant(ch));
                lastUnderscore = false;
            }
            else if (char.IsAsciiLetterLower(ch) || char.IsAsciiDigit(ch))
            {
                sb.Append(ch);
                lastUnderscore = false;
            }
            else if (!lastUnderscore)
            {
                sb.Append('_');
                lastUnderscore = true;
            }
        }

        while (sb.Length > 0 && sb[^1] == '_')
        {
            sb.Length--;
        }
    }

    private static ExplorerRecommendation RootJsonFilterRecommendation(string collection, string field) =>
        new(
            ExplorerRecommendationKind.Schema,
            DashboardTones.Warn,
            $"Filter a nested path instead of root JSON field '{field}'",
            $"'{field}' is a JSON column, so comparing the entire serialized object scans '{collection}'.",
            $"Filter on a nested scalar path such as '{field}.key' and create an expression index on that path.",
            TargetCollection: collection);

    private static string DescribeIndex(ExplorerEffectiveIndex index) =>
        index.Kind switch
        {
            ExplorerIndexKind.PrimaryKey => "id (primary key)",
            ExplorerIndexKind.ImplicitDefault => $"{index.FieldsText} (default index)",
            ExplorerIndexKind.ImplicitUnique => $"{index.Name} (unique field)",
            _ => $"{index.Name} ({index.FieldsText})",
        };

    private static string BuildShapeSummary(ExplorerState state, ExplorerQuerySpec spec)
    {
        var parts = new List<string>(5);
        if (state.IsSearch)
        {
            parts.Add("search: full-text search");
        }

        if (state.FilterField.Length > 0)
        {
            parts.Add(state.IsFieldComparison
                ? $"filter: {state.FilterField} ({state.FilterOp}) field {state.FilterValue}"
                : $"filter: {state.FilterField} ({state.FilterOp})");
        }

        if (!state.IsSearch)
        {
            parts.Add($"sort: {(spec.Sort.Direction == SortDirection.Desc ? "-" : string.Empty)}{spec.Sort.Field}");
        }

        if (spec.Include.Count > 0)
        {
            parts.Add($"include: {string.Join(", ", spec.Include)}");
        }

        parts.Add(spec.Offset > 0
            ? string.Create(CultureInfo.InvariantCulture, $"limit: {spec.Limit} · offset: {spec.Offset}")
            : string.Create(CultureInfo.InvariantCulture, $"limit: {spec.Limit}"));

        return string.Join(" · ", parts);
    }

    private static string BuildCreateIndexSnippet(ExplorerIndexSuggestion suggestion)
    {
        var fields = string.Join(", ", suggestion.Fields.Select(static f => $"\"{f}\""));
        return $"await db.Collection(\"{suggestion.Collection}\").CreateIndexAsync(\"{suggestion.IndexName}\", [{fields}]);";
    }

    private static string BuildSearchSnippet(string collection, int limit) =>
        string.Create(CultureInfo.InvariantCulture, $"await db.Collection(\"{collection}\").Search(\"<query>\").Limit({limit}).RunAsync();");

    private static string BuildCursorSnippet(string collection, ExplorerQuerySpec spec)
    {
        var sortCall = spec.Sort.Direction == SortDirection.Desc
            ? $".SortByDesc(\"{spec.Sort.Field}\")"
            : $".SortBy(\"{spec.Sort.Field}\")";
        return string.Create(
            CultureInfo.InvariantCulture,
            $"await db.Collection(\"{collection}\").Query(){sortCall}.Limit({spec.Limit}).After(page.NextCursor).IncludeTotal(false).RunAsync();");
    }

    private readonly record struct ResolvedRelationTarget(string TargetCollection, string TargetField);
}
