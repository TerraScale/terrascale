using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;

namespace TerraScale.Server.Features.Analytics;

public sealed record NodeStop(string Node, string Region, long StoppedAt, long PublishedThrough);

public readonly union NodeStopsOutcome(IReadOnlyDictionary<string, NodeStop>, AnalyticsStorageFailure);

public sealed partial class AnalyticsRollupStore
{
    public const string StopsCollection = "analytics_stops";

    private volatile bool _stopCleared;

    public bool StopCleared => _stopCleared;

    public async ValueTask<AnalyticsStorageFailure?> ClearStopAsync(CancellationToken cancellationToken)
    {
        var failure = await DeleteAsync(StopsCollection, DocumentNode(config.Node), cancellationToken);
        _stopCleared = failure is null;
        return failure;
    }

    public async ValueTask<AnalyticsStorageFailure?> WriteStopAsync(long stoppedAt, long publishedThrough, CancellationToken cancellationToken)
    {
        var created = await engine.CreateCollectionAsync(Db, StopsDefinition(), cancellationToken);
        AnalyticsStorageFailure? missing = created switch
        {
            CollectionDefinition => null,
            CollectionAlreadyExists => null,
            EngineValidationFailure v => new AnalyticsStorageFailure($"Invalid {StopsCollection} schema: {v.Message}"),
            StorageFailure s => new AnalyticsStorageFailure(s.Detail),
        };
        if (missing is { } createFailure)
        {
            return createFailure;
        }

        var payload = Build(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("node_id", config.Node);
            writer.WriteString("region", config.Region);
            writer.WriteNumber("stopped_at", stoppedAt);
            writer.WriteNumber("published_through", publishedThrough);
            writer.WriteEndObject();
        });
        var written = await engine.UpsertDocumentAsync(Db, StopsCollection, DocumentNode(config.Node), payload, cancellationToken);
        _stopCleared = false;
        return written switch
        {
            StoredDocument => null,
            CollectionNotFound nf => new AnalyticsStorageFailure($"Collection '{nf.Name}' is missing."),
            DocumentNotFound dnf => new AnalyticsStorageFailure($"Stop record '{dnf.Id}' vanished."),
            EngineValidationFailure v => new AnalyticsStorageFailure(v.Message),
            UniqueConstraintFailure u => new AnalyticsStorageFailure(u.Detail),
            ForeignKeyFailure fk => new AnalyticsStorageFailure(fk.Detail),
            StorageFailure s => new AnalyticsStorageFailure(s.Detail),
        };
    }

    public async ValueTask<NodeStopsOutcome> ReadStopsAsync(CancellationToken cancellationToken)
    {
        var listed = await engine.QueryAsync(Db, StopsCollection, new QueryRequest(Sort: [new SortSpec("id")], Limit: PageSize, IncludeTotal: false), cancellationToken);
        return listed switch
        {
            QueryResponse response => ToStops(response.Items),
            CollectionNotFound => new Dictionary<string, NodeStop>(StringComparer.Ordinal),
            EngineValidationFailure v => new AnalyticsStorageFailure(v.Message),
            StorageFailure s => new AnalyticsStorageFailure(s.Detail),
        };
    }

    private async ValueTask<AnalyticsStorageFailure?> DeleteAsync(string collection, string id, CancellationToken cancellationToken)
    {
        var deleted = await engine.DeleteDocumentAsync(Db, collection, id, cancellationToken);
        return deleted switch
        {
            DocumentDeleted => null,
            DocumentNotFound => null,
            CollectionNotFound => null,
            ForeignKeyFailure fk => new AnalyticsStorageFailure(fk.Detail),
            StorageFailure s => new AnalyticsStorageFailure(s.Detail),
        };
    }

    private static Dictionary<string, NodeStop> ToStops(IReadOnlyList<StoredDocument> items)
    {
        var stops = new Dictionary<string, NodeStop>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            if (Text(item.Data, "node_id") is { } node)
            {
                stops[node] = new NodeStop(node, Text(item.Data, "region") ?? string.Empty, Number(item.Data, "stopped_at"), Number(item.Data, "published_through"));
            }
        }

        return stops;
    }

    private static CreateCollectionRequest StopsDefinition() => new(
        StopsCollection,
        CollectionMode.Schema,
        [
            new FieldDefinition("node_id", FieldType.Text, Required: true),
            new FieldDefinition("region", FieldType.Text, Required: true),
            new FieldDefinition("stopped_at", FieldType.Whole, Required: true),
            new FieldDefinition("published_through", FieldType.Whole, Required: true),
        ]);
}
