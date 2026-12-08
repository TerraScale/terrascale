using System.Text.Json.Serialization;
using TerraScale.Sdk;

namespace TerraScaleFeatureBench;

[TerraScaleCollection("authors")]
public sealed record Author(string Name, string Email, string Region);

[TerraScaleCollection("articles")]
public sealed record Article(
    string Title,
    string Body,
    string Category,
    long Score,
    [property: JsonPropertyName("author_id")] string AuthorId,
    long Views = 0,
    bool Published = true,
    double? Rating = null);

[TerraScaleCollection("scratch")]
public sealed record ScratchDoc(int Step);

[TerraScaleCollection("scratch")]
public sealed record CounterDoc(string Kind, long Count);

[TerraScaleCollection("scratch")]
public sealed record LargeDoc(string Kind, string Tag, IReadOnlyList<LargeSection>? Sections = null);

public sealed record LargeSection(string Name, long Index, IReadOnlyList<string> Lines, LargeMeta Meta);

public sealed record LargeMeta(string Region, double Weight, bool Flag);

[TerraScaleCollection("evolve_items")]
public sealed record EvolveItem(string Label, long Seq, long? Priority = null);

[TerraScaleCollection("backup_records")]
public sealed record BackupRecord(long Seq, string Bucket, string Payload);

[TerraScaleCollection("tiering_records")]
public sealed record TieringRecord(long Seq, string Memo);

[TerraScaleCollection("repl_orders")]
public sealed record ReplOrder(string Code, string Origin, long Amount);

[TerraScaleCollection("webhook_items")]
public sealed record WebhookItem(string Marker, long Seq);

public static class Fixtures
{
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

    public static Article MakeArticle(int index, string authorId, int categories, string? categoryOverride = null)
    {
        var topic = Topics[index % Topics.Length];
        return new Article(
            $"Article {index}: {topic}",
            $"TerraScale benchmark document {index} covering {topic} across cloud regions with predictable latency.",
            categoryOverride ?? $"cat-{index % categories}",
            (index * 37L) % 1000L,
            authorId,
            index % 50,
            index % 5 != 0,
            ((index % 50) + 1) / 10.0);
    }

    public static LargeDoc MakeLargeDoc(string tag, int targetBytes)
    {
        var line = new string('x', 48);
        var sections = new List<LargeSection>();
        var approx = 0;
        var index = 0;
        while (approx < targetBytes)
        {
            var lines = new string[8];
            for (var k = 0; k < lines.Length; k++)
            {
                lines[k] = $"{tag}-{index}-{k}-{line}";
            }
            sections.Add(new LargeSection($"section-{index}", index, lines, new LargeMeta(index % 2 == 0 ? "gru" : "fra", index / 10.0, index % 3 == 0)));
            approx += lines.Sum(static l => l.Length + 3) + 96;
            index++;
        }
        return new LargeDoc("large", tag, sections);
    }

    public static string RandomWord(int length)
    {
        Span<char> chars = stackalloc char[length];
        for (var i = 0; i < length; i++)
        {
            chars[i] = (char)('a' + Random.Shared.Next(26));
        }
        return new string(chars);
    }

    public static CollectionSchemaBuilder AuthorsSchema() =>
        new CollectionSchemaBuilder()
            .StrictSchema()
            .Text("name", required: true, minLength: 1, maxLength: 120)
            .Text("email", required: true, unique: true)
            .Text("region", required: true);

    public static CollectionSchemaBuilder ArticlesSchema() =>
        new CollectionSchemaBuilder()
            .Hybrid()
            .Text("title", required: true, maxLength: 200, searchable: true)
            .Text("body", required: true, maxLength: 2000, searchable: true)
            .Text("category", required: true)
            .Whole("score", required: true, min: 0)
            .Whole("views", defaultValue: "0", min: 0)
            .Bool("published")
            .Real("rating", min: 0, max: 5)
            .Ref("author_id", "authors", OnDeleteAction.Cascade, required: true)
            .Index("by_category_score", "category", "score")
            .Index("by_author", "author_id");

    public static CollectionSchemaBuilder BackupRecordsSchema() =>
        new CollectionSchemaBuilder()
            .StrictSchema()
            .Whole("seq", required: true, min: 0)
            .Text("bucket", required: true)
            .Text("payload", required: true)
            .Index("by_seq", "seq");

    public static CollectionSchemaBuilder TieringRecordsSchema() =>
        new CollectionSchemaBuilder()
            .StrictSchema()
            .Whole("seq", required: true, min: 0)
            .Text("memo", required: true);

    public static CollectionSchemaBuilder ReplOrdersSchema() =>
        new CollectionSchemaBuilder()
            .StrictSchema()
            .Text("code", required: true)
            .Text("origin", required: true)
            .Whole("amount", required: true, min: 0)
            .Index("by_origin", "origin");

    public static CollectionSchemaBuilder EvolveItemsSchema() =>
        new CollectionSchemaBuilder()
            .Hybrid()
            .Text("label", required: true)
            .Whole("seq", required: true, min: 0);

    public static CollectionSchemaBuilder WebhookItemsSchema() =>
        new CollectionSchemaBuilder()
            .StrictSchema()
            .Text("marker", required: true)
            .Whole("seq", required: true, min: 0);
}
