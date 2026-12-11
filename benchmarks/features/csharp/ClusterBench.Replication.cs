using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json.Nodes;
using TerraScale.Sdk;

namespace TerraScaleFeatureBench;

public sealed partial class ClusterBench
{
    private async Task RunReplicationAsync()
    {
        var gruDb = gru.Database(env.ProjectId, env.ReplDb);
        var fraDb = fra.Database(env.ProjectId, env.ReplDb);
        var gruCol = gruDb.Collection<ReplOrder>();
        var fraCol = fraDb.Collection<ReplOrder>();
        var timeout = TimeSpan.FromMilliseconds(env.W("replication", "timeoutMs"));
        var ready = await runner.SetupAsync("replication", "repl_setup", async () =>
        {
            Ok.CollectionOrExists(await gruCol.CreateCollectionAsync(Fixtures.ReplOrdersSchema()), "create repl_orders");
            fra.SetBookmark(gru.LastBookmark);
        });
        if (!ready)
        {
            return;
        }

        await runner.RunSafeAsync("replication", "repl_causal_read", async () =>
        {
            async Task<double> RoundtripAsync(int i)
            {
                var code = $"gru-{env.Slug}-{env.RunTag}-{i}";
                var t0 = Stopwatch.GetTimestamp();
                var created = Ok.Doc(await gruCol.InsertAsync(new ReplOrder(code, "gru", 100 + i)), $"gru insert {i}");
                fra.SetBookmark(gru.LastBookmark);
                var replicated = Ok.Doc(await fraCol.GetAsync(created.Id), $"fra causal get {i}");
                var ms = Stats.Ms(t0);
                Ok.Check(replicated.Data.Code == code, $"fra replicated mismatch {replicated.Data.Code}");
                return ms;
            }
            await BenchRunner.WarmAsync(2, k => RoundtripAsync(100_000 + k));
            var count = env.W("replication", "causalReads");
            var samples = new List<double>(count);
            for (var i = 0; i < count; i++)
            {
                samples.Add(await RoundtripAsync(i));
            }
            return Stats.Latency("replication", "repl_causal_read", samples, samples.Sum(), count, "roundtrips");
        });

        await runner.RunSafeAsync("replication", "repl_bidirectional", async () =>
        {
            var count = env.W("replication", "bidirectional");
            var samples = new List<double>(count);
            for (var i = 0; i < count; i++)
            {
                var fromGru = i % 2 == 0;
                var (writer, reader, writerClient, readerClient, origin) = fromGru
                    ? (gruCol, fraCol, gru, fra, "gru")
                    : (fraCol, gruCol, fra, gru, "fra");
                var t0 = Stopwatch.GetTimestamp();
                var doc = Ok.Doc(await writer.InsertAsync(new ReplOrder($"bi-{origin}-{env.RunTag}-{i}", origin, i)), $"bi {origin} {i}");
                readerClient.SetBookmark(writerClient.LastBookmark);
                var got = Ok.Doc(await reader.GetAsync(doc.Id), $"bi read {i}");
                samples.Add(Stats.Ms(t0));
                Ok.Check(got.Data.Origin == origin, $"bi {origin} origin {got.Data.Origin}");
            }
            return Stats.Latency("replication", "repl_bidirectional", samples, samples.Sum(), count, "roundtrips");
        });

        await runner.RunSafeAsync("replication", "repl_lww_conflict", () => LwwConflictAsync(gruCol, fraCol, timeout));

        await runner.RunSafeAsync("replication", "repl_live_cross_node", async () =>
        {
            var count = env.W("replication", "crossNodeLive");
            var originTag = $"live_{env.Slug}_{env.RunTag}";
            var issued = new ConcurrentDictionary<string, long>(StringComparer.Ordinal);
            var seen = new ConcurrentDictionary<string, long>(StringComparer.Ordinal);
            await using var live = fraDb.Live();
            using var feed = live.Query<ReplOrder>("repl_orders", q => q.WhereEq("origin", originTag).Limit(500));
            void Observe()
            {
                var t = Stopwatch.GetTimestamp();
                foreach (var row in feed.Current.Items)
                {
                    if (issued.ContainsKey(row.Data.Code))
                    {
                        seen.TryAdd(row.Data.Code, t);
                    }
                }
            }
            feed.Changed += Observe;
            await Wait.UntilAsync(() => feed.Current.Status == LiveStatus.Live, timeout, () => $"cross-node live not ready ({feed.Current.Status})");
            var started = Stopwatch.GetTimestamp();
            for (var i = 0; i < count; i++)
            {
                var code = $"xnode-{env.Slug}-{env.RunTag}-{i}";
                issued[code] = Stopwatch.GetTimestamp();
                Ok.Doc(await gruCol.InsertAsync(new ReplOrder(code, originTag, i)), $"xnode insert {i}");
            }
            await Wait.UntilAsync(() => seen.Count >= count, timeout, () => $"cross-node live stalled at {seen.Count}/{count}", 5, Observe);
            feed.Changed -= Observe;
            var samples = seen.Select(kv => Stats.Ms(issued[kv.Key], kv.Value)).ToList();
            return Stats.Latency("replication", "repl_live_cross_node", samples, Stats.Ms(started, seen.Values.Max()), count, "events");
        });
    }

    private async Task<FeatureBenchRow> LwwConflictAsync(CollectionClient<ReplOrder> gruCol, CollectionClient<ReplOrder> fraCol, TimeSpan timeout)
    {
        var count = env.W("replication", "lwwConflicts");
        var samples = new List<double>(count);
        var gruWins = 0;
        var fraWins = 0;
        var polls = 0;
        for (var i = 0; i < count; i++)
        {
            var code = $"lww-{env.Slug}-{env.RunTag}-{i}";
            var seed = Ok.Doc(await gruCol.InsertAsync(new ReplOrder(code, "lww", 0)), $"lww seed {i}");
            fra.SetBookmark(gru.LastBookmark);
            Ok.Doc(await fraCol.GetAsync(seed.Id), $"lww seed visible on fra {i}");
            var gruValue = 10_000L + i * 2;
            var fraValue = 10_001L + i * 2;
            var t0 = Stopwatch.GetTimestamp();
            var gruWrite = gruCol.UpdateAsync(seed.Id, new JsonObject { ["amount"] = gruValue });
            var fraWrite = fraCol.UpdateAsync(seed.Id, new JsonObject { ["amount"] = fraValue });
            await Task.WhenAll(gruWrite, fraWrite);
            Ok.Doc(await gruWrite, $"lww gru update {i}");
            Ok.Doc(await fraWrite, $"lww fra update {i}");
            long? converged = null;
            var deadline = Stopwatch.GetTimestamp();
            while (converged is null)
            {
                Ok.Check(Stopwatch.GetElapsedTime(deadline) < timeout, $"lww {i} did not converge within {timeout.TotalMilliseconds}ms");
                polls++;
                var onGru = Ok.Doc(await gruCol.GetAsync(seed.Id), $"lww gru read {i}");
                var onFra = Ok.Doc(await fraCol.GetAsync(seed.Id), $"lww fra read {i}");
                if (onGru.Data.Amount == onFra.Data.Amount && onGru.Data.Amount != 0)
                {
                    converged = onGru.Data.Amount;
                }
                else
                {
                    await Task.Delay(5);
                }
            }
            samples.Add(Stats.Ms(t0));
            Ok.Check(converged == gruValue || converged == fraValue, $"lww {i} converged to unexpected {converged}");
            gruWins += converged == gruValue ? 1 : 0;
            fraWins += converged == fraValue ? 1 : 0;
        }
        return Stats.Latency(
            "replication",
            "repl_lww_conflict",
            samples,
            samples.Sum(),
            count,
            "conflicts",
            new Dictionary<string, JsonNode?> { ["gruWins"] = gruWins, ["fraWins"] = fraWins, ["polls"] = polls });
    }
}
