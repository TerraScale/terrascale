using System.Text.Json;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Databases.Models;

public sealed record QueueDeadLetters(string Queue, IReadOnlyList<QueueDeadMessage> Messages, DashboardError? Error);

public sealed record QueueOverview(
    IReadOnlyList<QueueStats> Queues,
    IReadOnlyList<QueueDeadLetters> DeadLetters,
    DashboardError? Error,
    bool Skipped = false)
{
    public static QueueOverview Cold { get; } = new([], [], null, true);

    public long Ready => Queues.Sum(static queue => (long)queue.Ready);

    public long Delayed => Queues.Sum(static queue => (long)queue.Delayed);

    public long InFlight => Queues.Sum(static queue => (long)queue.InFlight);

    public long Dead => Queues.Sum(static queue => (long)queue.Dead);

    public DateTimeOffset? OldestAt => Queues.Where(static queue => queue.OldestAt is not null).Min(static queue => queue.OldestAt);
}

public sealed record ChannelOverview(IReadOnlyList<ChannelStats> Channels, DashboardError? Error, bool Skipped = false)
{
    public static ChannelOverview Cold { get; } = new([], null, true);

    public long Subscribers => Channels.Sum(static channel => (long)channel.Subscribers);

    public long Present => Channels.Sum(static channel => (long)channel.Present);

    public long Published => Channels.Sum(static channel => (long)channel.Published);
}

public sealed record ConfigureQueueInput(string Database, string Queue, string MaxAttempts, string VisibilitySeconds);

public sealed record ReplayDeadInput(string Database, string Queue, string MessageId);

public sealed record BroadcastInput(string Database, string Channel, string Event, string Data);

public static class MessagingText
{
    public const int MaxNameLength = 96;
    public const int DefaultMaxAttempts = 5;
    public const int DefaultVisibilitySeconds = 30;
    public const int MaxDeadQueues = 10;
    public const int PreviewLength = 160;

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
}
