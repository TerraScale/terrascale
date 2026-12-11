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

internal static partial class Program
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

        if (coldMode)
        {
            var coldDir = Path.Combine(dataDir, "cold");
            Directory.CreateDirectory(coldDir);
            await using var coldEngine = new DocumentEngine(coldDir, TimeProvider.System, "bench-node", 16, 8192);
            var authors = await SetupDatabaseAsync(coldEngine, "cold", noOpLog);
            var sample = MakeArticlePayload(0, authors[0]);
            using var parsed = JsonDocument.Parse(sample);
            var doc = UnwrapWrite(await coldEngine.InsertDocumentAsync("cold", "articles", parsed.RootElement));
            var buf = new ArrayBufferWriter<byte>(1024);
            _ = UnwrapDirect(await coldEngine.WriteDocumentJsonAsync("cold", "articles", doc.Id, buf));
            Console.WriteLine(ElapsedMs(tBoot).ToString("F3", CultureInfo.InvariantCulture));
            return 0;
        }

        var warmupDir = Path.Combine(dataDir, "warmup");
        await RunWarmupAsync(warmupDir, noOpLog);

        var benchDir = Path.Combine(dataDir, "bench");
        Directory.CreateDirectory(benchDir);

        var tSetup = Stopwatch.GetTimestamp();
        await using var engine = new DocumentEngine(benchDir, TimeProvider.System, "bench-node", 16, 8192);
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

        var usage = ReadRUsage();
        var peakRssMb = ReadPeakRssMb(usage.MaxRssKb);

        var report = new BenchReport(
            "csharp",
            RuntimeInformation.FrameworkDescription,
            raw.sqlite3_libversion().utf8_to_string(),
            0,
            Math.Round(setupMs, 3),
            Math.Round(usage.TotalCpuMs, 3),
            Math.Round(usage.UserCpuMs, 3),
            Math.Round(usage.SysCpuMs, 3),
            Math.Round(peakRssMb, 2),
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
            using var parsed = JsonDocument.Parse(payload);
            var created = UnwrapWrite(await engine.InsertDocumentAsync(dbKey, "authors", parsed.RootElement));
            ids.Add(created.Id);
        }
        return ids;
    }

    private static async Task RunWarmupAsync(string warmupDir, bool noOpLog = false)
    {
        Directory.CreateDirectory(warmupDir);
        try
        {
            await using var engine = new DocumentEngine(warmupDir, TimeProvider.System, "bench-node", 16, 8192);
            var authors = await SetupDatabaseAsync(engine, "warmup", noOpLog);
            var warmBuf = new ArrayBufferWriter<byte>(16384);
            var ids = new List<string>(120);

            for (var i = 0; i < 60; i++)
            {
                var bytes = MakeArticlePayload(i, authors[i % authors.Count]);
                using var parsed = JsonDocument.Parse(bytes);
                var doc = UnwrapWrite(await engine.InsertDocumentAsync("warmup", "articles", parsed.RootElement));
                warmBuf.ResetWrittenCount();
                if (!StoredDocumentJsonConverter.TryWriteDirect(warmBuf, doc))
                {
                    _ = JsonSerializer.SerializeToUtf8Bytes(doc, JsonOptions);
                }
                ids.Add(doc.Id);
            }

            var bulkDocs = new JsonDocument[60];
            var ops = new List<TransactionOperation>(60);
            try
            {
                for (var i = 0; i < 60; i++)
                {
                    bulkDocs[i] = JsonDocument.Parse(MakeArticlePayload(60 + i, authors[(60 + i) % authors.Count]));
                    ops.Add(new TransactionOperation(TransactionOpKind.Create, "articles", null, bulkDocs[i].RootElement));
                }
                var txRes = UnwrapTx(await engine.ExecuteTransactionAsync("warmup", new TransactionRequest(ops)));
                warmBuf.ResetWrittenCount();
                if (!TransactionResponseJsonConverter.TryWriteDirect(warmBuf, txRes))
                {
                    _ = JsonSerializer.SerializeToUtf8Bytes(txRes, JsonOptions);
                }
                for (var i = 0; i < txRes.Results.Count; i++) { ids.Add(txRes.Results[i].Id); }
            }
            finally
            {
                for (var i = 0; i < bulkDocs.Length; i++) { bulkDocs[i]?.Dispose(); }
            }

            for (var i = 0; i < 1000; i++)
            {
                warmBuf.ResetWrittenCount();
                _ = UnwrapDirect(await engine.WriteDocumentJsonAsync("warmup", "articles", ids[i % ids.Count], warmBuf));
            }

            for (var i = 0; i < 200; i++)
            {
                var patch = Encoding.UTF8.GetBytes($"{{\"score\":{(i * 19) % 1000},\"views\":{i + 10}}}");
                using var parsed = JsonDocument.Parse(patch);
                var doc = UnwrapWrite(await engine.UpdateDocumentAsync("warmup", "articles", ids[i % ids.Count], parsed.RootElement, partial: true));
                warmBuf.ResetWrittenCount();
                if (!StoredDocumentJsonConverter.TryWriteDirect(warmBuf, doc))
                {
                    _ = JsonSerializer.SerializeToUtf8Bytes(doc, JsonOptions);
                }
            }

            var warmQueries = BuildAllFilteredQueries();
            for (var i = 0; i < 400; i++)
            {
                warmBuf.ResetWrittenCount();
                _ = UnwrapDirect(await engine.WriteQueryJsonAsync("warmup", "articles", warmQueries[i % Categories], warmBuf));
            }

            var warmSearches = BuildAllSearchRequests();
            for (var i = 0; i < 200; i++)
            {
                warmBuf.ResetWrittenCount();
                _ = UnwrapDirect(await engine.WriteSearchJsonAsync("warmup", "articles", warmSearches[i % warmSearches.Length], warmBuf));
            }

            var warmAgg = BuildAggregateRequest();
            for (var i = 0; i < 100; i++)
            {
                warmBuf.ResetWrittenCount();
                _ = UnwrapDirect(await engine.WriteAggregateJsonAsync("warmup", "articles", warmAgg, warmBuf));
            }

            await Task.Delay(100);
        }
        finally
        {
            if (Directory.Exists(warmupDir))
            {
                Directory.Delete(warmupDir, recursive: true);
            }
        }
    }

    private static async Task<BenchMetric> BenchInsertSingleAsync(DocumentEngine engine, List<string> authors, List<string> articleIds)
    {
        var payloads = new byte[InsertSingleCount][];
        for (var i = 0; i < InsertSingleCount; i++)
        {
            payloads[i] = MakeArticlePayload(i, authors[i % authors.Count]);
        }

        var samples = new double[InsertSingleCount];
        var buf = new ArrayBufferWriter<byte>(1024);
        long bytesOut = 0;

        var cpu0 = ReadRUsage();
        var tAll = Stopwatch.GetTimestamp();
        for (var i = 0; i < InsertSingleCount; i++)
        {
            var t0 = Stopwatch.GetTimestamp();
            using var parsed = JsonDocument.Parse(payloads[i]);
            var doc = UnwrapWrite(await engine.InsertDocumentAsync("bench", "articles", parsed.RootElement));
            buf.ResetWrittenCount();
            if (StoredDocumentJsonConverter.TryWriteDirect(buf, doc))
            {
                bytesOut += buf.WrittenCount;
            }
            else
            {
                bytesOut += JsonSerializer.SerializeToUtf8Bytes(doc, JsonOptions).Length;
            }
            samples[i] = ElapsedUs(t0);
            articleIds.Add(doc.Id);
        }
        var totalMs = ElapsedMs(tAll);
        var cpuMs = ReadRUsage().TotalCpuMs - cpu0.TotalCpuMs;
        return BuildMetric("insert_single", InsertSingleCount, totalMs, samples, cpuMs, bytesOut);
    }

    private static async Task<BenchMetric> BenchBulkInsertAsync(DocumentEngine engine, List<string> authors, List<string> articleIds)
    {
        var baseIdx = InsertSingleCount;
        var batches = new byte[BulkBatches][][];
        for (var b = 0; b < BulkBatches; b++)
        {
            batches[b] = new byte[BulkBatchSize][];
            for (var k = 0; k < BulkBatchSize; k++)
            {
                var idx = baseIdx + (b * BulkBatchSize) + k;
                batches[b][k] = MakeArticlePayload(idx, authors[idx % authors.Count]);
            }
        }

        var samples = new double[BulkBatches];
        var buf = new ArrayBufferWriter<byte>(16384);
        long bytesOut = 0;

        var cpu0 = ReadRUsage();
        var tAll = Stopwatch.GetTimestamp();
        for (var b = 0; b < BulkBatches; b++)
        {
            var rawPayloads = batches[b];
            var docs = new JsonDocument[BulkBatchSize];
            var ops = new List<TransactionOperation>(BulkBatchSize);
            var t0 = Stopwatch.GetTimestamp();
            try
            {
                for (var k = 0; k < BulkBatchSize; k++)
                {
                    docs[k] = JsonDocument.Parse(rawPayloads[k]);
                    ops.Add(new TransactionOperation(TransactionOpKind.Create, "articles", null, docs[k].RootElement));
                }
                var res = UnwrapTx(await engine.ExecuteTransactionAsync("bench", new TransactionRequest(ops)));
                buf.ResetWrittenCount();
                if (TransactionResponseJsonConverter.TryWriteDirect(buf, res)) { bytesOut += buf.WrittenCount; }
                else { bytesOut += JsonSerializer.SerializeToUtf8Bytes(res, JsonOptions).Length; }
                samples[b] = ElapsedUs(t0);
                for (var k = 0; k < res.Results.Count; k++) { articleIds.Add(res.Results[k].Id); }
            }
            finally
            {
                for (var k = 0; k < docs.Length; k++) { docs[k]?.Dispose(); }
            }
        }
        var totalMs = ElapsedMs(tAll);
        var cpuMs = ReadRUsage().TotalCpuMs - cpu0.TotalCpuMs;
        return BuildMetric("bulk_insert_250", BulkBatches * BulkBatchSize, totalMs, samples, cpuMs, bytesOut);
    }

    private static async Task<BenchMetric> BenchGetByIdAsync(DocumentEngine engine, List<string> articleIds)
    {
        var ids = articleIds.ToArray();
        var samples = new double[GetByIdCount];
        var buf = new ArrayBufferWriter<byte>(1024);
        long bytesOut = 0;

        var cpu0 = ReadRUsage();
        var tAll = Stopwatch.GetTimestamp();
        for (var i = 0; i < GetByIdCount; i++)
        {
            var id = ids[i % ids.Length];
            var t0 = Stopwatch.GetTimestamp();
            buf.ResetWrittenCount();
            _ = UnwrapDirect(await engine.WriteDocumentJsonAsync("bench", "articles", id, buf));
            bytesOut += buf.WrittenCount;
            samples[i] = ElapsedUs(t0);
        }
        var totalMs = ElapsedMs(tAll);
        var cpuMs = ReadRUsage().TotalCpuMs - cpu0.TotalCpuMs;
        return BuildMetric("get_by_id", GetByIdCount, totalMs, samples, cpuMs, bytesOut);
    }

    private static async Task<BenchMetric> BenchUpdatePartialAsync(DocumentEngine engine, List<string> articleIds)
    {
        var ids = articleIds.ToArray();
        var patches = new byte[UpdatePartialCount][];
        for (var i = 0; i < UpdatePartialCount; i++)
        {
            patches[i] = Encoding.UTF8.GetBytes($"{{\"score\":{((i * 53) + 17) % 1000},\"views\":{100 + i}}}");
        }

        var samples = new double[UpdatePartialCount];
        var buf = new ArrayBufferWriter<byte>(1024);
        long bytesOut = 0;

        var cpu0 = ReadRUsage();
        var tAll = Stopwatch.GetTimestamp();
        for (var i = 0; i < UpdatePartialCount; i++)
        {
            var id = ids[i % ids.Length];
            var t0 = Stopwatch.GetTimestamp();
            using var parsed = JsonDocument.Parse(patches[i]);
            var doc = UnwrapWrite(await engine.UpdateDocumentAsync("bench", "articles", id, parsed.RootElement, partial: true));
            buf.ResetWrittenCount();
            if (StoredDocumentJsonConverter.TryWriteDirect(buf, doc))
            {
                bytesOut += buf.WrittenCount;
            }
            else
            {
                bytesOut += JsonSerializer.SerializeToUtf8Bytes(doc, JsonOptions).Length;
            }
            samples[i] = ElapsedUs(t0);
        }
        var totalMs = ElapsedMs(tAll);
        var cpuMs = ReadRUsage().TotalCpuMs - cpu0.TotalCpuMs;
        return BuildMetric("update_partial", UpdatePartialCount, totalMs, samples, cpuMs, bytesOut);
    }

    private static async Task<BenchMetric> BenchQueryFilteredSortAsync(DocumentEngine engine)
    {
        var requests = BuildAllFilteredQueries();
        var samples = new double[QueryCount];
        var buf = new ArrayBufferWriter<byte>(16384);
        long bytesOut = 0;

        var cpu0 = ReadRUsage();
        var tAll = Stopwatch.GetTimestamp();
        for (var i = 0; i < QueryCount; i++)
        {
            var req = requests[i % Categories];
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
        var totalMs = ElapsedMs(tAll);
        var cpuMs = ReadRUsage().TotalCpuMs - cpu0.TotalCpuMs;
        return BuildMetric("query_filtered_sort", QueryCount, totalMs, samples, cpuMs, bytesOut);
    }

    private static async Task<BenchMetric> BenchSearchFtsAsync(DocumentEngine engine)
    {
        var requests = BuildAllSearchRequests();
        var samples = new double[SearchCount];
        var buf = new ArrayBufferWriter<byte>(16384);
        long bytesOut = 0;

        var cpu0 = ReadRUsage();
        var tAll = Stopwatch.GetTimestamp();
        for (var i = 0; i < SearchCount; i++)
        {
            var req = requests[i % requests.Length];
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
        var totalMs = ElapsedMs(tAll);
        var cpuMs = ReadRUsage().TotalCpuMs - cpu0.TotalCpuMs;
        return BuildMetric("search_fts_bm25", SearchCount, totalMs, samples, cpuMs, bytesOut);
    }

    private static async Task<BenchMetric> BenchAggregateGroupByAsync(DocumentEngine engine)
    {
        var req = BuildAggregateRequest();
        var samples = new double[AggregateCount];
        var buf = new ArrayBufferWriter<byte>(2048);
        long bytesOut = 0;

        var cpu0 = ReadRUsage();
        var tAll = Stopwatch.GetTimestamp();
        for (var i = 0; i < AggregateCount; i++)
        {
            var t0 = Stopwatch.GetTimestamp();
            buf.ResetWrittenCount();
            var written = UnwrapDirect(await engine.WriteAggregateJsonAsync("bench", "articles", req, buf));
            bytesOut += buf.WrittenCount;
            samples[i] = ElapsedUs(t0);
            if (written.ItemCount != Categories)
            {
                throw new InvalidOperationException($"Expected {Categories} aggregate groups, got {written.ItemCount}.");
            }
        }
        var totalMs = ElapsedMs(tAll);
        var cpuMs = ReadRUsage().TotalCpuMs - cpu0.TotalCpuMs;
        return BuildMetric("aggregate_groupby", AggregateCount, totalMs, samples, cpuMs, bytesOut);
    }

    private static async Task<BenchMetric> BenchConcurrentRwAsync(DocumentEngine engine, List<string> authors, List<string> articleIds)
    {
        var totalOps = (ConcurrentReaders * ConcurrentReadsPerReader) + ConcurrentWrites;
        var samples = new double[totalOps];
        var readIds = articleIds.ToArray();
        var baseIdx = InsertSingleCount + (BulkBatches * BulkBatchSize);
        var writePayloads = new byte[ConcurrentWrites][];
        for (var i = 0; i < ConcurrentWrites; i++)
        {
            writePayloads[i] = MakeArticlePayload(baseIdx + i, authors[i % authors.Count]);
        }

        ThreadPool.GetMinThreads(out var minWorker, out var minIo);
        if (minWorker < ConcurrentReaders + 4)
        {
            ThreadPool.SetMinThreads(ConcurrentReaders + 4, minIo);
        }

        long bytesOut = 0;
        using var ready = new CountdownEvent(ConcurrentReaders + 1);
        using var go = new ManualResetEventSlim(false);
        var tasks = new Task[ConcurrentReaders + 1];

        for (var r = 0; r < ConcurrentReaders; r++)
        {
            var readerIdx = r;
            tasks[r] = Task.Run(async () =>
            {
                var offset = readerIdx * ConcurrentReadsPerReader;
                var buf = new ArrayBufferWriter<byte>(1024);
                long localBytes = 0;
                ready.Signal();
                go.Wait();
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
            var buf = new ArrayBufferWriter<byte>(1024);
            long localBytes = 0;
            ready.Signal();
            go.Wait();
            for (var i = 0; i < ConcurrentWrites; i++)
            {
                var t0 = Stopwatch.GetTimestamp();
                using var parsed = JsonDocument.Parse(writePayloads[i]);
                var doc = UnwrapWrite(await engine.InsertDocumentAsync("bench", "articles", parsed.RootElement));
                buf.ResetWrittenCount();
                if (StoredDocumentJsonConverter.TryWriteDirect(buf, doc))
                {
                    localBytes += buf.WrittenCount;
                }
                else
                {
                    localBytes += JsonSerializer.SerializeToUtf8Bytes(doc, JsonOptions).Length;
                }
                samples[offset + i] = ElapsedUs(t0);
            }
            Interlocked.Add(ref bytesOut, localBytes);
        });

        ready.Wait();
        var cpu0 = ReadRUsage();
        var tAll = Stopwatch.GetTimestamp();
        go.Set();
        await Task.WhenAll(tasks);
        var totalMs = ElapsedMs(tAll);
        var cpuMs = ReadRUsage().TotalCpuMs - cpu0.TotalCpuMs;
        return BuildMetric("concurrent_rw", totalOps, totalMs, samples, cpuMs, bytesOut);
    }

    private static QueryRequest[] BuildAllFilteredQueries()
    {
        var requests = new QueryRequest[Categories];
        for (var i = 0; i < Categories; i++)
        {
            requests[i] = BuildFilteredQuery(i);
        }
        return requests;
    }

    private static SearchRequest[] BuildAllSearchRequests()
    {
        var requests = new SearchRequest[SearchTerms.Length];
        for (var i = 0; i < SearchTerms.Length; i++)
        {
            requests[i] = new SearchRequest(SearchTerms[i], Limit: 20, IncludeTotal: false);
        }
        return requests;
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

    private static BenchMetric BuildMetric(string name, int ops, double totalMs, double[] samples, double cpuMs, long bytesOut)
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
            Math.Round(Math.Max(0, cpuMs), 3),
            bytesOut);
    }

    private static double Percentile(double[] sorted, double p)
    {
        if (sorted.Length == 0) { return 0; }
        var idx = (int)Math.Ceiling(p * sorted.Length) - 1;
        if (idx < 0) { idx = 0; }
        if (idx >= sorted.Length) { idx = sorted.Length - 1; }
        return sorted[idx];
    }

    private static double ElapsedMs(long start) => (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
    private static double ElapsedUs(long start) => (Stopwatch.GetTimestamp() - start) * 1_000_000.0 / Stopwatch.Frequency;

    private static CpuUsage ReadRUsage()
    {
        if (GetRUsage(0, out var ru) != 0) { return default; }
        var userMs = (ru.RuUtime.TvSec * 1000.0) + (ru.RuUtime.TvUsec / 1000.0);
        var sysMs = (ru.RuStime.TvSec * 1000.0) + (ru.RuStime.TvUsec / 1000.0);
        return new CpuUsage(userMs, sysMs, ru.RuMaxrss);
    }

    private static double ReadPeakRssMb(long fallbackMaxRssKb)
    {
        if (File.Exists("/proc/self/status"))
        {
            foreach (var line in File.ReadLines("/proc/self/status"))
            {
                if (line.StartsWith("VmHWM:", StringComparison.Ordinal))
                {
                    var parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 2 && long.TryParse(parts[1], CultureInfo.InvariantCulture, out var kb)) { return kb / 1024.0; }
                }
            }
        }
        return fallbackMaxRssKb / 1024.0;
    }

    [LibraryImport("libc", EntryPoint = "getrusage")]
    private static partial int GetRUsage(int who, out RUsage usage);

    private readonly record struct CpuUsage(double UserCpuMs, double SysCpuMs, long MaxRssKb) { public double TotalCpuMs => UserCpuMs + SysCpuMs; }

    [StructLayout(LayoutKind.Sequential)]
    private struct TimeVal { public long TvSec; public long TvUsec; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RUsage
    {
        public TimeVal RuUtime; public TimeVal RuStime; public long RuMaxrss; public long RuIxrss;
        public long RuIdrss; public long RuIsrss; public long RuMinflt; public long RuMajflt;
        public long RuNswap; public long RuInblock; public long RuOublock; public long RuMsgsnd;
        public long RuMsgrcv; public long RuNsignals; public long RuNvcsw; public long RuNivcsw;
    }
}

internal sealed record BenchMetric(string Name, int Ops, double TotalMs, double OpsPerSec, double P50Us, double P95Us, double P99Us, double CpuMs, long BytesOut);

internal sealed record BenchReport(string Engine, string Runtime, string SqliteVersion, double ColdStartMs, double SetupMs, double TotalCpuMs, double UserCpuMs, double SysCpuMs, double PeakRssMb, IReadOnlyList<BenchMetric> Benchmarks);
