using System.Globalization;
using System.Text.Json;

namespace TerraScale.AppHost;

internal static class ProofPrinter
{
    public static void Print(ProofReport report)
    {
        Console.WriteLine();
        Console.WriteLine($"══ PROOF OF WORK REPORT — mode={report.Mode} nodes={string.Join(',', report.Nodes)} total={report.TotalSeconds}s");
        if (report.Directional is { } directional)
        {
            Title($"1. Directional replication ({directional.WritesPerOrigin} writes/origin, write ack p50 {directional.WriteAck.P50Ms}ms p99 {directional.WriteAck.P99Ms}ms)");
            Table(
                ["path", "emulated 1-way", "arrival p50", "p95", "p99", "min", "max", "bookmark read p50", "p99", "exact"],
                directional.Paths.Select(static p => new[]
                {
                    $"{p.From} → {p.To}",
                    Ms(p.OneWayEmulatedMs),
                    Ms(p.PushArrival.P50Ms),
                    Ms(p.PushArrival.P95Ms),
                    Ms(p.PushArrival.P99Ms),
                    Ms(p.PushArrival.MinMs),
                    Ms(p.PushArrival.MaxMs),
                    Ms(p.BookmarkRead.P50Ms),
                    Ms(p.BookmarkRead.P99Ms),
                    $"{p.BookmarkReadsExact}/{p.BookmarkReads}",
                }));
        }

        if (report.Storm is { } storm)
        {
            Title("2. Active-active concurrent storm");
            Table(
                ["writes", "ok", "elapsed", "writes/s", "ack p50", "ack p99", "convergence", "identical"],
                [[N(storm.Writes), N(storm.Succeeded), Ms(storm.ElapsedMs), F(storm.WritesPerSecond), Ms(storm.WriteAck.P50Ms), Ms(storm.WriteAck.P99Ms), Ms(storm.ConvergenceMs), storm.Identical ? "yes" : "NO"]]);
            Table(["node", "documents", "sha-256"], storm.Nodes.Select(static n => new[] { n.Node, N(n.Count), n.Sha256 }));
        }

        if (report.Conflict is { } conflict)
        {
            Title("3. Three-way simultaneous LWW conflict");
            Table(
                ["rounds", "convergence", "winner title", "winner body", "updatedAt", "final-round", "stable"],
                [[N(conflict.Rounds), Ms(conflict.ConvergenceMs), conflict.WinnerTitle, conflict.WinnerBody, conflict.WinnerUpdatedAt, conflict.WinnerFromFinalRound ? "yes" : "NO", conflict.Stable ? "yes" : "NO"]]);
        }

        if (report.Outage is { } outage)
        {
            Title($"4. Region outage + restart + anti-entropy catch-up ({outage.StoppedNode})");
            Table(
                ["stop", "mutations while down", "restart → /ready", "catch-up", "snapshot bootstrap", "cursor", "snapshots +", "blobs +", "json blob zstd", "png raw", "blobs exact"],
                [[Ms(outage.StopMs), N(outage.MutationsWhileDown), Ms(outage.RestartReadyMs), Ms(outage.CatchUpMs), outage.SnapshotBootstrapped ? "yes" : "NO", N(outage.BootstrapCursor), N(outage.SnapshotsStreamedDelta), N(outage.BlobsStreamedDelta), outage.CompressibleBlobZstd ? "yes" : "NO", outage.IncompressibleBlobRaw ? "yes" : "NO", outage.BlobsExact ? "yes" : "NO"]]);
        }

        if (report.Snapshot is { } snapshot)
        {
            Title($"5. Snapshot streaming over zstd ({snapshot.DatabaseKey})");
            Table(
                ["raw sqlite", "wire", "ratio", "saved", "download", "decompress", "encoding", "sqlite header", "legacy raw", "legacy header"],
                [[Kb(snapshot.RawBytes), Kb(snapshot.WireBytes), $"{F(snapshot.CompressionRatio)}x", $"{F(snapshot.SavingsPercent)}%", Ms(snapshot.DownloadMs), Ms(snapshot.DecompressMs), snapshot.ContentEncoding, snapshot.SqliteHeader ? "yes" : "NO", Kb(snapshot.LegacyRawBytes), snapshot.LegacySqliteHeader ? "yes" : "NO"]]);
        }

        if (report.Codecs.Count > 0)
        {
            Title("6. Codec shootout on real captured payloads (warm, averaged)");
            Table(
                ["payload", "codec", "raw", "compressed", "saved", "compress", "MB/s", "decompress", "MB/s", "round-trip", "exact"],
                report.Codecs.Select(static c => new[]
                {
                    c.Payload, c.Codec, Kb(c.RawBytes), Kb(c.CompressedBytes), $"{F(c.SavingsPercent)}%", Ms(c.CompressMs), F(c.CompressMBps), Ms(c.DecompressMs), F(c.DecompressMBps), Ms(c.RoundTripMs), c.Verified ? "yes" : "NO",
                }));
        }

        foreach (var telemetry in new[] { report.Telemetry, report.TelemetryAfterCatchUp })
        {
            if (telemetry is not null)
            {
                PrintTelemetry(telemetry);
            }
        }

        if (report.Wan.Count > 0)
        {
            Title("WAN latency emulator routes");
            Table(
                ["route", "listen", "one-way", "connections", "bytes → peer", "bytes ← peer"],
                report.Wan.Select(static w => new[] { $"{w.FromNode} → {w.ToNode}", N(w.ListenPort), Ms(w.OneWayMs), N(w.Connections), Kb(w.BytesToPeer), Kb(w.BytesFromPeer) }));
        }

        var failed = report.Checks.Where(static c => !c.Passed).ToList();
        Title($"Checks: {report.Checks.Count - failed.Count}/{report.Checks.Count} passed");
        foreach (var check in failed)
        {
            Console.WriteLine($"  FAIL [{check.Scenario}] {check.Name} — {check.Detail}");
        }

        Console.WriteLine();
        Console.WriteLine("── JSON report");
        Console.WriteLine(JsonSerializer.Serialize(report, ProofJsonContext.Default.ProofReport));
        Console.WriteLine();
        Console.WriteLine(report.Passed ? $"RESULT: PASS ({report.Mode})" : $"RESULT: FAIL ({report.Mode})");
    }

    private static void PrintTelemetry(ClusterWireTelemetry telemetry)
    {
        Title($"7. Live wire telemetry (/internal/replication/status) — {telemetry.Phase}");
        var rows = telemetry.Nodes.Select(static n => new[]
        {
            n.Node, n.Codec, N(n.PushRequests), N(n.PullRequests), N(n.SnapshotsStreamed), N(n.BlobsStreamed), Kb(n.UncompressedBytesSent), Kb(n.WireBytesSent), $"{F(n.SentReductionPercent)}%", Kb(n.UncompressedBytesReceived), Kb(n.WireBytesReceived), $"{F(n.ReceivedReductionPercent)}%",
        }).ToList();
        rows.Add(["cluster", "zstd-1", "", "", "", "", Kb(telemetry.UncompressedBytesSent), Kb(telemetry.WireBytesSent), $"{F(telemetry.SentReductionPercent)}%", Kb(telemetry.UncompressedBytesReceived), Kb(telemetry.WireBytesReceived), $"{F(telemetry.ReceivedReductionPercent)}%"]);
        Table(["node", "codec", "push", "pull", "snapshots", "blobs", "uncompressed sent", "wire sent", "saved", "uncompressed recv", "wire recv", "saved"], rows);
    }

    private static void Title(string title)
    {
        Console.WriteLine();
        Console.WriteLine(title);
    }

    private static void Table(IReadOnlyList<string> headers, IEnumerable<IReadOnlyList<string>> rows)
    {
        var data = rows.ToList();
        var widths = headers.Select((h, i) => Math.Max(h.Length, data.Count == 0 ? 0 : data.Max(r => r[i].Length))).ToArray();
        Console.WriteLine("  " + string.Join(" │ ", headers.Select((h, i) => h.PadRight(widths[i]))));
        Console.WriteLine("  " + string.Join("─┼─", widths.Select(static w => new string('─', w))));
        foreach (var row in data)
        {
            Console.WriteLine("  " + string.Join(" │ ", row.Select((c, i) => c.PadRight(widths[i]))));
        }
    }

    private static string Ms(double value) => value < 0 ? "n/a" : $"{value.ToString("0.00", CultureInfo.InvariantCulture)}ms";

    private static string F(double value) => value.ToString("0.##", CultureInfo.InvariantCulture);

    private static string N(long value) => value.ToString(CultureInfo.InvariantCulture);

    private static string Kb(long bytes) => $"{(bytes / 1024.0).ToString("0.0", CultureInfo.InvariantCulture)}KB";
}
