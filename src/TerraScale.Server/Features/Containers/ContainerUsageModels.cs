using System.ComponentModel;

namespace TerraScale.Server.Features.Containers;

public sealed record ContainerUsageRequest(
    [property: Description("First hour to include, as an hour-aligned UTC ISO 8601 time such as 2026-12-01T00:00:00Z. Defaults to 24 hours before to.")] string? From = null,
    [property: Description("End of the window (exclusive), as an hour-aligned UTC ISO 8601 time. Defaults to the start of the current UTC hour. The window spans at most 744 hours.")] string? To = null);

public sealed record ContainerUsageAmounts(
    long CpuNanos,
    long MemoryByteSeconds,
    long NetTxBytes,
    long NetRxBytes,
    long CoveredMs,
    long GapMs,
    long NetUnmeteredMs,
    long Samples,
    long Resets,
    long Baselines)
{
    public static readonly ContainerUsageAmounts Zero = new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0);

    public ContainerUsageAmounts Add(ContainerUsageAmounts other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return checked(new(
            CpuNanos + other.CpuNanos,
            MemoryByteSeconds + other.MemoryByteSeconds,
            NetTxBytes + other.NetTxBytes,
            NetRxBytes + other.NetRxBytes,
            CoveredMs + other.CoveredMs,
            GapMs + other.GapMs,
            NetUnmeteredMs + other.NetUnmeteredMs,
            Samples + other.Samples,
            Resets + other.Resets,
            Baselines + other.Baselines));
    }
}

public sealed record ContainerUsageHour(
    DateTimeOffset Hour,
    string State,
    int Containers,
    ContainerUsageAmounts? Usage,
    bool UnattributedUsage,
    int AttributionConflicts);

public sealed record ContainerUsageCoverage(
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

public sealed record ContainerUsageRateCard(
    string CpuCoreHour,
    string MemoryGibHour,
    string NetworkEgressGib,
    string NetworkIngressGib);

public sealed record ContainerUsageEstimate(
    string Currency,
    ContainerUsageRateCard Rates,
    string FinalAmount,
    string ProvisionalAmount,
    string TotalAmount,
    bool Complete,
    bool Charged);

public sealed record ContainerUsageResponse(
    string ProjectId,
    DateTimeOffset From,
    DateTimeOffset To,
    ContainerUsageAmounts Totals,
    ContainerUsageAmounts FinalTotals,
    ContainerUsageCoverage Coverage,
    ContainerUsageEstimate? Estimate,
    IReadOnlyList<ContainerUsageHour> Hours);

public static class ContainerUsageHourStates
{
    public const string Final = "final";
    public const string Provisional = "provisional";
    public const string Missing = "missing";
}
