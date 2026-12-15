using System.Text.Json.Nodes;
using TerraScale.Sdk;

namespace TerraScaleBench;

public sealed partial class E2eSuite
{
    private static readonly TimeSpan LiveTimeout = TimeSpan.FromSeconds(20);

    private static async Task WaitUntilAsync(Func<bool> predicate, string label)
    {
        using var cts = new CancellationTokenSource(LiveTimeout);
        while (!predicate())
        {
            if (cts.IsCancellationRequested)
            {
                throw new TimeoutException($"timed out waiting for {label}");
            }
            await Task.Delay(10, CancellationToken.None);
        }
    }

    private static string Kind(LiveOp<Item> op) => op switch
    {
        RowInserted<Item> => "put",
        RowUpdated<Item> => "chg",
        RowRemoved => "rm",
        RowMoved => "mv",
    };

    private static IReadOnlyList<LiveOp<Item>> OpsOf(LiveChange<Item> change) => change switch
    {
        LiveReset<Item> => [],
        LiveDelta<Item> delta => delta.Ops,
        LiveFailed failed => throw new InvalidOperationException($"live failed: {failed.Error.Code} {failed.Error.Message}"),
    };

    private static async Task CollectAsync(LiveQuery<Item> feed, List<string> seen, CancellationToken ct)
    {
        try
        {
            await foreach (var change in feed.ChangesAsync(ct))
            {
                foreach (var op in OpsOf(change))
                {
                    lock (seen)
                    {
                        seen.Add(Kind(op));
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private async Task<string?> LiveFramesAsync()
    {
        using var writerClient = new TerraScaleClient(new Uri(env.Url), env.ApiKey);
        var writer = writerClient.Database(env.ProjectId, env.Database).Collection<Item>();
        await using var live = _db.Live();
        using var feed = live.Query<Item>(q => q.WhereEq("category", "live-frames").SortBy("score").Limit(50));
        await WaitUntilAsync(() => feed.Current.Status == LiveStatus.Live, "live status");
        var seen = new List<string>();
        using var cts = new CancellationTokenSource(LiveTimeout);
        var collector = CollectAsync(feed, seen, cts.Token);
        var doc = Ok.Doc(await writer.InsertAsync(new Item("frame doc", "live-frames", 5)), "writer insert");
        await WaitUntilAsync(() => feed.Current.ById.ContainsKey(doc.Id), "live put");
        Ok.Doc(await writer.UpdateAsync(doc.Id, new JsonObject { ["views"] = 99 }), "writer update");
        await WaitUntilAsync(() => feed.Current.ById.TryGetValue(doc.Id, out var row) && row.Data.Views == 99, "live chg");
        Ok.Deleted(await writer.DeleteAsync(doc.Id), "writer delete");
        await WaitUntilAsync(() => !feed.Current.ById.ContainsKey(doc.Id), "live rm");
        await WaitUntilAsync(() => { lock (seen) { return seen.Contains("put") && seen.Contains("chg") && seen.Contains("rm"); } }, "put/chg/rm ops");
        await cts.CancelAsync();
        await collector;
        lock (seen)
        {
            return string.Join(",", seen);
        }
    }

    private async Task<string?> ConfirmedInsertAsync()
    {
        await using var live = _db.Live();
        using var feed = live.Query<Item>(q => q.WhereEq("category", "confirmed").Limit(50));
        await WaitUntilAsync(() => feed.Current.Status == LiveStatus.Live, "live status");
        var maxSeen = 0;
        var gate = new object();
        feed.Changed += () =>
        {
            var count = feed.Current.Items.Count(d => d.Data.Title == "confirmed insert");
            lock (gate)
            {
                maxSeen = Math.Max(maxSeen, count);
            }
        };
        var outcome = Ok.Describe(await feed.InsertAsync(new Item("confirmed insert", "confirmed", 3)));
        Ok.Check(outcome.StartsWith("settled:", StringComparison.Ordinal), $"insert outcome {outcome}");
        await WaitUntilAsync(() => feed.Current.Items.Count(d => d.Data.Title == "confirmed insert") == 1, "confirmed insert");
        var server = Ok.Page(await Items.Query().WhereEq("category", "confirmed").RunAsync(), "server check");
        Ok.Check(server.Items.Count == 1 && server.Items[0].Id == feed.Current.Items.Single().Id, "server state differs from live state");
        lock (gate)
        {
            Ok.Check(maxSeen <= 1, $"insert appeared {maxSeen} times");
        }
        return outcome;
    }

    private async Task<string?> RejectedUpdateAsync()
    {
        var seeded = Ok.Doc(await Items.InsertAsync(new Item("rollback target", "rollback", 50)), "seed");
        await using var live = _db.Live();
        using var feed = live.Query<Item>(q => q.WhereEq("category", "rollback").Limit(10));
        await WaitUntilAsync(() => feed.Current.ById.ContainsKey(seeded.Id), "seed visible");
        var scores = new List<long>();
        feed.Changed += () =>
        {
            if (feed.Current.ById.TryGetValue(seeded.Id, out var row))
            {
                lock (scores)
                {
                    scores.Add(row.Data.Score);
                }
            }
        };
        var outcome = Ok.Describe(await feed.UpdateAsync(seeded.Id, new JsonObject { ["score"] = -5 }));
        Ok.Check(outcome.StartsWith("rejected:", StringComparison.Ordinal), $"constraint violation not rejected ({outcome})");
        var score = feed.Current.ById[seeded.Id].Data.Score;
        Ok.Check(score == 50, $"live score {score} after rejection");
        var server = Ok.Doc(await Items.GetAsync(seeded.Id), "server check");
        Ok.Check(server.Data.Score == 50, "server state changed despite rejection");
        lock (scores)
        {
            Ok.Check(scores.All(s => s == 50), $"rejected score became visible: [{string.Join(",", scores)}]");
            return $"{outcome}, observed scores [{string.Join(",", scores)}]";
        }
    }
}
