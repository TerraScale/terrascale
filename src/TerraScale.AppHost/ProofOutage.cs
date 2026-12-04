using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;

namespace TerraScale.AppHost;

internal sealed partial class ProofSuite
{
    private const int BulkDocuments = 600;
    private const int OutageWritesPerRegion = 25;
    private const string ReportBlobKey = "docs/report.json";
    private const string PhotoBlobKey = "media/photo.png";

    private static readonly string[] LedgerCollections = ["entries"];

    private async Task<OutageReport> RunOutageAsync(CancellationToken cancellationToken)
    {
        Section($"Scenario 4 — stop {Sjc.Node} via Aspire, mutate on gru-1 + fra-1 (new {BulkDocuments}-doc database, blobs, PATCH, DELETE), restart, catch up");
        var commands = app.Services.GetRequiredService<ResourceCommandService>();
        var stopStarted = timeProvider.GetTimestamp();
        var stop = await commands.ExecuteCommandAsync(Sjc.Node, KnownResourceCommands.StopCommand, cancellationToken);
        var down = false;
        while (timeProvider.GetElapsedTime(stopStarted) < TimeSpan.FromSeconds(30))
        {
            var health = await client.GetAsync(Sjc, "/health", cancellationToken, new ProofRequest(Authenticated: false));
            if (health.Status == 0)
            {
                down = true;
                break;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(50), timeProvider, cancellationToken);
        }

        var stopMs = timeProvider.GetElapsedTime(stopStarted).TotalMilliseconds;
        if (!_checks.Check("outage", stop.Success && down, $"Aspire stopped {Sjc.Node} and its API refuses connections", $"{stopMs:0}ms {stop.Message}"))
        {
            return EmptyOutage(stopMs);
        }

        var mutations = 0;
        var random = new Random(11);
        var ledger = await client.PostAsync(Gru, $"/projects/{_projectId}/databases", new JsonObject { ["name"] = OutageDatabase }, cancellationToken);
        var entries = await client.PostAsync(Gru, $"{DbPath(OutageDatabase)}/collections", SchemaCollection("entries", ("origin", "Text", true), ("n", "Whole", true), ("amount", "Real", true), ("memo", "Text", true), ("audit", "Text", false)), cancellationToken);
        _checks.Check("outage", ledger.Status == 201 && entries.Status == 201, $"create database {OutageDatabase} + collection entries on gru-1 while {Sjc.Node} is down");
        var bulkFailures = 0;
        var bulkStarted = timeProvider.GetTimestamp();
        await Parallel.ForEachAsync(
            Enumerable.Range(0, BulkDocuments),
            new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = cancellationToken },
            async (n, token) =>
            {
                var local = new Random(n);
                var write = await client.PostAsync(Gru, $"{DbPath(OutageDatabase)}/collections/entries/documents", new JsonObject
                {
                    ["origin"] = Gru.Node,
                    ["n"] = n,
                    ["amount"] = Math.Round(local.NextDouble() * 10_000, 2),
                    ["memo"] = Sentence(local, 90),
                    ["audit"] = Sentence(local, 40),
                }, token);
                if (write.Status != 201)
                {
                    Interlocked.Increment(ref bulkFailures);
                }
            });
        mutations += BulkDocuments + 2;
        _checks.Check("outage", bulkFailures == 0, $"seed {BulkDocuments} ledger documents on gru-1", $"{timeProvider.GetElapsedTime(bulkStarted).TotalMilliseconds:0}ms");

        var targets = new List<(string Id, string? Bookmark)>();
        foreach (var origin in new[] { Gru, Fra })
        {
            for (var i = 0; i < OutageWritesPerRegion; i++)
            {
                var write = await client.PostAsync(origin, $"{DbPath(GeoDatabase)}/collections/events/documents", new JsonObject
                {
                    ["origin"] = $"{origin.Node}-outage",
                    ["seq"] = 1000 + i,
                    ["payload"] = Sentence(random, 20),
                }, cancellationToken);
                if (write.Status == 201 && Json.Str(write.Json, "id") is { } id)
                {
                    targets.Add((id, write.Bookmark));
                    mutations++;
                }
            }
        }

        if (!_checks.Check("outage", targets.Count >= 2, $"at least two outage writes acknowledged on gru-1 + fra-1", $"{targets.Count} writes"))
        {
            return EmptyOutage(stopMs);
        }

        var patched = await client.SendAsync(
            Fra,
            HttpMethod.Patch,
            $"{DbPath(GeoDatabase)}/collections/events/documents/{targets[0].Id}",
            new ProofRequest(Json: new JsonObject { ["payload"] = "patched on fra-1 while sjc-1 was down" }, Bookmark: targets[0].Bookmark),
            cancellationToken);
        var deleted = await client.SendAsync(
            Gru,
            HttpMethod.Delete,
            $"{DbPath(GeoDatabase)}/collections/events/documents/{targets[^1].Id}",
            new ProofRequest(Bookmark: targets[^1].Bookmark),
            cancellationToken);
        mutations += 2;
        _checks.Check(
            "outage",
            targets.Count == OutageWritesPerRegion * 2 && patched.Status == 200 && deleted.Status == 200,
            $"{OutageWritesPerRegion * 2} writes + PATCH on fra-1 (of a gru-1 doc) + DELETE on gru-1 (of a fra-1 doc) while down, via causal bookmarks",
            $"writes={targets.Count} patch={patched.Status} delete={deleted.Status}");

        var bucket = await client.PostAsync(Gru, $"/projects/{_projectId}/buckets", new JsonObject { ["name"] = "assets" }, cancellationToken);
        var reportBlob = Encoding.UTF8.GetBytes(string.Join('\n', Enumerable.Range(0, 900).Select(i => $"{{\"line\":{i},\"region\":\"{RegionTopology.Specs[i % 3].Region}\",\"text\":\"{Sentence(random, 12)}\"}}")));
        var photoBlob = new byte[48 * 1024];
        RandomNumberGenerator.Fill(photoBlob);
        byte[] pngMagic = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        pngMagic.CopyTo(photoBlob, 0);
        var putReport = await client.SendAsync(Gru, HttpMethod.Put, $"/projects/{_projectId}/buckets/assets/objects/{ReportBlobKey}", new ProofRequest(Raw: reportBlob, ContentType: "application/json"), cancellationToken);
        var putPhoto = await client.SendAsync(Fra, HttpMethod.Put, $"/projects/{_projectId}/buckets/assets/objects/{PhotoBlobKey}", new ProofRequest(Raw: photoBlob, ContentType: "image/png", Bookmark: bucket.Bookmark), cancellationToken);
        mutations += 3;
        _checks.Check("outage", bucket.Status == 201 && putReport.Status == 200 && putPhoto.Status == 200, $"upload {reportBlob.Length / 1024}KB JSON blob on gru-1 and {photoBlob.Length / 1024}KB PNG blob on fra-1 while down", $"{putReport.Status}/{putPhoto.Status}");

        var survivors = new[] { Gru, Fra };
        var reference = await ReadStateAsync(Gru, OutageDatabase, LedgerCollections, cancellationToken);
        var survivorsConverged = false;
        var convergeStarted = timeProvider.GetTimestamp();
        while (timeProvider.GetElapsedTime(convergeStarted) < ConvergenceTimeout)
        {
            var states = await Task.WhenAll(survivors.Select(n => ReadStateAsync(n, OutageDatabase, LedgerCollections, cancellationToken)));
            var geo = await Task.WhenAll(survivors.Select(n => ReadStateAsync(n, GeoDatabase, ["events"], cancellationToken)));
            var blobs = await Task.WhenAll(survivors.SelectMany(n => new[] { ReportBlobKey, PhotoBlobKey }.Select(key => client.GetAsync(n, $"/projects/{_projectId}/buckets/assets/objects/{key}", cancellationToken))));
            if (states.All(s => s.Sha256 == reference.Sha256) && geo[0].Sha256 == geo[1].Sha256 && blobs.All(static b => b.Status == 200))
            {
                survivorsConverged = true;
                break;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(50), timeProvider, cancellationToken);
        }

        _checks.Check("outage", survivorsConverged && reference.Count == BulkDocuments, "gru-1 and fra-1 converge (ledger, geo events, both blobs) while sjc-1 is down", $"ledger={reference.Count} docs {timeProvider.GetElapsedTime(convergeStarted).TotalMilliseconds:0}ms");
        var geoReference = await ReadStateAsync(Gru, GeoDatabase, ["events"], cancellationToken);
        var before = await ReadTelemetryAsync(cancellationToken);

        var restartStarted = timeProvider.GetTimestamp();
        var start = await commands.ExecuteCommandAsync(Sjc.Node, KnownResourceCommands.StartCommand, cancellationToken);
        double? readyMs = null;
        while (timeProvider.GetElapsedTime(restartStarted) < TimeSpan.FromSeconds(120))
        {
            var ready = await client.GetAsync(Sjc, "/ready", cancellationToken, new ProofRequest(Authenticated: false));
            if (ready.Status == 200)
            {
                readyMs = timeProvider.GetElapsedTime(restartStarted).TotalMilliseconds;
                break;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(25), timeProvider, cancellationToken);
        }

        if (!_checks.Check("outage", start.Success && readyMs is not null, $"Aspire restarted {Sjc.Node} on the same port + data dir", $"/ready after {readyMs:0}ms {start.Message}"))
        {
            return EmptyOutage(stopMs);
        }

        var readyAt = timeProvider.GetTimestamp();
        double? catchUpMs = null;
        var blobsExact = false;
        NodeState sjcLedger = new(Sjc.Node, -1, string.Empty);
        while (timeProvider.GetElapsedTime(readyAt) < ConvergenceTimeout)
        {
            sjcLedger = await ReadStateAsync(Sjc, OutageDatabase, LedgerCollections, cancellationToken);
            var sjcGeo = await ReadStateAsync(Sjc, GeoDatabase, ["events"], cancellationToken);
            var report = await client.GetAsync(Sjc, $"/projects/{_projectId}/buckets/assets/objects/{ReportBlobKey}", cancellationToken);
            var photo = await client.GetAsync(Sjc, $"/projects/{_projectId}/buckets/assets/objects/{PhotoBlobKey}", cancellationToken);
            blobsExact = report.Status == 200 && report.Body.AsSpan().SequenceEqual(reportBlob) && photo.Status == 200 && photo.Body.AsSpan().SequenceEqual(photoBlob);
            if (sjcLedger.Sha256 == reference.Sha256 && sjcGeo.Sha256 == geoReference.Sha256 && blobsExact)
            {
                catchUpMs = timeProvider.GetElapsedTime(readyAt).TotalMilliseconds;
                break;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(25), timeProvider, cancellationToken);
        }

        _checks.Check("outage", catchUpMs is not null, $"{Sjc.Node} catches up: {BulkDocuments}-doc ledger + geo events SHA-256 identical, both blobs byte-exact", $"{catchUpMs:0}ms after /ready");

        var status = await client.GetAsync(Sjc, "/internal/replication/status", cancellationToken, new ProofRequest(PeerSecret: true, Authenticated: false));
        var ledgerKey = DatabaseKey(OutageDatabase);
        var ledgerSummary = Json.Array(status.Json, "databases").FirstOrDefault(d => Json.Str(d, "databaseKey") == ledgerKey);
        var bootstrapCursor = Json.Array(ledgerSummary, "peerCursors").Select(static c => Json.Long(c, "lastSeq") ?? 0).DefaultIfEmpty(0).Max();
        var after = await ReadTelemetryAsync(cancellationToken);
        var snapshotsDelta = SumDelta(before, after, static t => t.SnapshotsStreamed, Gru.Node, Fra.Node);
        var blobsDelta = SumDelta(before, after, static t => t.BlobsStreamed, Gru.Node, Fra.Node);
        var bootstrapped = snapshotsDelta >= 1 && bootstrapCursor >= BulkDocuments;
        _checks.Check("outage", bootstrapped, $"{Sjc.Node} bootstrapped {ledgerKey} from a zstd snapshot and persisted the peer cursor", $"snapshots streamed +{snapshotsDelta}, cursor {bootstrapCursor}");
        _checks.Check("outage", blobsDelta >= 2, $"both missing blobs streamed from gru-1/fra-1 to {Sjc.Node} during catch-up (telemetry sampled right before restart)", $"blobs streamed +{blobsDelta}");

        var zstdReport = await client.GetAsync(Gru, $"/internal/replication/blobs/{_projectId}/assets/{ReportBlobKey}", cancellationToken, new ProofRequest(PeerSecret: true, AcceptEncoding: "zstd", Authenticated: false));
        var rawPhoto = await client.GetAsync(Fra, $"/internal/replication/blobs/{_projectId}/assets/{PhotoBlobKey}", cancellationToken, new ProofRequest(PeerSecret: true, AcceptEncoding: "zstd", Authenticated: false));
        var compressible = zstdReport.Status == 200 && zstdReport.ContentEncoding == "zstd" && zstdReport.Body.Length < reportBlob.Length;
        var incompressible = rawPhoto.Status == 200 && rawPhoto.ContentEncoding is null && rawPhoto.Body.Length == photoBlob.Length;
        _checks.Check("outage", compressible, "compressible JSON blob streams with Content-Encoding: zstd", $"{reportBlob.Length}B → {zstdReport.Body.Length}B on the wire");
        _checks.Check("outage", incompressible, "PNG blob (already compressed) streams raw without zstd framing", $"{rawPhoto.Body.Length}B, encoding={rawPhoto.ContentEncoding ?? "identity"}");

        return new OutageReport(
            Sjc.Node,
            Math.Round(stopMs, 2),
            mutations,
            BulkDocuments,
            Math.Round(readyMs ?? -1, 2),
            Math.Round(catchUpMs ?? -1, 2),
            bootstrapped,
            bootstrapCursor,
            snapshotsDelta,
            blobsDelta,
            compressible,
            incompressible,
            blobsExact,
            [reference, sjcLedger]);
    }

    private OutageReport EmptyOutage(double stopMs) =>
        new(Sjc.Node, Math.Round(stopMs, 2), 0, 0, -1, -1, false, 0, 0, 0, false, false, false, []);

    private static long SumDelta(
        IReadOnlyList<NodeWireTelemetry> before,
        IReadOnlyList<NodeWireTelemetry> after,
        Func<NodeWireTelemetry, long> selector,
        params string[] nodes)
    {
        var total = 0L;
        foreach (var node in nodes)
        {
            var previous = before.FirstOrDefault(t => t.Node == node) is { } b ? selector(b) : 0;
            var current = after.FirstOrDefault(t => t.Node == node) is { } a ? selector(a) : 0;
            total += current - previous;
        }

        return total;
    }
}
