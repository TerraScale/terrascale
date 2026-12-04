using System.Globalization;
using System.IO.Compression;
using ZstdSharp;

namespace TerraScale.AppHost;

internal sealed partial class ProofSuite
{
    private const int CodecWarmups = 3;
    private const int CodecIterations = 15;
    private const int OpLogBatchLimit = 100;

    private static readonly byte[] SqliteMagic = "SQLite format 3\0"u8.ToArray();

    private async Task<(SnapshotWireReport? Report, byte[] RawSnapshot)> RunSnapshotWireAsync(CancellationToken cancellationToken)
    {
        var key = DatabaseKey(OutageDatabase);
        Section($"Scenario 5 — large snapshot streaming of {key} with Accept-Encoding: zstd");
        var path = $"/internal/replication/snapshot/{Uri.EscapeDataString(key)}";
        var compressed = await client.GetAsync(Gru, path, cancellationToken, new ProofRequest(PeerSecret: true, AcceptEncoding: "zstd", Authenticated: false));
        if (!_checks.Check("snapshot", compressed.Status == 200 && compressed.ContentEncoding == "zstd", "snapshot responds with Content-Encoding: zstd", compressed.Error ?? $"HTTP {compressed.Status} encoding={compressed.ContentEncoding ?? "identity"}"))
        {
            return (null, []);
        }

        var decompressStarted = timeProvider.GetTimestamp();
        var raw = Decompress(compressed.Body);
        var decompressMs = timeProvider.GetElapsedTime(decompressStarted).TotalMilliseconds;
        var header = raw.AsSpan().StartsWith(SqliteMagic);
        var legacy = await client.GetAsync(Gru, path, cancellationToken, new ProofRequest(PeerSecret: true, Authenticated: false));
        var legacyHeader = legacy.Status == 200 && legacy.ContentEncoding is null && legacy.Body.AsSpan().StartsWith(SqliteMagic);
        var ratio = compressed.Body.Length == 0 ? 0 : (double)raw.Length / compressed.Body.Length;
        var savings = raw.Length == 0 ? 0 : 100.0 * (raw.Length - compressed.Body.Length) / raw.Length;
        _checks.Check("snapshot", raw.Length >= 500 * 1024, "snapshot is a realistic 500KB+ SQLite database", $"{raw.Length / 1024.0:0.0}KB");
        _checks.Check("snapshot", header, "decompressed snapshot starts with \"SQLite format 3\\0\"");
        _checks.Check("snapshot", legacyHeader && legacy.Body.Length == raw.Length, "raw callers without Accept-Encoding still receive the identical uncompressed SQLite file", $"{legacy.Body.Length}B identity");
        _checks.Check("snapshot", compressed.Body.Length < raw.Length, "zstd-1 shrinks the snapshot on the wire", $"{raw.Length}B → {compressed.Body.Length}B ({ratio:0.00}x, {savings:0.0}% saved)");
        var report = new SnapshotWireReport(
            key,
            raw.Length,
            compressed.Body.Length,
            Math.Round(ratio, 2),
            Math.Round(savings, 2),
            Math.Round(compressed.ElapsedMs, 2),
            Math.Round(decompressMs, 2),
            compressed.ContentEncoding ?? "identity",
            header,
            legacy.Body.Length,
            legacyHeader);
        return (report, raw);
    }

    private async Task<IReadOnlyList<CodecResult>> RunCodecShootoutAsync(byte[] snapshot, CancellationToken cancellationToken)
    {
        Section("Scenario 6 — codec shootout on real captured replication payloads");
        var key = DatabaseKey(OutageDatabase);
        var pull = await client.GetAsync(
            Gru,
            string.Create(CultureInfo.InvariantCulture, $"/internal/replication/pull?db={Uri.EscapeDataString(key)}&since=0&limit={OpLogBatchLimit}"),
            cancellationToken,
            new ProofRequest(PeerSecret: true, Authenticated: false));
        var hasBatch = pull.Status == 200 && pull.ContentEncoding is null && pull.Body.Length > 0;
        _checks.Check("codecs", hasBatch, $"captured live OpLog JSON batch ({OpLogBatchLimit} entries) from gru-1", $"{pull.Body.Length / 1024.0:0.0}KB");
        _checks.Check("codecs", snapshot.Length > 0, "captured live SQLite snapshot from gru-1", $"{snapshot.Length / 1024.0:0.0}KB");
        var payloads = new List<(string Name, byte[] Bytes)>();
        if (hasBatch)
        {
            payloads.Add(("oplog-json", pull.Body));
        }

        if (snapshot.Length > 0)
        {
            payloads.Add(("sqlite-snapshot", snapshot));
        }

        var results = new List<CodecResult>();
        foreach (var (name, bytes) in payloads)
        {
            results.Add(Benchmark(name, "uncompressed", bytes, static b => b.ToArray(), static b => b.ToArray()));
            results.Add(Benchmark(name, "zstd-1", bytes, static b => ZstdCompress(b, 1), ZstdUnwrap));
            results.Add(Benchmark(name, "zstd-3", bytes, static b => ZstdCompress(b, 3), ZstdUnwrap));
            results.Add(Benchmark(name, "brotli-fastest", bytes, static b => StreamCompress(b, static s => new BrotliStream(s, CompressionLevel.Fastest, leaveOpen: true)), static b => StreamDecompress(b, static s => new BrotliStream(s, CompressionMode.Decompress))));
            results.Add(Benchmark(name, "gzip-fastest", bytes, static b => StreamCompress(b, static s => new GZipStream(s, CompressionLevel.Fastest, leaveOpen: true)), static b => StreamDecompress(b, static s => new GZipStream(s, CompressionMode.Decompress))));
        }

        _checks.Check("codecs", results.All(static r => r.Verified), "every codec round-trips byte-exact");
        return results;
    }

    private async Task<ClusterWireTelemetry> RunTelemetryAsync(string phase, CancellationToken cancellationToken)
    {
        Section($"Scenario 7 — live cluster wire compression telemetry (/internal/replication/status) {phase}");
        var nodes = await ReadTelemetryAsync(cancellationToken);
        _checks.Check("telemetry", nodes.Count == layout.Nodes.Count && nodes.All(static n => n.Codec == "zstd-1"), "all regions report zstd-1 wire telemetry");
        var uncompressedSent = nodes.Sum(static n => n.UncompressedBytesSent);
        var wireSent = nodes.Sum(static n => n.WireBytesSent);
        var uncompressedReceived = nodes.Sum(static n => n.UncompressedBytesReceived);
        var wireReceived = nodes.Sum(static n => n.WireBytesReceived);
        var telemetry = new ClusterWireTelemetry(
            phase,
            nodes,
            uncompressedSent,
            wireSent,
            uncompressedReceived,
            wireReceived,
            Reduction(uncompressedSent, wireSent),
            Reduction(uncompressedReceived, wireReceived));
        _checks.Check("telemetry", wireSent < uncompressedSent, "aggregate replication wire bytes are below uncompressed bytes", $"{telemetry.SentReductionPercent}% saved on {uncompressedSent / 1024.0:0.0}KB");
        return telemetry;
    }

    private async Task<IReadOnlyList<NodeWireTelemetry>> ReadTelemetryAsync(CancellationToken cancellationToken)
    {
        var telemetry = new List<NodeWireTelemetry>();
        foreach (var node in layout.Nodes)
        {
            var status = await client.GetAsync(node, "/internal/replication/status", cancellationToken, new ProofRequest(PeerSecret: true, Authenticated: false));
            if (status.Status != 200 || Json.Walk(status.Json, "compression") is not { } compression)
            {
                continue;
            }

            telemetry.Add(new NodeWireTelemetry(
                node.Node,
                Json.Str(compression, "codec") ?? string.Empty,
                Json.Long(compression, "pushRequests") ?? 0,
                Json.Long(compression, "pullRequests") ?? 0,
                Json.Long(compression, "snapshotsStreamed") ?? 0,
                Json.Long(compression, "blobsStreamed") ?? 0,
                Json.Long(compression, "uncompressedBytesSent") ?? 0,
                Json.Long(compression, "wireBytesSent") ?? 0,
                Json.Long(compression, "uncompressedBytesReceived") ?? 0,
                Json.Long(compression, "wireBytesReceived") ?? 0,
                Json.Double(compression, "sentReductionPercent") ?? 0,
                Json.Double(compression, "receivedReductionPercent") ?? 0));
        }

        return telemetry;
    }

    private CodecResult Benchmark(string payload, string codec, byte[] raw, Func<byte[], byte[]> compress, Func<byte[], byte[]> decompress)
    {
        var compressed = compress(raw);
        var verified = decompress(compressed).AsSpan().SequenceEqual(raw);
        for (var i = 0; i < CodecWarmups; i++)
        {
            decompress(compress(raw));
        }

        var compressTicks = 0L;
        var decompressTicks = 0L;
        for (var i = 0; i < CodecIterations; i++)
        {
            var started = timeProvider.GetTimestamp();
            compressed = compress(raw);
            var middle = timeProvider.GetTimestamp();
            decompress(compressed);
            decompressTicks += timeProvider.GetTimestamp() - middle;
            compressTicks += middle - started;
        }

        var compressMs = compressTicks * 1000.0 / timeProvider.TimestampFrequency / CodecIterations;
        var decompressMs = decompressTicks * 1000.0 / timeProvider.TimestampFrequency / CodecIterations;
        var megabytes = raw.Length / (1024.0 * 1024.0);
        return new CodecResult(
            payload,
            codec,
            raw.Length,
            compressed.Length,
            Reduction(raw.Length, compressed.Length),
            Math.Round(compressMs, 3),
            Math.Round(compressMs <= 0 ? 0 : megabytes / (compressMs / 1000), 1),
            Math.Round(decompressMs, 3),
            Math.Round(decompressMs <= 0 ? 0 : megabytes / (decompressMs / 1000), 1),
            Math.Round(compressMs + decompressMs, 3),
            verified);
    }

    private static byte[] ZstdCompress(byte[] raw, int level)
    {
        using var compressor = new Compressor(level);
        return compressor.Wrap(raw).ToArray();
    }

    private static byte[] ZstdUnwrap(byte[] compressed)
    {
        using var decompressor = new Decompressor();
        return decompressor.Unwrap(compressed).ToArray();
    }

    private static byte[] Decompress(byte[] compressed)
    {
        using var source = new MemoryStream(compressed);
        using var decoder = new DecompressionStream(source);
        using var target = new MemoryStream();
        decoder.CopyTo(target);
        return target.ToArray();
    }

    private static byte[] StreamCompress(byte[] raw, Func<Stream, Stream> create)
    {
        using var target = new MemoryStream();
        using (var encoder = create(target))
        {
            encoder.Write(raw);
        }

        return target.ToArray();
    }

    private static byte[] StreamDecompress(byte[] compressed, Func<Stream, Stream> create)
    {
        using var source = new MemoryStream(compressed);
        using var decoder = create(source);
        using var target = new MemoryStream();
        decoder.CopyTo(target);
        return target.ToArray();
    }

    private static double Reduction(long raw, long wire) =>
        raw <= 0 ? 0 : Math.Round(100.0 * (raw - wire) / raw, 2);
}
