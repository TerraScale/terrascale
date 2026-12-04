using System.Collections.Concurrent;
using System.Text.Json.Nodes;

namespace TerraScale.AppHost;

internal sealed partial class ProofSuite
{
    private const int WritesPerOrigin = 20;
    private const int StormWritesPerNode = 100;
    private const int StormParallelismPerNode = 32;
    private const int ConflictRounds = 5;

    private static readonly string[] StormCollections = ["storm_schema", "storm_free"];

    private async Task<DirectionalReport> RunDirectionalAsync(CancellationToken cancellationToken)
    {
        Section($"Scenario 1 — all 6 directional paths: {WritesPerOrigin} writes per origin, push arrival + zero-sleep causal bookmark reads");
        var acks = new List<double>();
        var paths = new List<DirectionalPath>();
        var random = new Random(7);
        foreach (var origin in layout.Nodes)
        {
            var remotes = Others(origin).ToList();
            var arrival = remotes.ToDictionary(static r => r.Node, static _ => new List<double>(), StringComparer.Ordinal);
            var bookmarkLatency = remotes.ToDictionary(static r => r.Node, static _ => new List<double>(), StringComparer.Ordinal);
            var bookmarkExact = remotes.ToDictionary(static r => r.Node, static _ => 0, StringComparer.Ordinal);
            var writeFailures = 0;
            var missing = 0;
            for (var i = 0; i < WritesPerOrigin; i++)
            {
                var write = await client.PostAsync(origin, $"{DbPath(GeoDatabase)}/collections/events/documents", new JsonObject
                {
                    ["origin"] = origin.Node,
                    ["seq"] = i,
                    ["payload"] = Sentence(random, 24),
                }, cancellationToken);
                var ackAt = timeProvider.GetTimestamp();
                if (write.Status != 201 || Json.Str(write.Json, "id") is not { } id)
                {
                    writeFailures++;
                    continue;
                }

                acks.Add(write.ElapsedMs);
                var path = $"{DbPath(GeoDatabase)}/collections/events/documents/{id}";
                var seen = await Task.WhenAll(remotes.Select(r => WaitVisibleAsync(r, path, ackAt, TimeSpan.FromSeconds(15), cancellationToken)));
                for (var r = 0; r < remotes.Count; r++)
                {
                    if (seen[r] is { } ms)
                    {
                        arrival[remotes[r].Node].Add(ms);
                    }
                    else
                    {
                        missing++;
                    }
                }
            }

            for (var i = 0; i < WritesPerOrigin; i++)
            {
                var marker = $"{origin.Node}-{i}-{Sentence(random, 3)}";
                var write = await client.PostAsync(origin, $"{DbPath(GeoDatabase)}/collections/notes/documents", new JsonObject
                {
                    ["origin"] = origin.Node,
                    ["marker"] = marker,
                    ["tags"] = new JsonArray("causal", "bookmark", origin.Region),
                }, cancellationToken);
                if (write.Status != 201 || Json.Str(write.Json, "id") is not { } id || write.Bookmark is not { } bookmark)
                {
                    writeFailures++;
                    continue;
                }

                acks.Add(write.ElapsedMs);
                var path = $"{DbPath(GeoDatabase)}/collections/notes/documents/{id}";
                var reads = await Task.WhenAll(remotes.Select(r => client.SendAsync(r, HttpMethod.Get, path, new ProofRequest(Bookmark: bookmark), cancellationToken)));
                for (var r = 0; r < remotes.Count; r++)
                {
                    bookmarkLatency[remotes[r].Node].Add(reads[r].ElapsedMs);
                    if (reads[r].Status == 200 && Json.Str(reads[r].Json, "data", "marker") == marker)
                    {
                        bookmarkExact[remotes[r].Node]++;
                    }
                }
            }

            _checks.Check("directional", writeFailures == 0, $"{origin.Node}: {WritesPerOrigin * 2} writes acknowledged", $"{writeFailures} failures");
            _checks.Check("directional", missing == 0, $"{origin.Node}: every write arrived on both remote regions", $"{missing} missing");
            foreach (var remote in remotes)
            {
                var summary = LatencySummary.From(arrival[remote.Node]);
                var bookmarkSummary = LatencySummary.From(bookmarkLatency[remote.Node]);
                var oneWay = RegionTopology.OneWay(origin.Region, remote.Region).TotalMilliseconds;
                paths.Add(new DirectionalPath(origin.Node, remote.Node, Wan ? oneWay : 0, summary, bookmarkSummary, bookmarkExact[remote.Node], bookmarkLatency[remote.Node].Count));
                _checks.Check(
                    "directional",
                    bookmarkExact[remote.Node] == WritesPerOrigin,
                    $"{origin.Node} → {remote.Node}: zero-sleep bookmark reads return exact data",
                    $"{bookmarkExact[remote.Node]}/{WritesPerOrigin}, arrival p50 {summary.P50Ms}ms p99 {summary.P99Ms}ms");
            }
        }

        return new DirectionalReport(WritesPerOrigin * 2, LatencySummary.From(acks), paths);
    }

    private async Task<StormReport> RunStormAsync(CancellationToken cancellationToken)
    {
        var total = StormWritesPerNode * layout.Nodes.Count;
        Section($"Scenario 2 — active-active storm: {total} simultaneous writes ({StormWritesPerNode} per region, Schema + Schemaless)");
        var acks = new ConcurrentBag<double>();
        var failures = new ConcurrentBag<string>();
        long lastAck = 0;
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0L;
        var workers = layout.Nodes.Select(node => Task.Run(
            async () =>
            {
                await gate.Task;
                await Parallel.ForEachAsync(
                    Enumerable.Range(0, StormWritesPerNode),
                    new ParallelOptions { MaxDegreeOfParallelism = StormParallelismPerNode, CancellationToken = cancellationToken },
                    async (n, token) =>
                    {
                        var collection = StormCollections[n % StormCollections.Length];
                        var random = new Random(HashCode.Combine(node.ApiPort, n));
                        var body = new JsonObject
                        {
                            ["origin"] = node.Node,
                            ["n"] = n,
                            ["payload"] = Sentence(random, 16),
                        };
                        var write = await client.PostAsync(node, $"{DbPath(GeoDatabase)}/collections/{collection}/documents", body, token);
                        var now = timeProvider.GetTimestamp();
                        InterlockedMax(ref lastAck, now);
                        if (write.Status == 201)
                        {
                            acks.Add(write.ElapsedMs);
                        }
                        else
                        {
                            failures.Add(write.Describe());
                        }
                    });
            },
            cancellationToken)).ToList();
        started = timeProvider.GetTimestamp();
        gate.SetResult();
        await Task.WhenAll(workers);
        var elapsedMs = Math.Max(timeProvider.GetElapsedTime(started, Interlocked.Read(ref lastAck)).TotalMilliseconds, 0);
        var succeeded = acks.Count;
        var writesPerSecond = elapsedMs > 0 ? succeeded / (elapsedMs / 1000) : 0;
        _checks.Check("storm", failures.IsEmpty, $"{total} concurrent writes acknowledged", failures.IsEmpty ? $"{elapsedMs:0}ms, {writesPerSecond:0} writes/s" : failures.First());
        var (convergedMs, states) = await ConvergeAsync(GeoDatabase, StormCollections, total, Interlocked.Read(ref lastAck), cancellationToken);
        var identical = convergedMs is not null;
        _checks.Check(
            "storm",
            identical,
            $"all 3 regions hold exactly {total} documents with identical SHA-256",
            string.Join(", ", states.Select(static s => $"{s.Node}={s.Count}:{s.Sha256[..Math.Min(12, s.Sha256.Length)]}")));
        return new StormReport(
            total,
            succeeded,
            Math.Round(elapsedMs, 2),
            Math.Round(writesPerSecond, 1),
            LatencySummary.From(acks.ToArray()),
            Math.Round(convergedMs ?? -1, 2),
            states,
            identical);
    }

    private async Task<ConflictReport> RunConflictAsync(CancellationToken cancellationToken)
    {
        Section($"Scenario 3 — 3-way simultaneous LWW conflict: {ConflictRounds} rounds of concurrent PATCHes from gru-1, fra-1 and sjc-1");
        var created = await client.PostAsync(Gru, $"{DbPath(GeoDatabase)}/collections/conflicts/documents", new JsonObject
        {
            ["title"] = "Initial",
            ["body"] = "initial",
        }, cancellationToken);
        if (!_checks.Check("conflict", created.Status == 201 && Json.Str(created.Json, "id") is not null, "create contested document on gru-1", created.Describe()))
        {
            return new ConflictReport(ConflictRounds, -1, string.Empty, string.Empty, string.Empty, false, false);
        }

        var path = $"{DbPath(GeoDatabase)}/collections/conflicts/documents/{Json.Str(created.Json, "id")}";
        var visible = await Task.WhenAll(Others(Gru).Select(r => client.SendAsync(r, HttpMethod.Get, path, new ProofRequest(Bookmark: created.Bookmark), cancellationToken)));
        _checks.Check("conflict", visible.All(static v => v.Status == 200), "contested document visible on fra-1 and sjc-1 via bookmark");
        var finalRound = new List<(string Title, string Body)>();
        var finalBookmarks = new List<string>();
        long lastAck = 0;
        var patchFailures = 0;
        for (var round = 1; round <= ConflictRounds; round++)
        {
            var writes = layout.Nodes.Select(n => (Node: n, Title: $"From {n.Region.ToUpperInvariant()} r{round}", Body: $"{n.Region}-edit-r{round}")).ToList();
            var responses = await Task.WhenAll(writes.Select(w => client.PatchAsync(w.Node, path, new JsonObject { ["title"] = w.Title, ["body"] = w.Body }, cancellationToken)));
            lastAck = timeProvider.GetTimestamp();
            patchFailures += responses.Count(static r => r.Status != 200);
            Console.WriteLine($"    round {round}: {string.Join(" | ", responses.Select(static r => $"{r.Node} {r.Status} {r.Bookmark}"))}");
            if (round == ConflictRounds)
            {
                finalRound.AddRange(writes.Select(static w => (w.Title, w.Body)));
                finalBookmarks.AddRange(responses.Select(static r => r.Bookmark).OfType<string>());
            }
        }

        var bookmarkReads = await Task.WhenAll(layout.Nodes.SelectMany(n => finalBookmarks.Select(b => client.SendAsync(n, HttpMethod.Get, path, new ProofRequest(Bookmark: b), cancellationToken))));
        _checks.Check(
            "conflict",
            finalBookmarks.Count == layout.Nodes.Count && bookmarkReads.All(static r => r.Status == 200),
            $"every region observed all {layout.Nodes.Count} round-{ConflictRounds} bookmarks before convergence is judged",
            $"{finalBookmarks.Count} bookmarks, {bookmarkReads.Count(static r => r.Status == 200)}/{bookmarkReads.Length} bookmark reads OK");

        _checks.Check("conflict", patchFailures == 0, $"{ConflictRounds * 3} concurrent PATCHes acknowledged", $"{patchFailures} failures");
        (string Title, string Body, string UpdatedAt)? winner = null;
        double convergedMs = -1;
        while (timeProvider.GetElapsedTime(lastAck) < ConvergenceTimeout)
        {
            var states = await Task.WhenAll(layout.Nodes.Select(n => client.GetAsync(n, path, cancellationToken)));
            var tuples = states.Select(static s => (Title: Json.Str(s.Json, "data", "title") ?? string.Empty, Body: Json.Str(s.Json, "data", "body") ?? string.Empty, UpdatedAt: Json.Str(s.Json, "updatedAt") ?? string.Empty)).Distinct().ToList();
            if (states.All(static s => s.Status == 200) && tuples.Count == 1)
            {
                winner = tuples[0];
                convergedMs = timeProvider.GetElapsedTime(lastAck).TotalMilliseconds;
                break;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(10), timeProvider, cancellationToken);
        }

        if (!_checks.Check("conflict", winner is not null, "all 3 regions converge to one identical (title, body, updatedAt)", $"{convergedMs:0.0}ms after last PATCH") || winner is not { } final)
        {
            return new ConflictReport(ConflictRounds, -1, string.Empty, string.Empty, string.Empty, false, false);
        }

        var fromFinal = finalRound.Contains((final.Title, final.Body));
        _checks.Check("conflict", fromFinal, "winner is one coherent final-round write (title/body never mixed)", $"\"{final.Title}\" / \"{final.Body}\"");
        await Task.Delay(TimeSpan.FromMilliseconds(layout.ReplicationIntervalMs * 3), timeProvider, cancellationToken);
        var again = await Task.WhenAll(layout.Nodes.Select(n => client.GetAsync(n, path, cancellationToken)));
        var stable = again.All(s => Json.Str(s.Json, "data", "title") == final.Title && Json.Str(s.Json, "data", "body") == final.Body && Json.Str(s.Json, "updatedAt") == final.UpdatedAt);
        _checks.Check("conflict", stable, "converged winner is stable across further anti-entropy rounds");
        return new ConflictReport(ConflictRounds, Math.Round(convergedMs, 2), final.Title, final.Body, final.UpdatedAt, fromFinal, stable);
    }

    private static void InterlockedMax(ref long target, long value)
    {
        var current = Interlocked.Read(ref target);
        while (value > current)
        {
            var observed = Interlocked.CompareExchange(ref target, value, current);
            if (observed == current)
            {
                return;
            }

            current = observed;
        }
    }
}
