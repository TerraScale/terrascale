using System.Text.Json.Nodes;
using TerraScale.Dashboard.Pages.Explorer.Models;

namespace TerraScale.Dashboard.Pages.Explorer.ViewModels;

public static class ExplorerRebase
{
    public static ExplorerPatch Patch(JsonObject original, JsonObject edited)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(edited);
        var set = new JsonObject();
        foreach (var (key, value) in edited)
        {
            if (!original.TryGetPropertyValue(key, out var before) || !JsonNode.DeepEquals(before, value))
            {
                set[key] = value?.DeepClone();
            }
        }

        var unset = original.Select(static pair => pair.Key).Where(key => !edited.ContainsKey(key)).ToArray();
        return new ExplorerPatch(set, unset);
    }

    public static ExplorerRebased Rebase(JsonObject original, JsonObject edited, JsonObject latest)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(edited);
        ArgumentNullException.ThrowIfNull(latest);
        var theirs = new List<string>();
        var yours = new List<string>();
        Paths(original, latest, string.Empty, theirs);
        Paths(original, edited, string.Empty, yours);
        var both = theirs.Where(their => yours.Any(your => Overlaps(their, your))).ToArray();
        return new ExplorerRebased(MergeObject(original, edited, latest), new ExplorerConflictSummary(theirs, yours, both));
    }

    private static JsonObject MergeObject(JsonObject original, JsonObject edited, JsonObject latest)
    {
        var merged = new JsonObject();
        var keys = latest.Select(static pair => pair.Key)
            .Concat(edited.Select(static pair => pair.Key))
            .Concat(original.Select(static pair => pair.Key))
            .Distinct(StringComparer.Ordinal);
        foreach (var key in keys)
        {
            var inOriginal = original.TryGetPropertyValue(key, out var before);
            var inEdited = edited.TryGetPropertyValue(key, out var mine);
            var inLatest = latest.TryGetPropertyValue(key, out var current);
            var mineChanged = inOriginal != inEdited || (inEdited && !JsonNode.DeepEquals(before, mine));
            var theirsChanged = inOriginal != inLatest || (inLatest && !JsonNode.DeepEquals(before, current));
            if (!mineChanged)
            {
                Keep(merged, key, inLatest, current);
            }
            else if (!theirsChanged || !inEdited || mine is not JsonObject mineObject || current is not JsonObject currentObject)
            {
                Keep(merged, key, inEdited, mine);
            }
            else
            {
                merged[key] = MergeObject(before as JsonObject ?? new JsonObject(), mineObject, currentObject);
            }
        }

        return merged;
    }

    private static void Keep(JsonObject target, string key, bool present, JsonNode? value)
    {
        if (present)
        {
            target[key] = value?.DeepClone();
        }
    }

    private static void Paths(JsonNode? before, JsonNode? after, string prefix, List<string> changed)
    {
        if (before is JsonObject from && after is JsonObject to)
        {
            foreach (var key in from.Select(static pair => pair.Key).Concat(to.Select(static pair => pair.Key)).Distinct(StringComparer.Ordinal))
            {
                var path = prefix.Length == 0 ? key : $"{prefix}.{key}";
                var inFrom = from.TryGetPropertyValue(key, out var left);
                var inTo = to.TryGetPropertyValue(key, out var right);
                if (inFrom != inTo)
                {
                    changed.Add(path);
                }
                else
                {
                    Paths(left, right, path, changed);
                }
            }

            return;
        }

        if (!JsonNode.DeepEquals(before, after))
        {
            changed.Add(prefix);
        }
    }

    private static bool Overlaps(string left, string right) =>
        string.Equals(left, right, StringComparison.Ordinal)
        || left.StartsWith($"{right}.", StringComparison.Ordinal)
        || right.StartsWith($"{left}.", StringComparison.Ordinal);
}
