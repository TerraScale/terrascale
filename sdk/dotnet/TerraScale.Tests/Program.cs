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

const string rollout = """{"items":[{"database":"whole","state":"applied","changes":[],"complete":true},{"database":"part","state":"applied","changes":[],"complete":false},{"database":"unknown","state":"applied","changes":[]}]}""";
using (var servers = new StandIn(_ => $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {rollout.Length}\r\n\r\n{rollout}"))
{
    using var client = new TerraScaleClient(new Uri($"http://127.0.0.1:{servers.Port}"), "secret");
    var answered = await client.Tenancy("p").PreviewSchemaRolloutAsync("suite", 1, ["whole", "part", "unknown"]).ConfigureAwait(false);
    Check(
        answered is SchemaRolloutResult { Items: [{ Complete: true }, { Complete: false }, { Complete: null }] },
        "a rollout does not tell a complete database, an incomplete one and a server that does not say apart");
}

var claims = $$"""{"p":"p","s":"read","exp":{{TimeProvider.System.GetUtcNow().ToUnixTimeSeconds() + 3600}}}""";
var issued = $"v0.{System.Buffers.Text.Base64Url.EncodeToString(System.Text.Encoding.UTF8.GetBytes(claims))}.";
string? user = null;
using (var accounts = new StandIn(_ => $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nX-TerraScale-Read-Token: {issued}{user}\r\nContent-Length: {document.Length}\r\n\r\n{document}"))
{
    using var client = new TerraScaleClient(new TerraScaleClientOptions
    {
        BaseUrl = new Uri($"http://127.0.0.1:{accounts.Port}"),
        TokenProvider = (_, _) => ValueTask.FromResult(user),
    });
    var collection = client.Database("d").Collection("c");
    var sent = new List<string>();
    foreach (var next in new[] { "ana", "ana", "bob", "bob", null })
    {
        user = next;
        _ = await collection.GetAsync("a").ConfigureAwait(false);
        var line = accounts.Heads.TryDequeue(out var head) ? Array.Find(head.Split("\r\n"), value => value.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase)) : "nothing sent";
        sent.Add(line?.Split(' ')[^1].Replace(issued, "read:", StringComparison.Ordinal) ?? "none");
    }
    Check(string.Join(' ', sent) == "ana read:ana bob read:bob none", $"reads after a user switch sent {string.Join(' ', sent)}");
}

const string refusal = """{"error":{"code":"unauthorized","message":"Wrong key."}}""";
using (var refusing = new StandIn(_ => $"HTTP/1.1 401 Unauthorized\r\nContent-Type: application/json\r\nContent-Length: {refusal.Length}\r\n\r\n{refusal}"))
{
    using var client = new TerraScaleClient(new Uri($"http://127.0.0.1:{refusing.Port}"), "secret");
    using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    var ended = false;
    try
    {
        await foreach (var _ in client.Database("d").Collection("c").Query().WatchAsync(limit.Token).ConfigureAwait(false))
        {
        }
        ended = !limit.IsCancellationRequested;
    }
    catch (OperationCanceledException)
    {
        ended = false;
    }
    Check(ended, "a watch with a refused key did not end");
}

const string remaining = """{"code":"tenant_has_databases","message":"This tenant still has 2 databases.","requestId":"r","databases":["tsdb_a","tsdb_b"]}""";
using (var keeping = new StandIn(_ => $"HTTP/1.1 409 Conflict\r\nContent-Type: application/json\r\nContent-Length: {remaining.Length}\r\n\r\n{remaining}"))
{
    using var client = new TerraScaleClient(new Uri($"http://127.0.0.1:{keeping.Port}"), "secret");
    var refused = await client.Tenancy("p").DeleteTenantAsync("t").ConfigureAwait(false);
    Check(
        refused is ApiFailure and Conflict { Code: ApiErrorCodes.TenantHasDatabases, Databases: ["tsdb_a", "tsdb_b"] },
        "a refused tenant delete does not name the databases");
    Check(keeping.Heads.TryDequeue(out var asked) && asked.StartsWith("DELETE /projects/p/tenants/t ", StringComparison.Ordinal), "a tenant delete used another address");
}

failures += await QueueTests.RunAsync().ConfigureAwait(false);
failures += await RetryTests.RunAsync().ConfigureAwait(false);
failures += await TransactionTests.RunAsync().ConfigureAwait(false);
const string made = """{"created":[{"name":"shelf","mode":"Schemaless","fields":[],"indexes":[],"relations":[]}],"existing":[]}""";
using (var making = new StandIn(_ => $"HTTP/1.1 201 Created\r\nContent-Type: application/json\r\nContent-Length: {made.Length}\r\n\r\n{made}"))
{
    using var client = new TerraScaleClient(new Uri($"http://127.0.0.1:{making.Port}"), "secret");
    var created = await client.Database("d").CreateCollectionsAsync([new CreateCollectionRequest("shelf")], skipExisting: true).ConfigureAwait(false);
    Check(created is CreatedCollections { Created: [{ Name: "shelf" }], Existing: [] }, "bulk create does not read the created collections");
    Check(making.Heads.TryDequeue(out var asked) && asked.StartsWith("POST /databases/d/collections/bulk/create ", StringComparison.Ordinal), "bulk create used another address");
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
