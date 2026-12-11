using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using SQLitePCL;

namespace TerraScaleCoreBenchMinimal;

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
            using var coldDb = DbHandle.Open(Path.Combine(dbsDir, "cold.db"), "bench-node", clock, ulids, time);
            var authors = SeedAuthors(coldDb, "cold");
            var (id, _) = coldDb.InsertArticle(MakeArticlePayload(0, authors[0]));
            _ = coldDb.GetArticle(id);
            Console.WriteLine(ElapsedMs(tBoot).ToString("F3", CultureInfo.InvariantCulture));
            return 0;
        }

        RunWarmup(dbsDir, clock, ulids, time);

        var tSetup = Stopwatch.GetTimestamp();
        using var db = DbHandle.Open(Path.Combine(dbsDir, "bench.db"), "bench-node", clock, ulids, time);
        var authorIds = SeedAuthors(db, "bench");
        var setupMs = ElapsedMs(tSetup);

        var articleIds = new List<string>(InsertSingleCount + (BulkBatches * BulkBatchSize));
        var results = new List<BenchMetric>(8)
        {
            BenchInsertSingle(db, authorIds, articleIds),
            BenchBulkInsert(db, authorIds, articleIds),
            BenchGetById(db, articleIds),
            BenchUpdatePartial(db, articleIds),
            BenchQueryFilteredSort(db),
            BenchSearchFts(db),
            BenchAggregateGroupBy(db),
            await BenchConcurrentRwAsync(db, authorIds, articleIds),
        };

        var report = new BenchReport(
            "csharp-minimal",
            RuntimeInformation.FrameworkDescription,
            raw.sqlite3_libversion().utf8_to_string(),
            Math.Round(setupMs, 3),
            ReadPeakRssKb(),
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

    private static void RunWarmup(string dbsDir, Hlc clock, UlidGen ulids, TimeProvider time)
    {
        using var db = DbHandle.Open(Path.Combine(dbsDir, "warmup.db"), "bench-node", clock, ulids, time);
        var authors = SeedAuthors(db, "warmup");
        var ids = new List<string>(120);
        for (var i = 0; i < 60; i++)
        {
            var (id, _) = db.InsertArticle(MakeArticlePayload(i, authors[i % authors.Count]));
            ids.Add(id);
        }
        var batch = new byte[60][];
        for (var i = 0; i < 60; i++)
        {
            batch[i] = MakeArticlePayload(60 + i, authors[(60 + i) % authors.Count]);
        }
        var (bIds, _) = db.BulkInsertArticles(batch);
        ids.AddRange(bIds);

        for (var i = 0; i < 2500; i++)
        {
            _ = db.GetArticle(ids[i % ids.Count]);
        }
        for (var i = 0; i < 300; i++)
        {
            var patch = Encoding.UTF8.GetBytes($"{{\"score\":{(i * 19) % 1000},\"views\":{i + 10}}}");
            _ = db.UpdateArticlePartial(ids[i % ids.Count], patch);
        }
        for (var i = 0; i < 800; i++)
        {
            _ = db.QueryFilteredSort($"cat-{i % Categories}", 250, 20);
        }
        for (var i = 0; i < 300; i++)
        {
            _ = db.SearchFts(SearchTerms[i % SearchTerms.Length], 20);
        }
        for (var i = 0; i < 200; i++)
        {
            _ = db.AggregateGroupBy();
        }
        Thread.Sleep(100);
    }

    private static BenchMetric BenchInsertSingle(DbHandle db, List<string> authors, List<string> articleIds)
    {
        var samples = new double[InsertSingleCount];
        long bytesOut = 0;
        var tAll = Stopwatch.GetTimestamp();
        for (var i = 0; i < InsertSingleCount; i++)
        {
            var payload = MakeArticlePayload(i, authors[i % authors.Count]);
            var t0 = Stopwatch.GetTimestamp();
            var (id, len) = db.InsertArticle(payload);
            samples[i] = ElapsedUs(t0);
            bytesOut += len;
            articleIds.Add(id);
        }
        return BuildMetric("insert_single", InsertSingleCount, ElapsedMs(tAll), samples, bytesOut);
    }

    private static BenchMetric BenchBulkInsert(DbHandle db, List<string> authors, List<string> articleIds)
    {
        var samples = new double[BulkBatches];
        long bytesOut = 0;
        var tAll = Stopwatch.GetTimestamp();
        for (var b = 0; b < BulkBatches; b++)
        {
            var batch = new byte[BulkBatchSize][];
            for (var k = 0; k < BulkBatchSize; k++)
            {
                var idx = InsertSingleCount + (b * BulkBatchSize) + k;
                batch[k] = MakeArticlePayload(idx, authors[idx % authors.Count]);
            }
            var t0 = Stopwatch.GetTimestamp();
            var (bIds, len) = db.BulkInsertArticles(batch);
            samples[b] = ElapsedUs(t0);
            bytesOut += len;
            articleIds.AddRange(bIds);
        }
        return BuildMetric("bulk_insert_250", BulkBatches * BulkBatchSize, ElapsedMs(tAll), samples, bytesOut);
    }

    private static BenchMetric BenchGetById(DbHandle db, List<string> articleIds)
    {
        var samples = new double[GetByIdCount];
        long bytesOut = 0;
        var tAll = Stopwatch.GetTimestamp();
        for (var i = 0; i < GetByIdCount; i++)
        {
            var id = articleIds[i % articleIds.Count];
            var t0 = Stopwatch.GetTimestamp();
            bytesOut += db.GetArticle(id);
            samples[i] = ElapsedUs(t0);
        }
        return BuildMetric("get_by_id", GetByIdCount, ElapsedMs(tAll), samples, bytesOut);
    }

    private static BenchMetric BenchUpdatePartial(DbHandle db, List<string> articleIds)
    {
        var samples = new double[UpdatePartialCount];
        long bytesOut = 0;
        var tAll = Stopwatch.GetTimestamp();
        for (var i = 0; i < UpdatePartialCount; i++)
        {
            var id = articleIds[i % articleIds.Count];
            var patch = Encoding.UTF8.GetBytes($"{{\"score\":{((i * 53) + 17) % 1000},\"views\":{100 + i}}}");
            var t0 = Stopwatch.GetTimestamp();
            bytesOut += db.UpdateArticlePartial(id, patch);
            samples[i] = ElapsedUs(t0);
        }
        return BuildMetric("update_partial", UpdatePartialCount, ElapsedMs(tAll), samples, bytesOut);
    }

    private static BenchMetric BenchQueryFilteredSort(DbHandle db)
    {
        var samples = new double[QueryCount];
        long bytesOut = 0;
        var tAll = Stopwatch.GetTimestamp();
        for (var i = 0; i < QueryCount; i++)
        {
            var cat = $"cat-{i % Categories}";
            var t0 = Stopwatch.GetTimestamp();
            var (len, count) = db.QueryFilteredSort(cat, 250, 20);
            samples[i] = ElapsedUs(t0);
            if (count == 0)
            {
                throw new InvalidOperationException("empty query");
            }
            bytesOut += len;
        }
        return BuildMetric("query_filtered_sort", QueryCount, ElapsedMs(tAll), samples, bytesOut);
    }

    private static BenchMetric BenchSearchFts(DbHandle db)
    {
        var samples = new double[SearchCount];
        long bytesOut = 0;
        var tAll = Stopwatch.GetTimestamp();
        for (var i = 0; i < SearchCount; i++)
        {
            var term = SearchTerms[i % SearchTerms.Length];
            var t0 = Stopwatch.GetTimestamp();
            var (len, count) = db.SearchFts(term, 20);
            samples[i] = ElapsedUs(t0);
            if (count == 0)
            {
                throw new InvalidOperationException("empty search");
            }
            bytesOut += len;
        }
        return BuildMetric("search_fts_bm25", SearchCount, ElapsedMs(tAll), samples, bytesOut);
    }

    private static BenchMetric BenchAggregateGroupBy(DbHandle db)
    {
        var samples = new double[AggregateCount];
        long bytesOut = 0;
        var tAll = Stopwatch.GetTimestamp();
        for (var i = 0; i < AggregateCount; i++)
        {
            var t0 = Stopwatch.GetTimestamp();
            var (len, count) = db.AggregateGroupBy();
            samples[i] = ElapsedUs(t0);
            if (count != Categories)
            {
                throw new InvalidOperationException($"expected {Categories} groups, got {count}");
            }
            bytesOut += len;
        }
        return BuildMetric("aggregate_groupby", AggregateCount, ElapsedMs(tAll), samples, bytesOut);
    }

    private static async Task<BenchMetric> BenchConcurrentRwAsync(DbHandle db, List<string> authors, List<string> articleIds)
    {
        var totalOps = (ConcurrentReaders * ConcurrentReadsPerReader) + ConcurrentWrites;
        var samples = new double[totalOps];
        var readIds = articleIds.ToArray();
        long bytesOut = 0;
        var tAll = Stopwatch.GetTimestamp();

        var tasks = new Task[ConcurrentReaders + 1];
        for (var r = 0; r < ConcurrentReaders; r++)
        {
            var readerIdx = r;
            tasks[r] = Task.Run(() =>
            {
                var offset = readerIdx * ConcurrentReadsPerReader;
                long local = 0;
                for (var i = 0; i < ConcurrentReadsPerReader; i++)
                {
                    var id = readIds[(readerIdx * 97 + i) % readIds.Length];
                    var t0 = Stopwatch.GetTimestamp();
                    local += db.GetArticle(id);
                    samples[offset + i] = ElapsedUs(t0);
                }
                Interlocked.Add(ref bytesOut, local);
            });
        }

        tasks[ConcurrentReaders] = Task.Run(() =>
        {
            var offset = ConcurrentReaders * ConcurrentReadsPerReader;
            long local = 0;
            var baseIdx = InsertSingleCount + (BulkBatches * BulkBatchSize);
            for (var i = 0; i < ConcurrentWrites; i++)
            {
                var payload = MakeArticlePayload(baseIdx + i, authors[i % authors.Count]);
                var t0 = Stopwatch.GetTimestamp();
                var (_, len) = db.InsertArticle(payload);
                samples[offset + i] = ElapsedUs(t0);
                local += len;
            }
            Interlocked.Add(ref bytesOut, local);
        });

        await Task.WhenAll(tasks);
        return BuildMetric("concurrent_rw", totalOps, ElapsedMs(tAll), samples, bytesOut);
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

    private static BenchMetric BuildMetric(string name, int ops, double totalMs, double[] samples, long bytesOut)
    {
        Array.Sort(samples);
        return new BenchMetric(
            name,
            ops,
            Math.Round(totalMs, 3),
            Math.Round(ops / (totalMs / 1000.0), 1),
            Math.Round(Percentile(samples, 0.50), 2),
            Math.Round(Percentile(samples, 0.95), 2),
            Math.Round(Percentile(samples, 0.99), 2),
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

    private static long ReadPeakRssKb()
    {
        if (!File.Exists("/proc/self/status"))
        {
            return 0;
        }
        foreach (var line in File.ReadLines("/proc/self/status"))
        {
            if (line.StartsWith("VmHWM:", StringComparison.Ordinal))
            {
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && long.TryParse(parts[1], CultureInfo.InvariantCulture, out var kb))
                {
                    return kb;
                }
            }
        }
        return 0;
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
    long BytesOut);

internal sealed record BenchReport(
    string Lang,
    string Runtime,
    string SqliteVersion,
    double SetupMs,
    long PeakRssKb,
    IReadOnlyList<BenchMetric> Benchmarks);
