using System.Text.Json;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Functions.History;

public sealed record HistoryEntry(
    string ProjectId,
    InvocationDetail Detail,
    string? IssueKey,
    DateTimeOffset RetainUntil);

public sealed record HistoryFilter(
    string? Status,
    string? Trigger,
    string? Handler,
    int? Version,
    DateTimeOffset? From,
    DateTimeOffset? To,
    string? Environment);

public sealed record HistoryPage(IReadOnlyList<InvocationSummary> Items, IReadOnlyList<string> MissingNodes);

public sealed record HistoryLogLine(long Seq, string InvocationId, string Handler, int Version, LogLine Line);

public sealed record HistoryLogPage(string Node, long Through, IReadOnlyList<HistoryLogLine> Lines);

public sealed record HistoryCountRow(long MinuteMs, string Handler, int Version, string Trigger, long Invocations, long Errors, long CpuMs, long[] Histogram, string? Environment = null);

public sealed record HistoryTotalRow(string Function, string Environment, long Invocations, long Errors);

public sealed record HistoryLastRunRow(string Function, string Environment, string Handler, DateTimeOffset StartedAt, string Status);

public sealed record HistoryTotals(IReadOnlyList<HistoryTotalRow> Counts, IReadOnlyList<HistoryLastRunRow> LastRuns);

public sealed record HistoryIssueRow(
    string Key,
    string Type,
    string Message,
    IssueFrame? TopFrame,
    DateTimeOffset FirstSeenAt,
    DateTimeOffset LastSeenAt,
    long Count,
    IReadOnlyList<int> Versions);

public sealed record HistoryPeerRequest(
    string Op,
    string ProjectId,
    string Function,
    HistoryFilter? Filter,
    DateTimeOffset? Before,
    string? BeforeId,
    int Limit,
    string? InvocationId,
    long? AfterSeq,
    DateTimeOffset? Since);

public sealed record HistoryPeerResponse(
    string Node,
    IReadOnlyList<InvocationSummary>? Items,
    InvocationDetail? Detail,
    HistoryLogPage? Logs,
    IReadOnlyList<HistoryCountRow>? Counts,
    IReadOnlyList<HistoryIssueRow>? Issues,
    HistoryTotals? Totals = null);

public static class HistoryRetention
{
    public static TimeSpan For(string plan) => plan switch
    {
        "hobby" => TimeSpan.FromDays(7),
        "pro" => TimeSpan.FromDays(30),
        "scale" => TimeSpan.FromDays(30),
        "enterprise" or "platform" => TimeSpan.FromDays(90),
        _ => TimeSpan.FromHours(24),
    };

    public static readonly TimeSpan Counts = TimeSpan.FromDays(31);

    public static readonly JsonSerializerOptions Json = ServerJson.Options;

    public static readonly long[] LatencyBounds = [1, 2, 5, 10, 20, 50, 100, 200, 500, 1_000, 2_000, 5_000, 10_000, 20_000, 30_000, 60_000, 120_000, 300_000, 600_000, long.MaxValue];

    public static int LatencyBucket(long wallMs)
    {
        for (var i = 0; i < LatencyBounds.Length; i++)
        {
            if (wallMs <= LatencyBounds[i])
            {
                return i;
            }
        }

        return LatencyBounds.Length - 1;
    }

    public static long Percentile(long[] histogram, double fraction)
    {
        var total = histogram.Sum();
        if (total == 0)
        {
            return 0;
        }

        var target = (long)Math.Ceiling(total * fraction);
        long seen = 0;
        for (var i = 0; i < histogram.Length; i++)
        {
            seen += histogram[i];
            if (seen >= target)
            {
                return i == LatencyBounds.Length - 1 ? LatencyBounds[^2] : LatencyBounds[i];
            }
        }

        return LatencyBounds[^2];
    }
}
