using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Analytics;

public sealed record NodeWatermark(string Node, string Region, long PublishedThrough, long DaysPublishedThrough);

public sealed record RollupDocument(string Node, string Region, long BucketEpoch, IReadOnlyList<RollupCell> Cells);

public readonly record struct RollupsPublished(IReadOnlyList<ClosedRollup> Settled, int ProjectsGone);

public readonly union WatermarksOutcome(IReadOnlyDictionary<string, NodeWatermark>, AnalyticsStorageFailure);

public readonly union RollupDocumentsOutcome(IReadOnlyList<RollupDocument>, AnalyticsStorageFailure);

public readonly union RollupPublishOutcome(RollupsPublished, AnalyticsStorageFailure);

public sealed partial class AnalyticsRollupStore(DocumentEngine engine, AnalyticsConfig config, MetricsAggregator aggregator)
    : IServerInitializer, IDisposable
{
    public const string RollupsCollection = "analytics_rollups";

    public const string NodesCollection = "analytics_nodes";

    private const string Db = SystemStore.SystemDb;

    private const int PageSize = 1000;

    private const int TransactionSize = 100;

    private IDisposable? _remoteListener;

    int IServerInitializer.Order => 30;

    async ValueTask<StartupOutcome> IServerInitializer.InitializeServerAsync(CancellationToken cancellationToken)
    {
        foreach (var request in (CreateCollectionRequest[])[RollupsDefinition(), NodesDefinition()])
        {
            var created = await engine.CreateCollectionAsync(Db, request, cancellationToken);
            StartupOutcome? failed = created switch
            {
                CollectionDefinition => null,
                CollectionAlreadyExists => null,
                EngineValidationFailure v => new StartupFailed("Analytics", $"Invalid {request.Name} schema: {v.Message}"),
                StorageFailure s => new StartupFailed("Analytics", s.Detail),
            };
            if (failed is { } failure)
            {
                return failure;
            }
        }

        _remoteListener ??= engine.AddRemoteApplyListener(OnRemoteApplied);
        return new StartupReady();
    }

    public void Dispose() => _remoteListener?.Dispose();

    public static string DocumentNode(string node) =>
        Identifiers.IsValidDocumentId(node) && node.Length <= 64 && !node.Contains('_', StringComparison.Ordinal)
            ? node
            : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(node)))[..32];

    public static string RollupId(string projectId, long step, long bucketEpoch, string node) =>
        step == AnalyticsStore.DayStep
            ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{projectId}_d{bucketEpoch}_{DocumentNode(node)}")
            : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{projectId}_{bucketEpoch}_{DocumentNode(node)}");

    public async ValueTask<RollupPublishOutcome> PublishAsync(IReadOnlyList<ClosedRollup> hours, CancellationToken cancellationToken)
    {
        var settled = new List<ClosedRollup>(hours.Count);
        var gone = 0;
        for (var offset = 0; offset < hours.Count; offset += TransactionSize)
        {
            var batch = hours.Skip(offset).Take(TransactionSize).ToArray();
            var operations = batch
                .Select(hour => new TransactionOperation(TransactionOpKind.Upsert, RollupsCollection, RollupId(hour.ProjectId, hour.Step, hour.BucketEpoch, config.Node), Payload(hour)))
                .ToArray();
            var committed = await engine.ExecuteTransactionAsync(Db, new TransactionRequest(operations), cancellationToken);
            (int Gone, string? Failure) outcome = committed switch
            {
                TransactionResponse => (0, null),
                ForeignKeyFailure => await PublishEachAsync(batch, cancellationToken),
                CollectionNotFound nf => (0, $"Collection '{nf.Name}' is missing."),
                DocumentNotFound dnf => (0, $"Rollup '{dnf.Id}' vanished during publish."),
                EngineValidationFailure v => (0, v.Message),
                UniqueConstraintFailure u => (0, u.Detail),
                StorageFailure s => (0, s.Detail),
            };
            if (outcome.Failure is { } failure)
            {
                return settled.Count == 0
                    ? new AnalyticsStorageFailure(failure)
                    : new RollupsPublished(settled, gone);
            }

            settled.AddRange(batch);
            gone += outcome.Gone;
        }

        return new RollupsPublished(settled, gone);
    }

    private async ValueTask<(int Gone, string? Failure)> PublishEachAsync(ClosedRollup[] batch, CancellationToken cancellationToken)
    {
        var gone = 0;
        foreach (var hour in batch)
        {
            var upserted = await engine.UpsertDocumentAsync(Db, RollupsCollection, RollupId(hour.ProjectId, hour.Step, hour.BucketEpoch, config.Node), Payload(hour), cancellationToken);
            var failure = upserted switch
            {
                StoredDocument => null,
                ForeignKeyFailure => await ProjectGoneAsync(hour.ProjectId, cancellationToken) ? null : $"Project '{hour.ProjectId}' rejected rollup {hour.BucketEpoch}.",
                CollectionNotFound nf => $"Collection '{nf.Name}' is missing.",
                DocumentNotFound dnf => $"Rollup '{dnf.Id}' vanished during publish.",
                EngineValidationFailure v => v.Message,
                UniqueConstraintFailure u => u.Detail,
                StorageFailure s => s.Detail,
            };
            if (failure is not null)
            {
                return (gone, failure);
            }

            if (upserted is not StoredDocument)
            {
                gone++;
            }
        }

        return (gone, null);
    }

    private async ValueTask<bool> ProjectGoneAsync(string projectId, CancellationToken cancellationToken) =>
        await engine.GetDocumentAsync(Db, "projects", projectId, cancellationToken: cancellationToken) switch
        {
            DocumentNotFound => true,
            EngineValidationFailure => true,
            StoredDocument => false,
            CollectionNotFound => false,
            StorageFailure => false,
        };

    public async ValueTask<AnalyticsStorageFailure?> WriteWatermarkAsync(long publishedThrough, long daysPublishedThrough, CancellationToken cancellationToken)
    {
        var payload = Build(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("node_id", config.Node);
            writer.WriteString("region", config.Region);
            writer.WriteNumber("published_through", publishedThrough);
            writer.WriteNumber("days_published_through", daysPublishedThrough);
            writer.WriteEndObject();
        });
        var written = await engine.UpsertDocumentAsync(Db, NodesCollection, DocumentNode(config.Node), payload, cancellationToken);
        return written switch
        {
            StoredDocument => null,
            CollectionNotFound nf => new AnalyticsStorageFailure($"Collection '{nf.Name}' is missing."),
            DocumentNotFound dnf => new AnalyticsStorageFailure($"Watermark '{dnf.Id}' vanished."),
            EngineValidationFailure v => new AnalyticsStorageFailure(v.Message),
            UniqueConstraintFailure u => new AnalyticsStorageFailure(u.Detail),
            ForeignKeyFailure fk => new AnalyticsStorageFailure(fk.Detail),
            StorageFailure s => new AnalyticsStorageFailure(s.Detail),
        };
    }

    public async ValueTask<WatermarksOutcome> ReadWatermarksAsync(CancellationToken cancellationToken)
    {
        var listed = await engine.QueryAsync(Db, NodesCollection, new QueryRequest(Sort: [new SortSpec("id")], Limit: PageSize, IncludeTotal: false), cancellationToken);
        return listed switch
        {
            QueryResponse response => ToWatermarks(response.Items),
            CollectionNotFound => new Dictionary<string, NodeWatermark>(StringComparer.Ordinal),
            EngineValidationFailure v => new AnalyticsStorageFailure(v.Message),
            StorageFailure s => new AnalyticsStorageFailure(s.Detail),
        };
    }

    public async ValueTask<RollupDocumentsOutcome> ReadRollupsAsync(string projectId, long step, long fromEpoch, long toEpoch, string? node, CancellationToken cancellationToken)
    {
        var documents = new List<RollupDocument>();
        if (fromEpoch >= toEpoch)
        {
            return documents;
        }

        var after = string.Empty;
        while (true)
        {
            List<FilterNode> filters =
            [
                new FilterNode(FilterOperator.Eq, "project_id", Json(projectId)),
                new FilterNode(FilterOperator.Eq, "step", Json(step)),
                new FilterNode(FilterOperator.Gte, "bucket", Json(fromEpoch)),
                new FilterNode(FilterOperator.Lt, "bucket", Json(toEpoch)),
                new FilterNode(FilterOperator.Gt, "id", Json(after)),
            ];
            if (node is not null)
            {
                filters.Add(new FilterNode(FilterOperator.Eq, "node_id", Json(node)));
            }

            var listed = await engine.QueryAsync(
                Db,
                RollupsCollection,
                new QueryRequest(
                    Where: new FilterNode(FilterOperator.And, Children: filters),
                    Sort: [new SortSpec("id")],
                    Limit: PageSize,
                    IncludeTotal: false),
                cancellationToken);
            var (items, failure) = listed switch
            {
                QueryResponse response => (response.Items, (AnalyticsStorageFailure?)null),
                CollectionNotFound => ([], null),
                EngineValidationFailure v => ([], new AnalyticsStorageFailure(v.Message)),
                StorageFailure s => ((IReadOnlyList<StoredDocument>)[], new AnalyticsStorageFailure(s.Detail)),
            };
            if (failure is { } readFailure)
            {
                return readFailure;
            }

            foreach (var item in items)
            {
                if (ToRollup(item) is { } rollup)
                {
                    documents.Add(rollup);
                }
            }

            if (items.Count < PageSize)
            {
                return documents;
            }

            after = items[^1].Id;
        }
    }

    private void OnRemoteApplied(CommittedOpBatch batch)
    {
        if (!string.Equals(batch.DatabaseKey, Db, StringComparison.Ordinal))
        {
            return;
        }

        HashSet<string>? projects = null;
        foreach (var entry in batch.Entries)
        {
            if (string.Equals(entry.Collection, RollupsCollection, StringComparison.Ordinal)
                && entry.DocId is { } id
                && id.IndexOf('_', StringComparison.Ordinal) is > 0 and var cut)
            {
                (projects ??= new HashSet<string>(StringComparer.Ordinal)).Add(id[..cut]);
            }
        }

        if (projects is not null)
        {
            aggregator.NotifyFlushed(projects);
        }
    }

    private static Dictionary<string, NodeWatermark> ToWatermarks(IReadOnlyList<StoredDocument> items)
    {
        var watermarks = new Dictionary<string, NodeWatermark>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            if (Text(item.Data, "node_id") is { } node)
            {
                watermarks[node] = new NodeWatermark(node, Text(item.Data, "region") ?? string.Empty, Number(item.Data, "published_through"), Number(item.Data, "days_published_through"));
            }
        }

        return watermarks;
    }

    private static RollupDocument? ToRollup(StoredDocument item)
    {
        if (Text(item.Data, "node_id") is not { } node
            || !item.Data.TryGetValue("cells", out var cells)
            || cells.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var parsed = new List<RollupCell>(cells.GetArrayLength());
        foreach (var cell in cells.EnumerateArray())
        {
            if (ToCell(cell) is { } decoded)
            {
                parsed.Add(decoded);
            }
        }

        return new RollupDocument(node, Text(item.Data, "region") ?? string.Empty, Number(item.Data, "bucket"), parsed);
    }

    private static RollupCell? ToCell(JsonElement cell)
    {
        if (cell.ValueKind != JsonValueKind.Array || cell.GetArrayLength() < 2 + RollupValues.Required)
        {
            return null;
        }

        var database = cell[0].ValueKind == JsonValueKind.String ? cell[0].GetString() ?? string.Empty : string.Empty;
        var group = cell[1].ValueKind == JsonValueKind.String ? cell[1].GetString() ?? EndpointGroups.Other : EndpointGroups.Other;
        var values = new long[cell.GetArrayLength() - 2];
        for (var i = 0; i < values.Length; i++)
        {
            var element = cell[i + 2];
            values[i] = element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out var value) ? value : 0;
        }

        return RollupValues.ToTotals(values) is { } totals ? new RollupCell(database, group, totals) : null;
    }

    private JsonElement Payload(ClosedRollup hour) =>
        Build(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("project_id", hour.ProjectId);
            writer.WriteString("node_id", config.Node);
            writer.WriteString("region", config.Region);
            writer.WriteNumber("step", hour.Step);
            writer.WriteNumber("bucket", hour.BucketEpoch);
            writer.WriteStartArray("cells");
            foreach (var cell in hour.Cells)
            {
                writer.WriteStartArray();
                writer.WriteStringValue(cell.Database);
                writer.WriteStringValue(cell.EndpointGroup);
                var values = RollupValues.FromTotals(cell.Totals);
                var length = values.Length;
                while (length > RollupValues.Required && values[length - 1] == 0)
                {
                    length--;
                }

                for (var i = 0; i < length; i++)
                {
                    writer.WriteNumberValue(values[i]);
                }

                writer.WriteEndArray();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        });

    private static CreateCollectionRequest RollupsDefinition() => new(
        RollupsCollection,
        CollectionMode.Schema,
        [
            new FieldDefinition("project_id", FieldType.Ref, Required: true, RefCollection: "projects", OnDelete: OnDeleteAction.Cascade),
            new FieldDefinition("node_id", FieldType.Text, Required: true),
            new FieldDefinition("region", FieldType.Text, Required: true),
            new FieldDefinition("step", FieldType.Whole, Required: true),
            new FieldDefinition("bucket", FieldType.Whole, Required: true),
            new FieldDefinition("cells", FieldType.Json, Required: true),
        ],
        [
            new IndexDefinition("analytics_rollups_project_bucket", ["project_id", "step", "bucket"]),
            new IndexDefinition("analytics_rollups_node_bucket", ["node_id", "bucket"]),
        ]);

    private static CreateCollectionRequest NodesDefinition() => new(
        NodesCollection,
        CollectionMode.Schema,
        [
            new FieldDefinition("node_id", FieldType.Text, Required: true),
            new FieldDefinition("region", FieldType.Text, Required: true),
            new FieldDefinition("published_through", FieldType.Whole, Required: true),
            new FieldDefinition("days_published_through", FieldType.Whole, Required: true),
        ]);

    private static string? Text(IReadOnlyDictionary<string, JsonElement> data, string field) =>
        data.TryGetValue(field, out var element) && element.ValueKind == JsonValueKind.String ? element.GetString() : null;

    private static long Number(IReadOnlyDictionary<string, JsonElement> data, string field) =>
        data.TryGetValue(field, out var element) && element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out var value) ? value : 0;

    private static JsonElement Json(string value) => Build(writer => writer.WriteStringValue(value));

    private static JsonElement Json(long value) => Build(writer => writer.WriteNumberValue(value));

    private static JsonElement Build(Action<Utf8JsonWriter> write)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            write(writer);
        }

        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }
}
