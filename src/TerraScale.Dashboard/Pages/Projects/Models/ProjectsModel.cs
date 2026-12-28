using System.Collections.Frozen;
using System.Globalization;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Projects.Models;

public sealed record ProjectMetrics(int DatabaseCount, IReadOnlyList<string> Regions, bool AtLeast = false, string? Breakdown = null)
{
    public static string? DatabaseBreakdown(DatabaseCapacity capacity, bool platform)
    {
        ArgumentNullException.ThrowIfNull(capacity);
        if (capacity is not { Standard: { } shared, Tenant: > 0 and var tenant })
        {
            return null;
        }

        var label = platform && capacity.Personal == tenant ? "personal" : "tenant";
        return $"{DashboardFormat.Count(shared)} shared · {DashboardFormat.Count(tenant)} {label}";
    }
}

public sealed record ProjectsModel(
    IReadOnlyList<ProjectInfo> Projects,
    string? ActiveProjectId,
    DashboardError? Error,
    DateTimeOffset RenderedAt,
    DashboardLiveEvent? LastEvent)
{
    public IReadOnlyDictionary<string, ProjectMetrics> Metrics { get; init; } =
        FrozenDictionary<string, ProjectMetrics>.Empty;

    public AccountSummary? Summary { get; init; }

    public ProjectTransferList? Transfers { get; init; }

    public bool MetricsTruncated { get; init; }

    public ProjectInfo? Active => Projects.FirstOrDefault(p => string.Equals(p.Id, ActiveProjectId, StringComparison.Ordinal));

    public string ActionUrl(string action) => ProjectsRoutes.ActionUrl(action, ActiveProjectId);

    public bool Filterable => Projects.Count > 1;

    public string CreateBusy => DashboardBusy.Signal(ActionUrl("create"));

    public string SeedBusy => DashboardBusy.Signal(ActionUrl("seed-starter"));

    public string RenameBusy => DashboardBusy.Signal(ActionUrl("rename"));

    public string TransferBusy => DashboardBusy.Signal(ActionUrl("transfer"));

    public int OwnedCount => Projects.Count(IsOwner);

    public int SharedCount => Projects.Count - OwnedCount;

    public int TotalDatabases => Metrics.Values.Sum(static item => item.DatabaseCount);

    public bool TotalDatabasesAtLeast => MetricsTruncated || Metrics.Values.Any(static item => item.AtLeast);

    public bool HasDatabaseMetrics => Projects.Count == 0 || Metrics.Count > 0;

    public string TotalDatabasesDisplay =>
        !HasDatabaseMetrics
            ? "—"
            : TotalDatabasesAtLeast
                ? $"{DashboardFormat.Count(TotalDatabases)}+"
                : DashboardFormat.Count(TotalDatabases);

    public int DistinctRegionCount =>
        Metrics.Values
            .SelectMany(static item => item.Regions)
            .Distinct(StringComparer.Ordinal)
            .Count();

    public string DatabaseMetaDisplay
    {
        get
        {
            if (Projects.Count == 0)
            {
                return "Create a project to provision databases";
            }

            if (!HasDatabaseMetrics)
            {
                return "Database metrics unavailable";
            }

            if (TotalDatabases == 0)
            {
                return "Seed starter demo or create a database";
            }

            var regionCount = DistinctRegionCount;
            if (regionCount == 0)
            {
                return MetricsTruncated ? "Sampled; some projects unavailable" : "Across your workspace";
            }

            var regionText = regionCount == 1 ? "1 region" : $"{DashboardFormat.Count(regionCount)} regions";
            return TotalDatabasesAtLeast ? $"Sampled across {regionText}" : $"Across {regionText}";
        }
    }

    public string PlanNameDisplay =>
        Summary is { PlanName.Length: > 0 } summary ? summary.PlanName : "Plan unavailable";

    public string PlanStatusLabel
    {
        get
        {
            if (Summary is null)
            {
                return "Status unavailable";
            }

            if (Summary.IsPaymentIncomplete)
            {
                return "Payment not finished";
            }

            if (string.Equals(Summary.SubscriptionStatus, "unpaid", StringComparison.Ordinal))
            {
                return "Unpaid";
            }

            if (Summary.IsPastDue)
            {
                return "Past due";
            }

            if (Summary.CancelAtPeriodEnd)
            {
                return "Canceling";
            }

            return Summary.SubscriptionStatus.ToUpperInvariant() switch
            {
                "" or "ACTIVE" or "TRIALING" => "Active",
                "CANCELED" => "Canceled",
                "UNPAID" or "INCOMPLETE" or "INCOMPLETE_EXPIRED" => "Action needed",
                _ => Summary.SubscriptionStatus,
            };
        }
    }

    public string PlanStatusTone
    {
        get
        {
            if (Summary is null)
            {
                return DashboardTones.Muted;
            }

            if (Summary.IsPaymentIncomplete)
            {
                return DashboardTones.Warn;
            }

            if (string.Equals(Summary.SubscriptionStatus, "unpaid", StringComparison.Ordinal))
            {
                return DashboardTones.Danger;
            }

            if (Summary.IsPastDue)
            {
                return DashboardTones.Danger;
            }

            if (Summary.CancelAtPeriodEnd)
            {
                return DashboardTones.Warn;
            }

            return Summary.SubscriptionStatus.ToUpperInvariant() switch
            {
                "" or "ACTIVE" or "TRIALING" => DashboardTones.Ok,
                "CANCELED" => DashboardTones.Muted,
                _ => DashboardTones.Warn,
            };
        }
    }

    public string PlanDetailDisplay
    {
        get
        {
            if (Summary is null)
            {
                return SharedCount > 0
                    ? "Covers owned projects; shared projects use their owner’s plan"
                    : "Covers all projects you own";
            }

            if (Summary.IsPaymentIncomplete)
            {
                return "Finish payment in Billing";
            }

            if (string.Equals(Summary.SubscriptionStatus, "unpaid", StringComparison.Ordinal))
            {
                return "Pay the overdue invoice in Billing";
            }

            if (Summary.IsPastDue)
            {
                return "Update payment method in billing";
            }

            if (Summary.CancelAtPeriodEnd && Summary.CurrentPeriodEnd is { } endsAt)
            {
                return $"Ends {endsAt.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}";
            }

            return SharedCount > 0
                ? "Covers owned projects; shared projects use their owner’s plan"
                : "Covers all projects you own";
        }
    }

    public string DatabaseSummaryOf(ProjectInfo project)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (!Metrics.TryGetValue(project.Id, out var metric))
        {
            return "—";
        }

        if (metric.Breakdown is { } breakdown)
        {
            return $"{DashboardFormat.Count(metric.DatabaseCount)} databases · {breakdown}";
        }

        return metric.AtLeast
            ? $"{DashboardFormat.Count(metric.DatabaseCount)}+ databases"
            : metric.DatabaseCount == 1
                ? "1 database"
                : $"{DashboardFormat.Count(metric.DatabaseCount)} databases";
    }

    public string RegionSummaryOf(ProjectInfo project)
    {
        ArgumentNullException.ThrowIfNull(project);
        if (!Metrics.TryGetValue(project.Id, out var metric))
        {
            return "—";
        }

        if (metric.Regions.Count == 0)
        {
            return metric.DatabaseCount == 0 ? "None yet" : "Default";
        }

        return string.Join(", ", metric.Regions);
    }

    public string FilterTextOf(ProjectInfo project)
    {
        ArgumentNullException.ThrowIfNull(project);
        var regions = Metrics.TryGetValue(project.Id, out var metric) && metric.Regions.Count > 0
            ? string.Join(' ', metric.Regions)
            : null;
        return DashboardFilter.Text(
            project.Name,
            project.Id,
            RoleOf(project),
            project.IsPersonal ? "personal" : "team",
            regions);
    }

    public static bool IsOwner(ProjectInfo project)
    {
        ArgumentNullException.ThrowIfNull(project);
        return string.Equals(project.Role, ProjectRoles.Owner, StringComparison.Ordinal);
    }

    public static string RoleOf(ProjectInfo project)
    {
        ArgumentNullException.ThrowIfNull(project);
        return project.Role is { Length: > 0 } role ? role : "—";
    }

    public static bool CanEditProject(ProjectInfo project) => IsOwner(project) && !project.IsPlatform;

    public static string KindOf(ProjectInfo project)
    {
        ArgumentNullException.ThrowIfNull(project);
        return project.IsPlatform ? "Platform" : project.IsPersonal ? "Personal" : "Team";
    }

    public static bool CanCreateDatabase(ProjectInfo project)
    {
        ArgumentNullException.ThrowIfNull(project);
        return project.Role is ProjectRoles.Owner or ProjectRoles.Admin or ProjectRoles.Member;
    }

    public static bool CanManageKeys(ProjectInfo project)
    {
        ArgumentNullException.ThrowIfNull(project);
        return !project.IsPlatform && project.Role is ProjectRoles.Owner or ProjectRoles.Admin;
    }

    public bool IsActive(ProjectInfo project)
    {
        ArgumentNullException.ThrowIfNull(project);
        return string.Equals(project.Id, ActiveProjectId, StringComparison.Ordinal);
    }
}
