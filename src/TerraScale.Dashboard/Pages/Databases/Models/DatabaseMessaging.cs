using System.Text.Json;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Databases.Models;

public sealed record QueueDeadLetters(string Queue, IReadOnlyList<QueueDeadMessage> Messages, DashboardError? Error);

public sealed record MessagingHealth(string Label, string Tone, string Detail);

public sealed record QueueOverview(
    IReadOnlyList<QueueStats> Queues,
    IReadOnlyList<QueueDeadLetters> DeadLetters,
    DashboardError? Error,
    bool Skipped = false)
{
    public static QueueOverview Cold { get; } = new([], [], null, true);

    public long Ready => Queues.Sum(static queue => queue.Ready);

    public long Delayed => Queues.Sum(static queue => queue.Delayed);

    public long InFlight => Queues.Sum(static queue => queue.InFlight);

    public long Dead => Queues.Sum(static queue => queue.Dead);

    public long Enqueued => Queues.Sum(static queue => queue.Enqueued);

    public long Acknowledged => Queues.Sum(static queue => queue.Acknowledged);

    public long Backlog => Ready + Delayed + InFlight;

    public long TotalTracked => Backlog + Dead;

    public int QueuesWithDead => Queues.Count(static queue => queue.Dead > 0);

    public int QueuesWithBacklog => Queues.Count(static queue => QueueBacklog(queue) > 0);

    public double? CompletionRate => Enqueued > 0 ? Math.Clamp((double)Acknowledged / Enqueued, 0d, 1d) : null;

    public double? DeadShare => Enqueued > 0 ? Math.Clamp((double)Dead / Enqueued, 0d, 1d) : null;

    public DateTimeOffset? OldestAt => Queues.Where(static queue => queue.OldestAt is not null).Min(static queue => queue.OldestAt);

    public static long QueueBacklog(QueueStats queue)
    {
        ArgumentNullException.ThrowIfNull(queue);
        return queue.Ready + queue.Delayed + queue.InFlight;
    }

    public static double? QueueCompletionRate(QueueStats queue)
    {
        ArgumentNullException.ThrowIfNull(queue);
        return queue.Enqueued > 0 ? Math.Clamp((double)queue.Acknowledged / queue.Enqueued, 0d, 1d) : null;
    }

    public static bool IsWaitingForConsumers(QueueStats queue, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(queue);
        if (queue.Ready <= 0 || queue.InFlight > 0 || queue.OldestAt is not { } oldest)
        {
            return false;
        }

        var threshold = TimeSpan.FromSeconds(Math.Max(queue.VisibilitySeconds * 2, 60));
        return now - oldest >= threshold;
    }

    public static MessagingHealth QueueHealth(QueueStats queue, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(queue);
        if (queue.Dead > 0)
        {
            return new(
                "Dead letters",
                DashboardTones.Danger,
                queue.Dead == 1 ? "1 message exhausted max attempts" : $"{DashboardFormat.Count(queue.Dead)} messages exhausted max attempts");
        }

        if (IsWaitingForConsumers(queue, now))
        {
            return new(
                "Waiting",
                DashboardTones.Warn,
                $"Ready backlog waiting {MessagingText.Age(queue.OldestAt, now)} with no active leases");
        }

        if (queue.InFlight > 0)
        {
            return new(
                "Processing",
                DashboardTones.Ok,
                $"{DashboardFormat.Count(queue.InFlight)} leased to consumers");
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
                $"{DashboardFormat.Count(queue.Acknowledged)} acknowledged with zero dead letters");
        }

        return new("Idle", DashboardTones.Muted, "Configured with no messages sent yet");
    }

    public MessagingHealth OverallHealth(DateTimeOffset now, AnalyticsEndpointStat? apiTraffic = null)
    {
        if (Skipped)
        {
            return new("Cold storage", DashboardTones.Info, "Hydrate this database to inspect queues");
        }

        if (Error is not null)
        {
            return new("Unavailable", DashboardTones.Warn, "Queue statistics could not be loaded");
        }

        if (Dead > 0)
        {
            var queueText = QueuesWithDead == 1 ? "1 queue" : $"{DashboardFormat.Count(QueuesWithDead)} queues";
            return new(
                "Dead letters",
                DashboardTones.Danger,
                $"{DashboardFormat.Count(Dead)} dead across {queueText}");
        }

        var waiting = Queues.Count(queue => IsWaitingForConsumers(queue, now));
        if (waiting > 0)
        {
            return new(
                "Waiting for consumers",
                DashboardTones.Warn,
                waiting == 1 ? "1 queue has ready messages with no active leases" : $"{DashboardFormat.Count(waiting)} queues have ready messages with no active leases");
        }

        if (apiTraffic is { Requests: > 0 } stat && (double)stat.Errors / stat.Requests >= 0.05d)
        {
            return new(
                "API errors",
                DashboardTones.Warn,
                $"{DashboardFormat.Count(stat.Errors)} of {DashboardFormat.Count(stat.Requests)} queue API requests failed");
        }

        if (InFlight > 0)
        {
            return new("Processing", DashboardTones.Ok, $"{DashboardFormat.Count(InFlight)} in flight · {DashboardFormat.Count(Ready)} ready");
        }

        if (Backlog > 0)
        {
            return new("Queued", DashboardTones.Info, $"{DashboardFormat.Count(Backlog)} outstanding across {DashboardFormat.Count(QueuesWithBacklog)} queues");
        }

        if (Enqueued > 0)
        {
            return new("Healthy", DashboardTones.Ok, "Backlog drained with zero dead letters");
        }

        return new("Idle", DashboardTones.Muted, Queues.Count == 0 ? "No queues yet" : "No messages enqueued yet");
    }

    public IReadOnlyList<BreakdownBarItem> BacklogBreakdown()
    {
        if (TotalTracked <= 0)
        {
            return [];
        }

        List<BreakdownBarItem> items =
        [
            new("Ready", DashboardFormat.Count(Ready), Share(Ready, TotalTracked), "Due now for receive", DashboardTones.Accent),
            new("Delayed", DashboardFormat.Count(Delayed), Share(Delayed, TotalTracked), "Scheduled or backing off", "sky"),
            new("In flight", DashboardFormat.Count(InFlight), Share(InFlight, TotalTracked), "Leased to active workers", "teal"),
        ];
        if (Dead > 0)
        {
            items.Add(new("Dead letters", DashboardFormat.Count(Dead), Share(Dead, TotalTracked), "Exhausted max attempts", DashboardTones.Danger));
        }

        return items;
    }

    public IReadOnlyList<BreakdownBarItem> QueueShareBreakdown(out string heading)
    {
        if (TotalTracked > 0)
        {
            heading = "Messages by queue";
            return [.. Queues
                .Select(static queue => (Queue: queue, Count: QueueBacklog(queue) + queue.Dead))
                .Where(static item => item.Count > 0)
                .OrderByDescending(static item => item.Queue.Dead > 0)
                .ThenByDescending(static item => item.Count)
                .ThenBy(static item => item.Queue.Name, StringComparer.Ordinal)
                .Take(5)
                .Select(item => new BreakdownBarItem(
                    item.Queue.Name,
                    DashboardFormat.Count(item.Count),
                    Share(item.Count, TotalTracked),
                    QueueStateSummary(item.Queue),
                    item.Queue.Dead > 0 ? DashboardTones.Danger : DashboardTones.Accent))];
        }

        if (Enqueued > 0)
        {
            heading = "Lifetime volume by queue";
            return [.. Queues
                .Where(static queue => queue.Enqueued > 0)
                .OrderByDescending(static queue => queue.Enqueued)
                .ThenBy(static queue => queue.Name, StringComparer.Ordinal)
                .Take(5)
                .Select(queue => new BreakdownBarItem(
                    queue.Name,
                    DashboardFormat.Count(queue.Enqueued),
                    Share(queue.Enqueued, Enqueued),
                    $"{DashboardFormat.Count(queue.Acknowledged)} acked ({DashboardFormat.Percent(QueueCompletionRate(queue) ?? 0d)})",
                    "teal"))];
        }

        heading = "Messages by queue";
        return [];
    }

    private static string QueueStateSummary(QueueStats queue)
    {
        List<string> states = [];
        if (queue.Ready > 0) { states.Add($"{DashboardFormat.Count(queue.Ready)} ready"); }
        if (queue.Delayed > 0) { states.Add($"{DashboardFormat.Count(queue.Delayed)} delayed"); }
        if (queue.InFlight > 0) { states.Add($"{DashboardFormat.Count(queue.InFlight)} in flight"); }
        if (queue.Dead > 0) { states.Add($"{DashboardFormat.Count(queue.Dead)} dead"); }
        return string.Join(" · ", states);
    }

    private static double Share(long part, long total) => total > 0 ? Math.Clamp((double)part / total * 100d, 0d, 100d) : 0d;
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

public sealed record ReplayAllDeadInput(string Database, string Queue, string MessageIds);

public sealed record BroadcastInput(string Database, string Channel, string Event, string Data);

public static class MessagingText
{
    public const int MaxNameLength = 96;
    public const int MaxQueueKeyLength = 128;
    public const int MaxDelaySeconds = 86_400;
    public const int DefaultMaxAttempts = 5;
    public const int DefaultVisibilitySeconds = 30;
    public const int MaxDeadQueues = 10;
    public const int PreviewLength = 140;
    public const string QueuesEndpointGroup = "queues";
    public const string RealtimeEndpointGroup = "realtime";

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

    public static string FullBody(JsonElement body) =>
        body.ValueKind == JsonValueKind.Undefined ? "null" : body.GetRawText();

    public static string PrettyBody(JsonElement body) =>
        body.ValueKind == JsonValueKind.Undefined ? "null" : WorkspaceJson.Format(body);

    public static string Visibility(int seconds) =>
        seconds % 60 == 0 && seconds >= 60 ? $"{seconds / 60} min" : $"{seconds} s";

    public static string Age(DateTimeOffset? oldest, DateTimeOffset now)
    {
        if (oldest is not { } at)
        {
            return "—";
        }

        var age = now - at;
        return age.TotalSeconds < 1 ? "just now"
            : age.TotalMinutes < 1 ? $"{(int)age.TotalSeconds}s"
            : age.TotalHours < 1 ? $"{(int)age.TotalMinutes}m"
            : age.TotalDays < 1 ? $"{(int)age.TotalHours}h {age.Minutes}m"
            : $"{(int)age.TotalDays}d {age.Hours}h";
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
