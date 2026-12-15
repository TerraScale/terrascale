using System.Globalization;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Databases.Models;

public sealed record SchemaSelectorPreview(
    SchemaRolloutJobRequest Request,
    IReadOnlyList<DatabaseDirectoryEntry> Sample,
    long? Total,
    bool More,
    DashboardError? Error)
{
    public long Matched => Total ?? Sample.Count;

    public int UpToDate => Sample.Count(entry => entry.Database.Tenant is { } binding
        && binding.Version >= Request.Version
        && string.Equals(binding.Template, Request.Template, StringComparison.Ordinal));
}

public sealed record SchemaJobsView(
    IReadOnlyList<SchemaRolloutJob> Items,
    string? NextCursor,
    SchemaSelectorPreview? Selector,
    DashboardError? Error)
{
    public bool Watching => Items.Any(static job => SchemaJobStateNames.Active(job.State));
}

public static class SchemaJobStateNames
{
    public const string Queued = "queued";
    public const string Running = "running";
    public const string Paused = "paused";
    public const string Completed = "completed";
    public const string Failed = "failed";

    public static bool Active(string state) => state is Queued or Running;

    public static bool CanPause(SchemaRolloutJob job) => Active(job.State);

    public static bool CanResume(SchemaRolloutJob job) => job.State == Paused;

    public static bool CanRetry(SchemaRolloutJob job) => job.Failed > 0 && job.State is Completed or Failed or Paused;

    public static bool CanApply(SchemaRolloutJob job) => job.Selector.Preview && job.State == Completed && job.Applied + job.Pending > 0;

    public static string Label(string state) => state switch
    {
        Queued => "Queued",
        Running => "Running",
        Paused => "Paused",
        Completed => "Completed",
        Failed => "Failed",
        string => state,
    };

    public static string Tone(string state) => state switch
    {
        Queued => DashboardTones.Muted,
        Running => DashboardTones.Info,
        Paused => DashboardTones.Warn,
        Completed => DashboardTones.Ok,
        Failed => DashboardTones.Danger,
        string => DashboardTones.Muted,
    };
}

public static class SchemaJobText
{
    public static string Mode(SchemaRolloutJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        return job.Selector.Preview ? "Preview" : "Apply";
    }

    public static string Target(SchemaRolloutJobRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return $"{request.Template} v{request.Version.ToString(CultureInfo.InvariantCulture)}";
    }

    public static string Scope(SchemaRolloutJobRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var parts = new List<string>(4)
        {
            request.FromVersion is { } from ? $"on v{from.ToString(CultureInfo.InvariantCulture)}" : $"bound to {request.Template}",
        };
        if (request.Environment is { Length: > 0 } environment)
        {
            parts.Add($"env {environment}");
        }

        if (request.Service is { Length: > 0 } service)
        {
            parts.Add($"service {service}");
        }

        if (request.Name is { Length: > 0 } name)
        {
            parts.Add($"name {name}*");
        }

        return string.Join(" · ", parts);
    }

    public static string Counts(SchemaRolloutJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        var applied = job.Selector.Preview ? "ready" : "applied";
        var parts = new (long Count, string Label)[]
        {
            (job.Applied, applied),
            (job.Pending, "on first write"),
            (job.Blocked, "need review"),
            (job.Failed, "failed"),
        };
        var shown = parts.Where(static part => part.Count > 0).Select(static part => $"{DashboardFormat.Count(part.Count)} {part.Label}").ToArray();
        return shown.Length == 0 ? "Nothing processed yet" : string.Join(" · ", shown);
    }

    public static string Share(long count, long processed) =>
        processed <= 0 ? "0%" : (count * 100.0 / processed).ToString("0.###", CultureInfo.InvariantCulture) + "%";

    public static string Abbreviated(string id) => id.Length <= 12 ? id : id[..12];
}
