using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using SQLitePCL;

namespace TerraScaleCoreBenchMinimal;

[StructLayout(LayoutKind.Sequential)]
internal struct TimeVal
{
    public nint TvSec;
    public nint TvUsec;
}

[StructLayout(LayoutKind.Sequential)]
internal struct Rusage
{
    public TimeVal RuUtime;
    public TimeVal RuStime;
    public nint RuMaxRss;
    public nint RuIxRss;
    public nint RuIdRss;
    public nint RuIsRss;
    public nint RuMinFlt;
    public nint RuMajFlt;
    public nint RuNSwap;
    public nint RuInBlock;
    public nint RuOuBlock;
    public nint RuMsgSnd;
    public nint RuMsgRcv;
    public nint RuNSignals;
    public nint RuNvCsw;
    public nint RuNivCsw;
}

internal static partial class NativeMethods
{
    [LibraryImport("libc", EntryPoint = "getrusage")]
    internal static partial int GetRusage(int who, out Rusage usage);
}

internal readonly record struct ResourceUsage(double UserMs, double SysMs, double PeakRssMb)
{
    public double TotalCpuMs => UserMs + SysMs;
}

internal static class Program
{
    private const int Categories = 8;
    private const int InsertSingleCount = 500;
    private const int BulkBatches = 4;
    private const int BulkBatchSize = 250;
    private const int GetByIdCount = 5000;
    private const int UpdatePartialCount = 500;
    private const int QueryCount = 1000;
    private const int SearchCount = 1000;
    private const int AggregateCount = 500;
    private const int ConcurrentReaders = 8;
    private const int ConcurrentReadsPerReader = 500;
    private const int ConcurrentWrites = 400;

    private static readonly JsonSerializerOptions ReportJson = new(JsonSerializerDefaults.Web);

    private static readonly string[] Topics =
    [
        "distributed sqlite replication hybrid storage",
        "causal consistency multi region edge routing",
        "zstd cold tiering snapshot backup recovery",
        "reactive live queries optimistic ui mutations",
        "fulltext bm25 search indexing analytics",
        "atomic transactions relational foreign keys",
        "streaming cursor pagination ndjson export",
        "hmac webhook delivery cryptographic verification",
    ];

    private static readonly string[] SearchTerms =
    [
        "sqlite",
        "causal",
        "zstd",
        "reactive",
        "bm25",
        "atomic",
        "cursor",
        "hmac",
    ];

    public static async Task<int> Main(string[] args)
    {
        Batteries_V2.Init();
        var dataDir = ParseDataDir(args);
        var coldMode = args.Contains("--cold-check", StringComparer.Ordinal);
        var dbsDir = Path.Combine(dataDir, "dbs");
        Directory.CreateDirectory(dbsDir);

        var clock = new Hlc();
        var ulids = new UlidGen();
        var time = TimeProvider.System;
        var tBoot = Stopwatch.GetTimestamp();

        if (coldMode)
        {
            var coldBuf = new ArrayBufferWriter<byte>(2048);
            using var coldWriter = new Utf8JsonWriter(coldBuf);
            using var coldDb = DbHandle.Open(Path.Combine(dbsDir, "cold.db"), "bench-node", clock, ulids, time);
            var authors = SeedAuthors(coldDb, "cold");
            var (id, _) = coldDb.InsertArticle(MakeArticlePayload(0, authors[0]), coldBuf, coldWriter);
            _ = coldDb.GetArticle(id, coldBuf, coldWriter);
            Console.WriteLine(ElapsedMs(tBoot).ToString("F3", CultureInfo.InvariantCulture));
            return 0;
        }

        await RunWarmupAsync(dbsDir, clock, ulids, time);

        var tSetup = Stopwatch.GetTimestamp();
        using var db = DbHandle.Open(Path.Combine(dbsDir, "bench.db"), "bench-node", clock, ulids, time);
        var authorIds = SeedAuthors(db, "bench");
        var setupMs = ElapsedMs(tSetup);

        var output = new ArrayBufferWriter<byte>(16384);
        using var writer = new Utf8JsonWriter(output);
        var articleIds = new List<string>(InsertSingleCount + (BulkBatches * BulkBatchSize));
        var results = new BenchMetric[8];
        results[0] = BenchInsertSingle(db, authorIds, articleIds, output, writer);
        results[1] = BenchBulkInsert(db, authorIds, articleIds, output, writer);
        results[2] = BenchGetById(db, articleIds, output, writer);
        results[3] = BenchUpdatePartial(db, articleIds, output, writer);
        results[4] = BenchQueryFilteredSort(db, output, writer);
        results[5] = BenchSearchFts(db, output, writer);
        results[6] = BenchAggregateGroupBy(db, output, writer);
        results[7] = await BenchConcurrentRwAsync(db, authorIds, articleIds);

        var finalUsage = ReadResourceUsage();
        var report = new BenchReport(
            "csharp-minimal",
            RuntimeInformation.FrameworkDescription,
            raw.sqlite3_libversion().utf8_to_string(),
            0,
            Math.Round(setupMs, 3),
            Math.Round(finalUsage.TotalCpuMs, 3),
            Math.Round(finalUsage.UserMs, 3),
            Math.Round(finalUsage.SysMs, 3),
            Math.Round(finalUsage.PeakRssMb, 2),
            results);

        Console.WriteLine(JsonSerializer.Serialize(report, ReportJson));
        return 0;
    }

    private static string ParseDataDir(string[] args)
    {
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == "--data-dir")
            {
                return args[i + 1];
            }
        }
        return Path.Combine(Path.GetTempPath(), $"ts-core-bench-csmin-{Environment.ProcessId}");
    }

    private static List<string> SeedAuthors(DbHandle db, string key)
    {
        var ids = new List<string>(8);
        for (var i = 0; i < 8; i++)
        {
            var payload = Encoding.UTF8.GetBytes(
                $"{{\"name\":\"Author {i}\",\"email\":\"author-{key}-{i}@example.com\",\"region\":\"{(i % 2 == 0 ? "gru" : "fra")}\"}}");
            ids.Add(db.InsertAuthor(payload));
        }
        return ids;
    }

    private static async Task RunWarmupAsync(string dbsDir, Hlc clock, UlidGen ulids, TimeProvider time)
    {
        var output = new ArrayBufferWriter<byte>(16384);
        using var writer = new Utf8JsonWriter(output);
        using (var db = DbHandle.Open(Path.Combine(dbsDir, "warmup.db"), "bench-node", clock, ulids, time))
        {
            var authors = SeedAuthors(db, "warmup");
            var ids = new List<string>(120);
            for (var i = 0; i < 60; i++)
            {
                var (id, _) = db.InsertArticle(MakeArticlePayload(i, authors[i % authors.Count]), output, writer);
                ids.Add(id);
            }
            var batch = new byte[60][];
            for (var i = 0; i < 60; i++)
            {
                batch[i] = MakeArticlePayload(60 + i, authors[(60 + i) % authors.Count]);
            }
            var (bIds, _) = db.BulkInsertArticles(batch, output, writer);
            ids.AddRange(bIds);

            for (var i = 0; i < 1000; i++)
            {
                _ = db.GetArticle(ids[i % ids.Count], output, writer);
            }
            for (var i = 0; i < 200; i++)
            {
                var patch = Encoding.UTF8.GetBytes($"{{\"score\":{(i * 19) % 1000},\"views\":{i + 10}}}");
                _ = db.UpdateArticlePartial(ids[i % ids.Count], patch, output, writer);
            }
            for (var i = 0; i < 400; i++)
            {
                _ = db.QueryFilteredSort($"cat-{i % Categories}", 250, 20, output, writer);
            }
            for (var i = 0; i < 200; i++)
            {
                _ = db.SearchFts(SearchTerms[i % SearchTerms.Length], 20, output, writer);
            }
            for (var i = 0; i < 100; i++)
            {
                _ = db.AggregateGroupBy(output, writer);
            }
            await Task.Delay(100);
        }
    }

    private static BenchMetric BenchInsertSingle(
        DbHandle db,
        List<string> authors,
        List<string> articleIds,
        ArrayBufferWriter<byte> output,
        Utf8JsonWriter writer)
    {
        var payloads = new byte[InsertSingleCount][];
        for (var i = 0; i < InsertSingleCount; i++)
        {
            payloads[i] = MakeArticlePayload(i, authors[i % authors.Count]);
        }
        var insertedIds = new string[InsertSingleCount];
        var samples = new double[InsertSingleCount];
        long bytesOut = 0;

        var cpu0 = ReadResourceUsage();
        var tAll = Stopwatch.GetTimestamp();
        for (var i = 0; i < InsertSingleCount; i++)
        {
            var t0 = Stopwatch.GetTimestamp();
            var (id, len) = db.InsertArticle(payloads[i], output, writer);
            samples[i] = ElapsedUs(t0);
            bytesOut += len;
            insertedIds[i] = id;
        }
        var totalMs = ElapsedMs(tAll);
        var cpu1 = ReadResourceUsage();

        articleIds.AddRange(insertedIds);
        return BuildMetric("insert_single", InsertSingleCount, totalMs, samples, bytesOut, cpu0, cpu1);
    }

    private static BenchMetric BenchBulkInsert(
        DbHandle db,
        List<string> authors,
        List<string> articleIds,
        ArrayBufferWriter<byte> output,
        Utf8JsonWriter writer)
    {
        var batches = new byte[BulkBatches][][];
        for (var b = 0; b < BulkBatches; b++)
        {
            var batch = new byte[BulkBatchSize][];
            for (var k = 0; k < BulkBatchSize; k++)
            {
                var idx = InsertSingleCount + (b * BulkBatchSize) + k;
                batch[k] = MakeArticlePayload(idx, authors[idx % authors.Count]);
            }
            batches[b] = batch;
        }
        var batchIds = new string[BulkBatches][];
        var samples = new double[BulkBatches];
        long bytesOut = 0;

        var cpu0 = ReadResourceUsage();
        var tAll = Stopwatch.GetTimestamp();
        for (var b = 0; b < BulkBatches; b++)
        {
            var t0 = Stopwatch.GetTimestamp();
            var (bIds, len) = db.BulkInsertArticles(batches[b], output, writer);
            samples[b] = ElapsedUs(t0);
            bytesOut += len;
            batchIds[b] = bIds;
        }
        var totalMs = ElapsedMs(tAll);
        var cpu1 = ReadResourceUsage();

        for (var b = 0; b < BulkBatches; b++)
        {
            articleIds.AddRange(batchIds[b]);
        }
        return BuildMetric("bulk_insert_250", BulkBatches * BulkBatchSize, totalMs, samples, bytesOut, cpu0, cpu1);
    }

    private static BenchMetric BenchGetById(
        DbHandle db,
        List<string> articleIds,
        ArrayBufferWriter<byte> output,
        Utf8JsonWriter writer)
    {
        var ids = new string[GetByIdCount];
        for (var i = 0; i < GetByIdCount; i++)
        {
            ids[i] = articleIds[i % articleIds.Count];
        }
        var samples = new double[GetByIdCount];
        long bytesOut = 0;

        var cpu0 = ReadResourceUsage();
        var tAll = Stopwatch.GetTimestamp();
        for (var i = 0; i < GetByIdCount; i++)
        {
            var t0 = Stopwatch.GetTimestamp();
            bytesOut += db.GetArticle(ids[i], output, writer);
            samples[i] = ElapsedUs(t0);
        }
        var totalMs = ElapsedMs(tAll);
        var cpu1 = ReadResourceUsage();

        return BuildMetric("get_by_id", GetByIdCount, totalMs, samples, bytesOut, cpu0, cpu1);
    }

    private static BenchMetric BenchUpdatePartial(
        DbHandle db,
        List<string> articleIds,
        ArrayBufferWriter<byte> output,
        Utf8JsonWriter writer)
    {
        var ids = new string[UpdatePartialCount];
        var patches = new byte[UpdatePartialCount][];
        for (var i = 0; i < UpdatePartialCount; i++)
        {
            ids[i] = articleIds[i % articleIds.Count];
            patches[i] = Encoding.UTF8.GetBytes($"{{\"score\":{((i * 53) + 17) % 1000},\"views\":{100 + i}}}");
        }
        var samples = new double[UpdatePartialCount];
        long bytesOut = 0;

        var cpu0 = ReadResourceUsage();
        var tAll = Stopwatch.GetTimestamp();
        for (var i = 0; i < UpdatePartialCount; i++)
        {
            var t0 = Stopwatch.GetTimestamp();
            bytesOut += db.UpdateArticlePartial(ids[i], patches[i], output, writer);
            samples[i] = ElapsedUs(t0);
        }
        var totalMs = ElapsedMs(tAll);
        var cpu1 = ReadResourceUsage();

        return BuildMetric("update_partial", UpdatePartialCount, totalMs, samples, bytesOut, cpu0, cpu1);
    }

    private static BenchMetric BenchQueryFilteredSort(
        DbHandle db,
        ArrayBufferWriter<byte> output,
        Utf8JsonWriter writer)
    {
        var categories = new string[QueryCount];
        for (var i = 0; i < QueryCount; i++)
        {
            categories[i] = $"cat-{i % Categories}";
        }
        var samples = new double[QueryCount];
        long bytesOut = 0;

        var cpu0 = ReadResourceUsage();
        var tAll = Stopwatch.GetTimestamp();
        for (var i = 0; i < QueryCount; i++)
        {
            var t0 = Stopwatch.GetTimestamp();
            var (len, count) = db.QueryFilteredSort(categories[i], 250, 20, output, writer);
            samples[i] = ElapsedUs(t0);
            if (count == 0)
            {
                throw new InvalidOperationException("empty query");
            }
            bytesOut += len;
        }
        var totalMs = ElapsedMs(tAll);
        var cpu1 = ReadResourceUsage();

        return BuildMetric("query_filtered_sort", QueryCount, totalMs, samples, bytesOut, cpu0, cpu1);
    }

    private static BenchMetric BenchSearchFts(
        DbHandle db,
        ArrayBufferWriter<byte> output,
        Utf8JsonWriter writer)
    {
        var terms = new string[SearchCount];
        for (var i = 0; i < SearchCount; i++)
        {
            terms[i] = SearchTerms[i % SearchTerms.Length];
        }
        var samples = new double[SearchCount];
        long bytesOut = 0;

        var cpu0 = ReadResourceUsage();
        var tAll = Stopwatch.GetTimestamp();
        for (var i = 0; i < SearchCount; i++)
        {
            var t0 = Stopwatch.GetTimestamp();
            var (len, count) = db.SearchFts(terms[i], 20, output, writer);
            samples[i] = ElapsedUs(t0);
            if (count == 0)
            {
                throw new InvalidOperationException("empty search");
            }
            bytesOut += len;
        }
        var totalMs = ElapsedMs(tAll);
        var cpu1 = ReadResourceUsage();

        return BuildMetric("search_fts_bm25", SearchCount, totalMs, samples, bytesOut, cpu0, cpu1);
    }

    private static BenchMetric BenchAggregateGroupBy(
        DbHandle db,
        ArrayBufferWriter<byte> output,
        Utf8JsonWriter writer)
    {
        var samples = new double[AggregateCount];
        long bytesOut = 0;

        var cpu0 = ReadResourceUsage();
        var tAll = Stopwatch.GetTimestamp();
        for (var i = 0; i < AggregateCount; i++)
        {
            var t0 = Stopwatch.GetTimestamp();
            var (len, count) = db.AggregateGroupBy(output, writer);
            samples[i] = ElapsedUs(t0);
            if (count != Categories)
            {
                throw new InvalidOperationException($"expected {Categories} groups, got {count}");
            }
            bytesOut += len;
        }
        var totalMs = ElapsedMs(tAll);
        var cpu1 = ReadResourceUsage();

        return BuildMetric("aggregate_groupby", AggregateCount, totalMs, samples, bytesOut, cpu0, cpu1);
    }

    private static async Task<BenchMetric> BenchConcurrentRwAsync(DbHandle db, List<string> authors, List<string> articleIds)
    {
        var totalOps = (ConcurrentReaders * ConcurrentReadsPerReader) + ConcurrentWrites;
        var samples = new double[totalOps];
        var readIds = articleIds.ToArray();
        var readerIdSets = new string[ConcurrentReaders][];
        for (var r = 0; r < ConcurrentReaders; r++)
        {
            var set = new string[ConcurrentReadsPerReader];
            for (var i = 0; i < ConcurrentReadsPerReader; i++)
            {
                set[i] = readIds[(r * 97 + i) % readIds.Length];
            }
            readerIdSets[r] = set;
        }

        var writePayloads = new byte[ConcurrentWrites][];
        var baseIdx = InsertSingleCount + (BulkBatches * BulkBatchSize);
        for (var i = 0; i < ConcurrentWrites; i++)
        {
            writePayloads[i] = MakeArticlePayload(baseIdx + i, authors[i % authors.Count]);
        }

        long bytesOut = 0;
        using var ready = new CountdownEvent(ConcurrentReaders + 1);
        using var start = new ManualResetEventSlim(false);
        var tasks = new Task[ConcurrentReaders + 1];

        for (var r = 0; r < ConcurrentReaders; r++)
        {
            var readerIdx = r;
            var myIds = readerIdSets[r];
            tasks[r] = Task.Factory.StartNew(() =>
            {
                var offset = readerIdx * ConcurrentReadsPerReader;
                var localBuf = new ArrayBufferWriter<byte>(2048);
                using var localWriter = new Utf8JsonWriter(localBuf);
                long local = 0;
                ready.Signal();
                start.Wait();
                for (var i = 0; i < ConcurrentReadsPerReader; i++)
                {
                    var t0 = Stopwatch.GetTimestamp();
                    local += db.GetArticle(myIds[i], localBuf, localWriter);
                    samples[offset + i] = ElapsedUs(t0);
                }
                Interlocked.Add(ref bytesOut, local);
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }

        tasks[ConcurrentReaders] = Task.Factory.StartNew(() =>
        {
            var offset = ConcurrentReaders * ConcurrentReadsPerReader;
            var localBuf = new ArrayBufferWriter<byte>(2048);
            using var localWriter = new Utf8JsonWriter(localBuf);
            long local = 0;
            ready.Signal();
            start.Wait();
            for (var i = 0; i < ConcurrentWrites; i++)
            {
                var t0 = Stopwatch.GetTimestamp();
                var (_, len) = db.InsertArticle(writePayloads[i], localBuf, localWriter);
                samples[offset + i] = ElapsedUs(t0);
                local += len;
            }
            Interlocked.Add(ref bytesOut, local);
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

        ready.Wait();
        var cpu0 = ReadResourceUsage();
        var tAll = Stopwatch.GetTimestamp();
        start.Set();
        await Task.WhenAll(tasks);
        var totalMs = ElapsedMs(tAll);
        var cpu1 = ReadResourceUsage();

        return BuildMetric("concurrent_rw", totalOps, totalMs, samples, bytesOut, cpu0, cpu1);
    }

    private static byte[] MakeArticlePayload(int index, string authorId)
    {
        var topic = Topics[index % Topics.Length];
        var category = $"cat-{index % Categories}";
        var score = (index * 37L) % 1000L;
        var views = index % 50;
        var published = index % 5 != 0 ? "true" : "false";
        var rating = (((index % 50) + 1) / 10.0).ToString("F1", CultureInfo.InvariantCulture);
        return Encoding.UTF8.GetBytes(
            $"{{\"title\":\"Article {index}: {topic}\",\"body\":\"TerraScale benchmark document {index} covering {topic} across cloud regions with predictable latency.\",\"category\":\"{category}\",\"score\":{score},\"views\":{views},\"published\":{published},\"rating\":{rating},\"author_id\":\"{authorId}\"}}");
    }

    private static BenchMetric BuildMetric(
        string name,
        int ops,
        double totalMs,
        double[] samples,
        long bytesOut,
        ResourceUsage cpu0,
        ResourceUsage cpu1)
    {
        Array.Sort(samples);
        var cpuDelta = Math.Max(0, cpu1.TotalCpuMs - cpu0.TotalCpuMs);
        return new BenchMetric(
            name,
            ops,
            Math.Round(totalMs, 3),
            Math.Round(ops / (totalMs / 1000.0), 1),
            Math.Round(Percentile(samples, 0.50), 2),
            Math.Round(Percentile(samples, 0.95), 2),
            Math.Round(Percentile(samples, 0.99), 2),
            Math.Round(cpuDelta, 3),
            bytesOut);
    }

    private static double Percentile(double[] sorted, double p)
    {
        if (sorted.Length == 0)
        {
            return 0;
        }
        var idx = (int)Math.Ceiling(p * sorted.Length) - 1;
        if (idx < 0)
        {
            idx = 0;
        }
        if (idx >= sorted.Length)
        {
            idx = sorted.Length - 1;
        }
        return sorted[idx];
    }

    private static double ElapsedMs(long start) =>
        (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;

    private static double ElapsedUs(long start) =>
        (Stopwatch.GetTimestamp() - start) * 1_000_000.0 / Stopwatch.Frequency;

    private static ResourceUsage ReadResourceUsage()
    {
        if (OperatingSystem.IsLinux() && NativeMethods.GetRusage(0, out var usage) == 0)
        {
            var userMs = (usage.RuUtime.TvSec * 1000.0) + (usage.RuUtime.TvUsec / 1000.0);
            var sysMs = (usage.RuStime.TvSec * 1000.0) + (usage.RuStime.TvUsec / 1000.0);
            var peakRssMb = usage.RuMaxRss / 1024.0;
            return new ResourceUsage(userMs, sysMs, peakRssMb);
        }
        using var proc = Process.GetCurrentProcess();
        return new ResourceUsage(
            proc.UserProcessorTime.TotalMilliseconds,
            proc.PrivilegedProcessorTime.TotalMilliseconds,
            proc.PeakWorkingSet64 / (1024.0 * 1024.0));
    }
}

internal sealed record BenchMetric(
    string Name,
    int Ops,
    double TotalMs,
    double OpsPerSec,
    double P50Us,
    double P95Us,
    double P99Us,
    double CpuMs,
    long BytesOut);

internal sealed record BenchReport(
    string Engine,
    string Runtime,
    string SqliteVersion,
    double ColdStartMs,
    double SetupMs,
    double TotalCpuMs,
    double UserCpuMs,
    double SysCpuMs,
    double PeakRssMb,
    IReadOnlyList<BenchMetric> Benchmarks);
