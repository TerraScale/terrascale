namespace TerraScale.Engine.Schema;

public readonly record struct CollectionCircle(IReadOnlyList<string> Names);

public readonly union OrderCollectionsOutcome(IReadOnlyList<CreateCollectionRequest>, CollectionCircle);

public static class CollectionOrder
{
    public static OrderCollectionsOutcome TargetsFirst(IReadOnlyList<CreateCollectionRequest> collections)
    {
        ArgumentNullException.ThrowIfNull(collections);
        var waiting = collections.Select(static collection => collection.Name).ToHashSet(StringComparer.Ordinal);
        var left = collections.ToList();
        var ordered = new List<CreateCollectionRequest>(collections.Count);
        while (left.Count > 0)
        {
            var before = left.Count;
            left.RemoveAll(collection =>
            {
                if (Targets(collection).Any(waiting.Contains))
                {
                    return false;
                }

                ordered.Add(collection);
                waiting.Remove(collection.Name);
                return true;
            });
            if (left.Count == before)
            {
                return new CollectionCircle(WithoutFollowers(left));
            }
        }

        return ordered;
    }

    private static IReadOnlyList<string> WithoutFollowers(List<CreateCollectionRequest> left)
    {
        while (true)
        {
            var named = left.SelectMany(Targets).ToHashSet(StringComparer.Ordinal);
            if (left.RemoveAll(collection => !named.Contains(collection.Name)) == 0)
            {
                return [.. left.Select(static collection => collection.Name).Order(StringComparer.Ordinal)];
            }
        }
    }

    private static IEnumerable<string> Targets(CreateCollectionRequest collection) =>
        (collection.Fields ?? [])
            .Select(static field => field?.RefCollection)
            .OfType<string>()
            .Where(target => !string.Equals(target, collection.Name, StringComparison.Ordinal));
}
