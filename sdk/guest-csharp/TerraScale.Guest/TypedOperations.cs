using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace TerraScale.Guest;

public sealed record VectorMatch(string Id, double Score);
public sealed record VectorMatches(IReadOnlyList<VectorMatch> Items);
public sealed record CountMetric(long Count);
public readonly union CountResult(CountMetric, HostError);
public readonly union VectorResult(VectorMatches, HostError);

public sealed partial class DbClient
{
    public BulkInsertResult BulkInsert<T>(string collection, T[] items, JsonTypeInfo<T[]> type) =>
        BulkInsert(collection, w => JsonSerializer.Serialize(w, items, type));

    public BulkCountResult BulkUpdate<T>(string collection, DbFilter where, T patch, JsonTypeInfo<T> type) =>
        BulkUpdate(collection, where, w => JsonSerializer.Serialize(w, patch, type));

    public QueryResult Search(string collection, string query, int limit = 20) =>
        Search(collection, w =>
        {
            w.WriteString("query", query);
            w.WriteNumber("limit", limit);
        }) switch
        {
            HostError error => error,
            JsonElement result => ParsePage(result),
        };

    public CountResult Count(string collection) =>
        Aggregate(collection, w =>
        {
            w.WriteStartArray("metrics");
            w.WriteStartObject();
            w.WriteString("function", "Count");
            w.WriteString("as", "count");
            w.WriteEndObject();
            w.WriteEndArray();
        }) switch
        {
            HostError error => error,
            JsonElement result => ReadCount(result),
        };

    static CountResult ReadCount(JsonElement result)
    {
        var rows = GuestJson.GetElement(result, "rows");
        if (rows.ValueKind != JsonValueKind.Array) return HostError.Internal("Invalid aggregate response.");
        if (rows.GetArrayLength() == 0) return new CountMetric(0);
        return long.TryParse(GuestJson.GetElement(rows[0], "count").ToString(), out var count)
            ? new CountMetric(count) : HostError.Internal("Invalid count metric.");
    }

    public VectorResult VectorSearch(string collection, string field, IReadOnlyList<double> vector, int limit = 10) =>
        VectorSearch(collection, w =>
        {
            w.WriteString("field", field);
            w.WriteNumber("limit", limit);
            w.WriteStartArray("vector");
            foreach (var value in vector) w.WriteNumberValue(value);
            w.WriteEndArray();
        }) switch
        {
            HostError error => error,
            JsonElement result => Matches(result),
        };

    static VectorResult Matches(JsonElement result)
    {
        var hits = GuestJson.GetElement(result, "items");
        if (hits.ValueKind != JsonValueKind.Array) return HostError.Internal("Invalid vector response.");
        var items = new List<VectorMatch>();
        foreach (var row in hits.EnumerateArray())
            items.Add(new VectorMatch(GuestJson.GetString(row, "id"), row.GetProperty("score").GetDouble()));
        return new VectorMatches(items);
    }
}

public static partial class Apps
{
    public static HostRawResult Call<T>(string app, string export, T input, JsonTypeInfo<T> type) =>
        Call(app, export, JsonValue.Custom(w => JsonSerializer.Serialize(w, input, type)));
}

public static partial class AppRuntime
{
    public static int RunDescribeManifest<T>(T description, JsonTypeInfo<T> type) =>
        RunDescribeManifest(w => JsonSerializer.Serialize(w, description, type));

    public static int RunTool<T, TResult>(JsonTypeInfo<T> input, JsonTypeInfo<TResult> output, Func<T, TResult> handler) =>
        RunGuarded(frame =>
        {
            var payload = GuestJson.GetElement(frame.Meta, "payload");
            if (GuestJson.Deserialize(payload, input) is not T value)
                return GuestAbi.Fail("Invalid tool input.");
            var result = handler(value);
            return Reply(w =>
            {
                w.WriteStartObject();
                w.WritePropertyName("result");
                JsonSerializer.Serialize(w, result, output);
                w.WriteEndObject();
            });
        });

    public static int RunJob<T>(JsonTypeInfo<T> type, Func<T, BackgroundOutcome> handler) =>
        RunJob(meta => GuestJson.Deserialize(GuestJson.GetElement(meta, "payload"), type) is T value
            ? handler(value) : new BackgroundFailure("Invalid job input."));
}
