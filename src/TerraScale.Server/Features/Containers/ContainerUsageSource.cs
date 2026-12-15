using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Containers;

public sealed record SourceUsageReport(
    long? From,
    long? To,
    string? GroupBy,
    bool? Hourly,
    long? MaxCoveredIntervalMs,
    long? FinalizedBefore,
    IReadOnlyList<SourceUsageRow?>? Rows,
    bool FullFleet = false);

public sealed record SourceUsageRow(
    string? Region,
    string? ServiceName,
    long? CpuNanos,
    long? MemoryByteSeconds,
    long? NetTxBytes,
    long? NetRxBytes,
    long? CoveredMs,
    long? GapMs,
    long? NetUnmeteredMs,
    long? Samples,
    long? Resets,
    long? Baselines,
    string? ProjectId,
    string? PlacementId,
    string? NodeId,
    string? ContainerId,
    long? Hour);

public readonly record struct UsageKey(long Hour, string NodeId, string ContainerId);

public sealed record UsageObservation(UsageKey Key, string? ProjectId, ContainerUsageAmounts Amounts, bool Final, string File);

public sealed record AcceptedUsageReport(long From, long To, long FinalizedThrough, IReadOnlyList<UsageObservation> Observations);

public sealed record RejectedUsageReport(string Reason);

public readonly union UsageReportOutcome(AcceptedUsageReport, RejectedUsageReport);

public static class ContainerUsageSource
{
    public const long HourMs = 3_600_000;
    public const long MaxReportSpanMs = 400 * 24 * HourMs;
    public const string RequiredGrouping = "container";

    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = false,
        NumberHandling = JsonNumberHandling.Strict,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        AllowTrailingCommas = false,
        MaxDepth = 16,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
    };

    public static async ValueTask<UsageReportOutcome> ReadAsync(Stream stream, string file, CancellationToken cancellationToken)
    {
        SourceUsageReport? report;
        try
        {
            report = await JsonSerializer.DeserializeAsync<SourceUsageReport>(stream, Options, cancellationToken);
        }
        catch (JsonException ex)
        {
            return new RejectedUsageReport($"not a usage report: {ex.Message}");
        }

        return report is null ? new RejectedUsageReport("empty usage report") : Validate(report, file);
    }

    public static UsageReportOutcome Validate(SourceUsageReport report, string file)
    {
        ArgumentNullException.ThrowIfNull(report);
        if (!report.FullFleet)
        {
            return new RejectedUsageReport("use an unfiltered fleet export that confirms full coverage of projects");
        }
        if (report.Hourly is not true || !string.Equals(report.GroupBy, RequiredGrouping, StringComparison.Ordinal))
        {
            return new RejectedUsageReport($"export must use --by {RequiredGrouping} --hourly");
        }

        if (report is not { From: { } from, To: { } to, Rows: { } rows } || from < 0 || from >= to || !Aligned(from) || !Aligned(to) || to - from > MaxReportSpanMs)
        {
            return new RejectedUsageReport("from and to must be hour-aligned with from before to and span at most 400 days");
        }

        if (report.FinalizedBefore is < 0)
        {
            return new RejectedUsageReport("finalizedBefore must not be negative");
        }

        var finalizedThrough = report.FinalizedBefore is { } finalized ? Math.Min(to, finalized / HourMs * HourMs) : from;
        var seen = new HashSet<UsageKey>();
        var observations = new List<UsageObservation>(rows.Count);
        foreach (var row in rows)
        {
            if (Row(row, from, to, finalizedThrough, file) is not { } observation)
            {
                return new RejectedUsageReport("every row needs an hour inside the report, a node, a container and non-negative counters");
            }

            if (!seen.Add(observation.Key))
            {
                return new RejectedUsageReport("the report repeats an hour, node and container");
            }

            observations.Add(observation);
        }

        return new AcceptedUsageReport(from, to, Math.Max(from, finalizedThrough), observations);
    }

    public static string? NormalizeProjectId(string? projectId) =>
        AppOrigins.IsValidProjectId(projectId) ? projectId!.ToLowerInvariant() : null;

    private static UsageObservation? Row(SourceUsageRow? row, long from, long to, long finalizedThrough, string file)
    {
        if (row is not
            {
                Region: not null,
                NodeId: { Length: > 0 } node,
                ContainerId: { Length: > 0 } container,
                Hour: { } hour,
                CpuNanos: >= 0 and var cpu,
                MemoryByteSeconds: >= 0 and var memory,
                NetTxBytes: >= 0 and var tx,
                NetRxBytes: >= 0 and var rx,
                CoveredMs: >= 0 and var covered,
                GapMs: >= 0 and var gap,
                Samples: >= 0 and var samples,
                Resets: >= 0 and var resets,
                Baselines: >= 0 and var baselines,
            }
            || row.NetUnmeteredMs is < 0
            || hour < from || hour >= to || !Aligned(hour))
        {
            return null;
        }

        var amounts = new ContainerUsageAmounts(
            cpu, memory, tx, rx, covered, gap,
            row.NetUnmeteredMs ?? 0, samples, resets, baselines);
        return new UsageObservation(
            new UsageKey(hour, node, container),
            NormalizeProjectId(row.ProjectId),
            amounts,
            hour + HourMs <= finalizedThrough,
            file);
    }

    private static bool Aligned(long value) => value % HourMs == 0;
}
