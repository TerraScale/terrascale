using System.Text.Json;

namespace TerraScale.Engine.Live;

public static class LiveFieldDiffer
{
    public const int MaxObjectDepth = 16;

    private const string DataSegment = "data";
    private const string CreatedAtSegment = "createdAt";
    private const string UpdatedAtSegment = "updatedAt";

    public static IReadOnlyList<LiveFieldOp> DiffRow(LiveRowSnapshot previous, LiveRowSnapshot next)
    {
        var ops = new List<LiveFieldOp>();
        if (previous.CreatedAt.UtcTicks != next.CreatedAt.UtcTicks)
        {
            ops.Add(new LiveFieldSet([CreatedAtSegment], JsonSerializer.SerializeToElement(next.CreatedAt, EngineJson.Options)));
        }

        if (previous.UpdatedAt.UtcTicks != next.UpdatedAt.UtcTicks)
        {
            ops.Add(new LiveFieldSet([UpdatedAtSegment], JsonSerializer.SerializeToElement(next.UpdatedAt, EngineJson.Options)));
        }

        DiffFields(previous.Data, next.Data, [DataSegment], 0, ops);
        return ops;
    }

    public static bool JsonElementDeepEquals(JsonElement left, JsonElement right)
    {
        if (left.ValueKind != right.ValueKind)
        {
            return false;
        }

        switch (left.ValueKind)
        {
            case JsonValueKind.Object:
                return ObjectEquals(left, right);
            case JsonValueKind.Array:
                return ArrayEquals(left, right);
            case JsonValueKind.String:
                return string.Equals(left.GetString(), right.GetString(), StringComparison.Ordinal);
            case JsonValueKind.Number:
                return string.Equals(left.GetRawText(), right.GetRawText(), StringComparison.Ordinal);
            case JsonValueKind.True:
            case JsonValueKind.False:
            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
                return true;
        }

        return false;
    }

    private static void DiffFields(
        IReadOnlyDictionary<string, JsonElement> previous,
        IReadOnlyDictionary<string, JsonElement> next,
        string[] path,
        int depth,
        List<LiveFieldOp> ops)
    {
        foreach (var key in SortedUnion(previous.Keys, next.Keys))
        {
            var hadPrevious = previous.TryGetValue(key, out var before);
            var hasNext = next.TryGetValue(key, out var after);
            var fieldPath = Append(path, key);
            if (!hasNext)
            {
                ops.Add(new LiveFieldUnset(fieldPath));
            }
            else if (!hadPrevious)
            {
                ops.Add(new LiveFieldSet(fieldPath, after));
            }
            else
            {
                DiffValue(before, after, fieldPath, depth, ops);
            }
        }
    }

    private static void DiffValue(JsonElement previous, JsonElement next, string[] path, int depth, List<LiveFieldOp> ops)
    {
        if (previous.ValueKind == JsonValueKind.Object && next.ValueKind == JsonValueKind.Object && depth < MaxObjectDepth)
        {
            DiffFields(ToFields(previous), ToFields(next), path, depth + 1, ops);
            return;
        }

        if (!JsonElementDeepEquals(previous, next))
        {
            ops.Add(new LiveFieldSet(path, next));
        }
    }

    private static bool ObjectEquals(JsonElement left, JsonElement right)
    {
        var leftFields = ToFields(left);
        var rightFields = ToFields(right);
        if (leftFields.Count != rightFields.Count)
        {
            return false;
        }

        foreach (var (key, value) in leftFields)
        {
            if (!rightFields.TryGetValue(key, out var other) || !JsonElementDeepEquals(value, other))
            {
                return false;
            }
        }

        return true;
    }

    private static bool ArrayEquals(JsonElement left, JsonElement right)
    {
        if (left.GetArrayLength() != right.GetArrayLength())
        {
            return false;
        }

        using var leftItems = left.EnumerateArray();
        using var rightItems = right.EnumerateArray();
        while (leftItems.MoveNext() && rightItems.MoveNext())
        {
            if (!JsonElementDeepEquals(leftItems.Current, rightItems.Current))
            {
                return false;
            }
        }

        return true;
    }

    private static Dictionary<string, JsonElement> ToFields(JsonElement element)
    {
        var fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in element.EnumerateObject())
        {
            fields[property.Name] = property.Value;
        }

        return fields;
    }

    private static string[] SortedUnion(IEnumerable<string> left, IEnumerable<string> right)
    {
        var keys = new HashSet<string>(left, StringComparer.Ordinal);
        keys.UnionWith(right);
        var sorted = new string[keys.Count];
        keys.CopyTo(sorted);
        Array.Sort(sorted, StringComparer.Ordinal);
        return sorted;
    }

    private static string[] Append(string[] path, string segment)
    {
        var next = new string[path.Length + 1];
        path.CopyTo(next, 0);
        next[^1] = segment;
        return next;
    }
}
