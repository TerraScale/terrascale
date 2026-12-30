using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using TerraScale.Dashboard.Pages.Queues.ViewModels;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Queues.Models;

public sealed record QueueHealth(string Label, string Tone, string Detail);

public sealed record QueueRow(
    string Database,
    string Name,
    long Ready,
    long Delayed,
    long InFlight,
    long Dead,
    long ExpiredLeases,
    DateTimeOffset? OldestReadyAt,
    DateTimeOffset? OldestExpiredLeaseAt,
    DateTimeOffset? LastReceivedAt,
    int MaxAttempts,
    int VisibilitySeconds,
    long Enqueued,
    long Acknowledged,
    long Sent24h,
    long DeadLettered24h,
    double? WaitP95Ms,
    double? ProcessP95Ms,
    DateTimeOffset ObservedAt,
    IReadOnlyList<double?> Sparkline,
    QueueThroughputRate? Rate = null);

public sealed record QueueDelta(string Text, string Tone);

public sealed record QueueTotalsView(
    long Sent,
    long Received,
    long Acknowledged,
    long Retried,
    long LeasesExpired,
    long DeadLettered,
    long Replayed,
    long Purged,
    double? WaitP50Ms,
    double? WaitP95Ms,
    double? WaitP99Ms,
    double? ProcessP50Ms,
    double? ProcessP95Ms,
    double? ProcessP99Ms)
{
    public long Failed => Retried + LeasesExpired + DeadLettered;
}

public sealed record QueuePointView(
    DateTimeOffset BucketStart,
    long Sent,
    long Received,
    long Acknowledged,
    long Retried,
    long LeasesExpired,
    long DeadLettered,
    long Ready,
    long Delayed,
    long InFlight,
    long Dead,
    double? WaitP95Ms,
    double? ProcessP95Ms,
    bool HasGauge = true)
{
    public long Backlog => Ready + Delayed + InFlight;
    public long Failed => Retried + LeasesExpired + DeadLettered;
}

public sealed record QueueRankingRow(
    string Database,
    string Name,
    long Sent,
    long Acknowledged,
    long Retried,
    long LeasesExpired,
    long DeadLettered,
    double? WaitP95Ms,
    double? ProcessP95Ms,
    long Ready,
    long Dead)
{
    public long Failed => Retried + LeasesExpired + DeadLettered;
}

public sealed record QueueMetricsView(
    string Range,
    DateTimeOffset? ObservedAt,
    QueueTotalsView Totals,
    QueueTotalsView PreviousTotals,
    IReadOnlyList<QueuePointView> Series,
    IReadOnlyList<QueueRankingRow> TopByVolume,
    IReadOnlyList<QueueRankingRow> TopByFailures,
    IReadOnlyList<QueueRankingRow> TopByWaitingTime,
    IReadOnlyList<string> MissingRegions)
{
    public bool HasData => Series.Count > 0 || Totals.Sent > 0 || Totals.Acknowledged > 0 || Totals.Failed > 0;
}

public sealed record QueueErrorGroupView(
    string Signature,
    string DisplayText,
    bool HasSimilar,
    int Count,
    DateTimeOffset FirstSeenAt,
    DateTimeOffset LastSeenAt,
    string ExampleMessageId);

public sealed record QueueErrorsView(
    int Scanned,
    bool Truncated,
    IReadOnlyList<QueueErrorGroupView> Groups,
    DashboardError? Error = null);

public sealed record QueueOtherSummary(
    long Sent24h,
    long Acknowledged24h,
    long DeadLettered24h,
    long Ready,
    long Delayed,
    long InFlight,
    long Dead);

public sealed record DatabaseChoice(string Name, bool Cold);

public abstract record QueuesContent;

public sealed record ProjectQueuesContent(
    IReadOnlyList<QueueRow> Rows,
    string? NextCursor,
    DateTimeOffset? ObservedAt,
    IReadOnlyList<string> MissingRegions,
    QueueOtherSummary? Other,
    QueueMetricsView? Metrics,
    bool MetricsUnavailable,
    DashboardError? Error,
    DashboardError? MetricsError,
    bool ColdDatabase = false,
    bool UsedFallback = false) : QueuesContent;

public sealed record QueueDetailContent(
    QueueStats Stats,
    QueueThroughputRate? Rate,
    QueueMetricsView? Metrics,
    bool MetricsUnavailable,
    DashboardError? MetricsError,
    IReadOnlyList<QueueMessageInfo> Messages,
    string? MessagesCursor,
    DashboardError? MessagesError,
    QueueMessageInfo? InspectedMessage,
    string? MessageNotFoundId,
    QueueErrorsView Errors,
    bool ColdDatabase = false,
    DashboardError? Error = null,
    IReadOnlyList<QueueTopic>? Topics = null,
    DashboardError? TopicsError = null) : QueuesContent;

public sealed record QueuesTabModel(
    string ProjectId,
    QueuesQuery Query,
    IReadOnlyList<DatabaseChoice> Databases,
    QueuesContent Content,
    DateTimeOffset RenderedAt,
    string? Role)
{
    public bool CanAdminister => Role is null or ProjectRoles.Owner or ProjectRoles.Admin;

    public string ActionUrl(string action) => Query.IsDetail
        ? WorkspaceExpressions.WithQuery(
            QueuesRoutes.ActionUrl(ProjectId, action),
            (QueuesRoutes.TabField, Query.Tab == QueuesRoutes.DefaultTab ? null : Query.Tab),
            (QueuesRoutes.StateField, Query.Tab == QueuesRoutes.MessagesTab ? Query.State : null),
            (QueuesRoutes.RangeField, Query.Range == QueuesRoutes.DefaultRange ? null : Query.Range))
        : QueuesRoutes.ActionUrl(ProjectId, action);

    public string CurrentUrl => Query.PageUrl(ProjectId);

    public string RefreshUrl => QueuesRoutes.FragmentUrl(ProjectId, Query);
}

public static partial class QueueText
{
    public const string DeadState = "dead";
    public const string ReadyState = "ready";
    public const string DelayedState = "delayed";
    public const string InFlightState = "in_flight";
    public const int DefaultMaxAttempts = 5;
    public const int DefaultVisibilitySeconds = 30;
    public const int MaxNameLength = 96;
    public const int MaxKeyLength = 128;
    public const int PreviewLength = 120;
    public const int ErrorPreviewLength = 180;
    public static readonly TimeSpan ExpiredLeaseGrace = TimeSpan.FromSeconds(10);

    public static bool IsUlid(string? value) =>
        value is { Length: 26 } trimmed && UlidRegex().IsMatch(trimmed);

    public static bool IsName(string? value) =>
        value is { Length: > 0 and <= MaxNameLength } trimmed && NameRegex().IsMatch(trimmed);

    public static string NormalizeState(string? raw) => raw?.Trim().ToLowerInvariant() switch
    {
        DeadState => DeadState,
        DelayedState => DelayedState,
        InFlightState => InFlightState,
        _ => ReadyState,
    };

    public static bool IsPurgeableState(string? state) =>
        state is ReadyState or DelayedState or DeadState;

    public static string DeadReasonLabel(string? reason) => reason?.Trim() switch
    {
        null or "" => string.Empty,
        "max_attempts" => "Used all attempts",
        "expired" => "Expired before it was read",
        var other => other.Replace('_', ' '),
    };

    public static string StateLabel(string state) => state switch
    {
        DeadState => "Dead letter",
        InFlightState => "In flight",
        DelayedState => "Delayed",
        _ => "Ready",
    };

    public static string StateTone(string state) => state switch
    {
        DeadState => DashboardTones.Danger,
        InFlightState => DashboardTones.Ok,
        DelayedState => DashboardTones.Info,
        _ => DashboardTones.Muted,
    };

    public static bool HasExpiredLeases(long expiredLeases, DateTimeOffset? oldestExpiredLeaseAt, DateTimeOffset now) =>
        expiredLeases > 0 && oldestExpiredLeaseAt is { } at && now - at > ExpiredLeaseGrace;

    public static bool IsNoConsumer(long ready, long inFlight, DateTimeOffset? oldestReadyAt, DateTimeOffset? lastReceivedAt, int visibilitySeconds, DateTimeOffset now)
    {
        if (ready <= 0 || inFlight > 0 || oldestReadyAt is not { } oldest)
        {
            return false;
        }

        var threshold = TimeSpan.FromSeconds(Math.Max(visibilitySeconds * 2, 120));
        if (now - oldest <= threshold)
        {
            return false;
        }

        return lastReceivedAt is not { } last || now - last > threshold;
    }

    public static bool IsNoConsumerAge(long ready, long inFlight, long? oldestReadyAgeMs, DateTimeOffset? lastReceivedAt, int visibilitySeconds, DateTimeOffset now)
    {
        if (ready <= 0 || inFlight > 0 || oldestReadyAgeMs is not { } ageMs)
        {
            return false;
        }

        var thresholdMs = Math.Max(visibilitySeconds * 2, 120) * 1000L;
        if (ageMs <= thresholdMs)
        {
            return false;
        }

        return lastReceivedAt is not { } last || (now - last).TotalMilliseconds > thresholdMs;
    }

    public static int HealthRank(QueueRow row, DateTimeOffset now) =>
        row.Dead > 0 ? 0
        : HasExpiredLeases(row.ExpiredLeases, row.OldestExpiredLeaseAt, now) ? 1
        : IsNoConsumerAge(row.Ready, row.InFlight, row.OldestReadyAt is { } oldest ? (long)(now - oldest).TotalMilliseconds : null, row.LastReceivedAt, row.VisibilitySeconds, now) ? 2
        : row.Ready + row.Delayed + row.InFlight > 0 ? 3
        : 4;

    public static QueueHealth RowHealth(QueueRow row, DateTimeOffset now)
    {
        if (row.Dead > 0)
        {
            return new QueueHealth("Dead", DashboardTones.Danger, $"{DashboardFormat.Count(row.Dead)} dead {(row.Dead == 1 ? "letter" : "letters")}");
        }

        if (HasExpiredLeases(row.ExpiredLeases, row.OldestExpiredLeaseAt, now))
        {
            return new QueueHealth("Expired leases", DashboardTones.Warn, $"{DashboardFormat.Count(row.ExpiredLeases)} expired");
        }

        var ageMs = row.OldestReadyAt is { } oldest ? (long?)(now - oldest).TotalMilliseconds : null;
        if (IsNoConsumerAge(row.Ready, row.InFlight, ageMs, row.LastReceivedAt, row.VisibilitySeconds, now))
        {
            return new QueueHealth("No consumer", DashboardTones.Warn, "Ready messages are waiting");
        }

        if (row.Ready + row.Delayed + row.InFlight > 0)
        {
            return new QueueHealth("Queued", DashboardTones.Info, $"{DashboardFormat.Count(row.Ready)} ready · {DashboardFormat.Count(row.Delayed)} delayed");
        }

        return new QueueHealth("Idle", DashboardTones.Muted, "No pending messages");
    }

    public static QueueHealth StatsHealth(QueueStats stats, DateTimeOffset now)
    {
        if (stats.Paused)
        {
            return new QueueHealth("Paused", DashboardTones.Warn, "Consumers get no messages until the queue is resumed");
        }

        if (stats.Dead > 0)
        {
            return new QueueHealth("Dead", DashboardTones.Danger, $"{DashboardFormat.Count(stats.Dead)} dead {(stats.Dead == 1 ? "letter" : "letters")}");
        }

        if (HasExpiredLeases(stats.ExpiredLeases, stats.OldestExpiredLeaseAt, now))
        {
            return new QueueHealth("Expired leases", DashboardTones.Warn, $"{DashboardFormat.Count(stats.ExpiredLeases)} expired");
        }

        if (IsNoConsumer(stats.Ready, stats.InFlight, stats.OldestReadyAt, stats.LastReceivedAt, stats.VisibilitySeconds, now))
        {
            return new QueueHealth("No consumer", DashboardTones.Warn, "Ready messages are waiting");
        }

        if (stats.Ready + stats.Delayed + stats.InFlight > 0)
        {
            return new QueueHealth("Queued", DashboardTones.Info, $"{DashboardFormat.Count(stats.Ready)} ready · {DashboardFormat.Count(stats.Delayed)} delayed");
        }

        return new QueueHealth("Idle", DashboardTones.Muted, "No pending messages");
    }

    public static QueueHealth ProjectHealth(IReadOnlyList<QueueRow> rows, DateTimeOffset now)
    {
        if (rows.Count == 0)
        {
            return new QueueHealth("No queues", DashboardTones.Muted, "No queues exist in this project yet");
        }

        var dead = rows.Sum(static r => r.Dead);
        var expired = rows.Sum(static r => r.ExpiredLeases);
        var ready = rows.Sum(static r => r.Ready);
        var waiting = rows.Count(r => IsNoConsumerAge(r.Ready, r.InFlight, r.OldestReadyAt is { } o ? (long)(now - o).TotalMilliseconds : null, r.LastReceivedAt, r.VisibilitySeconds, now));
        if (dead > 0)
        {
            var detail = $"{DashboardFormat.Count(dead)} dead" + (expired > 0 ? $" · {DashboardFormat.Count(expired)} expired {(expired == 1 ? "lease" : "leases")}" : string.Empty) + $" · {DashboardFormat.Count(ready)} ready in {DashboardFormat.Count(rows.Count)} {(rows.Count == 1 ? "queue" : "queues")}";
            return new QueueHealth("Dead letters", DashboardTones.Danger, detail);
        }

        if (expired > 0)
        {
            return new QueueHealth("Expired leases", DashboardTones.Warn, $"{DashboardFormat.Count(expired)} expired {(expired == 1 ? "lease" : "leases")} · {DashboardFormat.Count(ready)} ready in {DashboardFormat.Count(rows.Count)} {(rows.Count == 1 ? "queue" : "queues")}");
        }

        if (waiting > 0)
        {
            return new QueueHealth("No consumer", DashboardTones.Warn, $"{DashboardFormat.Count(waiting)} {(waiting == 1 ? "queue has" : "queues have")} waiting messages");
        }

        return new QueueHealth("Healthy", DashboardTones.Ok, $"{DashboardFormat.Count(ready)} ready across {DashboardFormat.Count(rows.Count)} {(rows.Count == 1 ? "queue" : "queues")}");
    }

    public static QueueDelta? Delta(long current, long previous, bool higherIsWorse = false)
    {
        if (previous <= 0 && current <= 0)
        {
            return null;
        }

        if (previous <= 0)
        {
            return new QueueDelta("New", higherIsWorse ? DashboardTones.Warn : DashboardTones.Muted);
        }

        var diff = (current - previous) * 100d / previous;
        if (Math.Abs(diff) < 0.5d)
        {
            return new QueueDelta("0% vs prev", DashboardTones.Muted);
        }

        var sign = diff > 0 ? "+" : string.Empty;
        var tone = higherIsWorse
            ? (diff > 0 ? DashboardTones.Danger : DashboardTones.Ok)
            : DashboardTones.Muted;
        return new QueueDelta($"{sign}{diff.ToString("0.#", CultureInfo.InvariantCulture)}% vs prev", tone);
    }

    public static QueueDelta? DeltaMs(double? current, double? previous)
    {
        if (current is not { } cur || previous is not { } prev || prev <= 0d)
        {
            return null;
        }

        var diff = (cur - prev) * 100d / prev;
        if (Math.Abs(diff) < 0.5d)
        {
            return new QueueDelta("0% vs prev", DashboardTones.Muted);
        }

        var sign = diff > 0 ? "+" : string.Empty;
        return new QueueDelta($"{sign}{diff.ToString("0.#", CultureInfo.InvariantCulture)}% vs prev", diff > 15d ? DashboardTones.Warn : DashboardTones.Muted);
    }

    public static string Milliseconds(double? ms) => ms is not { } value
        ? "—"
        : value >= 1000d
            ? $"{(value / 1000d).ToString("0.##", CultureInfo.InvariantCulture)} s"
            : $"{value.ToString("0.#", CultureInfo.InvariantCulture)} ms";

    public static string ShortMessageId(string id) =>
        id.Length > 14 ? $"{id[..6]}…{id[^4..]}" : id;

    public static string Rate(QueueThroughputRate? rate) =>
        rate is null || (rate.InPerSecond <= 0.05d && rate.OutPerSecond <= 0.05d)
            ? string.Empty
            : $"{rate.InPerSecond.ToString("0.0", CultureInfo.InvariantCulture)}/s in · {rate.OutPerSecond.ToString("0.0", CultureInfo.InvariantCulture)}/s out";

    public static string Visibility(int seconds) =>
        seconds % 60 == 0 && seconds >= 60 ? $"{seconds / 60} min" : $"{seconds} s";

    public static string Limits(QueueStats stats)
    {
        ArgumentNullException.ThrowIfNull(stats);
        var parts = new List<string>(4) { $"{Attempts(stats.MaxAttempts)} · {Visibility(stats.VisibilitySeconds)} lease" };
        if (stats.MaxInFlight is { } inFlight)
        {
            parts.Add($"up to {DashboardFormat.Count(inFlight)} in flight");
        }

        if (stats.RateLimit is { } rate)
        {
            parts.Add($"{DashboardFormat.Count(rate.Messages)} per {(rate.Seconds == 1 ? "second" : $"{DashboardFormat.Count(rate.Seconds)} seconds")}");
        }

        return string.Join(" · ", parts);
    }

    public static string Filter(JsonElement? filter) =>
        filter is { ValueKind: JsonValueKind.Object } value ? value.GetRawText() : string.Empty;

    public static string Attempts(int count) =>
        count == 1 ? "1 attempt" : $"{DashboardFormat.Count(count)} attempts";

    public static string Body(JsonElement body)
    {
        if (body.ValueKind == JsonValueKind.Undefined)
        {
            return "null";
        }

        var text = body.GetRawText();
        return text.Length <= PreviewLength ? text : $"{text[..PreviewLength]}…";
    }

    public static string PrettyBody(JsonElement body) =>
        body.ValueKind == JsonValueKind.Undefined ? "null" : WorkspaceJson.Format(body);

    public static string ErrorPreview(string? error)
    {
        if (string.IsNullOrWhiteSpace(error))
        {
            return string.Empty;
        }

        var trimmed = error.Trim();
        return trimmed.Length <= ErrorPreviewLength ? trimmed : $"{trimmed[..ErrorPreviewLength]}…";
    }

    public static string Age(DateTimeOffset? at, DateTimeOffset now)
    {
        if (at is not { } timestamp)
        {
            return "—";
        }

        var age = now - timestamp;
        if (age.TotalSeconds < 0)
        {
            var ahead = -age;
            return ahead.TotalSeconds < 60 ? $"in {(int)ahead.TotalSeconds}s"
                : ahead.TotalMinutes < 60 ? $"in {(int)ahead.TotalMinutes}m"
                : ahead.TotalHours < 24 ? $"in {(int)ahead.TotalHours}h {ahead.Minutes}m"
                : $"in {(int)ahead.TotalDays}d";
        }

        return age.TotalSeconds < 1 ? "just now"
            : age.TotalMinutes < 1 ? $"{(int)age.TotalSeconds}s"
            : age.TotalHours < 1 ? $"{(int)age.TotalMinutes}m"
            : age.TotalDays < 1 ? $"{(int)age.TotalHours}h {age.Minutes}m"
            : $"{(int)age.TotalDays}d {age.Hours}h";
    }

    public static string Ago(DateTimeOffset? at, DateTimeOffset now)
    {
        if (at is not { } timestamp)
        {
            return "Unknown";
        }

        var age = Age(timestamp, now);
        return age == "just now" ? age : $"{age} ago";
    }

    public static string BucketLabel(DateTimeOffset at, string range) => range switch
    {
        "1h" or "24h" => at.ToUniversalTime().ToString("HH:mm", CultureInfo.InvariantCulture),
        _ => at.ToUniversalTime().ToString("MMM d", CultureInfo.InvariantCulture),
    };

    public static string BucketTime(DateTimeOffset at) =>
        at.ToUniversalTime().ToString("MMM d, HH:mm 'UTC'", CultureInfo.InvariantCulture);

    public static string SparklinePath(IReadOnlyList<double?> values, int width = 88, int height = 22)
    {
        if (values.Count < 2)
        {
            return string.Empty;
        }

        var max = values.Where(static v => v.HasValue).Select(static v => v!.Value).DefaultIfEmpty(0d).Max();
        var top = Math.Max(1d, max);
        var segments = new System.Text.StringBuilder();
        var open = false;
        for (var i = 0; i < values.Count; i++)
        {
            if (values[i] is not { } val)
            {
                open = false;
                continue;
            }

            var x = (double)i * width / Math.Max(1, values.Count - 1);
            var y = height - 2d - Math.Clamp(val / top, 0d, 1d) * (height - 4d);
            segments.Append(open ? " L" : " M")
                .Append(x.ToString("0.#", CultureInfo.InvariantCulture))
                .Append(' ')
                .Append(y.ToString("0.#", CultureInfo.InvariantCulture));
            open = true;
        }

        return segments.ToString().TrimStart();
    }

    [GeneratedRegex("^[0-9A-HJKMNP-TV-Z]{26}$", RegexOptions.IgnoreCase)]
    private static partial Regex UlidRegex();

    [GeneratedRegex("^[A-Za-z0-9_:\\-]{1,96}$")]
    private static partial Regex NameRegex();
}
