using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using TerraScale;

namespace TerraScaleBench;

[TerraScaleDocument]
public sealed record QueueBenchPayload(string Tag, string Id, string Pad);

internal sealed record QbSendWire(QueueBenchPayload Body);

internal sealed record QbBatchWire(QueueBenchPayloadEnvelope[] Messages);

internal sealed record QueueBenchPayloadEnvelope(QueueBenchPayload Body);

internal sealed record QbReceiveWire(int Limit, int WaitMs);

internal sealed record QbAckWire(string Id, string Lease);

internal sealed record QbAckBatchWire(IReadOnlyList<QbAckWire> Messages);

internal sealed record QbDeliveryWire(string Id, string Lease, QueueBenchPayload Body, int Attempt, DateTimeOffset EnqueuedAt, DateTimeOffset ExpiresAt);

internal sealed record QbReceiveResp(IReadOnlyList<QbDeliveryWire> Messages);

internal sealed record QbAckBatchResp(int Acknowledged, IReadOnlyList<string> Lost);

internal sealed record QbStatsWire(string Name, long Ready, long Delayed, long InFlight, long Dead, long Enqueued, long Acknowledged);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(QbSendWire))]
[JsonSerializable(typeof(QbBatchWire))]
[JsonSerializable(typeof(QbReceiveWire))]
[JsonSerializable(typeof(QbAckWire))]
[JsonSerializable(typeof(QbAckBatchWire))]
[JsonSerializable(typeof(QbReceiveResp))]
[JsonSerializable(typeof(QbAckBatchResp))]
[JsonSerializable(typeof(QbStatsWire))]
internal sealed partial class QueueBenchJsonContext : JsonSerializerContext;

internal sealed class QueueBench(
    string baseUrl,
    string apiKey,
    string projectId,
    string database,
    JsonObject workload,
    string sdkLabel)
{
    private const int MaxSamples = 10_000;
    private const int MaxPrefill = 80_000;

    private sealed record ScenarioDef(string Name, string Op, int Concurrency, int BatchSize, int WaitMs);

    private sealed record RunMetrics(long Ops, double TotalMs, double OpsPerSec, double CpuMs, long AllocBytes, double[] Samples, long Acked, long Verified);

    private sealed class SampleCap
    {
        private readonly double[] _values = new double[MaxSamples];
        private int _count;

        public void Add(double ms)
        {
            var idx = Interlocked.Increment(ref _count) - 1;
            _values[idx % MaxSamples] = ms;
        }

        public double[] Snapshot()
        {
            var len = Math.Min(Volatile.Read(ref _count), MaxSamples);
            var copy = new double[len];
            Array.Copy(_values, copy, len);
            return copy;
        }
    }

    private sealed class PlainQueueHttp(HttpClient client, string baseUrl, string apiKey, string projectId, string database, string queue)
    {
        private readonly string _base = $"{baseUrl}/projects/{Uri.EscapeDataString(projectId)}/databases/{Uri.EscapeDataString(database)}/queues/{Uri.EscapeDataString(queue)}";
        private readonly AuthenticationHeaderValue _auth = new("Bearer", apiKey);
        private readonly MediaTypeHeaderValue _jsonType = new("application/json");
        private readonly MediaTypeWithQualityHeaderValue _jsonAccept = new("application/json");

        public async Task SendAsync(QueueBenchPayload payload)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new QbSendWire(payload), QueueBenchJsonContext.Default.QbSendWire);
            using var req = Request(HttpMethod.Post, $"{_base}/send", bytes);
            using var res = await client.SendAsync(req).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                throw new InvalidOperationException($"http send {(int)res.StatusCode}: {await res.Content.ReadAsStringAsync().ConfigureAwait(false)}");
            }
            _ = await res.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
        }

        public async Task SendBatchAsync(QueueBenchPayload[] payloads)
        {
            var envelopes = new QueueBenchPayloadEnvelope[payloads.Length];
            for (var i = 0; i < payloads.Length; i++)
            {
                envelopes[i] = new QueueBenchPayloadEnvelope(payloads[i]);
            }
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new QbBatchWire(envelopes), QueueBenchJsonContext.Default.QbBatchWire);
            using var req = Request(HttpMethod.Post, $"{_base}/batch", bytes);
            using var res = await client.SendAsync(req).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                throw new InvalidOperationException($"http batch {(int)res.StatusCode}: {await res.Content.ReadAsStringAsync().ConfigureAwait(false)}");
            }
            _ = await res.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
        }

        public async Task<IReadOnlyList<QbDeliveryWire>> ReceiveAsync(int limit = 1, int waitMs = 0)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new QbReceiveWire(limit, waitMs), QueueBenchJsonContext.Default.QbReceiveWire);
            using var req = Request(HttpMethod.Post, $"{_base}/receive", bytes);
            using var res = await client.SendAsync(req).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                throw new InvalidOperationException($"http receive {(int)res.StatusCode}: {await res.Content.ReadAsStringAsync().ConfigureAwait(false)}");
            }
            var data = await res.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            var parsed = JsonSerializer.Deserialize(data, QueueBenchJsonContext.Default.QbReceiveResp)
                ?? throw new InvalidOperationException("empty receive response");
            return parsed.Messages;
        }

        public async Task AckAsync(string id, string lease)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new QbAckWire(id, lease), QueueBenchJsonContext.Default.QbAckWire);
            using var req = Request(HttpMethod.Post, $"{_base}/ack", bytes);
            using var res = await client.SendAsync(req).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                throw new InvalidOperationException($"http ack {(int)res.StatusCode}: {await res.Content.ReadAsStringAsync().ConfigureAwait(false)}");
            }
            _ = await res.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
        }

        public async Task<QbAckBatchResp> AckBatchAsync(IReadOnlyList<QbAckWire> messages)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(new QbAckBatchWire(messages), QueueBenchJsonContext.Default.QbAckBatchWire);
            using var req = Request(HttpMethod.Post, $"{_base}/ack/batch", bytes);
            using var res = await client.SendAsync(req).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                throw new InvalidOperationException($"http ack/batch {(int)res.StatusCode}: {await res.Content.ReadAsStringAsync().ConfigureAwait(false)}");
            }
            var data = await res.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            return JsonSerializer.Deserialize(data, QueueBenchJsonContext.Default.QbAckBatchResp)
                ?? throw new InvalidOperationException("empty ack/batch response");
        }

        public async Task<QbStatsWire> StatsAsync()
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, _base);
            req.Headers.Authorization = _auth;
            req.Headers.Accept.Add(_jsonAccept);
            using var res = await client.SendAsync(req).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode)
            {
                throw new InvalidOperationException($"http stats {(int)res.StatusCode}: {await res.Content.ReadAsStringAsync().ConfigureAwait(false)}");
            }
            var data = await res.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            return JsonSerializer.Deserialize(data, QueueBenchJsonContext.Default.QbStatsWire)
                ?? throw new InvalidOperationException("empty stats response");
        }

        public async Task DeleteForceAsync()
        {
            using var req = new HttpRequestMessage(HttpMethod.Delete, $"{_base}?force=true");
            req.Headers.Authorization = _auth;
            req.Headers.Accept.Add(_jsonAccept);
            using var res = await client.SendAsync(req).ConfigureAwait(false);
            if (!res.IsSuccessStatusCode && res.StatusCode != HttpStatusCode.NotFound)
            {
                throw new InvalidOperationException($"http delete {(int)res.StatusCode}: {await res.Content.ReadAsStringAsync().ConfigureAwait(false)}");
            }
        }

        private HttpRequestMessage Request(HttpMethod method, string url, byte[] body)
        {
            var req = new HttpRequestMessage(method, url)
            {
                Content = new ByteArrayContent(body),
            };
            req.Content.Headers.ContentType = _jsonType;
            req.Headers.Authorization = _auth;
            req.Headers.Accept.Add(_jsonAccept);
            return req;
        }
    }

    public async Task<List<BenchResult>> RunAsync()
    {
        var qc = workload["queues"]!.AsObject();
        var runs = EnvInt("TS_QUEUE_RUNS", qc["runs"]!.GetValue<int>());
        var warmupSeconds = EnvInt("TS_QUEUE_WARMUP_SECONDS", qc["warmupSeconds"]!.GetValue<int>());
        var measureSeconds = EnvInt("TS_QUEUE_MEASURE_SECONDS", qc["measureSeconds"]!.GetValue<int>());
        var payloads = EnvList("TS_QUEUE_PAYLOADS", qc["payloadBytes"]!.AsArray().Select(n => n!.GetValue<int>().ToString()).ToArray())
            .Select(int.Parse).ToArray();
        var variants = EnvList("TS_QUEUE_VARIANTS", qc["variants"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray());
        var onlyRaw = Environment.GetEnvironmentVariable("TS_QUEUE_ONLY") ?? Environment.GetEnvironmentVariable("TS_BENCH_ONLY");
        var only = string.IsNullOrWhiteSpace(onlyRaw)
            ? null
            : onlyRaw.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);

        var scenarios = new List<ScenarioDef>();
        foreach (var (name, node) in qc["scenarios"]!.AsObject())
        {
            if (only is not null && !only.Contains(name))
            {
                continue;
            }
            var obj = node!.AsObject();
            scenarios.Add(new ScenarioDef(
                name,
                obj["op"]!.GetValue<string>(),
                obj["concurrency"]!.GetValue<int>(),
                obj["batchSize"]!.GetValue<int>(),
                obj["waitMs"]?.GetValue<int>() ?? 20_000));
        }

        using var httpHandler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            UseCookies = false,
            EnableMultipleHttp2Connections = true,
        };
        using var plainClient = new HttpClient(httpHandler) { Timeout = TimeSpan.FromSeconds(60) };
        using var sdkClient = new TerraScaleClient(new Uri(baseUrl), apiKey);
        var db = sdkClient.Database(projectId, database);

        Emitter.Log($"[{sdkLabel}] queue bench .NET {Environment.Version} -> {baseUrl} (runs={runs}, measure={measureSeconds}s, warmup={warmupSeconds}s)");
        var results = new List<BenchResult>();

        foreach (var def in scenarios)
        {
            foreach (var payloadBytes in payloads)
            {
                var pad = PadForBytes(payloadBytes);
                var buckets = new Dictionary<string, List<RunMetrics>> { ["http"] = [], ["sdk"] = [] };
                for (var r = 0; r < runs; r++)
                {
                    var order = r % 2 == 0 ? variants : variants.Reverse().ToArray();
                    foreach (var variant in order)
                    {
                        var queueName = $"q_{def.Name}_{payloadBytes}_{variant}_{r}";
                        var m = await RunSingleAsync(plainClient, db, queueName, variant, def, pad, measureSeconds * 1000.0, warmupSeconds * 1000.0).ConfigureAwait(false);
                        buckets[variant].Add(m);
                        Emitter.Log($"  run {r + 1}/{runs} {def.Name}_{payloadBytes}b_{variant}: {m.OpsPerSec:F1} msg/s  cpu={m.CpuMs / Math.Max(1, m.Ops):F4}ms/msg  alloc={m.AllocBytes / Math.Max(1, m.Ops)}B/msg  msgs={m.Ops}");
                    }
                }
                foreach (var variant in variants)
                {
                    var row = Summarize(def, payloadBytes, variant, buckets[variant]);
                    Emitter.Log($"=> {row.Name,-34} med {row.OpsPerSec,9:F1} msg/s  p50 {row.P50Ms}ms  p95 {row.P95Ms}ms  p99 {row.P99Ms}ms  cpu {row.Extra["cpuMsPerMsg"]}ms/msg  alloc {row.Extra["allocBytesPerMsg"]}B/msg");
                    results.Add(row);
                }
            }
        }
        return results;
    }

    private async Task<RunMetrics> RunSingleAsync(
        HttpClient plainClient,
        DatabaseClient db,
        string queueName,
        string variant,
        ScenarioDef def,
        string pad,
        double measureMs,
        double warmupMs)
    {
        var http = new PlainQueueHttp(plainClient, baseUrl, apiKey, projectId, database, queueName);
        var sdk = db.Queue(queueName);
        var warmHttp = new PlainQueueHttp(plainClient, baseUrl, apiKey, projectId, database, $"{queueName}_w");
        var warmSdk = db.Queue($"{queueName}_w");
        await http.DeleteForceAsync().ConfigureAwait(false);
        await warmHttp.DeleteForceAsync().ConfigureAwait(false);

        var proc = Process.GetCurrentProcess();
        var payloadType = SdkJson.TypeInfo<QueueBenchPayload>();

        if (def.Op == "send_single")
        {
            var warmEnd = Stopwatch.GetTimestamp() + (long)(warmupMs * Stopwatch.Frequency / 1000.0);
            var wseq = 0;
            await Task.WhenAll(Enumerable.Range(0, def.Concurrency).Select(async _ =>
            {
                while (Stopwatch.GetTimestamp() < warmEnd)
                {
                    var body = new QueueBenchPayload("qbench", FormatSeq(Interlocked.Increment(ref wseq) - 1), pad);
                    if (variant == "http") { await warmHttp.SendAsync(body).ConfigureAwait(false); }
                    else { MustSend(await warmSdk.SendAsync(body, payloadType).ConfigureAwait(false)); }
                }
            })).ConfigureAwait(false);
            await warmHttp.DeleteForceAsync().ConfigureAwait(false);

            var nextSeq = 0;
            var deadline = Stopwatch.GetTimestamp() + (long)(measureMs * Stopwatch.Frequency / 1000.0);
            var samples = new SampleCap();
            var cpu0 = proc.TotalProcessorTime;
            var alloc0 = GC.GetTotalAllocatedBytes(precise: true);
            var t0 = Stopwatch.GetTimestamp();
            await Task.WhenAll(Enumerable.Range(0, def.Concurrency).Select(async _ =>
            {
                while (Stopwatch.GetTimestamp() < deadline)
                {
                    var seq = Interlocked.Increment(ref nextSeq) - 1;
                    var body = new QueueBenchPayload("qbench", FormatSeq(seq), pad);
                    var s0 = Stopwatch.GetTimestamp();
                    if (variant == "http") { await http.SendAsync(body).ConfigureAwait(false); }
                    else { MustSend(await sdk.SendAsync(body, payloadType).ConfigureAwait(false)); }
                    samples.Add(Stats.Ms(s0));
                }
            })).ConfigureAwait(false);
            var totalMs = Stats.Ms(t0);
            var alloc = GC.GetTotalAllocatedBytes(precise: true) - alloc0;
            var cpuMs = (proc.TotalProcessorTime - cpu0).TotalMilliseconds;
            var sent = nextSeq;
            var acked = await DrainAndVerifyAsync(http, sent, pad).ConfigureAwait(false);
            await AssertEmptyStatsAsync(http, sent, queueName).ConfigureAwait(false);
            await http.DeleteForceAsync().ConfigureAwait(false);
            return new RunMetrics(sent, totalMs, sent / (totalMs / 1000.0), cpuMs, alloc, samples.Snapshot(), acked, sent);
        }

        if (def.Op == "send_batch")
        {
            var warmEnd = Stopwatch.GetTimestamp() + (long)(warmupMs * Stopwatch.Frequency / 1000.0);
            var wseq = 0;
            while (Stopwatch.GetTimestamp() < warmEnd)
            {
                var batch = BuildBatch(ref wseq, def.BatchSize, pad);
                if (variant == "http") { await warmHttp.SendBatchAsync(batch).ConfigureAwait(false); }
                else { MustBatch(await warmSdk.SendBatchAsync(batch).ConfigureAwait(false)); }
            }
            await warmHttp.DeleteForceAsync().ConfigureAwait(false);

            var sent = 0;
            var deadline = Stopwatch.GetTimestamp() + (long)(measureMs * Stopwatch.Frequency / 1000.0);
            var samples = new SampleCap();
            var cpu0 = proc.TotalProcessorTime;
            var alloc0 = GC.GetTotalAllocatedBytes(precise: true);
            var t0 = Stopwatch.GetTimestamp();
            while (Stopwatch.GetTimestamp() < deadline)
            {
                var batch = BuildBatch(ref sent, def.BatchSize, pad);
                var s0 = Stopwatch.GetTimestamp();
                if (variant == "http") { await http.SendBatchAsync(batch).ConfigureAwait(false); }
                else { MustBatch(await sdk.SendBatchAsync(batch).ConfigureAwait(false)); }
                samples.Add(Stats.Ms(s0));
            }
            var totalMs = Stats.Ms(t0);
            var alloc = GC.GetTotalAllocatedBytes(precise: true) - alloc0;
            var cpuMs = (proc.TotalProcessorTime - cpu0).TotalMilliseconds;
            var acked = await DrainAndVerifyAsync(http, sent, pad).ConfigureAwait(false);
            await AssertEmptyStatsAsync(http, sent, queueName).ConfigureAwait(false);
            await http.DeleteForceAsync().ConfigureAwait(false);
            return new RunMetrics(sent, totalMs, sent / (totalMs / 1000.0), cpuMs, alloc, samples.Snapshot(), acked, sent);
        }

        if (def.Op == "receive_ack")
        {
            var warmCount = Math.Min(2000, Math.Max(200, def.Concurrency * 20));
            await PrefillAsync(warmHttp, warmCount, pad).ConfigureAwait(false);
            var w0 = Stopwatch.GetTimestamp();
            var wDone = 0;
            await Task.WhenAll(Enumerable.Range(0, def.Concurrency).Select(async _ =>
            {
                while (true)
                {
                    if (variant == "http")
                    {
                        var msgs = await warmHttp.ReceiveAsync(1, 0).ConfigureAwait(false);
                        if (msgs.Count == 0) { break; }
                        await warmHttp.AckAsync(msgs[0].Id, msgs[0].Lease).ConfigureAwait(false);
                    }
                    else
                    {
                        var msgs = MustReceive(await warmSdk.ReceiveAsync(new QueueReceiveOptions(1, TimeSpan.Zero)).ConfigureAwait(false));
                        if (msgs.Count == 0) { break; }
                        MustMutate(await warmSdk.AckAsync(msgs[0]).ConfigureAwait(false));
                    }
                    Interlocked.Increment(ref wDone);
                }
            })).ConfigureAwait(false);
            var wRate = Math.Max(50, wDone / Math.Max(0.05, Stats.Ms(w0) / 1000.0));
            await warmHttp.DeleteForceAsync().ConfigureAwait(false);

            var total = Math.Max(def.Concurrency * 10, Math.Min(MaxPrefill, (int)Math.Ceiling(wRate * (measureMs / 1000.0) * 1.1)));
            await PrefillAsync(http, total, pad).ConfigureAwait(false);
            var seen = new int[total];
            var verified = 0;
            var acked = 0;
            var samples = new SampleCap();
            var cpu0 = proc.TotalProcessorTime;
            var alloc0 = GC.GetTotalAllocatedBytes(precise: true);
            var t0 = Stopwatch.GetTimestamp();
            await Task.WhenAll(Enumerable.Range(0, def.Concurrency).Select(async _ =>
            {
                while (true)
                {
                    var s0 = Stopwatch.GetTimestamp();
                    if (variant == "http")
                    {
                        var msgs = await http.ReceiveAsync(1, 0).ConfigureAwait(false);
                        if (msgs.Count == 0) { break; }
                        Verify(msgs[0].Body, pad, seen, total);
                        await http.AckAsync(msgs[0].Id, msgs[0].Lease).ConfigureAwait(false);
                    }
                    else
                    {
                        var msgs = MustReceive(await sdk.ReceiveAsync(new QueueReceiveOptions(1, TimeSpan.Zero)).ConfigureAwait(false));
                        if (msgs.Count == 0) { break; }
                        Verify(msgs[0].BodyAs(payloadType)!, pad, seen, total);
                        MustMutate(await sdk.AckAsync(msgs[0]).ConfigureAwait(false));
                    }
                    samples.Add(Stats.Ms(s0));
                    Interlocked.Increment(ref verified);
                    Interlocked.Increment(ref acked);
                }
            })).ConfigureAwait(false);
            var totalMs = Stats.Ms(t0);
            var alloc = GC.GetTotalAllocatedBytes(precise: true) - alloc0;
            var cpuMs = (proc.TotalProcessorTime - cpu0).TotalMilliseconds;
            Ok.Check(verified == total && acked == total, $"{queueName}: got {verified}/{total}");
            await AssertEmptyStatsAsync(http, total, queueName).ConfigureAwait(false);
            await http.DeleteForceAsync().ConfigureAwait(false);
            return new RunMetrics(acked, totalMs, acked / (totalMs / 1000.0), cpuMs, alloc, samples.Snapshot(), acked, verified);
        }

        if (def.Op == "consume")
        {
            var warmCount = Math.Min(4000, Math.Max(300, def.Concurrency * 30));
            await PrefillAsync(warmHttp, warmCount, pad).ConfigureAwait(false);
            var w0 = Stopwatch.GetTimestamp();
            if (variant == "http")
            {
                _ = await ConsumePlainHttpAsync(warmHttp, def.Concurrency, warmCount, _ => { }).ConfigureAwait(false);
            }
            else
            {
                MustConsume(await warmSdk.ConsumeAsync<QueueBenchPayload>((_, _, _) => ValueTask.FromResult(QueueDecisions.Ack),
                    new QueueConsumeOptions { Concurrency = def.Concurrency, MaxMessages = warmCount, Wait = TimeSpan.FromSeconds(5) }).ConfigureAwait(false));
            }
            var wRate = Math.Max(100, warmCount / Math.Max(0.05, Stats.Ms(w0) / 1000.0));
            await warmHttp.DeleteForceAsync().ConfigureAwait(false);

            var total = Math.Max(def.Concurrency * 20, Math.Min(MaxPrefill, (int)Math.Ceiling(wRate * (measureMs / 1000.0) * 1.1)));
            await PrefillAsync(http, total, pad).ConfigureAwait(false);
            var seen = new int[total];
            var verified = 0;
            long acked;
            var samples = new SampleCap();
            var cpu0 = proc.TotalProcessorTime;
            var alloc0 = GC.GetTotalAllocatedBytes(precise: true);
            var t0 = Stopwatch.GetTimestamp();
            if (variant == "http")
            {
                acked = await ConsumePlainHttpAsync(http, def.Concurrency, total, body =>
                {
                    Verify(body, pad, seen, total);
                    Interlocked.Increment(ref verified);
                }).ConfigureAwait(false);
            }
            else
            {
                var summary = MustConsume(await sdk.ConsumeAsync<QueueBenchPayload>((body, _, _) =>
                {
                    Verify(body!, pad, seen, total);
                    Interlocked.Increment(ref verified);
                    return ValueTask.FromResult(QueueDecisions.Ack);
                }, new QueueConsumeOptions { Concurrency = def.Concurrency, MaxMessages = total, Wait = TimeSpan.FromSeconds(5) }).ConfigureAwait(false));
                acked = summary.Acknowledged;
            }
            var totalMs = Stats.Ms(t0);
            var alloc = GC.GetTotalAllocatedBytes(precise: true) - alloc0;
            var cpuMs = (proc.TotalProcessorTime - cpu0).TotalMilliseconds;
            Ok.Check(verified == total && acked == total, $"{queueName}: verified={verified} acked={acked} total={total}");
            await AssertEmptyStatsAsync(http, total, queueName).ConfigureAwait(false);
            await http.DeleteForceAsync().ConfigureAwait(false);
            return new RunMetrics(acked, totalMs, acked / (totalMs / 1000.0), cpuMs, alloc, samples.Snapshot(), acked, verified);
        }

        if (def.Op == "wakeup")
        {
            var wait = TimeSpan.FromMilliseconds(def.WaitMs);
            var warmIters = Math.Max(5, Math.Min(20, (int)Math.Ceiling(warmupMs / 25.0)));
            for (var i = 0; i < warmIters; i++)
            {
                var wseq = i;
                var body = new QueueBenchPayload("qbench", FormatSeq(wseq), pad);
                if (variant == "http")
                {
                    var consumer = warmHttp.ReceiveAsync(1, def.WaitMs);
                    await Task.Delay(5).ConfigureAwait(false);
                    await warmHttp.SendAsync(body).ConfigureAwait(false);
                    var msgs = await consumer.ConfigureAwait(false);
                    Ok.Check(msgs.Count == 1, "wakeup warm empty");
                    await warmHttp.AckAsync(msgs[0].Id, msgs[0].Lease).ConfigureAwait(false);
                }
                else
                {
                    var consumer = warmSdk.ReceiveAsync(new QueueReceiveOptions(1, wait));
                    await Task.Delay(5).ConfigureAwait(false);
                    await warmHttp.SendAsync(body).ConfigureAwait(false);
                    var msgs = MustReceive(await consumer.ConfigureAwait(false));
                    Ok.Check(msgs.Count == 1, "wakeup warm empty");
                    MustMutate(await warmSdk.AckAsync(msgs[0]).ConfigureAwait(false));
                }
            }
            await warmHttp.DeleteForceAsync().ConfigureAwait(false);

            var deadline = Stopwatch.GetTimestamp() + (long)(measureMs * Stopwatch.Frequency / 1000.0);
            const int maxIters = 1000;
            var seen = new int[maxIters];
            var count = 0;
            var totalWakeMs = 0.0;
            var samples = new SampleCap();
            var cpu0 = proc.TotalProcessorTime;
            var alloc0 = GC.GetTotalAllocatedBytes(precise: true);
            while (Stopwatch.GetTimestamp() < deadline && count < maxIters)
            {
                var body = new QueueBenchPayload("qbench", FormatSeq(count), pad);
                double wakeMs;
                if (variant == "http")
                {
                    var consumer = http.ReceiveAsync(1, def.WaitMs);
                    await Task.Delay(5).ConfigureAwait(false);
                    var tSend = Stopwatch.GetTimestamp();
                    await http.SendAsync(body).ConfigureAwait(false);
                    var msgs = await consumer.ConfigureAwait(false);
                    wakeMs = Stats.Ms(tSend);
                    Ok.Check(msgs.Count == 1, $"wakeup got {msgs.Count}");
                    Verify(msgs[0].Body, pad, seen, maxIters);
                    await http.AckAsync(msgs[0].Id, msgs[0].Lease).ConfigureAwait(false);
                }
                else
                {
                    var consumer = sdk.ReceiveAsync(new QueueReceiveOptions(1, wait));
                    await Task.Delay(5).ConfigureAwait(false);
                    var tSend = Stopwatch.GetTimestamp();
                    await http.SendAsync(body).ConfigureAwait(false);
                    var msgs = MustReceive(await consumer.ConfigureAwait(false));
                    wakeMs = Stats.Ms(tSend);
                    Ok.Check(msgs.Count == 1, $"wakeup got {msgs.Count}");
                    Verify(msgs[0].BodyAs(payloadType)!, pad, seen, maxIters);
                    MustMutate(await sdk.AckAsync(msgs[0]).ConfigureAwait(false));
                }
                samples.Add(wakeMs);
                totalWakeMs += wakeMs;
                count++;
            }
            var alloc = GC.GetTotalAllocatedBytes(precise: true) - alloc0;
            var cpuMs = (proc.TotalProcessorTime - cpu0).TotalMilliseconds;
            await AssertEmptyStatsAsync(http, count, queueName).ConfigureAwait(false);
            await http.DeleteForceAsync().ConfigureAwait(false);
            return new RunMetrics(count, totalWakeMs, count / (totalWakeMs / 1000.0), cpuMs, alloc, samples.Snapshot(), count, count);
        }

        throw new InvalidOperationException($"unknown queue op {def.Op}");
    }

    private static async Task<long> ConsumePlainHttpAsync(PlainQueueHttp http, int concurrency, int maxMessages, Action<QueueBenchPayload> onMessage)
    {
        var received = 0;
        var acked = 0L;
        var acks = new ConcurrentQueue<QbAckWire>();
        using var stop = new CancellationTokenSource();
        var flusher = Task.Run(async () =>
        {
            var batch = new List<QbAckWire>(250);
            while (!stop.IsCancellationRequested || !acks.IsEmpty)
            {
                while (batch.Count < 250 && acks.TryDequeue(out var item))
                {
                    batch.Add(item);
                }
                if (batch.Count > 0)
                {
                    var resp = await http.AckBatchAsync(batch).ConfigureAwait(false);
                    Ok.Check(resp.Lost.Count == 0, $"plain http consume lost {resp.Lost.Count} leases");
                    Interlocked.Add(ref acked, resp.Acknowledged);
                    batch.Clear();
                    continue;
                }
                await Task.Delay(1).ConfigureAwait(false);
            }
        });
        var running = new List<Task>(concurrency);
        while (received < maxMessages)
        {
            running.RemoveAll(static t => t.IsCompleted);
            if (running.Count >= concurrency)
            {
                await Task.WhenAny(running).ConfigureAwait(false);
                continue;
            }
            var room = Math.Min(concurrency - running.Count, maxMessages - received);
            var msgs = await http.ReceiveAsync(room, 5000).ConfigureAwait(false);
            foreach (var m in msgs)
            {
                received++;
                running.Add(Task.Run(() =>
                {
                    onMessage(m.Body);
                    acks.Enqueue(new QbAckWire(m.Id, m.Lease));
                }));
            }
        }
        await Task.WhenAll(running).ConfigureAwait(false);
        await stop.CancelAsync().ConfigureAwait(false);
        await flusher.ConfigureAwait(false);
        return acked;
    }

    private static QueueBenchPayload[] BuildBatch(ref int seq, int count, string pad)
    {
        var arr = new QueueBenchPayload[count];
        for (var i = 0; i < count; i++)
        {
            arr[i] = new QueueBenchPayload("qbench", FormatSeq(seq++), pad);
        }
        return arr;
    }

    private static async Task PrefillAsync(PlainQueueHttp http, int count, string pad)
    {
        var sent = 0;
        while (sent < count)
        {
            var size = Math.Min(250, count - sent);
            var batch = BuildBatch(ref sent, size, pad);
            await http.SendBatchAsync(batch).ConfigureAwait(false);
        }
    }

    private static void Verify(QueueBenchPayload body, string pad, int[] seen, int expected)
    {
        Ok.Check(body.Tag == "qbench", $"unexpected tag {body.Tag}");
        Ok.Check(body.Pad == pad, $"payload mismatch len={body.Pad.Length} expected={pad.Length}");
        var seq = int.Parse(body.Id, System.Globalization.CultureInfo.InvariantCulture);
        Ok.Check(seq >= 0 && seq < expected, $"out-of-range seq {body.Id}");
        Ok.Check(Interlocked.Exchange(ref seen[seq], 1) == 0, $"duplicate seq {seq}");
    }

    private static async Task<long> DrainAndVerifyAsync(PlainQueueHttp http, int expected, string pad)
    {
        var seen = new int[expected];
        var verified = 0;
        var acked = 0L;
        var empty = 0;
        while (acked < expected)
        {
            var batch = await http.ReceiveAsync(100, 0).ConfigureAwait(false);
            if (batch.Count == 0)
            {
                if (++empty > 20)
                {
                    break;
                }
                await Task.Delay(5).ConfigureAwait(false);
                continue;
            }
            empty = 0;
            var refs = new QbAckWire[batch.Count];
            for (var i = 0; i < batch.Count; i++)
            {
                Verify(batch[i].Body, pad, seen, expected);
                verified++;
                refs[i] = new QbAckWire(batch[i].Id, batch[i].Lease);
            }
            var resp = await http.AckBatchAsync(refs).ConfigureAwait(false);
            Ok.Check(resp.Lost.Count == 0, $"drain lost {resp.Lost.Count} leases");
            acked += resp.Acknowledged;
        }
        Ok.Check(verified == expected, $"drain verified {verified}, expected {expected}");
        return acked;
    }

    private static async Task AssertEmptyStatsAsync(PlainQueueHttp http, long expected, string label)
    {
        var stats = await http.StatsAsync().ConfigureAwait(false);
        Ok.Check(stats.Enqueued == expected, $"{label}: enqueued {stats.Enqueued} != {expected}");
        Ok.Check(stats.Acknowledged == expected, $"{label}: acknowledged {stats.Acknowledged} != {expected}");
        Ok.Check(stats.Ready == 0 && stats.InFlight == 0 && stats.Dead == 0, $"{label}: leftover ready={stats.Ready} inFlight={stats.InFlight} dead={stats.Dead}");
    }

    private static BenchResult Summarize(ScenarioDef def, int payloadBytes, string variant, List<RunMetrics> runs)
    {
        var rates = runs.Select(r => r.OpsPerSec).Order().ToList();
        var median = rates[rates.Count / 2];
        var totalOps = runs.Sum(r => r.Ops);
        var totalMs = runs.Sum(r => r.TotalMs);
        var totalCpu = runs.Sum(r => r.CpuMs);
        var totalAlloc = runs.Sum(r => r.AllocBytes);
        var totalAcked = runs.Sum(r => r.Acked);
        var totalVerified = runs.Sum(r => r.Verified);
        var allSamples = runs.SelectMany(r => r.Samples);
        var name = $"{def.Name}_{payloadBytes}b_{variant}";
        var extra = new Dictionary<string, object>
        {
            ["scenario"] = def.Name,
            ["payloadBytes"] = payloadBytes,
            ["variant"] = variant,
            ["concurrency"] = def.Concurrency,
            ["batchSize"] = def.BatchSize,
            ["runs"] = runs.Count,
            ["msgs"] = totalOps,
            ["acked"] = totalAcked,
            ["verified"] = totalVerified,
            ["cpuMsTotal"] = Math.Round(totalCpu, 2),
            ["cpuMsPerMsg"] = Math.Round(totalCpu / Math.Max(1, totalOps), 4),
            ["allocBytesPerMsg"] = Math.Round((double)totalAlloc / Math.Max(1, totalOps), 1),
            ["medianOpsPerSec"] = Math.Round(median, 1),
            ["minOpsPerSec"] = Math.Round(rates[0], 1),
            ["maxOpsPerSec"] = Math.Round(rates[^1], 1),
            ["runOpsPerSec"] = string.Join(',', runs.Select(r => r.OpsPerSec.ToString("F1", System.Globalization.CultureInfo.InvariantCulture))),
        };
        var res = Stats.Latency(name, "real", allSamples, totalMs, totalOps, "msgs", extra);
        return res with { OpsPerSec = Math.Round(median, 1) };
    }

    private static string PadForBytes(int targetBytes)
    {
        var overhead = JsonSerializer.SerializeToUtf8Bytes(new QueueBenchPayload("qbench", "00000000", string.Empty), QueueBenchJsonContext.Default.QueueBenchPayload).Length;
        var need = targetBytes - overhead;
        Ok.Check(need >= 0, $"payloadBytes {targetBytes} smaller than envelope {overhead}");
        return new string('x', need);
    }

    private static string FormatSeq(int seq) => seq.ToString("D8", System.Globalization.CultureInfo.InvariantCulture);

    private static int EnvInt(string name, int fallback) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } raw ? int.Parse(raw, System.Globalization.CultureInfo.InvariantCulture) : fallback;

    private static string[] EnvList(string name, string[] fallback) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } raw
            ? raw.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            : fallback;

    private static void MustSend(SendQueueMessageOutcome outcome)
    {
        switch (outcome)
        {
            case QueueSent: return;
            case ApiFailure f: throw new SdkCallFailed("send", f);
        }
    }

    private static void MustBatch(SendQueueBatchOutcome outcome)
    {
        switch (outcome)
        {
            case QueueBatchResponse: return;
            case ApiFailure f: throw new SdkCallFailed("sendBatch", f);
        }
    }

    private static IReadOnlyList<QueueDelivery> MustReceive(ReceiveQueueOutcome outcome) => outcome switch
    {
        QueueReceiveResponse r => r.Messages,
        ApiFailure f => throw new SdkCallFailed("receive", f),
    };

    private static void MustMutate(QueueMutationOutcome outcome)
    {
        switch (outcome)
        {
            case QueueMutation: return;
            case ApiFailure f: throw new SdkCallFailed("mutate", f);
        }
    }

    private static QueueConsumeSummary MustConsume(ConsumeQueueOutcome outcome) => outcome switch
    {
        QueueConsumeSummary s => s,
        ApiFailure f => throw new SdkCallFailed("consume", f),
    };
}
