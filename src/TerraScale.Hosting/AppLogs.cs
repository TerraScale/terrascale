namespace TerraScale.Hosting;

public sealed record AppLogEntry(DateTimeOffset At, int DurationMs, string Method, string Trigger, int Status, string Version, string? Error);
public sealed record AppLogPage(IReadOnlyList<AppLogEntry> Items, int Retained);
public readonly union AppLogResult(AppLogPage, HostingError);

public sealed class AppLogs(TimeProvider time)
{
    public const int MaxPerApp = 100;
    public const int MaxTotal = 5_000;
    private const int MaxCodeLength = 48;
    private static readonly TimeSpan ClearedWindow = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(1);

    private readonly Lock gate = new();
    private readonly Dictionary<string, Queue<LinkedListNode<Slot>>> apps = new(StringComparer.Ordinal);
    private readonly LinkedList<Slot> order = new();
    private readonly Dictionary<string, long> cleared = new(StringComparer.Ordinal);

    private sealed record Slot(string AppId, AppLogEntry Entry);

    public long Start() => time.GetTimestamp();

    public void Record(AppKey key, AppRequest request, string version, long started, AppExecutionResult result)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(request);
        var elapsed = time.GetElapsedTime(started);
        var (status, error) = result switch
        {
            AppExecution execution => (execution.Reply.Status, (string?)null),
            HostingError failure => (failure.Status, Sanitize(failure.Code)),
        };
        var entry = new AppLogEntry(
            time.GetUtcNow() - elapsed,
            (int)Math.Min(int.MaxValue, Math.Max(0, Math.Round(elapsed.TotalMilliseconds))),
            request.Method is "GET" or "POST" ? request.Method : "OTHER",
            request.IsAdmin ? "invoke" : request.Payment is not null ? "payment" : "web",
            status is >= 100 and <= 599 ? status : 500,
            AppOrigins.IsValidVersion(version) ? version : "",
            error);

        lock (gate)
        {
            if (cleared.TryGetValue(key.Id, out var at) && at >= started)
            {
                return;
            }
            if (!apps.TryGetValue(key.Id, out var entries))
            {
                entries = new Queue<LinkedListNode<Slot>>();
                apps[key.Id] = entries;
            }
            entries.Enqueue(order.AddLast(new Slot(key.Id, entry)));
            if (entries.Count > MaxPerApp)
            {
                order.Remove(entries.Dequeue());
            }
            while (order.Count > MaxTotal && order.First is { } oldest)
            {
                Evict(oldest);
            }
        }
    }

    public AppLogPage Read(AppKey key, IReadOnlyList<AppRelease> releases, int limit)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(releases);
        var since = releases.ToDictionary(release => release.Version, release => release.CreatedAt - ClockSkew, StringComparer.Ordinal);
        lock (gate)
        {
            if (!apps.TryGetValue(key.Id, out var entries))
            {
                return new AppLogPage([], 0);
            }
            var current = entries.Select(node => node.Value.Entry)
                .Where(entry => since.TryGetValue(entry.Version, out var created) && entry.At >= created)
                .ToArray();
            return new AppLogPage(current.Reverse().Take(limit).ToArray(), current.Length);
        }
    }

    public void Clear(AppKey key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var now = time.GetTimestamp();
        lock (gate)
        {
            foreach (var (id, at) in cleared.ToArray())
            {
                if (time.GetElapsedTime(at, now) > ClearedWindow)
                {
                    cleared.Remove(id);
                }
            }
            cleared[key.Id] = now;
            if (apps.Remove(key.Id, out var entries))
            {
                foreach (var node in entries)
                {
                    order.Remove(node);
                }
            }
        }
    }

    private void Evict(LinkedListNode<Slot> node)
    {
        order.Remove(node);
        if (apps.TryGetValue(node.Value.AppId, out var entries) && entries.TryPeek(out var head) && head == node)
        {
            entries.Dequeue();
            if (entries.Count == 0)
            {
                apps.Remove(node.Value.AppId);
            }
        }
    }

    private static string Sanitize(string code) =>
        code is { Length: > 0 and <= MaxCodeLength } && code.All(c => char.IsAsciiLetterLower(c) || c == '_')
            ? code
            : "app_failed";
}
