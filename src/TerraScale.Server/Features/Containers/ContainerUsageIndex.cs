namespace TerraScale.Server.Features.Containers;

public sealed record ProjectHourUsage(ContainerUsageAmounts Amounts, ContainerUsageAmounts FinalAmounts, int Containers, int Conflicts);

public sealed class ContainerUsageIndex
{
    private readonly Dictionary<string, Dictionary<long, ProjectHourUsage>> projects;
    private readonly HashSet<long> unattributedHours;
    private readonly HourRanges covered;
    private readonly HourRanges finalized;

    private ContainerUsageIndex(
        Dictionary<string, Dictionary<long, ProjectHourUsage>> projects,
        HashSet<long> unattributedHours,
        HourRanges covered,
        HourRanges finalized,
        int sourceFiles,
        int rejectedSourceFiles)
    {
        this.projects = projects;
        this.unattributedHours = unattributedHours;
        this.covered = covered;
        this.finalized = finalized;
        SourceFiles = sourceFiles;
        RejectedSourceFiles = rejectedSourceFiles;
    }

    public int SourceFiles { get; }

    public int RejectedSourceFiles { get; }

    public static ContainerUsageIndex Build(IReadOnlyList<AcceptedUsageReport> reports, int rejected)
    {
        ArgumentNullException.ThrowIfNull(reports);
        var candidates = new Dictionary<UsageKey, Candidate>();
        var covered = new HourRanges();
        var finalized = new HourRanges();
        foreach (var report in reports)
        {
            covered.Add(report.From, report.To);
            finalized.Add(report.From, report.FinalizedThrough);
            foreach (var observation in report.Observations)
            {
                candidates[observation.Key] = candidates.TryGetValue(observation.Key, out var existing)
                    ? existing.Merge(observation)
                    : new Candidate(observation);
            }
        }

        var projects = new Dictionary<string, Dictionary<long, ProjectHourUsage>>(StringComparer.Ordinal);
        var unattributed = new HashSet<long>();
        foreach (var (key, candidate) in candidates)
        {
            if (candidate.Conflict)
            {
                foreach (var claimant in candidate.Claimants)
                {
                    Accumulate(projects, claimant, key.Hour, null);
                }

                continue;
            }

            if (candidate.ProjectId is not { } projectId)
            {
                unattributed.Add(key.Hour);
                continue;
            }

            Accumulate(projects, projectId, key.Hour, candidate.Best);
        }

        covered.Seal();
        finalized.Seal();
        return new ContainerUsageIndex(projects, unattributed, covered, finalized, reports.Count, rejected);
    }

    public ContainerUsageResponse Query(string projectId, long from, long to, ContainerUsageRates? rates)
    {
        ArgumentNullException.ThrowIfNull(projectId);
        var hours = projects.GetValueOrDefault(projectId);
        var rows = new List<ContainerUsageHour>((int)((to - from) / ContainerUsageSource.HourMs));
        var totals = ContainerUsageAmounts.Zero;
        var finalTotals = ContainerUsageAmounts.Zero;
        int finalHours = 0, provisionalHours = 0, missingHours = 0;
        bool unattributedAny = false, conflictsAny = false;
        for (var hour = from; hour < to; hour += ContainerUsageSource.HourMs)
        {
            var state = !covered.Contains(hour)
                ? ContainerUsageHourStates.Missing
                : finalized.Contains(hour) ? ContainerUsageHourStates.Final : ContainerUsageHourStates.Provisional;
            var usage = hours?.GetValueOrDefault(hour);
            var unattributed = state != ContainerUsageHourStates.Missing && unattributedHours.Contains(hour);
            unattributedAny |= unattributed;
            conflictsAny |= usage is { Conflicts: > 0 };
            switch (state)
            {
                case ContainerUsageHourStates.Final:
                    finalHours++;
                    break;
                case ContainerUsageHourStates.Provisional:
                    provisionalHours++;
                    break;
                default:
                    missingHours++;
                    break;
            }

            var amounts = state == ContainerUsageHourStates.Missing ? null : usage?.Amounts ?? ContainerUsageAmounts.Zero;
            if (amounts is not null)
            {
                totals = totals.Add(amounts);
                finalTotals = finalTotals.Add(usage?.FinalAmounts ?? ContainerUsageAmounts.Zero);
            }

            rows.Add(new ContainerUsageHour(
                DateTimeOffset.FromUnixTimeMilliseconds(hour),
                state,
                usage?.Containers ?? 0,
                amounts,
                unattributed,
                usage?.Conflicts ?? 0));
        }

        var complete = provisionalHours == 0 && missingHours == 0 && !unattributedAny && !conflictsAny;
        var coverage = new ContainerUsageCoverage(
            rows.Count,
            finalHours,
            provisionalHours,
            missingHours,
            complete,
            totals.GapMs > 0,
            totals.NetUnmeteredMs > 0,
            unattributedAny,
            conflictsAny,
            SourceFiles,
            RejectedSourceFiles);
        return new ContainerUsageResponse(
            projectId,
            DateTimeOffset.FromUnixTimeMilliseconds(from),
            DateTimeOffset.FromUnixTimeMilliseconds(to),
            totals,
            finalTotals,
            coverage,
            rates is null ? null : ContainerUsageEstimator.Estimate(rates, totals, finalTotals, complete),
            rows);
    }

    private static void Accumulate(
        Dictionary<string, Dictionary<long, ProjectHourUsage>> projects,
        string projectId,
        long hour,
        UsageObservation? observation)
    {
        if (!projects.TryGetValue(projectId, out var hours))
        {
            hours = [];
            projects[projectId] = hours;
        }

        var current = hours.GetValueOrDefault(hour) ?? new ProjectHourUsage(ContainerUsageAmounts.Zero, ContainerUsageAmounts.Zero, 0, 0);
        hours[hour] = observation is null
            ? current with { Conflicts = current.Conflicts + 1 }
            : new ProjectHourUsage(
                current.Amounts.Add(observation.Amounts),
                observation.Final ? current.FinalAmounts.Add(observation.Amounts) : current.FinalAmounts,
                current.Containers + 1,
                current.Conflicts);
    }

    private sealed class Candidate
    {
        public Candidate(UsageObservation observation)
        {
            Best = observation;
            Claim(observation.ProjectId);
        }

        public UsageObservation Best { get; private set; }

        public HashSet<string> Claimants { get; } = new(StringComparer.Ordinal);

        public string? ProjectId => Claimants.Count == 1 ? Claimants.First() : null;

        public bool Conflict => Claimants.Count > 1;

        public Candidate Merge(UsageObservation observation)
        {
            Claim(observation.ProjectId);
            if (Rank(observation, Best) > 0)
            {
                Best = observation;
            }

            return this;
        }

        private void Claim(string? projectId)
        {
            if (projectId is not null)
            {
                Claimants.Add(projectId);
            }
        }

        private static int Rank(UsageObservation left, UsageObservation right)
        {
            var a = left.Amounts;
            var b = right.Amounts;
            ReadOnlySpan<int> order =
            [
                left.Final.CompareTo(right.Final),
                a.Samples.CompareTo(b.Samples),
                (a.CoveredMs + a.GapMs).CompareTo(b.CoveredMs + b.GapMs),
                a.CpuNanos.CompareTo(b.CpuNanos),
                a.MemoryByteSeconds.CompareTo(b.MemoryByteSeconds),
                a.NetTxBytes.CompareTo(b.NetTxBytes),
                a.NetRxBytes.CompareTo(b.NetRxBytes),
                string.CompareOrdinal(right.File, left.File),
            ];
            foreach (var step in order)
            {
                if (step != 0)
                {
                    return step;
                }
            }

            return 0;
        }
    }

    private sealed class HourRanges
    {
        private List<(long Start, long End)> ranges = [];

        public void Add(long start, long end)
        {
            if (end > start)
            {
                ranges.Add((start, end));
            }
        }

        public void Seal()
        {
            ranges.Sort();
            var merged = new List<(long Start, long End)>(ranges.Count);
            foreach (var range in ranges)
            {
                if (merged.Count > 0 && range.Start <= merged[^1].End)
                {
                    merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, range.End));
                }
                else
                {
                    merged.Add(range);
                }
            }

            ranges = merged;
        }

        public bool Contains(long hour)
        {
            int low = 0, high = ranges.Count - 1;
            while (low <= high)
            {
                var mid = low + ((high - low) / 2);
                if (hour < ranges[mid].Start)
                {
                    high = mid - 1;
                }
                else if (hour >= ranges[mid].End)
                {
                    low = mid + 1;
                }
                else
                {
                    return true;
                }
            }

            return false;
        }
    }
}
