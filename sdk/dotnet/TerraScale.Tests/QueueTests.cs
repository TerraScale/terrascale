using System.Collections.Concurrent;
using System.Text.Json;
using TerraScale;

namespace TerraScale.Tests;

internal static class QueueTests
{
    public static async Task<int> RunAsync()
    {
        var failures = 0;
        await TestSendAndBatchAsync().ConfigureAwait(false);
        await TestAckBatchAsync().ConfigureAwait(false);
        await TestTopicsAndOptionsAsync().ConfigureAwait(false);
        await TestConsumeBatchAndRetryErrorAsync().ConfigureAwait(false);
        await TestConsumePrefetchExtendAndLostAsync().ConfigureAwait(false);
        await TestConsumeCancelDrainAsync().ConfigureAwait(false);
        return failures;

        void Check(bool passed, string message)
        {
            if (!passed)
            {
                failures++;
                Console.Error.WriteLine($"queue: {message}");
            }
        }

        async Task TestSendAndBatchAsync()
        {
            var seen = new ConcurrentQueue<(string Head, string Body)>();
            using var server = new HttpQueueStandIn((head, body) =>
            {
                seen.Enqueue((head, body));
                if (head.Contains("/batch ", StringComparison.Ordinal))
                {
                    return """{"messages":[{"id":"m1","duplicate":false},{"id":"m2","duplicate":false}]}""";
                }
                return """{"id":"m1","duplicate":false}""";
            });
            using var client = new TerraScaleClient(new Uri($"http://127.0.0.1:{server.Port}"), "secret");
            var q = client.Database("p", "d").Queue("jobs");
            var typeInfo = JsonSerializerOptions.Default.GetTypeInfo<string>();
            var sent = await q.SendAsync("hello", typeInfo).ConfigureAwait(false);
            Check(sent is QueueSent { Id: "m1", Duplicate: false }, "SendAsync failed");
            var batch = await q.SendBatchAsync(["a", "b"], typeInfo).ConfigureAwait(false);
            Check(batch is QueueBatchResponse { Messages.Count: 2 }, "SendBatchAsync failed");
            Check(seen.TryDequeue(out var first) && first.Head.Contains("/queues/jobs/send ", StringComparison.Ordinal) && first.Body == """{"body":"hello"}""", "SendAsync body mismatch");
            Check(seen.TryDequeue(out var second) && second.Head.Contains("/queues/jobs/batch ", StringComparison.Ordinal) && second.Body == """{"messages":[{"body":"a"},{"body":"b"}]}""", "SendBatchAsync body mismatch");

            var fields = new Dictionary<string, object?> { ["n"] = 1, ["tags"] = new[] { "x" }, ["none"] = null };
            _ = await q.SendAsync(fields).ConfigureAwait(false);
            Check(seen.TryDequeue(out var one) && one.Body == """{"body":{"n":1,"tags":["x"],"none":null}}""", "a dictionary as a message");
            _ = await q.SendBatchAsync(new List<Dictionary<string, object?>> { fields, new() { ["n"] = 2 } }).ConfigureAwait(false);
            Check(seen.TryDequeue(out var many) && many.Body == """{"messages":[{"body":{"n":1,"tags":["x"],"none":null}},{"body":{"n":2}}]}""", "dictionaries as a batch");
            var data = client.Database("p", "d").Transaction().Create("notes", fields).Update("notes", "a", fields).Upsert("notes", "b", fields).Enqueue("jobs", fields).ToRequest().Operations;
            Check(data.Count == 4 && data.All(static operation => operation.Data?.GetRawText().Contains("""{"n":1,"tags":["x"],"none":null}""", StringComparison.Ordinal) == true), "dictionaries in a transaction");
        }

        async Task TestTopicsAndOptionsAsync()
        {
            var seen = new ConcurrentQueue<(string Head, string Body)>();
            using var server = new HttpQueueStandIn((head, body) =>
            {
                seen.Enqueue((head, body));
                return head switch
                {
                    _ when head.Contains("/publish ", StringComparison.Ordinal) => """{"queues":[{"queue":"mail","id":"m1","duplicate":false}]}""",
                    _ when head.Contains("/receive ", StringComparison.Ordinal) => """{"acknowledged":1,"lost":["m2"],"messages":[]}""",
                    _ when head.Contains("/send ", StringComparison.Ordinal) => """{"id":"m2","duplicate":false,"replaced":"m1"}""",
                    _ => """{"name":"mail","ready":0,"delayed":0,"inFlight":0,"dead":0,"expiredLeases":0,"maxAttempts":5,"visibilitySeconds":30,"enqueued":0,"acknowledged":0,"paused":true,"rateLimit":{"messages":5,"seconds":1},"topics":[{"topic":"orders","filter":{"type":"paid"}}]}""",
                };
            });
            using var client = new TerraScaleClient(new Uri($"http://127.0.0.1:{server.Port}"), "secret");
            var db = client.Database("p", "d");
            var published = await db.Topic("orders").PublishAsync(new Dictionary<string, object?> { ["n"] = 1 }).ConfigureAwait(false);
            Check(published is TopicPublished { Queues: [{ Queue: "mail", Id: "m1" }] } && Next("/topics/orders/publish ", """{"body":{"n":1}}"""), "publish");
            var subscribed = await db.Topic("orders").SubscribeAsync("mail", new Dictionary<string, object?> { ["type"] = "paid" }).ConfigureAwait(false);
            Check(subscribed is QueueStats { Paused: true, RateLimit: { Messages: 5 }, Topics: [{ Topic: "orders", Filter: not null }] } && Next("/topics/orders/queues/mail ", """{"filter":{"type":"paid"}}"""), "subscribe");
            var q = db.Queue("mail");
            var sent = await q.SendAsync(1, new QueueSendOptions(DeduplicationId: "a") { OnDuplicate = QueueDuplicateAction.Replace, Priority = 9, ExpiresIn = TimeSpan.FromMinutes(1) }).ConfigureAwait(false);
            Check(sent is QueueSent { Id: "m2", Replaced: "m1" } && Next("/send ", """{"body":1,"deduplicationId":"a","onDuplicate":"replace","priority":9,"expiresInMs":60000}"""), "send options");
            var received = await q.ReceiveAsync(new QueueReceiveOptions(250) { Ack = [new QueueLeaseRef("m1", "l1"), new QueueLeaseRef("m2", "l2")] }).ConfigureAwait(false);
            Check(received is QueueReceiveResponse { Acknowledged: 1, Lost: ["m2"] } && Next("/receive ", """{"limit":250,"ack":[{"id":"m1","lease":"l1"},{"id":"m2","lease":"l2"}]}"""), "acknowledge and receive");
            _ = await q.ConfigureAsync(new QueueConfiguration { Paused = false, MaxInFlight = 3, RateLimit = new QueueRateLimit(5, 2) }).ConfigureAwait(false);
            Check(Next("/queues/mail ", """{"paused":false,"maxInFlight":3,"rateLimit":{"messages":5,"seconds":2}}"""), "settings");
            Check(await q.SendAsync(1, new QueueSendOptions(Group: "g") { Priority = 1 }).ConfigureAwait(false) is ApiFailure && seen.IsEmpty, "a priority in a group is refused here");
            Check(db.Transaction().Publish("orders", 1).ToRequest().Operations is [{ Op: TransactionOpKind.Publish, Collection: "orders" }], "publish in a transaction");

            bool Next(string head, string body)
            {
                var found = seen.TryDequeue(out var request);
                var fits = found && request.Head.Contains(head, StringComparison.Ordinal) && request.Body == body;
                if (!fits) { Console.Error.WriteLine(request.Head?.Split('\n')[0] + " " + request.Body); }
                return fits;
            }
        }

        async Task TestAckBatchAsync()
        {
            var seen = new ConcurrentQueue<(string Head, string Body)>();
            using var server = new HttpQueueStandIn((head, body) =>
            {
                seen.Enqueue((head, body));
                return """{"acknowledged":1,"lost":["m2"]}""";
            });
            using var client = new TerraScaleClient(new Uri($"http://127.0.0.1:{server.Port}"), "secret");
            var q = client.Database("p", "d").Queue("jobs");
            var empty = await q.AckBatchAsync(Array.Empty<QueueLeaseRef>()).ConfigureAwait(false);
            Check(empty is ApiFailure, "empty AckBatchAsync should fail");
            var invalid = await q.AckBatchAsync([new QueueLeaseRef("m1", "")], CancellationToken.None).ConfigureAwait(false);
            Check(invalid is ApiFailure, "empty lease AckBatchAsync should fail");
            var ok = await q.AckBatchAsync([new QueueLeaseRef("m1", "l1"), new QueueLeaseRef("m2", "l2")]).ConfigureAwait(false);
            Check(ok is QueueAckBatchResponse { Acknowledged: 1, Lost: ["m2"] }, "AckBatchAsync response mismatch");
            Check(seen.TryDequeue(out var req) && req.Head.Contains("/queues/jobs/ack/batch ", StringComparison.Ordinal) && req.Body == """{"messages":[{"id":"m1","lease":"l1"},{"id":"m2","lease":"l2"}]}""", "AckBatchAsync request mismatch");
        }

        async Task TestConsumeBatchAndRetryErrorAsync()
        {
            var recv = 0;
            var ackBatchBodies = new ConcurrentQueue<string>();
            var retryBodies = new ConcurrentQueue<string>();
            using var server = new HttpQueueStandIn((head, body) =>
            {
                if (head.Contains("/receive ", StringComparison.Ordinal))
                {
                    if (Interlocked.Increment(ref recv) == 1)
                    {
                        var exp = TimeProvider.System.GetUtcNow().AddSeconds(30).ToString("O");
                        return $$"""{"messages":[{"id":"m1","body":"ok","attempt":1,"enqueuedAt":"{{exp}}","lease":"l1","expiresAt":"{{exp}}"},{"id":"m2","body":"ok","attempt":1,"enqueuedAt":"{{exp}}","lease":"l2","expiresAt":"{{exp}}"},{"id":"m3","body":"throw","attempt":1,"enqueuedAt":"{{exp}}","lease":"l3","expiresAt":"{{exp}}"},{"id":"m4","body":"retry","attempt":1,"enqueuedAt":"{{exp}}","lease":"l4","expiresAt":"{{exp}}"}]}""";
                    }
                    return """{"messages":[]}""";
                }
                if (head.Contains("/ack/batch ", StringComparison.Ordinal))
                {
                    ackBatchBodies.Enqueue(body);
                    return """{"acknowledged":1,"lost":["m2"]}""";
                }
                if (head.Contains("/ack ", StringComparison.Ordinal))
                {
                    return """{"id":"single"}""";
                }
                if (head.Contains("/retry ", StringComparison.Ordinal))
                {
                    retryBodies.Enqueue(body);
                    return """{"id":"r"}""";
                }
                return "{}";
            });
            using var client = new TerraScaleClient(new Uri($"http://127.0.0.1:{server.Port}"), "secret");
            var q = client.Database("p", "d").Queue("jobs");
            var summary = await q.ConsumeAsync(
                (msg, _) =>
                {
                    var kind = msg.Body.GetString();
                    if (kind == "throw")
                    {
                        throw new InvalidOperationException(new string('e', NativeQueueClient.MaxErrorLength + 400));
                    }
                    return ValueTask.FromResult(kind == "retry" ? QueueDecisions.Retry(TimeSpan.FromMilliseconds(25)) : QueueDecisions.Ack);
                },
                new QueueConsumeOptions
                {
                    Concurrency = 4,
                    MaxMessages = 4,
                    AutoExtend = false,
                    RetryDelay = (_, _) => TimeSpan.FromMilliseconds(10),
                }).ConfigureAwait(false);
            Check(summary is QueueConsumeSummary { Received: 4, Failed: 1, Retried: 2, Acknowledged: var acked, LeaseLost: var lost } && acked + lost == 2, $"consume summary unexpected: {summary}");
            var retries = retryBodies.ToList();
            Check(retries.Count == 2, $"expected 2 retries, got {retries.Count}");
            var thrown = retries.FirstOrDefault(r => r.Contains("\"m3\"", StringComparison.Ordinal));
            Check(thrown is not null && thrown.Contains("\"delayMs\":10", StringComparison.Ordinal), "thrown retry missing delay");
            if (thrown is not null)
            {
                using var doc = JsonDocument.Parse(thrown);
                var err = doc.RootElement.GetProperty("error").GetString() ?? string.Empty;
                Check(err.Length == NativeQueueClient.MaxErrorLength, $"error text length {err.Length} != {NativeQueueClient.MaxErrorLength}");
            }
            Check(retries.Any(r => r.Contains("\"m4\"", StringComparison.Ordinal) && r.Contains("\"delayMs\":25", StringComparison.Ordinal)), "manual retry missing delay");
        }

        async Task TestConsumePrefetchExtendAndLostAsync()
        {
            var prefetched = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var recv = 0;
            var extended = new ConcurrentBag<string>();
            var handled = new ConcurrentQueue<string>();
            var acked = new ConcurrentQueue<string>();
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var server = new HttpQueueStandIn((Func<string, string, (string, string)>)((head, body) =>
            {
                if (head.Contains("/receive ", StringComparison.Ordinal))
                {
                    var n = Interlocked.Increment(ref recv);
                    var exp = TimeProvider.System.GetUtcNow().AddMilliseconds(800).ToString("O");
                    if (n == 1)
                    {
                        return ("200 OK", $$"""{"messages":[{"id":"p1","body":"a","attempt":1,"enqueuedAt":"{{exp}}","lease":"l1","expiresAt":"{{exp}}"}]}""");
                    }
                    if (n == 2)
                    {
                        prefetched.SetResult();
                        return ("200 OK", $$"""{"messages":[{"id":"p2","body":"b","attempt":1,"enqueuedAt":"{{exp}}","lease":"l2","expiresAt":"{{exp}}"}]}""");
                    }
                    return ("200 OK", """{"messages":[]}""");
                }
                if (head.Contains("/extend ", StringComparison.Ordinal))
                {
                    using var doc = JsonDocument.Parse(body);
                    var id = doc.RootElement.GetProperty("id").GetString() ?? "";
                    extended.Add(id);
                    if (id == "p2")
                    {
                        return ("409 Conflict", """{"error":{"code":"lease_lost","message":"gone"}}""");
                    }
                    var next = TimeProvider.System.GetUtcNow().AddSeconds(30).ToString("O");
                    return ("200 OK", $$"""{"id":"{{id}}","expiresAt":"{{next}}"}""");
                }
                if (head.Contains("/ack ", StringComparison.Ordinal))
                {
                    using var doc = JsonDocument.Parse(body);
                    acked.Enqueue(doc.RootElement.GetProperty("id").GetString() ?? "");
                    return ("200 OK", """{"id":"p1"}""");
                }
                return ("200 OK", "{}");
            }));
            using var client = new TerraScaleClient(new Uri($"http://127.0.0.1:{server.Port}"), "secret");
            var q = client.Database("p", "d").Queue("jobs");
            var consuming = q.ConsumeAsync(
                async (msg, _) =>
                {
                    handled.Enqueue(msg.Id);
                    if (msg.Id == "p1")
                    {
                        await gate.Task.ConfigureAwait(false);
                    }
                    return QueueDecisions.Ack;
                },
                new QueueConsumeOptions { Concurrency = 1, Prefetch = 1, MaxMessages = 2, AutoExtend = true });
            await prefetched.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            await Task.Delay(700).ConfigureAwait(false);
            Check(recv >= 2, $"expected prefetch >= 2 receives, got {recv}");
            Check(extended.Contains("p1"), "p1 was not extended while running");
            Check(extended.Contains("p2"), "p2 was not extended while prefetched");
            gate.SetResult();
            var outcome = await consuming.ConfigureAwait(false);
            Check(outcome is QueueConsumeSummary { Acknowledged: 1, LeaseLost: 1 }, $"prefetch outcome unexpected: {outcome}");
            Check(handled.ToArray() is ["p1"], "lost prefetched message p2 should not be handled");
            Check(acked.ToArray() is ["p1"], "only p1 should be acked");
        }

        async Task TestConsumeCancelDrainAsync()
        {
            using var cts = new CancellationTokenSource();
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var handled = new ConcurrentQueue<string>();
            var acked = new ConcurrentQueue<string>();
            var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var server = new HttpQueueStandIn((head, body) =>
            {
                if (head.Contains("/receive ", StringComparison.Ordinal))
                {
                    var exp = TimeProvider.System.GetUtcNow().AddSeconds(30).ToString("O");
                    return $$"""{"messages":[{"id":"s1","body":1,"attempt":1,"enqueuedAt":"{{exp}}","lease":"l1","expiresAt":"{{exp}}"},{"id":"s2","body":2,"attempt":1,"enqueuedAt":"{{exp}}","lease":"l2","expiresAt":"{{exp}}"}]}""";
                }
                if (head.Contains("/ack ", StringComparison.Ordinal))
                {
                    using var doc = JsonDocument.Parse(body);
                    acked.Enqueue(doc.RootElement.GetProperty("id").GetString() ?? "");
                    return """{"id":"s1"}""";
                }
                return "{}";
            });
            using var client = new TerraScaleClient(new Uri($"http://127.0.0.1:{server.Port}"), "secret");
            var q = client.Database("p", "d").Queue("jobs");
            var consuming = q.ConsumeAsync(
                async (msg, _) =>
                {
                    handled.Enqueue(msg.Id);
                    started.TrySetResult();
                    await gate.Task.ConfigureAwait(false);
                    return QueueDecisions.Ack;
                },
                new QueueConsumeOptions { Concurrency = 1, Prefetch = 1, AutoExtend = false },
                cts.Token);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            await cts.CancelAsync().ConfigureAwait(false);
            gate.SetResult();
            var outcome = await consuming.ConfigureAwait(false);
            Check(outcome is QueueConsumeSummary { Acknowledged: 1 }, $"cancel outcome unexpected: {outcome}");
            Check(handled.ToArray() is ["s1"], "only started handler s1 should run");
            Check(acked.ToArray() is ["s1"], "only running handler s1 should be acked");
        }
    }
}

internal sealed class HttpQueueStandIn : IDisposable
{
    private readonly System.Net.Sockets.TcpListener _listener = new(System.Net.IPAddress.Loopback, 0);
    private readonly Func<string, string, (string Status, string Body)> _reply;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;

    public HttpQueueStandIn(Func<string, string, string> reply)
        : this((head, body) => ("200 OK", reply(head, body)))
    {
    }

    public HttpQueueStandIn(Func<string, string, (string Status, string Body)> reply)
    {
        _reply = reply;
        _listener.Start();
        Port = ((System.Net.IPEndPoint)_listener.LocalEndpoint).Port;
        _loop = AcceptAsync(_stop.Token);
    }

    public int Port { get; }

    public void Dispose()
    {
        _stop.Cancel();
        _listener.Stop();
        try { _loop.GetAwaiter().GetResult(); } catch { }
        _stop.Dispose();
    }

    private async Task AcceptAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                _ = HandleAsync(client, ct);
            }
            catch
            {
                break;
            }
        }
    }

    private async Task HandleAsync(System.Net.Sockets.TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            var stream = client.GetStream();
            var buffer = new byte[16 * 1024];
            var received = 0;
            while (!ct.IsCancellationRequested)
            {
                var headEnd = -1;
                while ((headEnd = FindHeaderEnd(buffer.AsSpan(0, received))) < 0)
                {
                    if (received == buffer.Length)
                    {
                        Array.Resize(ref buffer, buffer.Length * 2);
                    }
                    var read = await stream.ReadAsync(buffer.AsMemory(received), ct).ConfigureAwait(false);
                    if (read == 0)
                    {
                        return;
                    }
                    received += read;
                }
                var head = System.Text.Encoding.ASCII.GetString(buffer, 0, headEnd);
                var bodyStart = headEnd + 4;
                var contentLength = ParseContentLength(head);
                while (received - bodyStart < contentLength)
                {
                    if (bodyStart + contentLength > buffer.Length)
                    {
                        Array.Resize(ref buffer, Math.Max(buffer.Length * 2, bodyStart + contentLength));
                    }
                    var read = await stream.ReadAsync(buffer.AsMemory(received), ct).ConfigureAwait(false);
                    if (read == 0)
                    {
                        return;
                    }
                    received += read;
                }
                var body = contentLength > 0 ? System.Text.Encoding.UTF8.GetString(buffer, bodyStart, contentLength) : string.Empty;
                var consumed = bodyStart + contentLength;
                var leftover = received - consumed;
                if (leftover > 0)
                {
                    Buffer.BlockCopy(buffer, consumed, buffer, 0, leftover);
                }
                received = leftover;
                var (status, respBody) = _reply(head, body);
                var respBytes = System.Text.Encoding.UTF8.GetBytes(respBody);
                var respHead = System.Text.Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: application/json\r\nContent-Length: {respBytes.Length}\r\n\r\n");
                await stream.WriteAsync(respHead, ct).ConfigureAwait(false);
                await stream.WriteAsync(respBytes, ct).ConfigureAwait(false);
            }
        }
    }

    private static int FindHeaderEnd(ReadOnlySpan<byte> span) => span.IndexOf("\r\n\r\n"u8);

    private static int ParseContentLength(string head)
    {
        foreach (var line in head.Split("\r\n"))
        {
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) && int.TryParse(line.AsSpan(15).Trim(), out var len))
            {
                return len;
            }
        }
        return 0;
    }
}
