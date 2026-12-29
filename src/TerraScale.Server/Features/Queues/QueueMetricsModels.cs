using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using TerraScale.Server.Features.Analytics;

namespace TerraScale.Server.Features.Queues;

public enum ProjectQueueSort
{
    Problems,
    Depth,
    Throughput,
    Failures,
    Name,
}

public sealed record QueuePercentiles(
    double? P50Ms,
    double? P95Ms,
    double? P99Ms,
    long Samples);

public sealed record QueueMetricTotals(
    long Sent,
    long Received,
    long Acknowledged,
    long Retried,
    long LeasesExpired,
    long DeadLettered,
    long Replayed,
    long Purged,
    long BytesSent,
    QueuePercentiles WaitMs,
    QueuePercentiles ProcessMs);

public sealed record QueueMetricsSeriesPoint(
    DateTimeOffset BucketStart,
    long Sent,
    long Received,
    long Acknowledged,
    long Retried,
    long LeasesExpired,
    long DeadLettered,
    long Replayed,
    long Purged,
    long BytesSent,
    long? Ready,
    long? Delayed,
    long? InFlight,
    long? Dead,
    long? OldestReadyAgeMs,
    DateTimeOffset? LastReceivedAt,
    QueuePercentiles WaitMs,
    QueuePercentiles ProcessMs)
{
    public bool? HasGauge { get; init; }
}

public sealed record QueueRankingItem(
    string Database,
    string Name,
    long Sent,
    long Acknowledged,
    long Retried,
    long LeasesExpired,
    long DeadLettered,
    long BytesSent,
    double? WaitP95Ms,
    double? ProcessP95Ms,
    long Ready,
    long Dead);

public sealed record ProjectQueueEntry(
    string Database,
    string Name,
    long Ready,
    long Delayed,
    long InFlight,
    long Dead,
    long? OldestReadyAgeMs,
    DateTimeOffset? LastReceivedAt,
    long Sent24h,
    long Received24h,
    long Acknowledged24h,
    long Retried24h,
    long LeasesExpired24h,
    long DeadLettered24h,
    long Replayed24h,
    long Purged24h,
    long BytesSent24h,
    double? WaitP95Ms,
    double? ProcessP95Ms,
    DateTimeOffset ObservedAt,
    IReadOnlyList<long>? SentHourly24h = null)
{
    public long? ExpiredLeases { get; init; }
    public DateTimeOffset? OldestExpiredLeaseAt { get; init; }
    public int? MaxAttempts { get; init; }
    public int? VisibilitySeconds { get; init; }
}

public sealed record ProjectQueueOther(
    long Sent24h,
    long Acknowledged24h,
    long DeadLettered24h,
    long Ready,
    long Delayed,
    long InFlight,
    long Dead);

public sealed record ProjectQueuesResponse(
    string ProjectId,
    IReadOnlyList<ProjectQueueEntry> Queues,
    string? NextCursor,
    DateTimeOffset? ObservedAt,
    AnalyticsCoverage? Coverage = null,
    ProjectQueueOther? Other = null);

public sealed record ProjectQueueMetricsResponse(
    string ProjectId,
    string Range,
    string? Database,
    DateTimeOffset? ObservedAt,
    QueueMetricTotals Totals,
    QueueMetricTotals PreviousTotals,
    IReadOnlyList<QueueMetricsSeriesPoint> Series,
    IReadOnlyList<QueueRankingItem> TopByVolume,
    IReadOnlyList<QueueRankingItem> TopByFailures,
    IReadOnlyList<QueueRankingItem> TopByWaitingTime,
    AnalyticsCoverage? Coverage = null);

public sealed record QueueMetricsResponse(
    string ProjectId,
    string Database,
    string Queue,
    string Range,
    DateTimeOffset? ObservedAt,
    QueueMetricTotals Totals,
    QueueMetricTotals PreviousTotals,
    IReadOnlyList<QueueMetricsSeriesPoint> Series,
    AnalyticsCoverage? Coverage = null);

public sealed record QueueErrorGroup(
    string Signature,
    int Count,
    DateTimeOffset FirstSeenAt,
    DateTimeOffset LastSeenAt,
    string ExampleMessageId,
    string? ExampleError = null);

public sealed record QueueErrorsResponse(
    string ProjectId,
    string Database,
    string Queue,
    int Scanned,
    bool Truncated,
    IReadOnlyList<QueueErrorGroup> Groups);

[InlineArray(QueueHistogram.Buckets)]
public struct QueueHistogramData
{
    private long _element0;
}

public static class QueueHistogram
{
    public const int Buckets = 16;

    private static readonly long[] UpperBoundsMs =
        [1, 2, 5, 10, 25, 50, 100, 250, 500, 1_000, 2_500, 5_000, 10_000, 30_000, 60_000];

    public static int IndexFor(long durationMs)
    {
        var bounds = UpperBoundsMs;
        for (var i = 0; i < bounds.Length; i++)
        {
            if (durationMs <= bounds[i])
            {
                return i;
            }
        }

        return bounds.Length;
    }

    public static QueuePercentiles Compute(ReadOnlySpan<long> counts, long maxMs)
    {
        long total = 0;
        for (var i = 0; i < counts.Length; i++)
        {
            total += counts[i];
        }

        if (total == 0)
        {
            return new QueuePercentiles(null, null, null, 0);
        }

        return new QueuePercentiles(
            At(counts, total, maxMs, 0.50),
            At(counts, total, maxMs, 0.95),
            At(counts, total, maxMs, 0.99),
            total);
    }

    public static double? SingleQuantile(ReadOnlySpan<long> counts, long maxMs, double quantile)
    {
        long total = 0;
        for (var i = 0; i < counts.Length; i++)
        {
            total += counts[i];
        }

        return total == 0 ? null : At(counts, total, maxMs, quantile);
    }

    private static double At(ReadOnlySpan<long> counts, long total, long maxMs, double quantile)
    {
        var target = quantile * total;
        long cumulative = 0;
        for (var i = 0; i < counts.Length; i++)
        {
            var count = counts[i];
            if (count > 0 && cumulative + count >= target)
            {
                double lower = i == 0 ? 0 : UpperBoundsMs[i - 1];
                double upper = i < UpperBoundsMs.Length ? UpperBoundsMs[i] : Math.Max(UpperBoundsMs[^1], maxMs);
                if (cumulative + count == total && maxMs > lower)
                {
                    if (count == 1)
                    {
                        return Round(maxMs);
                    }

                    upper = maxMs;
                }

                var fraction = Math.Clamp((target - cumulative) / (double)count, 0, 1);
                return Round(lower + ((upper - lower) * fraction));
            }

            cumulative += count;
        }

        return maxMs > UpperBoundsMs[^1] ? Round(maxMs) : UpperBoundsMs[^1];
    }

    public static double Round(double value) => Math.Round(value, 3, MidpointRounding.AwayFromZero);
}

public readonly record struct QueueBucketKey(
    long BucketEpoch,
    string ProjectId,
    string Database,
    string Queue,
    string Region);

public sealed class QueueBucketValues
{
    public long Sent { get; set; }
    public long Received { get; set; }
    public long Acknowledged { get; set; }
    public long Retried { get; set; }
    public long LeasesExpired { get; set; }
    public long DeadLettered { get; set; }
    public long Replayed { get; set; }
    public long Purged { get; set; }
    public long BytesSent { get; set; }
    public long WaitMaxMs { get; set; }
    public long ProcessMaxMs { get; set; }
    public long[] WaitHist { get; } = new long[QueueHistogram.Buckets];
    public long[] ProcessHist { get; } = new long[QueueHistogram.Buckets];
    public bool HasGauge { get; set; }
    public long Ready { get; set; }
    public long Delayed { get; set; }
    public long InFlight { get; set; }
    public long Dead { get; set; }
    public long? OldestReadyAgeMs { get; set; }
    public long? LastReceivedAtMs { get; set; }
    public long ObservedAtMs { get; set; }
    public long ExpiredLeases { get; set; }
    public long? OldestExpiredLeaseAtMs { get; set; }
    public int MaxAttempts { get; set; }
    public int VisibilitySeconds { get; set; }
    public long AliveAtMs { get; set; }
    public long DeletedAtMs { get; set; }

    public bool HasCounts =>
        Sent != 0 || Received != 0 || Acknowledged != 0 || Retried != 0
        || LeasesExpired != 0 || DeadLettered != 0 || Replayed != 0 || Purged != 0 || BytesSent != 0;

    public bool IsEmpty => !HasCounts && !HasGauge && WaitMaxMs == 0 && ProcessMaxMs == 0 && AliveAtMs == 0 && DeletedAtMs == 0;

    public void AddCountsAndHistograms(QueueBucketValues other)
    {
        Sent += other.Sent;
        Received += other.Received;
        Acknowledged += other.Acknowledged;
        Retried += other.Retried;
        LeasesExpired += other.LeasesExpired;
        DeadLettered += other.DeadLettered;
        Replayed += other.Replayed;
        Purged += other.Purged;
        BytesSent += other.BytesSent;
        WaitMaxMs = Math.Max(WaitMaxMs, other.WaitMaxMs);
        ProcessMaxMs = Math.Max(ProcessMaxMs, other.ProcessMaxMs);
        for (var i = 0; i < QueueHistogram.Buckets; i++)
        {
            WaitHist[i] += other.WaitHist[i];
            ProcessHist[i] += other.ProcessHist[i];
        }
    }

    public void MergeGauge(QueueBucketValues other)
    {
        if (other.AliveAtMs > AliveAtMs)
        {
            AliveAtMs = other.AliveAtMs;
        }

        if (other.DeletedAtMs > DeletedAtMs)
        {
            DeletedAtMs = other.DeletedAtMs;
        }

        if (!other.HasGauge)
        {
            return;
        }

        if (!HasGauge || other.ObservedAtMs >= ObservedAtMs)
        {
            HasGauge = true;
            Ready = other.Ready;
            Delayed = other.Delayed;
            InFlight = other.InFlight;
            Dead = other.Dead;
            OldestReadyAgeMs = other.OldestReadyAgeMs;
            LastReceivedAtMs = other.LastReceivedAtMs;
            ObservedAtMs = other.ObservedAtMs;
            ExpiredLeases = other.ExpiredLeases;
            OldestExpiredLeaseAtMs = other.OldestExpiredLeaseAtMs;
            MaxAttempts = other.MaxAttempts;
            VisibilitySeconds = other.VisibilitySeconds;
        }
    }

    public void Add(QueueBucketValues other)
    {
        AddCountsAndHistograms(other);
        MergeGauge(other);
    }

    public QueueMetricTotals ToTotals() => new(
        Sent,
        Received,
        Acknowledged,
        Retried,
        LeasesExpired,
        DeadLettered,
        Replayed,
        Purged,
        BytesSent,
        QueueHistogram.Compute(WaitHist, WaitMaxMs),
        QueueHistogram.Compute(ProcessHist, ProcessMaxMs));
}

public readonly record struct QueueBucketDelta(QueueBucketKey Key, QueueBucketValues Values);

public sealed record QueueGaugeState(
    string ProjectId,
    string Database,
    string Queue,
    string Region,
    long Ready,
    long Delayed,
    long InFlight,
    long Dead,
    long? OldestReadyAgeMs,
    long? LastReceivedAtMs,
    long ObservedAtMs,
    long? ExpiredLeases = null,
    long? OldestExpiredLeaseAtMs = null,
    int? MaxAttempts = null,
    int? VisibilitySeconds = null,
    long? AliveAtMs = null,
    long? DeletedAtMs = null)
{
    internal static QueueGaugeState Merge(QueueGaugeState a, QueueGaugeState b)
    {
        var newer = b.ObservedAtMs >= a.ObservedAtMs ? b : a;
        var older = ReferenceEquals(newer, b) ? a : b;
        var alive = a.AliveAtMs is null ? b.AliveAtMs : b.AliveAtMs is null ? a.AliveAtMs : Math.Max(a.AliveAtMs.Value, b.AliveAtMs.Value);
        var deleted = a.DeletedAtMs is null ? b.DeletedAtMs : b.DeletedAtMs is null ? a.DeletedAtMs : Math.Max(a.DeletedAtMs.Value, b.DeletedAtMs.Value);
        var pickGauge = newer.ObservedAtMs > 0 ? newer : older;
        var fallback = ReferenceEquals(pickGauge, newer) ? older : newer;
        return pickGauge with
        {
            AliveAtMs = alive,
            DeletedAtMs = deleted,
            ExpiredLeases = pickGauge.ExpiredLeases ?? fallback.ExpiredLeases,
            OldestExpiredLeaseAtMs = pickGauge.MaxAttempts is > 0 ? pickGauge.OldestExpiredLeaseAtMs : fallback.OldestExpiredLeaseAtMs,
            MaxAttempts = pickGauge.MaxAttempts ?? fallback.MaxAttempts,
            VisibilitySeconds = pickGauge.VisibilitySeconds ?? fallback.VisibilitySeconds,
        };
    }
}

public static partial class QueueErrorNormalizer
{
    public const int MaxSignatureLength = 240;

    public static string Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "Unknown error";
        }

        var value = raw.Trim();
        if (value.Length > 512)
        {
            value = value[..512];
        }

        value = IsoTimestampRegex().Replace(value, "<ts>");
        value = EmailRegex().Replace(value, "<email>");
        value = UuidRegex().Replace(value, "<id>");
        value = Ipv4Regex().Replace(value, "<ip>");
        value = HexTokenRegex().Replace(value, "<id>");
        value = PrefixedIdRegex().Replace(value, "<id>");
        value = NumberRegex().Replace(value, "<num>");
        value = WhitespaceRegex().Replace(value, " ").Trim();
        if (value.Length > MaxSignatureLength)
        {
            return value[..MaxSignatureLength];
        }

        return value.Length == 0 ? "Unknown error" : value;
    }

    [GeneratedRegex(@"\b\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}:\d{2}(?:\.\d+)?(?:Z|[+-]\d{2}:?\d{2})?\b", RegexOptions.CultureInvariant)]
    private static partial Regex IsoTimestampRegex();

    [GeneratedRegex(@"\b[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}\b", RegexOptions.CultureInvariant)]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b", RegexOptions.CultureInvariant)]
    private static partial Regex UuidRegex();

    [GeneratedRegex(@"\b(?:\d{1,3}\.){3}\d{1,3}\b", RegexOptions.CultureInvariant)]
    private static partial Regex Ipv4Regex();

    [GeneratedRegex(@"\b(?:0x)?[0-9a-fA-F]{12,}\b", RegexOptions.CultureInvariant)]
    private static partial Regex HexTokenRegex();

    [GeneratedRegex(@"\b[a-z]{2,12}_[A-Za-z0-9]{10,}\b", RegexOptions.CultureInvariant)]
    private static partial Regex PrefixedIdRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9])\d+(?:\.\d+)?", RegexOptions.CultureInvariant)]
    private static partial Regex NumberRegex();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRegex();
}
