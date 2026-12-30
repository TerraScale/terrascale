using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using TerraScale;

namespace TerraScale.Tests;

[TerraScaleCollection("rules")]
internal sealed record Rule(string Name, int Rate);

internal static class TransactionTests
{
    private const string Version = "2026-12-30T11:00:00.1234567+00:00";

    public static async Task<int> RunAsync()
    {
        var failures = 0;
        var version = DateTimeOffset.Parse(Version, System.Globalization.CultureInfo.InvariantCulture);
        await WireAsync().ConfigureAwait(false);
        Refusals();
        await ResultsAsync().ConfigureAwait(false);
        await StaleAsync().ConfigureAwait(false);
        await DocumentsAsync().ConfigureAwait(false);
        await SearchAsync().ConfigureAwait(false);
        return failures;

        void Check(bool passed, string message)
        {
            if (!passed)
            {
                failures++;
                Console.Error.WriteLine($"transaction: {message}");
            }
        }

        async Task WireAsync()
        {
            var bodies = new ConcurrentQueue<string>();
            using var server = new HttpQueueStandIn((_, body) =>
            {
                bodies.Enqueue(body);
                return """{"results":[]}""";
            });
            using var client = new TerraScaleClient(new Uri($"http://127.0.0.1:{server.Port}"), "secret");
            var database = client.Database("d");
            var transaction = database.Transaction()
                .Check("rules", "tax", version)
                .Check<Rule>("vat", version)
                .Create("orders", new JsonObject { ["n"] = 1 })
                .Update("orders", "a", new JsonObject { ["n"] = 2 }, version)
                .Upsert<Rule>("vat", new Rule("é", 3), version)
                .Upsert("orders", "b", JsonElement.Parse("""{"n":[1.10,"x"]}"""))
                .Delete("orders", "c", ifExists: true)
                .Delete("orders", "d", version, ifExists: true)
                .Delete("orders", "e", ifExists: false)
                .ReturnDocuments(false);
            _ = await transaction.CommitAsync().ConfigureAwait(false);
            _ = await database.CommitTransactionAsync(transaction.ToRequest()).ConfigureAwait(false);
            _ = await database.Transaction().Delete("orders", "a").CommitAsync().ConfigureAwait(false);
            const string expected = """
                {"operations":[{"op":"Check","collection":"rules","id":"tax","ifUpdatedAt":"2026-12-30T11:00:00.1234567+00:00"},
                {"op":"Check","collection":"rules","id":"vat","ifUpdatedAt":"2026-12-30T11:00:00.1234567+00:00"},
                {"op":"Create","collection":"orders","data":{"n":1}},
                {"op":"Update","collection":"orders","id":"a","data":{"n":2},"ifUpdatedAt":"2026-12-30T11:00:00.1234567+00:00"},
                {"op":"Upsert","collection":"rules","id":"vat","data":{"name":"\u00E9","rate":3},"ifUpdatedAt":"2026-12-30T11:00:00.1234567+00:00"},
                {"op":"Upsert","collection":"orders","id":"b","data":{"n":[1.10,"x"]}},
                {"op":"Delete","collection":"orders","id":"c","ifExists":true},
                {"op":"Delete","collection":"orders","id":"d","ifUpdatedAt":"2026-12-30T11:00:00.1234567+00:00","ifExists":true},
                {"op":"Delete","collection":"orders","id":"e"}],"returnDocuments":false}
                """;
            var wanted = expected.ReplaceLineEndings("");
            Check(bodies.TryDequeue(out var built) && built == wanted, $"the builder sent {built}");
            Check(bodies.TryDequeue(out var request) && request == wanted, $"the request sent {request}");
            Check(bodies.TryDequeue(out var plain) && plain == """{"operations":[{"op":"Delete","collection":"orders","id":"a"}]}""", $"a plain delete sent {plain}");
        }

        void Refusals()
        {
            using var client = new TerraScaleClient(new Uri("http://127.0.0.1:9"), "secret");
            var transaction = client.Database("d").Transaction();
            Check(Refused(() => transaction.Check("rules", "", version)), "a check without an id was accepted");
            Check(Refused(() => transaction.Check("", "tax", version)), "a check without a collection was accepted");
            Check(Refused(() => transaction.Check("rules", "tax", default)), "a check without a version was accepted");
            Check(Refused(() => transaction.Update("rules", "tax", new JsonObject(), default(DateTimeOffset))), "an update with an empty version was accepted");
            Check(Refused(() => transaction.Delete("rules", "tax", default(DateTimeOffset))), "a delete with an empty version was accepted");
            Check(transaction.Count == 0, "a refused operation stayed in the transaction");
        }

        async Task ResultsAsync()
        {
            const string answer = $$$"""
                {"later":[{"a":1}],"results":[{"op":"Check","collection":"rules","id":"tax"},
                {"op":"Update","collection":"orders","id":"a","updatedAt":"{{{Version}}}","later":{}},
                {"op":"Delete","collection":"orders","id":"b","missing":true,"document":null},
                {"op":"Enqueue","collection":"jobs","id":"m"},
                {"op":"Create","collection":"orders","id":"c","document":{"id":"c","createdAt":"{{{Version}}}","updatedAt":"{{{Version}}}","data":{"n":12345678901234567890.10,"s":"\u00e9","s":"last"} } }]}
                """;
            using var server = new HttpQueueStandIn((_, _) => answer);
            using var client = new TerraScaleClient(new Uri($"http://127.0.0.1:{server.Port}"), "secret");
            var outcome = await client.Database("d").Transaction().Check("rules", "tax", version).CommitAsync().ConfigureAwait(false);
            Check(
                outcome is TransactionResponse
                {
                    Results:
                    [
                        { Op: TransactionOpKind.Check, Collection: "rules", Id: "tax", Document: null, UpdatedAt: null, Missing: false },
                        { Op: TransactionOpKind.Update, Document: null, UpdatedAt: { } updated },
                        { Op: TransactionOpKind.Delete, Missing: true, UpdatedAt: null },
                        { Op: TransactionOpKind.Enqueue, Collection: "jobs" },
                        { Op: TransactionOpKind.Create, Collection: "orders", Document: { Id: "c" } document },
                    ],
                }
                && updated == version && document.UpdatedAt == version
                && document.Data.Count == 2 && document.Data["n"].GetRawText() == "12345678901234567890.10" && document.Data["s"].GetString() == "last",
                "the results were not read as sent");
        }

        async Task StaleAsync()
        {
            using var server = new HttpQueueStandIn((_, _) =>
                ("412 Precondition Failed", """{"code":"precondition_failed","message":"changed","operation":{"index":1,"collection":"rules","id":"tax"}}"""));
            using var client = new TerraScaleClient(new Uri($"http://127.0.0.1:{server.Port}"), "secret");
            var outcome = await client.Database("d").Transaction().Check("rules", "tax", version).CommitAsync().ConfigureAwait(false);
            Check(
                outcome is ApiFailure { StatusCode: 412, Code: ApiErrorCodes.PreconditionFailed, Operation: { Index: 1, Collection: "rules", Id: "tax" } },
                "a stale version does not name its operation");
        }

        async Task DocumentsAsync()
        {
            var answer = "";
            using var server = new HttpQueueStandIn((_, _) => answer);
            using var client = new TerraScaleClient(new Uri($"http://127.0.0.1:{server.Port}"), "secret");
            var rules = client.Database("d").Collection("rules");
            foreach (var broken in new[] { """{"id":"a","data":[]}""", """{"id":"a"} x""", """{"id":1}""", """{"id":"a","updatedAt":"soon"}""", """{"id":"a","data":{"n":}}""", "" })
            {
                answer = broken;
                var read = await rules.GetAsync("a").ConfigureAwait(false);
                Check(read is ApiFailure { Code: ApiErrorCodes.InvalidJson }, $"the answer '{broken}' was accepted");
            }
            answer = "null";
            Check(await rules.GetAsync("a").ConfigureAwait(false) is ApiFailure { Code: ApiErrorCodes.EmptyResponse }, "an answer of null was accepted");
            answer = """{"items":[{"id":"a","score":1.5,"data":{"n":{"m":[1,2]}}},{"id":"b","data":{}}],"total":7,"limit":2,"offset":4,"nextCursor":"c","later":true}""";
            Check(
                await rules.ListAsync().ConfigureAwait(false) is QueryResponse { Items: [{ Id: "a", Score: 1.5 } first, { Id: "b", Score: null, Data.Count: 0 }], Total: 7, Limit: 2, Offset: 4, NextCursor: "c" }
                    && first.Data["n"].GetProperty("m")[1].GetInt32() == 2,
                "a page was not read as sent");
        }

        async Task SearchAsync()
        {
            var heads = new ConcurrentQueue<(string Line, string Body)>();
            using var server = new HttpQueueStandIn((head, body) =>
            {
                heads.Enqueue((head.Split("\r\n")[0], body));
                return """{"items":[{"id":"a","score":0.5}],"total":1,"limit":20,"offset":0}""";
            });
            using var client = new TerraScaleClient(new Uri($"http://127.0.0.1:{server.Port}"), "secret");
            var rules = client.Database("d").Collection("rules");
            var search = rules.Search("tax rate").Match(SearchMatch.Any).Languages(SearchLanguage.Pt, SearchLanguage.En).Limit(500);
            Check(await search.RunIdsAsync().ConfigureAwait(false) is SearchHits { Items: [{ Id: "a", Score: 0.5 }], Total: 1 }, "ids were not read as sent");
            Check(
                heads.TryDequeue(out var get) && get.Line == "GET /databases/d/collections/rules/search?idsOnly=true&languages=pt%2Cen&limit=500&match=any&q=tax%20rate HTTP/1.1",
                $"a search for ids asked {get.Line}");
            _ = await rules.Search("tax").Vector("v", [1f, 0.5f]).Scores().RunAsync().ConfigureAwait(false);
            Check(
                heads.TryDequeue(out var post) && post.Line.StartsWith("POST ", StringComparison.Ordinal) && post.Body.Contains("\"vector\":{\"field\":\"v\",\"vector\":[1,0.5]}", StringComparison.Ordinal),
                $"a search with a vector sent {post.Line} {post.Body}");
            Check(Refused(() => rules.Search("tax").Select("name").RunIdsAsync()), "a search for ids accepted select");
            Check(Refused(() => rules.Search("tax").Include("owner").RunIdsAsync()), "a search for ids accepted include");
        }
    }

    private static bool Refused(Func<object> call)
    {
        try
        {
            _ = call();
            return false;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }
}
