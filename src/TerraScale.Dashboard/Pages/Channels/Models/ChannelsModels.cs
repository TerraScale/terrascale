using TerraScale.Dashboard.Pages.Databases.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Channels.Models;

public static class ChannelsRoutes
{
    public const string Key = DashboardTabs.ChannelsKey;
    public const string StreamPath = "/_/app/channels/stream";
    public const string DefaultRange = "24h";
    public static readonly IReadOnlyList<string> Ranges = ["1h", "24h", "7d", "30d"];

    public static string NormalizeRange(string? raw) =>
        raw is { Length: > 0 } value && Ranges.Contains(value, StringComparer.Ordinal) ? value : DefaultRange;

    public static string PageUrl(string projectId, string? database = null, string? range = null)
    {
        var baseUrl = DashboardTabs.PageUrl(Key, projectId);
        var parts = new List<string>(2);
        if (database is { Length: > 0 } db)
        {
            parts.Add($"db={Uri.EscapeDataString(db)}");
        }

        if (range is { Length: > 0 } r && r != DefaultRange)
        {
            parts.Add($"range={Uri.EscapeDataString(r)}");
        }

        return parts.Count == 0 ? baseUrl : $"{baseUrl}{(baseUrl.Contains('?') ? '&' : '?')}{string.Join('&', parts)}";
    }

    public static string StreamUrl(string projectId, string? database = null, string? range = null)
    {
        var parts = new List<string>(3) { $"project={Uri.EscapeDataString(projectId)}" };
        if (database is { Length: > 0 } db)
        {
            parts.Add($"db={Uri.EscapeDataString(db)}");
        }

        if (range is { Length: > 0 } r && r != DefaultRange)
        {
            parts.Add($"range={Uri.EscapeDataString(r)}");
        }

        return $"{StreamPath}?{string.Join('&', parts)}";
    }
}

public sealed record ChannelDirectoryRow(
    string Database,
    string Name,
    int Subscribers,
    int Present,
    long Published)
{
    public bool Active => Subscribers > 0 || Present > 0;
}

public sealed record ChannelsTrafficSummary(
    long Requests,
    long Errors,
    long BytesOut)
{
    public double ErrorRate => Requests > 0 ? (double)Errors / Requests : 0d;
}

public sealed record ChannelsTabModel(
    string ProjectId,
    string Range,
    string? Database,
    IReadOnlyList<string> Databases,
    IReadOnlyList<ChannelDirectoryRow> Channels,
    ChannelsTrafficSummary? Traffic,
    DashboardError? Error,
    DateTimeOffset LoadedAt)
{
    public long TotalSubscribers => Channels.Sum(static c => (long)c.Subscribers);
    public long TotalPresent => Channels.Sum(static c => (long)c.Present);
    public long TotalPublished => Channels.Sum(static c => c.Published);
    public int ActiveCount => Channels.Count(static c => c.Active);
    public string StreamUrl => ChannelsRoutes.StreamUrl(ProjectId, Database, Range);
}
