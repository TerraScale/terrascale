using System.Text.Json;
using TerraScale;

namespace TerraScale.Tests;

internal static class RetryTests
{
    private const string Stats = """{"name":"jobs","ready":0,"delayed":0,"inFlight":0,"dead":0,"expiredLeases":0,"maxAttempts":5,"visibilitySeconds":30,"enqueued":0,"acknowledged":0}""";

    public static async Task<int> RunAsync()
    {
        var failures = 0;
        var text = JsonSerializerOptions.Default.GetTypeInfo<string>();
        using var parsed = JsonDocument.Parse("\"a\"");
        var body = parsed.RootElement.Clone();
        var withId = new QueueSendOptions(DeduplicationId: "d1");
        (string Name, bool Safe, Func<NativeQueueClient, Task<ApiFailure?>> Run)[] calls =
        [
            ("send", false, async q => await q.SendAsync("a", text).ConfigureAwait(false) is ApiFailure failure ? failure : null),
            ("send with an id", true, async q => await q.SendAsync("a", text, withId).ConfigureAwait(false) is ApiFailure failure ? failure : null),
            ("batch", false, async q => await q.SendBatchAsync(["a", "b"], text).ConfigureAwait(false) is ApiFailure failure ? failure : null),
            ("batch with ids", true, async q => await q.SendBatchAsync([new QueueBatchMessage(body, withId), new QueueBatchMessage(body, new QueueSendOptions(DeduplicationId: "d2"))]).ConfigureAwait(false) is ApiFailure failure ? failure : null),
            ("batch with one id", false, async q => await q.SendBatchAsync([new QueueBatchMessage(body, withId), new QueueBatchMessage(body)]).ConfigureAwait(false) is ApiFailure failure ? failure : null),
            ("receive", false, async q => await q.ReceiveAsync().ConfigureAwait(false) is ApiFailure failure ? failure : null),
            ("ack", false, async q => await q.AckAsync("m1", "l1").ConfigureAwait(false) is ApiFailure failure ? failure : null),
            ("ack batch", false, async q => await q.AckBatchAsync([new QueueLeaseRef("m1", "l1")]).ConfigureAwait(false) is ApiFailure failure ? failure : null),
            ("retry", false, async q => await q.RetryAsync("m1", "l1").ConfigureAwait(false) is ApiFailure failure ? failure : null),
            ("extend", false, async q => await q.ExtendAsync("m1", "l1").ConfigureAwait(false) is ApiFailure failure ? failure : null),
            ("configure", false, async q => await q.ConfigureAsync(new QueueConfiguration(MaxAttempts: 5)).ConfigureAwait(false) is ApiFailure failure ? failure : null),
        ];
        foreach (var (name, safe, run) in calls)
        {
            await ExpectAsync(name, run, Refusal("queue_moving"), 2).ConfigureAwait(false);
            await ExpectAsync(name, run, Refusal("queue_owner_unavailable"), safe ? 2 : 1).ConfigureAwait(false);
            await ExpectAsync(name, run, Refusal("storage_busy"), safe ? 2 : 1).ConfigureAwait(false);
            await ExpectAsync(name, run, null, safe ? 2 : 1).ConfigureAwait(false);
        }

        await CreatesAsync("strong_owner_unavailable", 2).ConfigureAwait(false);
        await CreatesAsync("strong_outcome_unknown", 1).ConfigureAwait(false);
        await StopsAsync("three attempts", Refusal("queue_moving"), 3).ConfigureAwait(false);
        await StopsAsync("a long wait", Refusal("queue_moving", "60"), 1).ConfigureAwait(false);
        await WaitsAsync().ConfigureAwait(false);
        await BatchesAsync().ConfigureAwait(false);
        return failures;

        async Task ExpectAsync(string name, Func<NativeQueueClient, Task<ApiFailure?>> run, string? first, int wanted)
        {
            var seen = 0;
            using var server = new StandIn(path => Interlocked.Increment(ref seen) == 1 ? first : Answer(path));
            using var client = new TerraScaleClient(new Uri($"http://127.0.0.1:{server.Port}"), "secret");
            var failure = await run(client.Database("p", "d").Queue("jobs")).ConfigureAwait(false);
            var why = first is null ? "a lost connection" : first[(first.IndexOf("\"code\"", StringComparison.Ordinal) + 8)..].Split('"')[0];
            Check(seen == wanted, $"{name} after {why}: {seen} calls instead of {wanted}");
            Check(wanted == 2 ? failure is null : failure is { OutcomeUnknown: true, IsRetryable: false }, $"{name} after {why}: {failure?.Code ?? "no failure"}");
        }

        async Task CreatesAsync(string code, int wanted)
        {
            const string document = """{"id":"a","createdAt":"2026-01-01T00:00:00Z","updatedAt":"2026-01-01T00:00:00Z","data":{"n":1}}""";
            var seen = 0;
            using var server = new StandIn(_ => Interlocked.Increment(ref seen) == 1 ? Refusal(code) : $"HTTP/1.1 201 Created\r\nContent-Type: application/json\r\nContent-Length: {document.Length}\r\n\r\n{document}");
            using var client = new TerraScaleClient(new Uri($"http://127.0.0.1:{server.Port}"), "secret");
            var outcome = await client.Database("d").Collection("c").InsertAsync(new System.Text.Json.Nodes.JsonObject { ["n"] = 1 }).ConfigureAwait(false);
            Check(seen == wanted, $"a create after {code}: {seen} calls instead of {wanted}");
            Check(wanted == 2 ? outcome is not ApiFailure : outcome is ApiFailure failure && failure is { OutcomeUnknown: true, IsRetryable: false }, $"a create after {code} ended wrong");
        }

        async Task StopsAsync(string name, string always, int wanted)
        {
            using var server = new StandIn(_ => always);
            using var client = new TerraScaleClient(new Uri($"http://127.0.0.1:{server.Port}"), "secret");
            var outcome = await client.Database("p", "d").Queue("jobs").SendAsync("a", text).ConfigureAwait(false);
            Check(server.Heads.Count == wanted, $"{name}: {server.Heads.Count} calls instead of {wanted}");
            Check(outcome is ApiFailure failure && failure is { Code: ApiErrorCodes.QueueMoving, OutcomeUnknown: false, IsRetryable: true }, $"{name}: the failure does not say that nothing was stored");
        }

        async Task WaitsAsync()
        {
            var seen = 0;
            using var server = new StandIn(path => Interlocked.Increment(ref seen) == 1 ? Refusal("queue_moving", "1") : Answer(path));
            using var client = new TerraScaleClient(new Uri($"http://127.0.0.1:{server.Port}"), "secret");
            var started = TimeProvider.System.GetTimestamp();
            var outcome = await client.Database("p", "d").Queue("jobs").SendAsync("a", text).ConfigureAwait(false);
            var waited = TimeProvider.System.GetElapsedTime(started);
            Check(outcome is QueueSent && waited >= TimeSpan.FromMilliseconds(950), $"Retry-After of 1 s: waited {waited.TotalMilliseconds:0} ms");
        }

        async Task BatchesAsync()
        {
            var refused = 0;
            var batches = 0;
            using var server = new HttpQueueStandIn((head, sent) =>
            {
                if (!head.Contains("/batch ", StringComparison.Ordinal))
                {
                    return ("200 OK", """{"id":"m1","duplicate":false}""");
                }
                if (Interlocked.Increment(ref batches) == 1)
                {
                    refused++;
                    return ("503 Busy\r\nRetry-After: 0", """{"code":"queue_owner_unavailable","message":"x"}""");
                }
                using var messages = JsonDocument.Parse(sent);
                var count = messages.RootElement.GetProperty("messages").GetArrayLength();
                return ("200 OK", $$"""{"messages":[{{string.Join(',', Enumerable.Repeat("""{"id":"m1","duplicate":false}""", count))}}]}""");
            });
            using var client = new TerraScaleClient(new Uri($"http://127.0.0.1:{server.Port}"), "secret");
            var queue = client.Database("p", "d").Queue("jobs");
            var outcomes = await Task.WhenAll(Enumerable.Range(0, 40).Select(i => queue.SendAsync("a", text, new QueueSendOptions(DeduplicationId: $"d{i}")))).ConfigureAwait(false);
            Check(refused == 1 && outcomes.All(static outcome => outcome is QueueSent), $"sends that go out together: {outcomes.Count(static outcome => outcome is ApiFailure)} failed, {refused} batches refused");
        }

        void Check(bool passed, string message)
        {
            if (!passed)
            {
                failures++;
                Console.Error.WriteLine($"retry: {message}");
            }
        }
    }

    internal static string Refusal(string code, string retryAfter = "0")
    {
        var body = $$"""{"code":"{{code}}","message":"x"}""";
        return $"HTTP/1.1 503 Busy\r\nRetry-After: {retryAfter}\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\n\r\n{body}";
    }

    private static string Answer(string path)
    {
        var body = path switch
        {
            _ when path.EndsWith("/send", StringComparison.Ordinal) => """{"id":"m1","duplicate":false}""",
            _ when path.EndsWith("/ack/batch", StringComparison.Ordinal) => """{"acknowledged":1,"lost":[]}""",
            _ when path.EndsWith("/batch", StringComparison.Ordinal) => """{"messages":[{"id":"m1","duplicate":false},{"id":"m2","duplicate":false}]}""",
            _ when path.EndsWith("/receive", StringComparison.Ordinal) => """{"messages":[]}""",
            _ when path.EndsWith("/jobs", StringComparison.Ordinal) => Stats,
            _ => """{"id":"m1"}""",
        };
        return $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {body.Length}\r\n\r\n{body}";
    }
}
