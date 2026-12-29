using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using TerraScale.Server.Features.Functions.History;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Functions;

public sealed record HistoryCursor(DateTimeOffset StartedAt, string Id)
{
    public string Encode() => Convert.ToBase64String(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{StartedAt.ToUnixTimeMilliseconds()}:{Id}")))
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static HistoryCursor? Decode(string? value)
    {
        if (value is not { Length: > 0 and < 128 })
        {
            return null;
        }

        try
        {
            var padded = value.Replace('-', '+').Replace('_', '/');
            padded += new string('=', (4 - padded.Length % 4) % 4);
            var text = Encoding.UTF8.GetString(Convert.FromBase64String(padded));
            var split = text.IndexOf(':', StringComparison.Ordinal);
            return split > 0 && long.TryParse(text.AsSpan(0, split), NumberStyles.None, CultureInfo.InvariantCulture, out var ms)
                ? new HistoryCursor(DateTimeOffset.FromUnixTimeMilliseconds(ms), text[(split + 1)..])
                : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }
}

public sealed record LogTail(IReadOnlyList<HistoryLogLine> Lines, IReadOnlyDictionary<string, long> Cursors, IReadOnlyList<string> MissingRegions);

public sealed record ProjectTotals(
    IReadOnlyDictionary<(string Function, string Environment), (long Invocations, long Errors)> Counts,
    IReadOnlyDictionary<(string Function, string Environment, string Handler), HistoryLastRunRow> LastRuns,
    IReadOnlyList<string> MissingRegions);

public sealed partial class FunctionHistory(
    HistoryStore store,
    HistoryPeerClient peers,
    PeerDiscovery discovery,
    ServerConfig server,
    TimeProvider time,
    ILogger<FunctionHistory> logger)
{
    public const int SampleAbovePerSecond = 100;

    private static readonly TimeSpan WrittenWithin = TimeSpan.FromSeconds(1);

    private readonly Channel<PendingEntry> pending = Channel.CreateBounded<PendingEntry>(
        new BoundedChannelOptions(20_000) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private readonly ConcurrentDictionary<(string, string), SampleWindow> samples = new();

    public string NewInvocationId()
    {
        var id = Ulid.NewUlid(time.GetUtcNow()).ToString();
        return id[..22] + NodeTag(server.Node);
    }

    public static string NodeTag(string node)
    {
        const string alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
        var hash = BitConverter.ToUInt32(SHA256.HashData(Encoding.UTF8.GetBytes(node)), 0) & 0xFFFFF;
        Span<char> tag = stackalloc char[4];
        for (var i = 3; i >= 0; i--)
        {
            tag[i] = alphabet[(int)(hash & 31)];
            hash >>= 5;
        }

        return new string(tag);
    }

    public void Record(string projectId, string plan, InvocationDetail detail)
    {
        ArgumentNullException.ThrowIfNull(detail);
        var retain = detail.StartedAt + HistoryRetention.For(plan);
        var entry = new HistoryEntry(projectId, detail, IssueKey(detail.Error), retain);
        var stored = detail.Status != "ok" || Admit(projectId, detail.Function, detail.StartedAt);
        _ = pending.Writer.TryWrite(new PendingEntry(entry, stored, null));
    }

    public async ValueTask WrittenAsync(CancellationToken cancellationToken)
    {
        var written = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (pending.Writer.TryWrite(new PendingEntry(null, false, written)))
        {
            await Task.WhenAny(written.Task, Task.Delay(WrittenWithin, time, cancellationToken));
        }
    }

    private bool Admit(string projectId, string function, DateTimeOffset at)
    {
        var second = at.ToUnixTimeSeconds();
        if (samples.Count > 512)
        {
            foreach (var pair in samples)
            {
                if (second - pair.Value.LastSecond > 10)
                {
                    _ = samples.TryRemove(pair.Key, out _);
                }
            }
        }

        var window = samples.GetOrAdd((projectId, function), static _ => new SampleWindow());
        return window.Admit(second);
    }

    public static string? IssueKey(InvocationError? error)
    {
        if (error is null)
        {
            return null;
        }

        var top = error.Frames.FirstOrDefault(static frame => frame.IsUserCode);
        var text = string.Create(CultureInfo.InvariantCulture, $"{error.Type}\n{top?.Function}\n{top?.File}\n{top?.Line}");
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)).AsSpan(0, 8));
    }

    internal async ValueTask FlushAsync(CancellationToken cancellationToken)
    {
        while (await pending.Reader.WaitToReadAsync(cancellationToken))
        {
            var stored = new List<HistoryEntry>();
            var counted = new List<HistoryEntry>();
            var waiting = new List<TaskCompletionSource>();
            while (stored.Count + counted.Count < 500 && pending.Reader.TryRead(out var item))
            {
                if (item.Entry is { } entry)
                {
                    (item.Stored ? stored : counted).Add(entry);
                }

                if (item.Written is { } written)
                {
                    waiting.Add(written);
                }
            }

            try
            {
                await store.AppendAsync(stored, counted, cancellationToken);
            }
            catch (Microsoft.Data.Sqlite.SqliteException error)
            {
                LogWriteFailed(logger, error.SqliteErrorCode);
            }

            foreach (var written in waiting)
            {
                written.SetResult();
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200), time, cancellationToken);
        }
    }

    public ValueTask PurgeAsync(string projectId, string function, CancellationToken cancellationToken) =>
        store.PurgeAsync(projectId, function, cancellationToken);

    public ValueTask PurgeProjectAsync(string projectId, CancellationToken cancellationToken) =>
        store.PurgeAsync(projectId, null, cancellationToken);

    private List<Task<PeerAnswer>> AskPeers(Func<PeerDescriptor, HistoryPeerRequest> request, CancellationToken cancellationToken) =>
        [.. discovery.GetPeers().Select(async peer => new PeerAnswer(
            peer,
            discovery.IsReachable(peer.Node)
                ? await peers.AskAsync(peer, request(peer), cancellationToken)
                : new HistoryPeerMissing(peer.Node, "the node is not reachable")))];

    private static IReadOnlyList<string> RegionsOf(IEnumerable<PeerDescriptor> silent) =>
        [.. silent.Select(static peer => peer.Region).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    private static async Task<(List<HistoryPeerResponse> Answers, IReadOnlyList<string> MissingRegions)> GatherAsync(List<Task<PeerAnswer>> asked)
    {
        var answers = new List<HistoryPeerResponse>();
        var silent = new List<PeerDescriptor>();
        foreach (var (peer, outcome) in await Task.WhenAll(asked))
        {
            switch (outcome)
            {
                case HistoryPeerResponse answer:
                    answers.Add(answer);
                    break;
                case HistoryPeerMissing:
                    silent.Add(peer);
                    break;
            }
        }

        return (answers, RegionsOf(silent));
    }

    private async Task<(List<HistoryPeerResponse> Answers, IReadOnlyList<string> MissingRegions)> FanOutAsync(HistoryPeerRequest request, Func<Task<HistoryPeerResponse>> local, CancellationToken cancellationToken)
    {
        var asked = AskPeers(_ => request, cancellationToken);
        var mine = await local();
        var (answers, missing) = await GatherAsync(asked);
        answers.Insert(0, mine);
        return (answers, missing);
    }

    public async ValueTask<WireList<InvocationSummary>> ListAsync(string projectId, string function, HistoryFilter filter, string? cursor, int limit, CancellationToken cancellationToken)
    {
        var after = HistoryCursor.Decode(cursor);
        var request = new HistoryPeerRequest("list", projectId, function, filter, after?.StartedAt, after?.Id, limit + 1, null, null, null);
        var (answers, missing) = await FanOutAsync(
            request,
            async () => new HistoryPeerResponse(server.Node, await store.ListAsync(projectId, function, filter, after?.StartedAt, after?.Id, limit + 1, cancellationToken), null, null, null, null),
            cancellationToken);
        var merged = answers.SelectMany(static answer => answer.Items ?? [])
            .DistinctBy(static item => item.Id)
            .OrderByDescending(static item => item.StartedAt.ToUnixTimeMilliseconds())
            .ThenByDescending(static item => item.Id, StringComparer.Ordinal)
            .Take(limit + 1)
            .ToList();
        string? next = null;
        if (merged.Count > limit)
        {
            merged.RemoveAt(merged.Count - 1);
            next = new HistoryCursor(merged[^1].StartedAt, merged[^1].Id).Encode();
        }

        return new WireList<InvocationSummary>(merged, next, missing);
    }

    public async ValueTask<FunctionResult<InvocationDetail>> GetAsync(string projectId, string function, string id, CancellationToken cancellationToken)
    {
        if (await store.GetAsync(projectId, function, id, cancellationToken) is { } local)
        {
            return local;
        }

        var request = new HistoryPeerRequest("get", projectId, function, null, null, null, 1, id, null, null);
        var silent = new List<PeerDescriptor>();
        await foreach (var asked in Task.WhenEach(AskPeers(_ => request, cancellationToken)))
        {
            var (peer, outcome) = await asked;
            switch (outcome)
            {
                case HistoryPeerResponse { Detail: { } found }:
                    return found;
                case HistoryPeerResponse:
                    break;
                case HistoryPeerMissing:
                    silent.Add(peer);
                    break;
            }
        }

        var tag = id.Length == 26 ? id[22..] : string.Empty;
        var ranOnKnownNode = NodeTag(server.Node) == tag || discovery.GetPeers().Any(peer => NodeTag(peer.Node) == tag);
        var missing = RegionsOf(ranOnKnownNode ? silent.Where(peer => NodeTag(peer.Node) == tag) : silent);
        return missing.Count == 0
            ? FunctionProblem.NotFound("not_found", $"The invocation {id} was not found; it may be older than the plan's history retention.")
            : new FunctionProblem(
                StatusCodes.Status503ServiceUnavailable,
                "region_unavailable",
                $"The invocation {id} may have run in {string.Join(", ", missing)}, which did not answer in time. Retry shortly.",
                TimeSpan.FromSeconds(10));
    }

    public async ValueTask<LogTail> TailAsync(string projectId, string function, IReadOnlyDictionary<string, long>? cursors, DateTimeOffset? since, CancellationToken cancellationToken)
    {
        long? After(string node) => cursors is not null && cursors.TryGetValue(node, out var seq) ? seq : null;
        DateTimeOffset? Since(long? after) => after is null ? since ?? time.GetUtcNow() : null;

        var asked = AskPeers(
            peer =>
            {
                var after = After(peer.Node);
                return new HistoryPeerRequest("logs", projectId, function, null, null, null, 1, null, after, Since(after));
            },
            cancellationToken);
        var mine = After(server.Node);
        var own = await store.LogsAsync(projectId, function, mine, Since(mine), cancellationToken);
        var (answers, missing) = await GatherAsync(asked);
        List<HistoryLogPage> pages = [own, .. answers.Select(static answer => answer.Logs).OfType<HistoryLogPage>()];
        var next = new Dictionary<string, long>(cursors ?? new Dictionary<string, long>(), StringComparer.Ordinal);
        foreach (var page in pages)
        {
            next[page.Node] = page.Through;
        }

        return new LogTail([.. pages.SelectMany(static page => page.Lines).OrderBy(static line => line.Line.At)], next, missing);
    }

    public async ValueTask<WireList<FunctionIssue>> IssuesAsync(string projectId, string function, CancellationToken cancellationToken)
    {
        var (answers, missing) = await FanOutAsync(
            new HistoryPeerRequest("issues", projectId, function, null, null, null, 1, null, null, null),
            async () => new HistoryPeerResponse(server.Node, null, null, null, null, await store.IssuesAsync(projectId, function, cancellationToken)),
            cancellationToken);
        return new WireList<FunctionIssue>([.. answers.SelectMany(static answer => answer.Issues ?? [])
            .GroupBy(static issue => issue.Key, StringComparer.Ordinal)
            .Select(static group =>
            {
                var latest = group.MaxBy(static issue => issue.LastSeenAt)!;
                return new FunctionIssue(
                    group.Key,
                    latest.Type,
                    latest.Message,
                    latest.TopFrame,
                    group.Min(static issue => issue.FirstSeenAt),
                    latest.LastSeenAt,
                    group.Sum(static issue => issue.Count),
                    [.. group.SelectMany(static issue => issue.Versions).Distinct().Order()],
                    "open");
            })
            .OrderByDescending(static issue => issue.LastSeenAt)], null, missing);
    }

    public static (TimeSpan Span, long BucketMs)? Range(string? range) => range switch
    {
        null or "" or "24h" => (TimeSpan.FromHours(24), 15 * 60_000),
        "1h" => (TimeSpan.FromHours(1), 60_000),
        "7d" => (TimeSpan.FromDays(7), 2 * 3_600_000),
        "30d" => (TimeSpan.FromDays(30), 6 * 3_600_000),
        _ => null,
    };

    public async ValueTask<FunctionMetrics> MetricsAsync(string projectId, string function, string range, long bucketMs, TimeSpan span, string? environment, string? handler, int? version, long deadLetters, CancellationToken cancellationToken)
    {
        var now = time.GetUtcNow();
        var since = now - span;
        var (answers, missing) = await FanOutAsync(
            new HistoryPeerRequest("counts", projectId, function, null, null, null, 1, null, null, since),
            async () => new HistoryPeerResponse(server.Node, null, null, null, await store.CountsAsync(projectId, function, since, cancellationToken), null),
            cancellationToken);
        var rows = answers.SelectMany(static answer => answer.Counts ?? [])
            .Where(row => (environment is null || row.Environment is null || row.Environment == environment) && (handler is null || row.Handler == handler) && (version is null || row.Version == version))
            .ToList();
        var start = since.ToUnixTimeMilliseconds() / bucketMs * bucketMs;
        var buckets = new SortedDictionary<long, (long Invocations, long Errors, long Cpu, long[] Histogram)>();
        for (var at = start; at <= now.ToUnixTimeMilliseconds(); at += bucketMs)
        {
            buckets[at] = (0, 0, 0, new long[HistoryRetention.LatencyBounds.Length]);
        }

        var all = new long[HistoryRetention.LatencyBounds.Length];
        foreach (var row in rows)
        {
            var key = row.MinuteMs / bucketMs * bucketMs;
            if (!buckets.TryGetValue(key, out var bucket))
            {
                continue;
            }

            for (var i = 0; i < Math.Min(row.Histogram.Length, all.Length); i++)
            {
                bucket.Histogram[i] += row.Histogram[i];
                all[i] += row.Histogram[i];
            }

            buckets[key] = (bucket.Invocations + row.Invocations, bucket.Errors + row.Errors, bucket.Cpu + row.CpuMs, bucket.Histogram);
        }

        var series = new MetricSeries(
            [.. buckets.Select(static pair => new[] { pair.Key, pair.Value.Invocations })],
            [.. buckets.Select(static pair => new[] { pair.Key, pair.Value.Errors })],
            [.. buckets.Select(static pair => new[] { pair.Key, HistoryRetention.Percentile(pair.Value.Histogram, 0.5) })],
            [.. buckets.Select(static pair => new[] { pair.Key, HistoryRetention.Percentile(pair.Value.Histogram, 0.95) })],
            [.. buckets.Select(static pair => new[] { pair.Key, pair.Value.Cpu })]);
        var totals = new MetricTotals(rows.Sum(static row => row.Invocations), rows.Sum(static row => row.Errors), HistoryRetention.Percentile(all, 0.95), deadLetters);
        return new FunctionMetrics(range, bucketMs, series, totals, new MetricBreakdown(
            Breakdown(rows, static row => row.Version.ToString(CultureInfo.InvariantCulture)),
            Breakdown(rows, static row => row.Handler),
            Breakdown(rows, static row => row.Trigger)), missing);
    }

    private static IReadOnlyList<MetricBreakdownItem> Breakdown(List<HistoryCountRow> rows, Func<HistoryCountRow, string> key) =>
        [.. rows.GroupBy(key, StringComparer.Ordinal)
            .Select(static group => new MetricBreakdownItem(group.Key, group.Sum(static row => row.Invocations), group.Sum(static row => row.Errors)))
            .OrderByDescending(static item => item.Invocations)];

    public async ValueTask<ProjectTotals> TotalsAsync(string projectId, string? function, CancellationToken cancellationToken)
    {
        var name = function ?? string.Empty;
        var since = time.GetUtcNow().AddHours(-24);
        var (answers, missing) = await FanOutAsync(
            new HistoryPeerRequest("totals", projectId, name, null, null, null, 1, null, null, since),
            async () => new HistoryPeerResponse(server.Node, null, null, null, null, null, await store.TotalsAsync(projectId, name, since, cancellationToken)),
            cancellationToken);
        var parts = answers.Select(static answer => answer.Totals).OfType<HistoryTotals>().ToList();
        return new ProjectTotals(
            parts.SelectMany(static part => part.Counts)
                .GroupBy(static row => (row.Function, row.Environment))
                .ToDictionary(static group => group.Key, static group => (group.Sum(static row => row.Invocations), group.Sum(static row => row.Errors))),
            parts.SelectMany(static part => part.LastRuns)
                .GroupBy(static row => (row.Function, row.Environment, row.Handler))
                .ToDictionary(static group => group.Key, static group => group.MaxBy(static row => row.StartedAt)!),
            missing);
    }

    [LoggerMessage(EventId = 9402, Level = LogLevel.Warning, Message = "Writing functions history failed with SQLite error {Code}; the batch was dropped")]
    private static partial void LogWriteFailed(ILogger logger, int code);

    private readonly record struct PeerAnswer(PeerDescriptor Peer, HistoryPeerOutcome Outcome);

    private readonly record struct PendingEntry(HistoryEntry? Entry, bool Stored, TaskCompletionSource? Written);

    private sealed class SampleWindow
    {
        private readonly Lock gate = new();
        private long second;
        private int count;

        public long LastSecond => Interlocked.Read(ref second);

        public bool Admit(long now)
        {
            lock (gate)
            {
                if (now != second)
                {
                    Interlocked.Exchange(ref second, now);
                    count = 0;
                }

                count++;
                return count <= SampleAbovePerSecond;
            }
        }
    }
}
