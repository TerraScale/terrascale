using System.Text.Json;
using System.Text.Json.Nodes;
using TerraScale;
using TerraScale.Tests;

const string document = """{"id":"a","createdAt":"2026-01-01T00:00:00Z","updatedAt":"2026-01-01T00:00:00Z","data":{},"deleted":true}""";
var failures = 0;

using var landing = new StandIn(_ => $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {document.Length}\r\n\r\n{document}");
var address = $"http://localhost:{landing.Port}";
foreach (var status in new[] { 301, 302, 303, 307, 308 })
{
    using var source = new StandIn(path => $"HTTP/1.1 {status} Moved\r\nLocation: {address}{path}\r\nContent-Length: 0\r\n\r\n");
    var origin = new Uri($"http://127.0.0.1:{source.Port}");
    using (var client = new TerraScaleClient(origin, "secret"))
    {
        foreach (var (name, failure) in await WritesAsync(client).ConfigureAwait(false))
        {
            Check(
                failure is { OutcomeUnknown: false } refused && refused.StatusCode == status && refused.Code == ApiErrorCodes.Redirected
                    && refused.Message == $"This address redirects to {address}. Use that as the base URL.",
                $"{status} {name}: {Describe(failure)}");
        }
        Check(landing.Heads.IsEmpty, $"{status}: a write reached the other address");
        var read = await client.Database("d").Collection("c").GetAsync("a").ConfigureAwait(false);
        Check(read is StoredDocument, $"{status}: a read did not follow the redirect");
        Check(landing.Heads.TryDequeue(out var head) && !head.Contains("secret", StringComparison.Ordinal), $"{status}: a read sent the key to another host");
    }

    using var http = new HttpClient();
    using var following = new TerraScaleClient(origin, http, "secret");
    foreach (var (name, failure) in await WritesAsync(following).ConfigureAwait(false))
    {
        Check(failure is { } refused && refused.Code == ApiErrorCodes.Redirected, $"{status} {name} with an own HttpClient: {Describe(failure)}");
    }
    landing.Heads.Clear();
}

using (var dropping = new StandIn(path => path.EndsWith("/warm", StringComparison.Ordinal) ? $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {document.Length}\r\n\r\n{document}" : null))
{
    using var client = new TerraScaleClient(new Uri($"http://127.0.0.1:{dropping.Port}"), "secret");
    var collection = client.Database("d").Collection("c");
    _ = await collection.GetAsync("warm").ConfigureAwait(false);
    dropping.Heads.Clear();
    _ = await collection.DeleteAsync("a", DateTimeOffset.UnixEpoch).ConfigureAwait(false);
    Check(dropping.Heads.Count == 1, $"a conditional delete arrived {dropping.Heads.Count} times after a lost connection");
}

Console.WriteLine(failures == 0 ? "ok" : $"{failures} checks failed");
return failures == 0 ? 0 : 1;

void Check(bool passed, string message)
{
    if (!passed)
    {
        failures++;
        Console.Error.WriteLine(message);
    }
}

static string Describe(ApiFailure? failure) => failure is { } known ? $"{known.StatusCode} {known.Code}: {known.Message}" : "reported as saved";

static async Task<List<(string Name, ApiFailure? Failure)>> WritesAsync(TerraScaleClient client)
{
    var database = client.Database("d");
    var things = database.Collection("c");
    var files = client.Files("p");
    var body = new JsonObject { ["n"] = 1 };
    var filter = Filter.Eq("n", 1);
    var text = JsonSerializerOptions.Default.GetTypeInfo<string>();
    return
    [
        ("insert", await things.InsertAsync(body).ConfigureAwait(false) is ApiFailure inserted ? inserted : null),
        ("update", await things.UpdateAsync("a", body).ConfigureAwait(false) is ApiFailure updated ? updated : null),
        ("upsert", await things.UpsertAsync("a", body).ConfigureAwait(false) is ApiFailure upserted ? upserted : null),
        ("delete", await things.DeleteAsync("a").ConfigureAwait(false) is ApiFailure deleted ? deleted : null),
        ("bulk insert", await things.BulkInsertAsync([body]).ConfigureAwait(false) is ApiFailure inserts ? inserts : null),
        ("bulk update", await things.BulkUpdateAsync(filter, body).ConfigureAwait(false) is ApiFailure updates ? updates : null),
        ("bulk delete", await things.BulkDeleteAsync(filter).ConfigureAwait(false) is ApiFailure deletes ? deletes : null),
        ("enqueue", await database.Queues().Queue("q", text).EnqueueAsync("job").ConfigureAwait(false) is ApiFailure queued ? queued : null),
        ("create bucket", await files.CreateBucketAsync("b").ConfigureAwait(false) is ApiFailure created ? created : null),
        ("upload", await files.UploadAsync("b", "k", "text"u8.ToArray()).ConfigureAwait(false) is ApiFailure uploaded ? uploaded : null),
        ("delete file", await files.DeleteObjectAsync("b", "k").ConfigureAwait(false) is ApiFailure removed ? removed : null),
    ];
}
