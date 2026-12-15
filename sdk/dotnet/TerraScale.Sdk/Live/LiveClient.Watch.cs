namespace TerraScale.Sdk;

public sealed partial class LiveClient
{
    public LiveQuery<T> Watch<T>(DocumentQuery<T> query, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(query);
        return Watch(query.Collection, query.ToRequest(), name);
    }

    public LiveQuery Watch(DocumentQuery query, string? name = null)
    {
        ArgumentNullException.ThrowIfNull(query);
        return Watch(query.Collection, query.ToRequest(), name);
    }

    internal LiveQuery<T> Watch<T>(CollectionClient<T> collection, QueryRequest request, string? name)
    {
        EnsureSameDatabase(collection.Untyped.Database, "query");
        var spec = LiveSpecs.Rows(collection.Name, request);
        return RegisterRows(
            NameOrNull(name),
            collection.Name,
            spec,
            (resolved, created) => new LiveQuery<T>(this, resolved, collection, created));
    }

    internal LiveQuery Watch(CollectionClient collection, QueryRequest request, string? name)
    {
        EnsureSameDatabase(collection.Database, "query");
        var spec = LiveSpecs.Rows(collection.Name, request);
        return RegisterRows(
            NameOrNull(name),
            collection.Name,
            spec,
            (resolved, created) => new LiveQuery(this, resolved, collection, created));
    }

    private static string? NameOrNull(string? name)
    {
        if (name is not null)
        {
            ArgumentException.ThrowIfNullOrEmpty(name);
        }
        return name;
    }

    private void EnsureSameDatabase(DatabaseClient other, string parameter)
    {
        if (ReferenceEquals(Database, other)
            || (ReferenceEquals(Database.Transport, other.Transport) && string.Equals(Database.Path, other.Path, StringComparison.Ordinal)))
        {
            return;
        }
        throw new ArgumentException(
            "The query belongs to a different database or client than this live session. Open the session with the query's own database.Live().",
            parameter);
    }
}
