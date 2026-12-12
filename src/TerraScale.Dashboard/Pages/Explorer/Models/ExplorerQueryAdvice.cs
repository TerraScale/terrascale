using System.Globalization;

namespace TerraScale.Dashboard.Pages.Explorer.Models;

public enum ExplorerIndexKind
{
    PrimaryKey,
    Declared,
    ImplicitUnique,
    ImplicitDefault,
}

public sealed record ExplorerEffectiveIndex(
    string Name,
    IReadOnlyList<string> Fields,
    bool Unique,
    ExplorerIndexKind Kind)
{
    public string KindLabel => Kind switch
    {
        ExplorerIndexKind.PrimaryKey => "primary key",
        ExplorerIndexKind.Declared => Unique ? "declared unique" : "declared",
        ExplorerIndexKind.ImplicitUnique => "unique field",
        ExplorerIndexKind.ImplicitDefault => "engine default",
        _ => "index",
    };

    public string FieldsText => string.Join(", ", Fields);
}

public enum ExplorerRecommendationKind
{
    Index,
    CompositeIndex,
    RelationIndex,
    Search,
    Pagination,
    Schema,
}

public sealed record ExplorerIndexSuggestion(
    string Collection,
    string IndexName,
    IReadOnlyList<string> Fields,
    bool Unique = false)
{
    public string FieldsText => string.Join(", ", Fields);
}

public sealed record ExplorerRecommendation(
    ExplorerRecommendationKind Kind,
    string Tone,
    string Title,
    string Reason,
    string Action,
    ExplorerIndexSuggestion? SuggestedIndex = null,
    string? SdkSnippet = null,
    string? TargetCollection = null)
{
    public string KindLabel => Kind switch
    {
        ExplorerRecommendationKind.Index => "Index",
        ExplorerRecommendationKind.CompositeIndex => "Composite index",
        ExplorerRecommendationKind.RelationIndex => "Relation index",
        ExplorerRecommendationKind.Search => "Full-text search",
        ExplorerRecommendationKind.Pagination => "Pagination",
        ExplorerRecommendationKind.Schema => "Schema",
        _ => "Query",
    };

    public string SeverityLabel => string.Equals(Tone, DashboardTones.Warn, StringComparison.Ordinal) ? "Actionable" : "Tip";
}

public sealed record ExplorerQueryAdvice(
    string PathLabel,
    string PathTone,
    string PlanSummary,
    string ShapeSummary,
    string? MatchedIndex,
    bool FastPathEligible,
    TimeSpan? ObservedDuration,
    long? MatchedTotal,
    int ReturnedItems,
    bool IndexesFromServer,
    IReadOnlyList<ExplorerEffectiveIndex> EffectiveIndexes,
    IReadOnlyList<ExplorerRecommendation> Recommendations)
{
    public bool HasWarnings => Recommendations.Any(static r => string.Equals(r.Tone, DashboardTones.Warn, StringComparison.Ordinal));

    public int WarningCount => Recommendations.Count(static r => string.Equals(r.Tone, DashboardTones.Warn, StringComparison.Ordinal));

    public string DurationText => ObservedDuration is { } elapsed
        ? elapsed.TotalMilliseconds < 1d
            ? "< 1 ms"
            : elapsed.TotalMilliseconds < 1000d
                ? string.Create(CultureInfo.InvariantCulture, $"{elapsed.TotalMilliseconds:0.#} ms")
                : string.Create(CultureInfo.InvariantCulture, $"{elapsed.TotalSeconds:0.00} s")
        : "—";
}
