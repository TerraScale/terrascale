using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;
using TerraScale.Sdk;

namespace TerraScaleFeatureBench;

public sealed partial class RealtimeBench
{
    private const int ProbePolls = 15;
    private const int ProbePollMs = 10;

    private async Task ProbeAsync(string probeId, string category, Func<bool> ready, TimeSpan probeTimeout, string label)
    {
        var deadline = Stopwatch.GetTimestamp();
        var attempt = 0;
        while (!ready())
        {
            if (Stopwatch.GetElapsedTime(deadline) > probeTimeout)
            {
                throw new TimeoutException($"{label} probe timed out after {attempt} attempts");
            }
            attempt++;
            Ok.Doc(await _articles.UpsertAsync(probeId, Make(attempt, category, $"probe-{attempt}")), $"{label} probe {attempt}");
            for (var k = 0; k < ProbePolls && !ready(); k++)
            {
                await Task.Delay(ProbePollMs);
            }
        }
    }

    private static async Task DrainAsync(Task reader)
    {
        try
        {
            await reader;
        }
        catch (OperationCanceledException ex)
        {
            Emitter.Log($"    sse reader cancelled: {ex.Message}");
        }
    }

    private async Task<FeatureBenchRow> SseChangeStreamAsync()
    {
        var count = env.W("realtime", "sseEvents");
        var timeout = Timeout;
        var category = $"sse_{env.Slug}_{env.RunTag}";
        var probeId = $"sse_probe_{env.Slug}_{env.RunTag}";
        using var cts = new CancellationTokenSource();
        var issued = new ConcurrentDictionary<string, long>(StringComparer.Ordinal);
        var received = new ConcurrentDictionary<string, long>(StringComparer.Ordinal);
        var streamReady = 0;

        await using var sub = Ok.Sub(await _articles.SubscribeAsync(new SubscribeOptions(), cts.Token), "subscribe sse");
        var reader = Task.Run(async () =>
        {
            await foreach (var item in sub.ReadAllAsync(cts.Token))
            {
                if (item is not CollectionChangeEvent<Article> change)
                {
                    continue;
                }
                if (change.DocumentId == probeId)
                {
                    Volatile.Write(ref streamReady, 1);
                    continue;
                }
                if (issued.ContainsKey(change.DocumentId) && received.TryAdd(change.DocumentId, Stopwatch.GetTimestamp()) && received.Count >= count)
                {
                    break;
                }
            }
        });
        try
        {
            await ProbeAsync(probeId, category, () => Volatile.Read(ref streamReady) == 1, timeout, "sse");
            var started = Stopwatch.GetTimestamp();
            for (var i = 0; i < count; i++)
            {
                var id = $"sse_{env.Slug}_{env.RunTag}_{i}";
                issued[id] = Stopwatch.GetTimestamp();
                Ok.Doc(await _articles.UpsertAsync(id, Make(i, category, $"sse-{i}")), $"sse write {i}");
            }
            await Wait.UntilAsync(
                () => received.Count >= count,
                timeout,
                () => $"SSE stream stalled at {received.Count}/{count} ({Ok.SubEnd(sub.End)})");
            var samples = received.Select(kv => Stats.Ms(issued[kv.Key], kv.Value)).ToList();
            var last = received.Values.Max();
            return Stats.Latency("realtime", "sse_change_stream", samples, Stats.Ms(started, last), count, "events");
        }
        finally
        {
            await cts.CancelAsync();
            await DrainAsync(reader);
        }
    }

    private async Task<FeatureBenchRow> SseResumeAsync()
    {
        var count = env.W("realtime", "sseResumeEvents");
        var timeout = Timeout;
        var category = $"sseresume_{env.Slug}_{env.RunTag}";
        var probeId = $"sse_resume_probe_{env.Slug}_{env.RunTag}";
        var prefix = $"sse_resume_{env.Slug}_{env.RunTag}_";
        string? lastEventId = null;
        var firstReady = 0;

        using (var cts = new CancellationTokenSource())
        {
            await using var first = Ok.Sub(await _articles.SubscribeAsync(new SubscribeOptions(), cts.Token), "subscribe sse resume");
            var reader = Task.Run(async () =>
            {
                await foreach (var item in first.ReadAllAsync(cts.Token))
                {
                    if (item is CollectionChangeEvent<Article> change && change.DocumentId == probeId)
                    {
                        Volatile.Write(ref lastEventId, change.Raw.EventId);
                        Volatile.Write(ref firstReady, 1);
                    }
                }
            });
            try
            {
                await ProbeAsync(probeId, category, () => Volatile.Read(ref firstReady) == 1, timeout, "sse resume");
            }
            finally
            {
                await cts.CancelAsync();
                await DrainAsync(reader);
            }
        }
        var resumeFrom = Volatile.Read(ref lastEventId);
        Ok.Check(resumeFrom is { Length: > 0 }, "sse resume did not record a Last-Event-ID");

        var expected = new List<string>(count);
        for (var i = 0; i < count; i++)
        {
            var id = $"{prefix}{i}";
            expected.Add(id);
            Ok.Doc(await _articles.UpsertAsync(id, Make(i, category, $"resume-{i}")), $"sse resume missed write {i}");
        }

        var order = new List<string>(count);
        var arrivals = new List<long>(count);
        var gate = new Lock();
        using var resumeCts = new CancellationTokenSource();
        var reconnectAt = Stopwatch.GetTimestamp();
        await using var resumed = Ok.Sub(
            await _articles.SubscribeAsync(new SubscribeOptions { LastEventId = resumeFrom }, resumeCts.Token),
            "resubscribe sse with Last-Event-ID");
        var replay = Task.Run(async () =>
        {
            await foreach (var item in resumed.ReadAllAsync(resumeCts.Token))
            {
                if (item is not CollectionChangeEvent<Article> change || !change.DocumentId.StartsWith(prefix, StringComparison.Ordinal))
                {
                    continue;
                }
                lock (gate)
                {
                    if (!order.Contains(change.DocumentId))
                    {
                        order.Add(change.DocumentId);
                        arrivals.Add(Stopwatch.GetTimestamp());
                    }
                    if (order.Count >= count)
                    {
                        break;
                    }
                }
            }
        });
        try
        {
            await Wait.UntilAsync(
                () =>
                {
                    lock (gate)
                    {
                        return order.Count >= count;
                    }
                },
                timeout,
                () => $"sse resume replayed {order.Count}/{count} ({Ok.SubEnd(resumed.End)})");
        }
        finally
        {
            await resumeCts.CancelAsync();
            await DrainAsync(replay);
        }
        List<string> replayed;
        List<long> times;
        lock (gate)
        {
            replayed = [.. order];
            times = [.. arrivals];
        }
        Ok.Check(replayed.SequenceEqual(expected, StringComparer.Ordinal), $"sse resume replay out of order: {string.Join(",", replayed)}");
        var samples = times.Select(t => Stats.Ms(reconnectAt, t)).ToList();
        return Stats.Latency(
            "realtime",
            "sse_resume",
            samples,
            Stats.Ms(reconnectAt, times.Max()),
            count,
            "events",
            new Dictionary<string, JsonNode?>
            {
                ["replayed"] = replayed.Count,
                ["firstEventMs"] = Stats.Round(samples.Min()),
            });
    }
}
