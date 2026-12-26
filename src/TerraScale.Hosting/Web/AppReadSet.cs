using TerraScale.Engine.Replication;

namespace TerraScale.Hosting;

public sealed class AppReadSet
{
    private readonly Dictionary<string, HashSet<string>?> _collections;

    private AppReadSet(string databaseKey, Dictionary<string, HashSet<string>?> collections)
    {
        DatabaseKey = databaseKey;
        _collections = collections;
    }

    public static AppReadSet None { get; } = new("", new(StringComparer.Ordinal));

    public string DatabaseKey { get; }

    internal static AppReadSet From(string databaseKey, IReadOnlyList<AppQuery> queries)
    {
        var collections = new Dictionary<string, HashSet<string>?>(StringComparer.Ordinal);
        foreach (var query in queries)
        {
            if (query.Id is { } id)
            {
                if (!collections.TryGetValue(query.Collection, out var ids))
                {
                    collections[query.Collection] = new HashSet<string>(StringComparer.Ordinal) { id };
                }
                else
                {
                    ids?.Add(id);
                }
            }
            else
            {
                collections[query.Collection] = null;
            }
        }
        return new AppReadSet(databaseKey, collections);
    }

    internal bool Affected(AppChangeSet changes)
    {
        if (_collections.Count == 0 || !string.Equals(DatabaseKey, changes.DatabaseKey, StringComparison.Ordinal))
        {
            return false;
        }
        if (changes.Everything)
        {
            return true;
        }
        foreach (var (collection, read) in _collections)
        {
            if (!changes.Collections.TryGetValue(collection, out var written))
            {
                continue;
            }
            if (read is null || written is null || read.Overlaps(written))
            {
                return true;
            }
        }
        return false;
    }
}

internal sealed class AppChangeSet
{
    private const int MaxIds = 256;
    private static readonly Dictionary<string, HashSet<string>?> NoCollections = new(StringComparer.Ordinal);

    private AppChangeSet(string databaseKey, bool everything, Dictionary<string, HashSet<string>?> collections)
    {
        DatabaseKey = databaseKey;
        Everything = everything;
        Collections = collections;
    }

    public string DatabaseKey { get; }

    public bool Everything { get; }

    public IReadOnlyDictionary<string, HashSet<string>?> Collections { get; }

    public static AppChangeSet All(string databaseKey) => new(databaseKey, true, NoCollections);

    public static AppChangeSet From(CommittedOpBatch batch)
    {
        var collections = new Dictionary<string, HashSet<string>?>(StringComparer.Ordinal);
        foreach (var entry in batch.Entries)
        {
            if (batch.SeqsChangingOtherRows.Contains(entry.Seq))
            {
                return All(batch.DatabaseKey);
            }
            switch (entry.Kind)
            {
                case OpLogKinds.DocumentInsert or OpLogKinds.DocumentUpdate or OpLogKinds.DocumentUpsert when entry.DocId is { } id:
                    if (!collections.TryGetValue(entry.Collection, out var ids))
                    {
                        collections[entry.Collection] = new HashSet<string>(StringComparer.Ordinal) { id };
                    }
                    else if (ids is not null)
                    {
                        ids.Add(id);
                        if (ids.Count > MaxIds)
                        {
                            collections[entry.Collection] = null;
                        }
                    }
                    break;
                case OpLogKinds.CollectionCreate or OpLogKinds.CollectionAddField or OpLogKinds.CollectionAddRelation
                    or OpLogKinds.CollectionDescriptionSet
                    or OpLogKinds.CollectionDropField or OpLogKinds.CollectionDropRelation
                    or OpLogKinds.IndexCreate or OpLogKinds.IndexDrop or CommittedOpBatch.CollectionInvalidated:
                    collections[entry.Collection] = null;
                    break;
                default:
                    return All(batch.DatabaseKey);
            }
        }
        return new AppChangeSet(batch.DatabaseKey, false, collections);
    }
}
