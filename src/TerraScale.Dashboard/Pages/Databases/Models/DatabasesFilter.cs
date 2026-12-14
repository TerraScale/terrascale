namespace TerraScale.Dashboard.Pages.Databases.Models;

public static class DatabasesFilter
{
    public const string TableId = "databases-table";
    public const string TierSignal = "_dbFilterTier";
    public const string RegionSignal = "_dbFilterRegion";
    public const string ActivitySignal = "_dbFilterActivity";

    public const string Active = "active";
    public const string Idle = "idle";
    public const string Errors = "errors";

    private static readonly string Rows = $"[...document.querySelectorAll({DashboardJson.JsString($"#{TableId} tbody tr[data-database]")})]";

    public static readonly string Signals = DashboardResponses.Signals(new Dictionary<string, object?>(StringComparer.Ordinal)
    {
        [TierSignal] = string.Empty,
        [RegionSignal] = string.Empty,
        [ActivitySignal] = string.Empty,
    });

    public static readonly string Any =
        $"(${TierSignal} !== '' || ${RegionSignal} !== '' || ${ActivitySignal} !== '')";

    public static readonly string Show = Matches("el");

    public static readonly string NoMatches = $"{Any} && !{Rows}.some(row => {Matches("row")})";

    public static readonly string Count = $"'Showing ' + {Rows}.filter(row => {Matches("row")}).length + ' of ' + {Rows}.length";

    public static readonly string Clear = $"${TierSignal} = ''; ${RegionSignal} = ''; ${ActivitySignal} = ''";

    public static string Activity(DirectoryRow card)
    {
        ArgumentNullException.ThrowIfNull(card);
        if (!card.HasTraffic)
        {
            return string.Empty;
        }

        var state = card.Requests > 0 ? Active : Idle;
        return card.ErrorRate > 0 ? $"{state} {Errors}" : state;
    }

    public static string RegionCodes(DatabaseInfo database)
    {
        ArgumentNullException.ThrowIfNull(database);
        return database.Regions is { Count: > 0 } regions
            ? string.Join(' ', regions.Select(static region => region.ToLowerInvariant()))
            : string.Empty;
    }

    private static string Matches(string row) =>
        $"((!${TierSignal} || {row}.dataset.tier === ${TierSignal})"
        + $" && (!${RegionSignal} || (' ' + ({row}.dataset.regions || '') + ' ').includes(' ' + ${RegionSignal} + ' '))"
        + $" && (!${ActivitySignal} || (' ' + ({row}.dataset.activity || '') + ' ').includes(' ' + ${ActivitySignal} + ' ')))";
}
