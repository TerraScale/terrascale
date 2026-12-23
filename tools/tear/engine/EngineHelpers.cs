using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using TerraScale.Engine;
using TerraScale.Engine.Live;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;

namespace TerraScale.TearHost;

public interface ITearTest : IAsyncDisposable
{
    string Id { get; }

    int MaxConcurrency { get; }

    void SyncClock(ulong nowNs);

    Task<JsonElement> ChoicesAsync();

    Task<JsonElement> ActAsync(JsonElement action);

    Task<JsonElement[]> ActRoundAsync(IReadOnlyList<JsonElement> actions);

    Task<JsonElement> SettleAsync();

    Task CheckAsync();
}

public static class EngineHelpers
{
    public const string DatabaseKey = "tear";
    public const string CollectionName = "items";

    public static int StepSeed(int seed, int step) => unchecked((seed * 397) ^ (step * 486187739));

    public static readonly string[] Pool = ["d0", "d1", "d2", "d3"];

    public static QueryRequest ItemsQuery() =>
        new(
            Where: null,
            Sort: [new SortSpec("score", SortDirection.Asc), new SortSpec("title", SortDirection.Asc)],
            Limit: 100,
            Offset: 0,
            IncludeTotal: false);

    public static JsonElement ParseElement(string raw)
    {
        using var doc = JsonDocument.Parse(raw);
        return doc.RootElement.Clone();
    }

    public static JsonElement ToElement(JsonNode node) => ParseElement(node.ToJsonString());

    public static JsonObject MakeDoc(string id, int count)
    {
        var doc = new JsonObject
        {
            ["title"] = $"t-{id}-{count}",
            ["score"] = count % 4,
            ["flag"] = count % 2 == 0,
            ["meta"] = new JsonObject
            {
                ["x"] = count,
                ["y"] = id,
            },
        };
        return doc;
    }

    public static async Task CreateItemsCollectionAsync(DocumentEngine engine)
    {
        var request = new CreateCollectionRequest(
            CollectionName,
            CollectionMode.Schema,
            [
                new FieldDefinition("title", FieldType.Text, Required: true, MinLength: 1, MaxLength: 120),
                new FieldDefinition("score", FieldType.Whole, Required: true),
                new FieldDefinition("flag", FieldType.Bool),
                new FieldDefinition("meta", FieldType.Json),
            ],
            [],
            []);
        var outcome = await engine.CreateCollectionAsync(DatabaseKey, request).ConfigureAwait(false);
        _ = RequireCreated(outcome);
    }

    public static CollectionDefinition RequireCreated(CreateCollectionOutcome outcome) => outcome switch
    {
        CollectionDefinition definition => definition,
        CollectionAlreadyExists exists => throw new AssertFailureException("create-collection", $"collection '{exists.Name}' already exists"),
        EngineValidationFailure invalid => throw new AssertFailureException("create-collection", invalid.Message),
        StorageFailure failure => throw new DefectException("create-collection: " + failure.Detail),
    };

    public static StoredDocument RequireStored(WriteDocumentOutcome outcome, string what) => outcome switch
    {
        StoredDocument doc => doc,
        CollectionNotFound missing => throw new AssertFailureException("write-outcome", $"{what}: collection '{missing.Name}' not found"),
        DocumentNotFound missing => throw new AssertFailureException("write-outcome", $"{what}: document '{missing.Id}' not found in '{missing.Collection}'"),
        EngineValidationFailure invalid => throw new AssertFailureException("write-outcome", $"{what}: {invalid.Message}"),
        UniqueConstraintFailure unique => throw new AssertFailureException("write-outcome", $"{what}: unique constraint: {unique.Detail}"),
        ForeignKeyFailure foreign => throw new AssertFailureException("write-outcome", $"{what}: foreign key: {foreign.Detail}"),
        StorageFailure failure => throw new DefectException($"{what}: storage: {failure.Detail}"),
    };

    public static DocumentDeleted RequireDeleted(DeleteDocumentOutcome outcome, string what) => outcome switch
    {
        DocumentDeleted deleted => deleted,
        CollectionNotFound missing => throw new AssertFailureException("delete-outcome", $"{what}: collection '{missing.Name}' not found"),
        DocumentNotFound missing => throw new AssertFailureException("delete-outcome", $"{what}: document '{missing.Id}' not found in '{missing.Collection}'"),
        ForeignKeyFailure foreign => throw new AssertFailureException("delete-outcome", $"{what}: foreign key: {foreign.Detail}"),
        StorageFailure failure => throw new DefectException($"{what}: storage: {failure.Detail}"),
    };

    public static IReadOnlyList<StoredDocument> RequireQuery(QueryDocumentsOutcome outcome, string what) => outcome switch
    {
        QueryResponse response => response.Items,
        CollectionNotFound missing => throw new AssertFailureException("query-outcome", $"{what}: collection '{missing.Name}' not found"),
        EngineValidationFailure invalid => throw new AssertFailureException("query-outcome", $"{what}: {invalid.Message}"),
        StorageFailure failure => throw new DefectException($"{what}: storage: {failure.Detail}"),
    };

    public static async Task<IReadOnlyList<StoredDocument>> QueryItemsAsync(DocumentEngine engine)
    {
        var outcome = await engine.QueryAsync(DatabaseKey, CollectionName, ItemsQuery()).ConfigureAwait(false);
        return RequireQuery(outcome, "query items");
    }

    public static async Task<LiveQuerySnapshot> LiveSnapshotAsync(DocumentEngine engine)
    {
        var specs = new Dictionary<string, LiveQuerySpec>(StringComparer.Ordinal)
        {
            ["q"] = new LiveQuerySpec(CollectionName, Query: ItemsQuery()),
        };
        var outcome = await engine.ExecuteLiveBatchAsync(DatabaseKey, specs).ConfigureAwait(false);
        var batch = outcome switch
        {
            LiveBatchResult result => result,
            DatabaseAbsent => throw new DefectException("live batch: database absent"),
            StorageFailure failure => throw new DefectException("live batch: " + failure.Detail),
        };
        var item = batch.Results["q"];
        return item switch
        {
            LiveQuerySnapshot snapshot => snapshot,
            LiveQueryError error => throw new AssertFailureException("live-batch", $"live query error {error.Code}: {error.Message}"),
        };
    }

    public static LiveQuerySnapshot FullSnapshot(IReadOnlyList<StoredDocument> docs)
    {
        var rows = new LiveRowSnapshot[docs.Count];
        for (var i = 0; i < docs.Count; i++)
        {
            rows[i] = LiveCanonical.ToLiveRow(docs[i]);
        }

        return new LiveQuerySnapshot(LiveCanonical.QueryDigest(null, rows), rows, null);
    }

    public static string CanonicalDoc(StoredDocument doc)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("id", doc.Id);
            writer.WriteString("createdAt", doc.CreatedAt.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture));
            writer.WriteString("updatedAt", doc.UpdatedAt.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture));
            writer.WritePropertyName("data");
            writer.WriteStartObject();
            foreach (var key in doc.Data.Keys.OrderBy(static k => k, StringComparer.Ordinal))
            {
                writer.WritePropertyName(key);
                WriteCanonicalValue(writer, doc.Data[key]);
            }

            writer.WriteEndObject();
            writer.WriteEndObject();
            writer.Flush();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteCanonicalValue(Utf8JsonWriter writer, JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            writer.WriteStartObject();
            foreach (var property in value.EnumerateObject().OrderBy(static p => p.Name, StringComparer.Ordinal))
            {
                writer.WritePropertyName(property.Name);
                WriteCanonicalValue(writer, property.Value);
            }

            writer.WriteEndObject();
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            writer.WriteStartArray();
            foreach (var item in value.EnumerateArray())
            {
                WriteCanonicalValue(writer, item);
            }

            writer.WriteEndArray();
        }
        else
        {
            value.WriteTo(writer);
        }
    }

    public static bool DataEquals(IReadOnlyDictionary<string, JsonElement> left, IReadOnlyDictionary<string, JsonElement> right)
    {
        if (left.Count != right.Count)
        {
            return false;
        }

        foreach (var (key, value) in left)
        {
            if (!right.TryGetValue(key, out var other) || !LiveFieldDiffer.JsonElementDeepEquals(value, other))
            {
                return false;
            }
        }

        return true;
    }

    public static string SnapshotDetail(LiveQuerySnapshot snapshot) =>
        $"count={snapshot.Rows.Count} total={snapshot.Total?.ToString(CultureInfo.InvariantCulture) ?? "null"} digest={snapshot.Digest} ids=[{string.Join(",", snapshot.Rows.Select(static r => r.Id))}]";

    public static void AssertSnapshotsEqual(LiveQuerySnapshot expected, LiveQuerySnapshot observed, string name)
    {
        if (expected.Total != observed.Total)
        {
            throw new AssertFailureException(name, $"total differs: expected {SnapshotDetail(expected)}, observed {SnapshotDetail(observed)}", SnapshotDetail(expected), SnapshotDetail(observed));
        }

        if (expected.Rows.Count != observed.Rows.Count)
        {
            throw new AssertFailureException(name, $"row count differs: expected {SnapshotDetail(expected)}, observed {SnapshotDetail(observed)}", SnapshotDetail(expected), SnapshotDetail(observed));
        }

        for (var i = 0; i < expected.Rows.Count; i++)
        {
            var left = expected.Rows[i];
            var right = observed.Rows[i];
            if (!string.Equals(left.Id, right.Id, StringComparison.Ordinal)
                || !string.Equals(left.Hash, right.Hash, StringComparison.Ordinal)
                || left.CreatedAt != right.CreatedAt
                || left.UpdatedAt != right.UpdatedAt
                || !DataEquals(left.Data, right.Data))
            {
                throw new AssertFailureException(
                    name,
                    $"row {i} differs: expected {left.Id}/{left.Hash}, observed {right.Id}/{right.Hash}; expected {SnapshotDetail(expected)}, observed {SnapshotDetail(observed)}",
                    SnapshotDetail(expected),
                    SnapshotDetail(observed));
            }
        }

        if (!string.Equals(expected.Digest, observed.Digest, StringComparison.Ordinal))
        {
            throw new AssertFailureException(name, $"digest differs: expected {SnapshotDetail(expected)}, observed {SnapshotDetail(observed)}", expected.Digest, observed.Digest);
        }
    }

    public static JsonObject SnapshotJson(LiveQuerySnapshot snapshot)
    {
        var ids = new JsonArray();
        for (var i = 0; i < snapshot.Rows.Count; i++)
        {
            ids.Add(snapshot.Rows[i].Id);
        }

        return new JsonObject
        {
            ["count"] = snapshot.Rows.Count,
            ["ids"] = ids,
            ["digest"] = snapshot.Digest,
        };
    }

    public static async Task DeleteDirectoryAsync(string path)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                Directory.Delete(path, recursive: true);
                return;
            }
            catch (DirectoryNotFoundException)
            {
                return;
            }
            catch (Exception ex) when (attempt < 5 && ex is IOException or UnauthorizedAccessException)
            {
                await Task.Delay(50).ConfigureAwait(false);
            }
        }
    }

    public static async Task PrepareDirectoryAsync(string path)
    {
        await DeleteDirectoryAsync(path).ConfigureAwait(false);
        Directory.CreateDirectory(path);
    }
}
