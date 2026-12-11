using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using SQLitePCL;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;

namespace TerraScaleCoreBench;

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

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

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
        var dataDir = ParseDataDir(args);
        var coldMode = args.Contains("--cold-check", StringComparer.Ordinal);
        var noOpLog = args.Contains("--no-oplog", StringComparer.Ordinal);
        Directory.CreateDirectory(dataDir);

        var tBoot = Stopwatch.GetTimestamp();
        await using var engine = new DocumentEngine(dataDir, TimeProvider.System, "bench-node", 16, 8192);

        if (coldMode)
        {
            var authors = await SetupDatabaseAsync(engine, "cold");
            var sample = MakeArticlePayload(0, authors[0]);
            var doc = UnwrapWrite(await engine.InsertDocumentAsync("cold", "articles", ParseJson(sample)));
            var fetched = UnwrapGet(await engine.GetDocumentAsync("cold", "articles", doc.Id));
            _ = JsonSerializer.SerializeToUtf8Bytes(fetched, JsonOptions);
            Console.WriteLine(ElapsedMs(tBoot).ToString("F3", CultureInfo.InvariantCulture));
            return 0;
        }

        await RunWarmupAsync(engine, noOpLog);

        var tSetup = Stopwatch.GetTimestamp();
        var authorIds = await SetupDatabaseAsync(engine, "bench", noOpLog);
        var setupMs = ElapsedMs(tSetup);

        var results = new List<BenchMetric>(8);
        var articleIds = new List<string>(InsertSingleCount + (BulkBatches * BulkBatchSize) + ConcurrentWrites);

        results.Add(await BenchInsertSingleAsync(engine, authorIds, articleIds));
        results.Add(await BenchBulkInsertAsync(engine, authorIds, articleIds));
        results.Add(await BenchGetByIdAsync(engine, articleIds));
        results.Add(await BenchUpdatePartialAsync(engine, articleIds));
        results.Add(await BenchQueryFilteredSortAsync(engine));
        results.Add(await BenchSearchFtsAsync(engine));
        results.Add(await BenchAggregateGroupByAsync(engine));
        results.Add(await BenchConcurrentRwAsync(engine, authorIds, articleIds));

        var report = new BenchReport(
            "csharp",
            RuntimeInformation.FrameworkDescription,
            raw.sqlite3_libversion().utf8_to_string(),
            Math.Round(setupMs, 3),
            ReadPeakRssKb(),
            results);

        Console.WriteLine(JsonSerializer.Serialize(report, JsonOptions));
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
        return Path.Combine(Path.GetTempPath(), $"ts-core-bench-cs-{Environment.ProcessId}");
    }

    private static async Task<List<string>> SetupDatabaseAsync(DocumentEngine engine, string dbKey, bool noOpLog = false)
    {
        if (noOpLog)
        {
            engine.SetDatabaseOpLogPersistence(dbKey, false);
        }
        var authorsReq = new CreateCollectionRequest(
            "authors",
            CollectionMode.Schema,
            [
                new FieldDefinition("name", FieldType.Text, Required: true, MinLength: 1, MaxLength: 120),
                new FieldDefinition("email", FieldType.Text, Required: true, Unique: true),
                new FieldDefinition("region", FieldType.Text, Required: true),
            ],
            [],
            []);
        EnsureCollection(await engine.CreateCollectionAsync(dbKey, authorsReq));

        var articlesReq = new CreateCollectionRequest(
            "articles",
            CollectionMode.Hybrid,
            [
                new FieldDefinition("title", FieldType.Text, Required: true, MaxLength: 200, Searchable: true),
                new FieldDefinition("body", FieldType.Text, Required: true, MaxLength: 2000, Searchable: true),
                new FieldDefinition("category", FieldType.Text, Required: true),
                new FieldDefinition("score", FieldType.Whole, Required: true, Min: 0),
                new FieldDefinition("views", FieldType.Whole, DefaultValue: "0", Min: 0),
                new FieldDefinition("published", FieldType.Bool),
                new FieldDefinition("rating", FieldType.Real, Min: 0, Max: 5),
                new FieldDefinition("author_id", FieldType.Ref, Required: true, RefCollection: "authors", OnDelete: OnDeleteAction.Cascade),
            ],
            [
                new IndexDefinition("by_category_score", ["category", "score"]),
                new IndexDefinition("by_author", ["author_id"]),
            ],
            []);
        EnsureCollection(await engine.CreateCollectionAsync(dbKey, articlesReq));

        var ids = new List<string>(8);
        for (var i = 0; i < 8; i++)
        {
            var payload = Encoding.UTF8.GetBytes(
                $"{{\"name\":\"Author {i}\",\"email\":\"author-{dbKey}-{i}@example.com\",\"region\":\"{(i % 2 == 0 ? "gru" : "fra")}\"}}");
            var created = UnwrapWrite(await engine.InsertDocumentAsync(dbKey, "authors", ParseJson(payload)));
            ids.Add(created.Id);
        }
        return ids;
    }

    private static async Task RunWarmupAsync(DocumentEngine engine, bool noOpLog = false)
    {
        var authors = await SetupDatabaseAsync(engine, "warmup", noOpLog);
        var ids = new List<string>(150);
        for (var i = 0; i < 60; i++)
        {
            var bytes = MakeArticlePayload(i, authors[i % authors.Count]);
            var doc = UnwrapWrite(await engine.InsertDocumentAsync("warmup", "articles", ParseJson(bytes)));
            _ = JsonSerializer.SerializeToUtf8Bytes(doc, JsonOptions);
            ids.Add(doc.Id);
        }

        var ops = new List<TransactionOperation>(60);
        for (var i = 60; i < 120; i++)
        {
            ops.Add(new TransactionOperation(TransactionOpKind.Create, "articles", null, ParseJson(MakeArticlePayload(i, authors[i % authors.Count]))));
        }
        var txRes = UnwrapTx(await engine.ExecuteTransactionAsync("warmup", new TransactionRequest(ops)));
        _ = JsonSerializer.SerializeToUtf8Bytes(txRes, JsonOptions);
        for (var i = 0; i < txRes.Results.Count; i++)
        {
            ids.Add(txRes.Results[i].Id);
        }

        var warmBuf = new ArrayBufferWriter<byte>(16384);
        for (var i = 0; i < 2500; i++)
        {
            warmBuf.ResetWrittenCount();
            _ = UnwrapDirect(await engine.WriteDocumentJsonAsync("warmup", "articles", ids[i % ids.Count], warmBuf));
        }

        for (var i = 0; i < 300; i++)
        {
            var patch = Encoding.UTF8.GetBytes($"{{\"score\":{(i * 19) % 1000},\"views\":{i + 10}}}");
            var doc = UnwrapWrite(await engine.UpdateDocumentAsync("warmup", "articles", ids[i % ids.Count], ParseJson(patch), partial: true));
            warmBuf.ResetWrittenCount();
            if (!StoredDocumentJsonConverter.TryWriteDirect(warmBuf, doc)) { _ = JsonSerializer.SerializeToUtf8Bytes(doc, JsonOptions); }
        }

        for (var i = 0; i < 800; i++)
        {
            warmBuf.ResetWrittenCount();
            _ = UnwrapDirect(await engine.WriteQueryJsonAsync("warmup", "articles", BuildFilteredQuery(i), warmBuf));
        }

        for (var i = 0; i < 300; i++)
        {
            warmBuf.ResetWrittenCount();
            _ = UnwrapDirect(await engine.WriteSearchJsonAsync("warmup", "articles", new SearchRequest(SearchTerms[i % SearchTerms.Length], Limit: 20, IncludeTotal: false), warmBuf));
        }

        for (var i = 0; i < 200; i++)
        {
            var a = UnwrapAggregate(await engine.AggregateAsync("warmup", "articles", BuildAggregateRequest()));
            _ = JsonSerializer.SerializeToUtf8Bytes(a, JsonOptions);
        }

        await Task.Delay(100);
    }

    private static async Task<BenchMetric> BenchInsertSingleAsync(DocumentEngine engine, List<string> authors, List<string> articleIds)
    {
        var samples = new double[InsertSingleCount];
        var tAll = Stopwatch.GetTimestamp();
        long bytesOut = 0;
        for (var i = 0; i < InsertSingleCount; i++)
        {
            var payload = MakeArticlePayload(i, authors[i % authors.Count]);
            var t0 = Stopwatch.GetTimestamp();
            var doc = UnwrapWrite(await engine.InsertDocumentAsync("bench", "articles", ParseJson(payload)));
            bytesOut += JsonSerializer.SerializeToUtf8Bytes(doc, JsonOptions).Length;
            samples[i] = ElapsedUs(t0);
            articleIds.Add(doc.Id);
        }
        return BuildMetric("insert_single", InsertSingleCount, ElapsedMs(tAll), samples, bytesOut);
    }

    private static async Task<BenchMetric> BenchBulkInsertAsync(DocumentEngine engine, List<string> authors, List<string> articleIds)
    {
        var samples = new double[BulkBatches];
        var tAll = Stopwatch.GetTimestamp();
        long bytesOut = 0;
        var baseIdx = InsertSingleCount;
        for (var b = 0; b < BulkBatches; b++)
        {
            var rawPayloads = new byte[BulkBatchSize][];
            for (var k = 0; k < BulkBatchSize; k++)
            {
                var idx = baseIdx + (b * BulkBatchSize) + k;
                rawPayloads[k] = MakeArticlePayload(idx, authors[idx % authors.Count]);
            }

            var t0 = Stopwatch.GetTimestamp();
            var ops = new List<TransactionOperation>(BulkBatchSize);
            for (var k = 0; k < BulkBatchSize; k++)
            {
                ops.Add(new TransactionOperation(TransactionOpKind.Create, "articles", null, ParseJson(rawPayloads[k])));
            }
            var res = UnwrapTx(await engine.ExecuteTransactionAsync("bench", new TransactionRequest(ops)));
            bytesOut += JsonSerializer.SerializeToUtf8Bytes(res, JsonOptions).Length;
            samples[b] = ElapsedUs(t0);
            for (var k = 0; k < res.Results.Count; k++)
            {
                articleIds.Add(res.Results[k].Id);
            }
        }
        return BuildMetric("bulk_insert_250", BulkBatches * BulkBatchSize, ElapsedMs(tAll), samples, bytesOut);
    }

    private static async Task<BenchMetric> BenchGetByIdAsync(DocumentEngine engine, List<string> articleIds)
    {
        var samples = new double[GetByIdCount];
        var buf = new ArrayBufferWriter<byte>(1024);
        var tAll = Stopwatch.GetTimestamp();
        long bytesOut = 0;
        for (var i = 0; i < GetByIdCount; i++)
        {
            var id = articleIds[i % articleIds.Count];
            var t0 = Stopwatch.GetTimestamp();
            buf.ResetWrittenCount();
            _ = UnwrapDirect(await engine.WriteDocumentJsonAsync("bench", "articles", id, buf));
            bytesOut += buf.WrittenCount;
            samples[i] = ElapsedUs(t0);
        }
        return BuildMetric("get_by_id", GetByIdCount, ElapsedMs(tAll), samples, bytesOut);
    }

    private static async Task<BenchMetric> BenchUpdatePartialAsync(DocumentEngine engine, List<string> articleIds)
    {
        var samples = new double[UpdatePartialCount];
        var buf = new ArrayBufferWriter<byte>(1024);
        var tAll = Stopwatch.GetTimestamp();
        long bytesOut = 0;
        for (var i = 0; i < UpdatePartialCount; i++)
        {
            var id = articleIds[i % articleIds.Count];
            var patch = Encoding.UTF8.GetBytes($"{{\"score\":{((i * 53) + 17) % 1000},\"views\":{100 + i}}}");
            var t0 = Stopwatch.GetTimestamp();
            var doc = UnwrapWrite(await engine.UpdateDocumentAsync("bench", "articles", id, ParseJson(patch), partial: true));
            buf.ResetWrittenCount();
            if (StoredDocumentJsonConverter.TryWriteDirect(buf, doc)) { bytesOut += buf.WrittenCount; }
            else { bytesOut += JsonSerializer.SerializeToUtf8Bytes(doc, JsonOptions).Length; }
            samples[i] = ElapsedUs(t0);
        }
        return BuildMetric("update_partial", UpdatePartialCount, ElapsedMs(tAll), samples, bytesOut);
    }

    private static async Task<BenchMetric> BenchQueryFilteredSortAsync(DocumentEngine engine)
    {
        var samples = new double[QueryCount];
        var buf = new ArrayBufferWriter<byte>(16384);
        var tAll = Stopwatch.GetTimestamp();
        long bytesOut = 0;
        for (var i = 0; i < QueryCount; i++)
        {
            var req = BuildFilteredQuery(i);
            var t0 = Stopwatch.GetTimestamp();
            buf.ResetWrittenCount();
            var written = UnwrapDirect(await engine.WriteQueryJsonAsync("bench", "articles", req, buf));
            bytesOut += buf.WrittenCount;
            samples[i] = ElapsedUs(t0);
            if (written.ItemCount == 0)
            {
                throw new InvalidOperationException("Filtered query returned 0 rows.");
            }
        }
        return BuildMetric("query_filtered_sort", QueryCount, ElapsedMs(tAll), samples, bytesOut);
    }

    private static async Task<BenchMetric> BenchSearchFtsAsync(DocumentEngine engine)
    {
        var samples = new double[SearchCount];
        var buf = new ArrayBufferWriter<byte>(16384);
        var tAll = Stopwatch.GetTimestamp();
        long bytesOut = 0;
        for (var i = 0; i < SearchCount; i++)
        {
            var req = new SearchRequest(SearchTerms[i % SearchTerms.Length], Limit: 20, IncludeTotal: false);
            var t0 = Stopwatch.GetTimestamp();
            buf.ResetWrittenCount();
            var written = UnwrapDirect(await engine.WriteSearchJsonAsync("bench", "articles", req, buf));
            bytesOut += buf.WrittenCount;
            samples[i] = ElapsedUs(t0);
            if (written.ItemCount == 0)
            {
                throw new InvalidOperationException("FTS search returned 0 rows.");
            }
        }
        return BuildMetric("search_fts_bm25", SearchCount, ElapsedMs(tAll), samples, bytesOut);
    }

    private static async Task<BenchMetric> BenchAggregateGroupByAsync(DocumentEngine engine)
    {
        var samples = new double[AggregateCount];
        var tAll = Stopwatch.GetTimestamp();
        long bytesOut = 0;
        var req = BuildAggregateRequest();
        for (var i = 0; i < AggregateCount; i++)
        {
            var t0 = Stopwatch.GetTimestamp();
            var res = UnwrapAggregate(await engine.AggregateAsync("bench", "articles", req));
            bytesOut += JsonSerializer.SerializeToUtf8Bytes(res, JsonOptions).Length;
            samples[i] = ElapsedUs(t0);
            if (res.Rows.Count != Categories)
            {
                throw new InvalidOperationException($"Expected {Categories} aggregate groups, got {res.Rows.Count}.");
            }
        }
        return BuildMetric("aggregate_groupby", AggregateCount, ElapsedMs(tAll), samples, bytesOut);
    }

    private static async Task<BenchMetric> BenchConcurrentRwAsync(DocumentEngine engine, List<string> authors, List<string> articleIds)
    {
        var totalOps = (ConcurrentReaders * ConcurrentReadsPerReader) + ConcurrentWrites;
        var samples = new double[totalOps];
        var readIds = articleIds.ToArray();
        var tAll = Stopwatch.GetTimestamp();
        long bytesOut = 0;

        var tasks = new Task[ConcurrentReaders + 1];
        for (var r = 0; r < ConcurrentReaders; r++)
        {
            var readerIdx = r;
            tasks[r] = Task.Run(async () =>
            {
                var offset = readerIdx * ConcurrentReadsPerReader;
                var buf = new ArrayBufferWriter<byte>(1024);
                long localBytes = 0;
                for (var i = 0; i < ConcurrentReadsPerReader; i++)
                {
                    var id = readIds[(readerIdx * 97 + i) % readIds.Length];
                    var t0 = Stopwatch.GetTimestamp();
                    buf.ResetWrittenCount();
                    _ = UnwrapDirect(await engine.WriteDocumentJsonAsync("bench", "articles", id, buf));
                    localBytes += buf.WrittenCount;
                    samples[offset + i] = ElapsedUs(t0);
                }
                Interlocked.Add(ref bytesOut, localBytes);
            });
        }

        tasks[ConcurrentReaders] = Task.Run(async () =>
        {
            var offset = ConcurrentReaders * ConcurrentReadsPerReader;
            long localBytes = 0;
            var baseIdx = InsertSingleCount + (BulkBatches * BulkBatchSize);
            for (var i = 0; i < ConcurrentWrites; i++)
            {
                var payload = MakeArticlePayload(baseIdx + i, authors[i % authors.Count]);
                var t0 = Stopwatch.GetTimestamp();
                var doc = UnwrapWrite(await engine.InsertDocumentAsync("bench", "articles", ParseJson(payload)));
                localBytes += JsonSerializer.SerializeToUtf8Bytes(doc, JsonOptions).Length;
                samples[offset + i] = ElapsedUs(t0);
            }
            Interlocked.Add(ref bytesOut, localBytes);
        });

        await Task.WhenAll(tasks);
        return BuildMetric("concurrent_rw", totalOps, ElapsedMs(tAll), samples, bytesOut);
    }

    private static QueryRequest BuildFilteredQuery(int i)
    {
        var cat = $"cat-{i % Categories}";
        var filter = new FilterNode(
            FilterOperator.And,
            Children:
            [
                new FilterNode(FilterOperator.Eq, Field: "category", Value: JsonSerializer.SerializeToElement(cat)),
                new FilterNode(FilterOperator.Gte, Field: "score", Value: JsonSerializer.SerializeToElement(250)),
            ]);
        return new QueryRequest(
            Where: filter,
            Sort: [new SortSpec("score", SortDirection.Desc)],
            Limit: 20,
            IncludeTotal: false);
    }

    private static AggregateRequest BuildAggregateRequest() =>
        new(
            GroupBy: ["category"],
            Metrics:
            [
                new AggregateMetric("count", AggregateFunction.Count),
                new AggregateMetric("avg_score", AggregateFunction.Avg, "score"),
                new AggregateMetric("sum_views", AggregateFunction.Sum, "views"),
                new AggregateMetric("max_rating", AggregateFunction.Max, "rating"),
            ]);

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

    private static JsonElement ParseJson(byte[] utf8)
    {
        using var doc = JsonDocument.Parse(utf8);
        return doc.RootElement.Clone();
    }

    private static void EnsureCollection(CreateCollectionOutcome outcome)
    {
        var err = outcome switch
        {
            CollectionDefinition => (string?)null,
            CollectionAlreadyExists => null,
            EngineValidationFailure v => v.Message,
            StorageFailure s => s.Detail,
        };
        if (err is not null)
        {
            throw new InvalidOperationException(err);
        }
    }

    private static StoredDocument UnwrapWrite(WriteDocumentOutcome outcome) => outcome switch
    {
        StoredDocument d => d,
        CollectionNotFound nf => throw new InvalidOperationException($"CollectionNotFound: {nf.Name}"),
        DocumentNotFound dnf => throw new InvalidOperationException($"DocumentNotFound: {dnf.Collection}/{dnf.Id}"),
        EngineValidationFailure v => throw new InvalidOperationException($"Validation: {v.Message}"),
        UniqueConstraintFailure u => throw new InvalidOperationException($"Unique: {u.Detail}"),
        ForeignKeyFailure fk => throw new InvalidOperationException($"FK: {fk.Detail}"),
        StorageFailure s => throw new InvalidOperationException($"Storage: {s.Detail}"),
    };

    private static DirectJsonWritten UnwrapDirect(DirectJsonReadOutcome outcome) => outcome switch
    {
        DirectJsonWritten w => w,
        CollectionNotFound nf => throw new InvalidOperationException($"CollectionNotFound: {nf.Name}"),
        DocumentNotFound dnf => throw new InvalidOperationException($"DocumentNotFound: {dnf.Collection}/{dnf.Id}"),
        EngineValidationFailure v => throw new InvalidOperationException($"Validation: {v.Message}"),
        StorageFailure s => throw new InvalidOperationException($"Storage: {s.Detail}"),
    };

    private static StoredDocument UnwrapGet(GetDocumentOutcome outcome) => outcome switch
    {
        StoredDocument d => d,
        CollectionNotFound nf => throw new InvalidOperationException($"CollectionNotFound: {nf.Name}"),
        DocumentNotFound dnf => throw new InvalidOperationException($"DocumentNotFound: {dnf.Collection}/{dnf.Id}"),
        EngineValidationFailure v => throw new InvalidOperationException($"Validation: {v.Message}"),
        StorageFailure s => throw new InvalidOperationException($"Storage: {s.Detail}"),
    };

    private static QueryResponse UnwrapQuery(QueryDocumentsOutcome outcome) => outcome switch
    {
        QueryResponse r => r,
        CollectionNotFound nf => throw new InvalidOperationException($"CollectionNotFound: {nf.Name}"),
        EngineValidationFailure v => throw new InvalidOperationException($"Validation: {v.Message}"),
        StorageFailure s => throw new InvalidOperationException($"Storage: {s.Detail}"),
    };

    private static AggregateResponse UnwrapAggregate(AggregateDocumentsOutcome outcome) => outcome switch
    {
        AggregateResponse r => r,
        CollectionNotFound nf => throw new InvalidOperationException($"CollectionNotFound: {nf.Name}"),
        EngineValidationFailure v => throw new InvalidOperationException($"Validation: {v.Message}"),
        StorageFailure s => throw new InvalidOperationException($"Storage: {s.Detail}"),
    };

    private static TransactionResponse UnwrapTx(TransactionOutcome outcome) => outcome switch
    {
        TransactionResponse r => r,
        CollectionNotFound nf => throw new InvalidOperationException($"CollectionNotFound: {nf.Name}"),
        DocumentNotFound dnf => throw new InvalidOperationException($"DocumentNotFound: {dnf.Collection}/{dnf.Id}"),
        EngineValidationFailure v => throw new InvalidOperationException($"Validation: {v.Message}"),
        UniqueConstraintFailure u => throw new InvalidOperationException($"Unique: {u.Detail}"),
        ForeignKeyFailure fk => throw new InvalidOperationException($"FK: {fk.Detail}"),
        StorageFailure s => throw new InvalidOperationException($"Storage: {s.Detail}"),
    };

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
