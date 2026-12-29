using System.Globalization;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Observe.Errors;

internal sealed record AppErrorListQuery(
    string? Status = null,
    string? Search = null,
    string? Release = null,
    string? Level = null,
    string? Source = null,
    string? Assignee = null,
    string? Sort = null,
    string? Range = null,
    int Limit = 25,
    string? Cursor = null,
    string? TenantId = null);

internal static class AppErrorMerge
{
    public static AppErrorIssueListResponse MergeList(
        AppKey key,
        ErrorTrendWindow window,
        IReadOnlyList<AppErrorIssueRecord> replicatedIssues,
        IReadOnlyList<AppErrorPartialResponse> partials,
        AppErrorCoverage coverage,
        AppErrorListQuery query)
    {
        var mergedStats = MergePartialIssues(partials);
        var tenantMatches = query.TenantId is null ? null : partials
            .SelectMany(static partial => partial.TenantMatches ?? [])
            .ToHashSet(StringComparer.Ordinal);
        var byFingerprint = new Dictionary<string, AppErrorIssueRecord>(replicatedIssues.Count, StringComparer.Ordinal);
        for (var i = 0; i < replicatedIssues.Count; i++)
        {
            byFingerprint[replicatedIssues[i].Fingerprint] = replicatedIssues[i];
        }

        var allSummaries = new List<AppErrorIssueSummary>(Math.Max(replicatedIssues.Count, mergedStats.Count));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var openCount = 0;
        var resolvedCount = 0;
        var ignoredCount = 0;

        for (var i = 0; i < replicatedIssues.Count; i++)
        {
            var rec = replicatedIssues[i];
            if (tenantMatches is not null && !tenantMatches.Contains(rec.Fingerprint))
            {
                continue;
            }

            seen.Add(rec.Fingerprint);
            mergedStats.TryGetValue(rec.Fingerprint, out var stats);
            var summary = BuildSummary(rec, stats, window);
            CountStatus(summary.Status, ref openCount, ref resolvedCount, ref ignoredCount);
            allSummaries.Add(summary);
        }

        foreach (var (fp, stats) in mergedStats)
        {
            if ((tenantMatches is null || tenantMatches.Contains(fp)) && seen.Add(fp))
            {
                var summary = BuildSummaryFromStatsOnly(fp, stats, window);
                CountStatus(summary.Status, ref openCount, ref resolvedCount, ref ignoredCount);
                allSummaries.Add(summary);
            }
        }

        var statusFilter = string.IsNullOrWhiteSpace(query.Status) ? ErrorIssueStatuses.Open : query.Status.Trim().ToLowerInvariant();
        var searchFilter = string.IsNullOrWhiteSpace(query.Search) ? null : query.Search.Trim();
        var releaseFilter = string.IsNullOrWhiteSpace(query.Release) ? null : query.Release.Trim();
        var levelFilter = string.IsNullOrWhiteSpace(query.Level) ? null : query.Level.Trim().ToLowerInvariant();
        var sourceFilter = string.IsNullOrWhiteSpace(query.Source) ? null : query.Source.Trim().ToLowerInvariant();
        var assigneeFilter = string.IsNullOrWhiteSpace(query.Assignee) ? null : query.Assignee.Trim();

        var filtered = new List<AppErrorIssueSummary>(allSummaries.Count);
        for (var i = 0; i < allSummaries.Count; i++)
        {
            var item = allSummaries[i];
            if (statusFilter != "all" && !string.Equals(item.Status, statusFilter, StringComparison.Ordinal))
            {
                continue;
            }

            if (releaseFilter is not null && !item.Releases.Contains(releaseFilter, StringComparer.Ordinal))
            {
                continue;
            }

            if (levelFilter is not null && !string.Equals(item.Level, levelFilter, StringComparison.Ordinal))
            {
                continue;
            }

            if (sourceFilter is not null && !string.Equals(item.Source, sourceFilter, StringComparison.Ordinal))
            {
                continue;
            }

            if (assigneeFilter is not null)
            {
                if (string.Equals(assigneeFilter, "unassigned", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrEmpty(item.Assignee))
                    {
                        continue;
                    }
                }
                else if (!string.Equals(item.Assignee, assigneeFilter, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
            }

            if (searchFilter is not null && !MatchesSearch(item, byFingerprint.GetValueOrDefault(item.Fingerprint), searchFilter))
            {
                continue;
            }

            filtered.Add(item);
        }

        var sort = string.IsNullOrWhiteSpace(query.Sort) ? "lastseen" : query.Sort.Trim().ToLowerInvariant();
        filtered.Sort((a, b) => sort switch
        {
            "firstseen" => CompareDescThenId(b.FirstSeen, a.FirstSeen, a.IssueId, b.IssueId),
            "count" => CompareDescLongThenId(a.Count, b.Count, a.IssueId, b.IssueId),
            "users" => CompareDescLongThenId(a.AffectedUsers, b.AffectedUsers, a.IssueId, b.IssueId),
            _ => CompareDescThenId(a.LastSeen, b.LastSeen, a.IssueId, b.IssueId),
        });

        var offset = ParseCursor(query.Cursor);
        var limit = Math.Clamp(query.Limit, 1, 100);
        var total = filtered.Count;
        var page = new List<AppErrorIssueSummary>(Math.Min(limit, Math.Max(0, total - offset)));
        for (var i = offset; i < total && page.Count < limit; i++)
        {
            page.Add(filtered[i]);
        }

        var nextCursor = offset + page.Count < total ? (offset + page.Count).ToString(CultureInfo.InvariantCulture) : null;
        return new AppErrorIssueListResponse(
            key.ProjectId, key.Name, window.Range, page, nextCursor, total,
            new AppErrorStatusCounts(openCount, resolvedCount, ignoredCount),
            AppErrorConfig.DistinctPrecisionDescription, coverage);
    }

    public static AppErrorIssueDetailResponse MergeDetail(
        AppKey key,
        string fingerprint,
        ErrorTrendWindow window,
        AppErrorIssueRecord? replicated,
        IReadOnlyList<AppErrorPartialDetailResponse> partials,
        AppErrorCoverage coverage,
        int eventLimit)
    {
        var summaryPartials = new List<AppErrorPartialResponse>(partials.Count);
        var events = new List<AppErrorEventDetail>();
        var seenEventIds = new HashSet<string>(StringComparer.Ordinal);

        for (var i = 0; i < partials.Count; i++)
        {
            var p = partials[i];
            if (p.Issue is { } issuePartial)
            {
                summaryPartials.Add(new AppErrorPartialResponse(p.Node, p.Region, [issuePartial]));
            }

            for (var e = 0; e < p.Events.Count; e++)
            {
                var ev = p.Events[e];
                if (seenEventIds.Add(ev.EventId))
                {
                    events.Add(ev);
                }
            }
        }

        events.Sort(static (a, b) =>
        {
            var cmp = b.OccurredAt.CompareTo(a.OccurredAt);
            return cmp != 0 ? cmp : string.CompareOrdinal(b.EventId, a.EventId);
        });

        var clamped = Math.Clamp(eventLimit, 1, 100);
        if (events.Count > clamped)
        {
            events.RemoveRange(clamped, events.Count - clamped);
        }

        var mergedStats = MergePartialIssues(summaryPartials);
        mergedStats.TryGetValue(fingerprint, out var stats);
        var summary = replicated is not null
            ? BuildSummary(replicated, stats, window)
            : BuildSummaryFromStatsOnly(fingerprint, stats ?? new MergedIssueStats(), window);

        return new AppErrorIssueDetailResponse(
            key.ProjectId, key.Name, window.Range, summary, replicated?.Notes ?? [],
            events, summary.Trend, AppErrorConfig.DistinctPrecisionDescription, coverage);
    }

    public static (long Recent, long Baseline, long BaselineHours) MergeSpikes(IReadOnlyList<AppErrorPartialSpikeResponse> partials)
    {
        long recent = 0;
        long baseline = 0;
        long maxHours = 1;
        for (var i = 0; i < partials.Count; i++)
        {
            recent += partials[i].RecentCount;
            baseline += partials[i].BaselineCount;
            if (partials[i].BaselineHours > maxHours)
            {
                maxHours = partials[i].BaselineHours;
            }
        }

        return (recent, baseline, maxHours);
    }

    private static Dictionary<string, MergedIssueStats> MergePartialIssues(IReadOnlyList<AppErrorPartialResponse> partials)
    {
        var map = new Dictionary<string, MergedIssueStats>(StringComparer.Ordinal);
        for (var i = 0; i < partials.Count; i++)
        {
            var issues = partials[i].Issues;
            for (var j = 0; j < issues.Count; j++)
            {
                var item = issues[j];
                if (!map.TryGetValue(item.Fingerprint, out var agg))
                {
                    agg = new MergedIssueStats();
                    map[item.Fingerprint] = agg;
                }

                agg.Merge(item);
            }
        }

        return map;
    }

    private static AppErrorIssueSummary BuildSummary(AppErrorIssueRecord rec, MergedIssueStats? stats, ErrorTrendWindow window)
    {
        var firstSeen = rec.FirstSeen;
        var lastSeen = rec.LastSeen;
        var releases = new List<string>(rec.Releases);
        var seenRel = new HashSet<string>(rec.Releases, StringComparer.Ordinal);
        long count = 0;
        long dropped = 0;
        long users = 0;
        long tenants = 0;

        if (stats is not null)
        {
            count = stats.Count;
            dropped = stats.DroppedCount;
            users = stats.Users.Estimate();
            tenants = stats.Tenants.Estimate();
            if (stats.FirstSeenMs > 0)
            {
                var fs = DateTimeOffset.FromUnixTimeMilliseconds(stats.FirstSeenMs);
                if (fs < firstSeen)
                {
                    firstSeen = fs;
                }
            }

            if (stats.LastSeenMs > 0)
            {
                var ls = DateTimeOffset.FromUnixTimeMilliseconds(stats.LastSeenMs);
                if (ls > lastSeen)
                {
                    lastSeen = ls;
                }
            }

            for (var i = 0; i < stats.Releases.Count && releases.Count < 32; i++)
            {
                if (seenRel.Add(stats.Releases[i]))
                {
                    releases.Add(stats.Releases[i]);
                }
            }
        }

        return new AppErrorIssueSummary(
            rec.Fingerprint, rec.Fingerprint, rec.Status, rec.Type, rec.Title, rec.Culprit,
            rec.Level, rec.Source, rec.Assignee, firstSeen, lastSeen,
            rec.FirstRelease, rec.LastRelease, releases, count, dropped, users, tenants,
            rec.ResolvedInRelease, rec.ResolvedAt, rec.RegressionCount, rec.LastRegressedAt,
            rec.LastRegressedInRelease, rec.IgnoreRule, rec.Notes.Count,
            BuildTrendSeries(window, stats?.Trend), rec.UpdatedAt, rec.UpdatedBy);
    }

    private static AppErrorIssueSummary BuildSummaryFromStatsOnly(string fingerprint, MergedIssueStats stats, ErrorTrendWindow window)
    {
        var firstSeen = stats.FirstSeenMs > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(stats.FirstSeenMs) : DateTimeOffset.FromUnixTimeSeconds(window.EndEpoch);
        var lastSeen = stats.LastSeenMs > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(stats.LastSeenMs) : firstSeen;
        return new AppErrorIssueSummary(
            fingerprint, fingerprint, ErrorIssueStatuses.Open,
            string.IsNullOrEmpty(stats.Type) ? "Error" : stats.Type,
            string.IsNullOrEmpty(stats.Title) ? "Unhandled error" : stats.Title,
            string.IsNullOrEmpty(stats.Culprit) ? "unknown" : stats.Culprit,
            string.IsNullOrEmpty(stats.Level) ? "error" : stats.Level,
            string.IsNullOrEmpty(stats.Source) ? "auto" : stats.Source,
            null, firstSeen, lastSeen,
            string.IsNullOrEmpty(stats.FirstRelease) ? "unknown" : stats.FirstRelease,
            string.IsNullOrEmpty(stats.LastRelease) ? "unknown" : stats.LastRelease,
            stats.Releases, stats.Count, stats.DroppedCount, stats.Users.Estimate(), stats.Tenants.Estimate(),
            null, null, 0, null, null, null, 0, BuildTrendSeries(window, stats.Trend), lastSeen, "system");
    }

    private static List<AppErrorTrendPoint> BuildTrendSeries(ErrorTrendWindow window, Dictionary<long, long>? buckets)
    {
        var count = (int)Math.Clamp((window.EndEpoch - window.StartEpoch) / window.StepSeconds, 1, 64);
        var points = new List<AppErrorTrendPoint>(count);
        for (var ep = window.StartEpoch; ep < window.EndEpoch; ep += window.StepSeconds)
        {
            points.Add(new AppErrorTrendPoint(DateTimeOffset.FromUnixTimeSeconds(ep), buckets is not null && buckets.TryGetValue(ep, out var c) ? c : 0L));
        }

        return points;
    }

    private static bool MatchesSearch(AppErrorIssueSummary item, AppErrorIssueRecord? record, string query)
    {
        if (item.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
            || item.Type.Contains(query, StringComparison.OrdinalIgnoreCase)
            || item.Culprit.Contains(query, StringComparison.OrdinalIgnoreCase)
            || item.Fingerprint.Contains(query, StringComparison.OrdinalIgnoreCase)
            || (item.Assignee is not null && item.Assignee.Contains(query, StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        for (var i = 0; i < item.Releases.Count; i++)
        {
            if (item.Releases[i].Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        if (record is not null)
        {
            for (var i = 0; i < record.Notes.Count; i++)
            {
                if (record.Notes[i].Body.Contains(query, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static void CountStatus(string status, ref int open, ref int resolved, ref int ignored)
    {
        if (status == ErrorIssueStatuses.Resolved)
        {
            resolved++;
        }
        else if (status == ErrorIssueStatuses.Ignored)
        {
            ignored++;
        }
        else
        {
            open++;
        }
    }

    private static int CompareDescThenId(DateTimeOffset a, DateTimeOffset b, string idA, string idB)
    {
        var cmp = b.CompareTo(a);
        return cmp != 0 ? cmp : string.CompareOrdinal(idA, idB);
    }

    private static int CompareDescLongThenId(long a, long b, string idA, string idB)
    {
        var cmp = b.CompareTo(a);
        return cmp != 0 ? cmp : string.CompareOrdinal(idA, idB);
    }

    private static int ParseCursor(string? cursor) =>
        !string.IsNullOrWhiteSpace(cursor)
        && int.TryParse(cursor.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed)
        && parsed >= 0
            ? parsed
            : 0;

    private sealed class MergedIssueStats
    {
        private readonly HashSet<string> _releaseSet = new(StringComparer.Ordinal);
        public List<string> Releases { get; } = [];
        public long Count { get; private set; }
        public long DroppedCount { get; private set; }
        public long FirstSeenMs { get; private set; }
        public long LastSeenMs { get; private set; }
        public string FirstRelease { get; private set; } = string.Empty;
        public string LastRelease { get; private set; } = string.Empty;
        public string Type { get; private set; } = string.Empty;
        public string Title { get; private set; } = string.Empty;
        public string Culprit { get; private set; } = string.Empty;
        public string Level { get; private set; } = "error";
        public string Source { get; private set; } = "auto";
        public ErrorDistinctSketch Users { get; } = new();
        public ErrorDistinctSketch Tenants { get; } = new();
        public Dictionary<long, long> Trend { get; } = [];

        public void Merge(AppErrorPartialIssue p)
        {
            Count += p.Count;
            DroppedCount += p.DroppedCount;
            if (FirstSeenMs == 0 || (p.FirstSeenMs > 0 && p.FirstSeenMs < FirstSeenMs))
            {
                FirstSeenMs = p.FirstSeenMs;
                if (!string.IsNullOrEmpty(p.FirstRelease))
                {
                    FirstRelease = p.FirstRelease;
                }
            }

            if (p.LastSeenMs >= LastSeenMs)
            {
                LastSeenMs = p.LastSeenMs;
                LastRelease = p.LastRelease;
                Type = p.Type;
                Title = p.Title;
                Culprit = p.Culprit;
                Level = p.Level;
                Source = p.Source;
            }

            for (var i = 0; i < p.Releases.Count && Releases.Count < 32; i++)
            {
                if (_releaseSet.Add(p.Releases[i]))
                {
                    Releases.Add(p.Releases[i]);
                }
            }

            if (!string.IsNullOrEmpty(p.UserSketchBase64))
            {
                try
                {
                    Users.MergeFrom(Convert.FromBase64String(p.UserSketchBase64));
                }
                catch (FormatException)
                {
                }
            }

            if (!string.IsNullOrEmpty(p.TenantSketchBase64))
            {
                try
                {
                    Tenants.MergeFrom(Convert.FromBase64String(p.TenantSketchBase64));
                }
                catch (FormatException)
                {
                }
            }

            for (var i = 0; i < p.Trend.Count; i++)
            {
                var pt = p.Trend[i];
                Trend[pt.BucketEpoch] = Trend.GetValueOrDefault(pt.BucketEpoch) + pt.Count;
            }
        }
    }
}
