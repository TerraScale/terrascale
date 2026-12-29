using System.Text.Json;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Databases.Models;

public sealed record MessagingHealth(string Label, string Tone, string Detail);

public sealed record QueueThroughputRate(double InPerSecond, double OutPerSecond);

public sealed record QueueDetailViewData(
    QueueStats Stats,
    string State,
    IReadOnlyList<QueueMessageInfo> Messages,
    string? NextCursor,
    string Cursor,
    QueueMessageInfo? InspectedMessage,
    string? MessageNotFoundId,
    DashboardError? MessagesError,
    QueueThroughputRate? Rate);

public sealed record QueueOverview(
    IReadOnlyList<QueueStats> Queues,
    DashboardError? Error,
    bool Skipped = false)
{
    public static QueueOverview Cold { get; } = new([], null, true);

    public string? NextCursor { get; init; }

    public string Cursor { get; init; } = string.Empty;

    public IReadOnlyDictionary<string, QueueThroughputRate> Rates { get; init; } =
        new Dictionary<string, QueueThroughputRate>(StringComparer.Ordinal);

    public QueueDetailViewData? Selected { get; init; }

    public DashboardError? SelectedError { get; init; }

    public long Ready => Queues.Sum(static queue => queue.Ready);

    public long Delayed => Queues.Sum(static queue => queue.Delayed);

    public long InFlight => Queues.Sum(static queue => queue.InFlight);

    public long Dead => Queues.Sum(static queue => queue.Dead);

    public long ExpiredLeases => Queues.Sum(static queue => queue.ExpiredLeases);

    public long Enqueued => Queues.Sum(static queue => queue.Enqueued);

    public long Acknowledged => Queues.Sum(static queue => queue.Acknowledged);

    public long Backlog => Ready + Delayed + InFlight;

    public int QueuesWithDead => Queues.Count(static queue => queue.Dead > 0);

    public DateTimeOffset? OldestReadyAt =>
        Queues.Where(static queue => queue.OldestReadyAt is not null).Min(static queue => queue.OldestReadyAt);

    public QueueThroughputRate? TotalRate
    {
        get
        {
            if (Rates.Count == 0)
            {
                return null;
            }

            var inRate = 0d;
            var outRate = 0d;
            foreach (var rate in Rates.Values)
            {
                inRate += rate.InPerSecond;
                outRate += rate.OutPerSecond;
            }

            return new QueueThroughputRate(inRate, outRate);
        }
    }

    public static long QueueBacklog(QueueStats queue)
    {
        ArgumentNullException.ThrowIfNull(queue);
        return queue.Ready + queue.Delayed + queue.InFlight;
    }

    public static bool HasExpiredLeases(QueueStats queue, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(queue);
        return queue.ExpiredLeases > 0
            && queue.OldestExpiredLeaseAt is { } at
            && now - at > MessagingText.ExpiredLeaseGrace;
    }

    public static bool IsNoConsumer(QueueStats queue, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(queue);
        if (queue.Ready <= 0 || queue.InFlight > 0 || queue.OldestReadyAt is not { } oldest)
        {
            return false;
        }

        var threshold = TimeSpan.FromSeconds(Math.Max(queue.VisibilitySeconds * 2, 120));
        if (now - oldest <= threshold)
        {
            return false;
        }

        return queue.LastReceivedAt is not { } last || now - last > threshold;
    }

    public static int HealthRank(QueueStats queue, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(queue);
        if (queue.Dead > 0) { return 0; }
        if (HasExpiredLeases(queue, now)) { return 1; }
        if (IsNoConsumer(queue, now)) { return 2; }
        if (queue.InFlight > 0) { return 3; }
        if (QueueBacklog(queue) > 0) { return 4; }
        if (queue.Enqueued > 0) { return 5; }
        return 6;
    }

    public static IReadOnlyList<QueueStats> SortProblemsFirst(IReadOnlyList<QueueStats> queues, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(queues);
        return [.. queues
            .OrderBy(queue => HealthRank(queue, now))
            .ThenByDescending(static queue => queue.Dead)
            .ThenByDescending(static queue => queue.ExpiredLeases)
            .ThenBy(static queue => queue.OldestReadyAt ?? DateTimeOffset.MaxValue)
            .ThenBy(static queue => queue.Name, StringComparer.Ordinal)];
    }

    public static MessagingHealth QueueHealth(QueueStats queue, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(queue);
        if (queue.Dead > 0)
        {
            return new(
                "Dead",
                DashboardTones.Danger,
                queue.Dead == 1 ? "1 message exhausted max attempts" : $"{DashboardFormat.Count(queue.Dead)} messages exhausted max attempts");
        }

        if (HasExpiredLeases(queue, now))
        {
            var noun = queue.ExpiredLeases == 1 ? "1 message" : $"{DashboardFormat.Count(queue.ExpiredLeases)} messages";
            return new(
                "Expired leases",
                DashboardTones.Warn,
                $"A consumer took {noun} and did not finish in time");
        }

        if (IsNoConsumer(queue, now))
        {
            var detail = queue.LastReceivedAt is { } last
                ? $"Last read {MessagingText.Ago(last, now)}"
                : "Last read unknown";
            return new("No consumer", DashboardTones.Warn, detail);
        }

        if (queue.InFlight > 0)
        {
            return new(
                "Processing",
                DashboardTones.Ok,
                $"{DashboardFormat.Count(queue.InFlight)} in flight");
        }

        if (QueueBacklog(queue) > 0)
        {
            return new(
                "Queued",
                DashboardTones.Info,
                $"{DashboardFormat.Count(queue.Ready)} ready · {DashboardFormat.Count(queue.Delayed)} delayed");
        }

        if (queue.Enqueued > 0)
        {
            return new(
                "Healthy",
                DashboardTones.Ok,
                $"{DashboardFormat.Count(queue.Acknowledged)} acknowledged");
        }

        return new("Idle", DashboardTones.Muted, "No messages sent yet");
    }

    public MessagingHealth OverallHealth(DateTimeOffset now, AnalyticsEndpointStat? apiTraffic = null)
    {
        if (Skipped)
        {
            return new("Cold storage", DashboardTones.Info, "Hydrate this database to inspect queues");
        }

        if (Error is not null)
        {
            return new("Unavailable", DashboardTones.Danger, "Queue service could not be reached");
        }

        var expiredQueues = Queues.Count(queue => HasExpiredLeases(queue, now));
        var waitingQueues = Queues.Count(queue => IsNoConsumer(queue, now));
        var parts = new List<string>();
        if (Dead > 0)
        {
            parts.Add($"{DashboardFormat.Count(Dead)} dead");
        }

        if (expiredQueues > 0)
        {
            parts.Add(expiredQueues == 1 ? "1 expired lease" : $"{DashboardFormat.Count(expiredQueues)} expired leases");
        }

        if (waitingQueues > 0)
        {
            parts.Add($"{DashboardFormat.Count(waitingQueues)} no consumer");
        }

        parts.Add($"{DashboardFormat.Count(Ready)} ready in {DashboardFormat.Count(Queues.Count)} {(Queues.Count == 1 ? "queue" : "queues")}");
        var summary = string.Join(" · ", parts);

        if (Dead > 0)
        {
            return new("Dead letters", DashboardTones.Danger, summary);
        }

        if (expiredQueues > 0)
        {
            return new("Expired leases", DashboardTones.Warn, summary);
        }

        if (waitingQueues > 0)
        {
            return new("No consumer", DashboardTones.Warn, summary);
        }

        if (apiTraffic is { Requests: > 0 } stat && (double)stat.Errors / stat.Requests >= 0.05d)
        {
            return new(
                "API errors",
                DashboardTones.Warn,
                $"{DashboardFormat.Count(stat.Errors)} of {DashboardFormat.Count(stat.Requests)} queue API requests failed");
        }

        if (Queues.Count == 0)
        {
            return new("No queues", DashboardTones.Muted, "No queues exist in this database yet");
        }

        if (InFlight > 0)
        {
            return new("Healthy", DashboardTones.Ok, summary);
        }

        if (Backlog > 0)
        {
            return new("Queued", DashboardTones.Info, summary);
        }

        if (Enqueued > 0)
        {
            return new("Healthy", DashboardTones.Ok, summary);
        }

        return new("Idle", DashboardTones.Muted, summary);
    }
}

public sealed record ChannelOverview(IReadOnlyList<ChannelStats> Channels, DashboardError? Error, bool Skipped = false)
{
    public static ChannelOverview Cold { get; } = new([], null, true);

    public long Subscribers => Channels.Sum(static channel => (long)channel.Subscribers);

    public long Present => Channels.Sum(static channel => (long)channel.Present);

    public long Published => Channels.Sum(static channel => channel.Published);

    public int ActiveChannels => Channels.Count(static channel => channel.Subscribers > 0 || channel.Present > 0);

    public int QuietChannels => Channels.Count(static channel => channel.Subscribers == 0 && channel.Present == 0);

    public MessagingHealth OverallHealth(AnalyticsEndpointStat? apiTraffic = null)
    {
        if (Error is not null)
        {
            return new("Unavailable", DashboardTones.Warn, "Channel statistics could not be loaded");
        }

        if (apiTraffic is { Requests: > 0 } stat && (double)stat.Errors / stat.Requests >= 0.05d)
        {
            return new(
                "Elevated errors",
                DashboardTones.Danger,
                $"{DashboardFormat.Count(stat.Errors)} of {DashboardFormat.Count(stat.Requests)} realtime API requests failed");
        }

        if (Subscribers > 0 || Present > 0)
        {
            return new(
                "Active",
                DashboardTones.Ok,
                $"{DashboardFormat.Count(Subscribers)} open subscriptions · {DashboardFormat.Count(Present)} present");
        }

        if (Published > 0 || Channels.Count > 0)
        {
            return new(
                "No live listeners",
                DashboardTones.Info,
                $"{DashboardFormat.Count(Published)} events published on this node");
        }

        return new("Idle", DashboardTones.Muted, "No recent channel activity on this server");
    }

    public IReadOnlyList<BreakdownBarItem> ActivityBreakdown(out string heading)
    {
        if (Published > 0)
        {
            heading = "Published events by channel";
            return [.. Channels
                .Where(static channel => channel.Published > 0)
                .OrderByDescending(static channel => channel.Published)
                .ThenBy(static channel => channel.Name, StringComparer.Ordinal)
                .Take(5)
                .Select(channel => new BreakdownBarItem(
                    channel.Name,
                    DashboardFormat.Count(channel.Published),
                    Share(channel.Published, Published),
                    $"{DashboardFormat.Count(channel.Subscribers)} sub · {DashboardFormat.Count(channel.Present)} present",
                    channel.Subscribers > 0 || channel.Present > 0 ? DashboardTones.Accent : "slate"))];
        }

        if (Subscribers > 0)
        {
            heading = "Open subscribers by channel";
            return [.. Channels
                .Where(static channel => channel.Subscribers > 0)
                .OrderByDescending(static channel => channel.Subscribers)
                .ThenBy(static channel => channel.Name, StringComparer.Ordinal)
                .Take(5)
                .Select(channel => new BreakdownBarItem(
                    channel.Name,
                    DashboardFormat.Count(channel.Subscribers),
                    Share(channel.Subscribers, Subscribers),
                    $"{DashboardFormat.Count(channel.Present)} present",
                    "sky"))];
        }

        if (Present > 0)
        {
            heading = "Presence by channel";
            return [.. Channels
                .Where(static channel => channel.Present > 0)
                .OrderByDescending(static channel => channel.Present)
                .ThenBy(static channel => channel.Name, StringComparer.Ordinal)
                .Take(5)
                .Select(channel => new BreakdownBarItem(
                    channel.Name,
                    DashboardFormat.Count(channel.Present),
                    Share(channel.Present, Present),
                    "Relayed or local presence",
                    "teal"))];
        }

        heading = "Channel activity";
        return [];
    }

    private static double Share(long part, long total) => total > 0 ? Math.Clamp((double)part / total * 100d, 0d, 100d) : 0d;
}

public sealed record ConfigureQueueInput(string Database, string Queue, string MaxAttempts, string VisibilitySeconds);

public sealed record SendQueueMessageInput(
    string Database,
    string Queue,
    string Body,
    string DelaySeconds,
    string Group,
    string DeduplicationId);

public sealed record ReplayDeadInput(string Database, string Queue, string MessageId);

public sealed record ReplaySelectedDeadInput(string Database, string Queue, string MessageIds);

public sealed record ReplayAllDeadInput(string Database, string Queue);

public sealed record PurgeQueueInput(string Database, string Queue, string State, string ConfirmName);

public sealed record DeleteQueueInput(string Database, string Queue, bool Force, string ConfirmName);

public sealed record BroadcastInput(string Database, string Channel, string Event, string Data);

public static class MessagingText
{
    public const int MaxNameLength = 96;
    public const int MaxQueueKeyLength = 128;
    public const int MaxDelaySeconds = 86_400;
    public const int DefaultMaxAttempts = 5;
    public const int DefaultVisibilitySeconds = 30;
    public const int PreviewLength = 120;
    public const int ErrorPreviewLength = 240;
    public const string QueuesEndpointGroup = "queues";
    public const string RealtimeEndpointGroup = "realtime";
    public static readonly TimeSpan ExpiredLeaseGrace = TimeSpan.FromSeconds(10);

    public static bool IsResourceName(string name)
    {
        if (name.Length is 0 or > MaxNameLength)
        {
            return false;
        }

        foreach (var c in name)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '_' or ':' or '-'))
            {
                return false;
            }
        }

        return true;
    }

    public static bool IsUlid(string value)
    {
        if (value.Length != 26)
        {
            return false;
        }

        foreach (var c in value)
        {
            var upper = char.ToUpperInvariant(c);
            var valid = (upper >= '0' && upper <= '9')
                || (upper >= 'A' && upper <= 'H')
                || (upper >= 'J' && upper <= 'K')
                || (upper >= 'M' && upper <= 'N')
                || (upper >= 'P' && upper <= 'T')
                || (upper >= 'V' && upper <= 'Z');
            if (!valid)
            {
                return false;
            }
        }

        return true;
    }

    public static string NormalizeState(string raw) => raw switch
    {
        QueueMessageStates.Ready => QueueMessageStates.Ready,
        QueueMessageStates.Delayed => QueueMessageStates.Delayed,
        QueueMessageStates.InFlight => QueueMessageStates.InFlight,
        QueueMessageStates.Dead => QueueMessageStates.Dead,
        _ => string.Empty,
    };

    public static bool IsPurgeableState(string state) =>
        state is QueueMessageStates.Ready or QueueMessageStates.Delayed or QueueMessageStates.Dead;

    public static string StateLabel(string state) => state switch
    {
        QueueMessageStates.Dead => "Dead letter",
        QueueMessageStates.InFlight => "In flight",
        QueueMessageStates.Delayed => "Delayed",
        _ => "Ready",
    };

    public static string StateTone(string state) => state switch
    {
        QueueMessageStates.Dead => DashboardTones.Danger,
        QueueMessageStates.InFlight => DashboardTones.Ok,
        QueueMessageStates.Delayed => DashboardTones.Info,
        _ => DashboardTones.Muted,
    };

    public static string DeadReasonLabel(string? reason) => reason?.Trim() switch
    {
        null or "" => string.Empty,
        "max_attempts" => "Used all attempts",
        var other => other.Replace('_', ' '),
    };

    public static string ShortMessageId(string id) =>
        id.Length > 14 ? $"{id[..6]}…{id[^4..]}" : id;

    public static string Rate(QueueThroughputRate? rate) =>
        rate is null
            ? string.Empty
            : $"{rate.InPerSecond.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)}/s in · {rate.OutPerSecond.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)}/s out";

    public static AnalyticsEndpointStat? EndpointTraffic(ProjectAnalytics? analytics, string group) =>
        analytics?.Endpoints.FirstOrDefault(endpoint => string.Equals(endpoint.EndpointGroup, group, StringComparison.OrdinalIgnoreCase));

    public static double? EndpointErrorRate(AnalyticsEndpointStat? stat) =>
        stat is { Requests: > 0 } ? Math.Clamp((double)stat.Errors / stat.Requests, 0d, 1d) : null;

    public static string Body(JsonElement body)
    {
        if (body.ValueKind == JsonValueKind.Undefined)
        {
            return "null";
        }

        var text = body.GetRawText();
        return text.Length <= PreviewLength ? text : $"{text[..PreviewLength]}…";
    }

    public static string ErrorPreview(string? error)
    {
        if (string.IsNullOrWhiteSpace(error))
        {
            return string.Empty;
        }

        var trimmed = error.Trim();
        return trimmed.Length <= ErrorPreviewLength ? trimmed : $"{trimmed[..ErrorPreviewLength]}…";
    }

    public static string PrettyBody(JsonElement body) =>
        body.ValueKind == JsonValueKind.Undefined ? "null" : WorkspaceJson.Format(body);

    public static string Visibility(int seconds) =>
        seconds % 60 == 0 && seconds >= 60 ? $"{seconds / 60} min" : $"{seconds} s";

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

    public static string DomId(string prefix, string database, string name)
    {
        Span<char> buffer = stackalloc char[name.Length];
        for (var i = 0; i < name.Length; i++)
        {
            buffer[i] = char.IsAsciiLetterOrDigit(name[i]) || name[i] is '-' or '_' ? name[i] : '-';
        }

        return $"{prefix}-{database}-{new string(buffer)}";
    }

    public static string SafeSignalSuffix(string name)
    {
        Span<char> buffer = stackalloc char[name.Length];
        for (var i = 0; i < name.Length; i++)
        {
            buffer[i] = char.IsAsciiLetterOrDigit(name[i]) ? name[i] : '_';
        }

        return new string(buffer);
    }
}
