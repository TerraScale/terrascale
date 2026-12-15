namespace TerraScale.Dashboard.Pages.Containers.Models;

public static class ContainerRolloutStates
{
    public const string None = "none";
    public const string Pending = "pending";
    public const string Applying = "applying";
    public const string Active = "active";
    public const string Failed = "failed";
    public const string Superseded = "superseded";
}

public static class ContainerUsageHourStates
{
    public const string Final = "final";
    public const string Provisional = "provisional";
    public const string Missing = "missing";
}

public sealed record ContainerReleaseView(
    long Version,
    string Image,
    string Kind,
    long? RollbackOf,
    DateTimeOffset RequestedAt,
    string State,
    string? Detail,
    DateTimeOffset? ObservedAt);

public sealed record ContainerServiceView(
    string Service,
    string Region,
    string Repository,
    long Version,
    ContainerReleaseView? Requested,
    ContainerReleaseView? Active,
    string Rollout,
    IReadOnlyList<ContainerReleaseView> Releases)
{
    public IReadOnlyList<string>? Digests { get; init; }

    public ContainerRegistryView? Registry { get; init; }

    public bool CanDeploy => CanRequest && (Digests is null || Digests.Any(digest => digest != ContainersTabModel.Digest(Active?.Image ?? string.Empty)));

    public string? ManagedInRegion { get; init; }

    public DashboardError? DetailError { get; init; }

    public bool HistoryLoaded { get; init; }

    public bool InProgress => Rollout is ContainerRolloutStates.Pending or ContainerRolloutStates.Applying;

    public bool CanRequest => ManagedInRegion is null && DetailError is null && HistoryLoaded && !InProgress;

    public bool CanRollBackTo(ContainerReleaseView release)
    {
        ArgumentNullException.ThrowIfNull(release);
        return CanRequest
            && Active is { } active
            && release.Image.StartsWith(Repository + "@", StringComparison.Ordinal)
            && (Digests is null || Digests.Contains(ContainersTabModel.Digest(release.Image), StringComparer.Ordinal))
            && release.Version < active.Version
            && release.ObservedAt is not null
            && release.State == ContainerRolloutStates.Superseded
            && release.Detail is null
            && !string.Equals(release.Image, active.Image, StringComparison.Ordinal);
    }
}

public sealed record ContainerRegistryTagView(string Tag, string Digest, long SizeBytes);

public sealed record ContainerRegistryView(
    string Repository,
    long StoredBytes,
    long? LimitBytes,
    IReadOnlyList<ContainerRegistryTagView> Tags)
{
    public double? Ratio => LimitBytes is > 0 ? (double)StoredBytes / LimitBytes.Value : null;
}

public sealed record ContainerReleaseAcceptedView(ContainerServiceView Service, long Version, bool Replayed);

public sealed record ContainerUsageAmountsView(
    long CpuNanos,
    long MemoryByteSeconds,
    long NetTxBytes,
    long NetRxBytes,
    long CoveredMs,
    long GapMs,
    long NetUnmeteredMs,
    long Samples,
    long Resets,
    long Baselines);

public sealed record ContainerUsageCoverageView(
    int Hours,
    int FinalHours,
    int ProvisionalHours,
    int MissingHours,
    bool Complete,
    bool HasGaps,
    bool HasUnmeteredNetwork,
    bool HasUnattributedUsage,
    bool HasAttributionConflicts,
    int SourceFiles,
    int RejectedSourceFiles);

public sealed record ContainerUsageRatesView(
    string CpuCoreHour,
    string MemoryGibHour,
    string NetworkEgressGib,
    string NetworkIngressGib);

public sealed record ContainerUsageEstimateView(
    string Currency,
    ContainerUsageRatesView Rates,
    string FinalAmount,
    string ProvisionalAmount,
    string TotalAmount,
    bool Complete,
    bool Charged);

public sealed record ContainerUsageHourView(
    DateTimeOffset Hour,
    string State,
    int Containers,
    bool UnattributedUsage,
    int AttributionConflicts);

public sealed record ContainerUsageView(
    DateTimeOffset From,
    DateTimeOffset To,
    ContainerUsageAmountsView Totals,
    ContainerUsageAmountsView FinalTotals,
    ContainerUsageCoverageView Coverage,
    ContainerUsageEstimateView? Estimate,
    IReadOnlyList<ContainerUsageHourView> Hours);
