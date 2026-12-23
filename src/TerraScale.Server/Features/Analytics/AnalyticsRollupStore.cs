using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Replication;
using TerraScale.Engine.Schema;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Analytics;

public sealed record NodeWatermark(string Node, string Region, long PublishedThrough, long DaysPublishedThrough, long? StoppedAt = null);

public sealed record RollupDocument(string Node, string Region, long BucketEpoch, IReadOnlyList<RollupCell> Cells, long Part = 0, long Parts = 1);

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
        _remoteListener ??= engine.AddRemoteApplyListener(OnRemoteApplied);
        await ClearStopAsync(cancellationToken);
        return new StartupReady();
    }

    public async ValueTask<AnalyticsStorageFailure?> EnsureCollectionsAsync(CancellationToken cancellationToken)
    {
        foreach (var request in (CreateCollectionRequest[])[RollupsDefinition(), NodesDefinition()])
        {
            var created = await engine.CreateCollectionAsync(Db, request, cancellationToken);
            AnalyticsStorageFailure? failed = created switch
            {
                CollectionDefinition => null,
                CollectionAlreadyExists => null,
                EngineValidationFailure v => new AnalyticsStorageFailure($"Invalid {request.Name} schema: {v.Message}"),
                StorageFailure s => new AnalyticsStorageFailure(s.Detail),
            };
            if (failed is { } failure)
            {
                return failure;
            }
        }

        foreach (var field in PartFields)
        {
            if (await AddMissingFieldAsync(field, cancellationToken) is { } failure)
            {
                return failure;
            }
        }

        return null;
    }

    private async ValueTask<AnalyticsStorageFailure?> AddMissingFieldAsync(FieldDefinition field, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            var current = await engine.GetCollectionAsync(Db, RollupsCollection, cancellationToken);
            var present = current switch
            {
                CollectionDefinition definition => (bool?)definition.Fields.Any(existing => string.Equals(existing.Name, field.Name, StringComparison.Ordinal)),
                CollectionNotFound => null,
                StorageFailure => null,
            };
            if (present is true)
            {
                return null;
            }

            var added = await engine.AddFieldAsync(Db, RollupsCollection, field, cancellationToken);
            AnalyticsStorageFailure? failed = added switch
            {
                CollectionDefinition => null,
                CollectionNotFound nf => new AnalyticsStorageFailure($"Collection '{nf.Name}' is missing."),
                EngineValidationFailure v => new AnalyticsStorageFailure($"Invalid {RollupsCollection} field {field.Name}: {v.Message}"),
                UniqueConstraintFailure u => new AnalyticsStorageFailure(u.Detail),
                ForeignKeyFailure fk => new AnalyticsStorageFailure(fk.Detail),
                StorageFailure s => new AnalyticsStorageFailure(s.Detail),
            };
            if (failed is null || attempt >= 2)
            {
                return failed;
            }
        }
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

    public async ValueTask<RollupPublishOutcome> PublishAsync(IReadOnlyList<ClosedRollup> rollups, CancellationToken cancellationToken)
    {
        var settled = new List<ClosedRollup>(rollups.Count);
        var gone = 0;
        for (var offset = 0; offset < rollups.Count; offset += TransactionSize)
        {
            var batch = rollups.Skip(offset).Take(TransactionSize).ToArray();
            var writes = new List<RollupWrite>(batch.Length);
            foreach (var rollup in batch)
            {
                (RollupWrite Write, string? Failure) prepared = await PrepareAsync(rollup, cancellationToken) switch
                {
                    RollupWrite ready => (ready, null),
                    AnalyticsStorageFailure failed => (default, failed.Message),
                };
                if (prepared.Failure is { } prepareFailure)
                {
                    return Stopped(settled, gone, prepareFailure);
                }

                if (prepared.Write.Payload is not null)
                {
                    writes.Add(prepared.Write);
                }
            }

            var outcome = writes.Count == 0 ? (0, null) : await CommitAsync(writes, cancellationToken);
            if (outcome.Failure is { } failure)
            {
                return Stopped(settled, gone, failure);
            }

            settled.AddRange(batch);
            gone += outcome.Gone;
        }

        return new RollupsPublished(settled, gone);
    }

    private static RollupPublishOutcome Stopped(List<ClosedRollup> settled, int gone, string failure) =>
        settled.Count == 0 ? new AnalyticsStorageFailure(failure) : new RollupsPublished(settled, gone);

    private async ValueTask<(int Gone, string? Failure)> CommitAsync(List<RollupWrite> writes, CancellationToken cancellationToken)
    {
        var operations = writes
            .SelectMany(static write => write.Stale
                .Select(static stale => new TransactionOperation(TransactionOpKind.Delete, RollupsCollection, stale))
                .Prepend(new TransactionOperation(TransactionOpKind.Upsert, RollupsCollection, write.Id, write.Payload)))
            .ToArray();
        var committed = await engine.ExecuteTransactionAsync(Db, new TransactionRequest(operations), cancellationToken);
        return committed switch
        {
            TransactionResponse => (0, null),
            ForeignKeyFailure => await PublishEachAsync(writes, cancellationToken),
            CollectionNotFound nf => (0, $"Collection '{nf.Name}' is missing."),
            DocumentNotFound dnf => (0, $"Rollup '{dnf.Id}' vanished during publish."),
            EngineValidationFailure v => (0, v.Message),
            UniqueConstraintFailure u => (0, u.Detail),
            StorageFailure s => (0, s.Detail),
        };
    }

    private async ValueTask<(int Gone, string? Failure)> PublishEachAsync(List<RollupWrite> writes, CancellationToken cancellationToken)
    {
        var gone = 0;
        foreach (var write in writes)
        {
            var upserted = await engine.UpsertDocumentAsync(Db, RollupsCollection, write.Id, write.Payload!.Value, cancellationToken);
            (bool Vanished, string? Failure) result = upserted switch
            {
                StoredDocument => (false, null),
                ForeignKeyFailure => await RejectedAsync(write.Rollup, cancellationToken),
                CollectionNotFound nf => (false, $"Collection '{nf.Name}' is missing."),
                DocumentNotFound dnf => (false, $"Rollup '{dnf.Id}' vanished during publish."),
                EngineValidationFailure v => (false, v.Message),
                UniqueConstraintFailure u => (false, u.Detail),
                StorageFailure s => (false, s.Detail),
            };
            if (result.Failure is { } failure)
            {
                return (gone, failure);
            }

            gone += result.Vanished ? 1 : 0;
            foreach (var stale in result.Vanished ? [] : write.Stale)
            {
                if (await DeleteAsync(RollupsCollection, stale, cancellationToken) is { } staleFailure)
                {
                    return (gone, staleFailure.Message);
                }
            }
        }

        return (gone, null);
    }

    private async ValueTask<(bool Vanished, string? Failure)> RejectedAsync(ClosedRollup rollup, CancellationToken cancellationToken) =>
        await ProjectGoneAsync(rollup.ProjectId, cancellationToken)
            ? (true, null)
            : (false, $"Project '{rollup.ProjectId}' rejected rollup {rollup.BucketEpoch}.");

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

    public async ValueTask<RollupDocumentsOutcome> ReadRollupsAsync(string projectId, long step, long fromEpoch, long toEpoch, string? node, string? database, CancellationToken cancellationToken)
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
            ];
            if (after.Length > 0)
            {
                filters.Add(new FilterNode(FilterOperator.Gt, "id", Json(after)));
            }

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
                if (ToRollup(item, database) is { } rollup)
                {
                    documents.Add(rollup);
                }
            }

            if (items.Count < PageSize)
            {
                return CurrentParts(documents);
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
            aggregator.NoteRemoteRollups(projects);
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

    private static RollupDocument? ToRollup(StoredDocument item, string? database = null)
    {
        if (Text(item.Data, "node_id") is not { } node
            || !item.Data.TryGetValue("cells", out var cells)
            || cells.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var parsed = new List<RollupCell>(database is null ? cells.GetArrayLength() : 0);
        foreach (var cell in cells.EnumerateArray())
        {
            if (ToCell(cell, database) is { } decoded)
            {
                parsed.Add(decoded);
            }
        }

        return new RollupDocument(node, Text(item.Data, "region") ?? string.Empty, Number(item.Data, "bucket"), parsed, Number(item.Data, "part"), Math.Max(1, Number(item.Data, "parts")));
    }

    private static RollupCell? ToCell(JsonElement cell, string? filter)
    {
        if (cell.ValueKind != JsonValueKind.Array || cell.GetArrayLength() < 2 + RollupValues.Required)
        {
            return null;
        }

        var fields = cell.EnumerateArray();
        fields.MoveNext();
        var name = fields.Current;
        if (filter is not null && (name.ValueKind != JsonValueKind.String || !name.ValueEquals(filter)))
        {
            return null;
        }

        var database = filter ?? (name.ValueKind == JsonValueKind.String ? name.GetString() : null) ?? string.Empty;
        fields.MoveNext();
        var group = fields.Current.ValueKind == JsonValueKind.String ? fields.Current.GetString() : null;
        Span<long> values = stackalloc long[RollupValues.Length];
        var count = 0;
        while (count < values.Length && fields.MoveNext())
        {
            var element = fields.Current;
            values[count++] = element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out var value) ? value : 0;
        }

        return RollupValues.ToTotals(values[..count]) is { } totals
            ? new RollupCell(database, group ?? EndpointGroups.Other, totals)
            : null;
    }

    private JsonElement Payload(string projectId, long step, long bucket, CellMap cells) =>
        Build(writer =>
        {
            writer.WriteStartObject();
            writer.WriteString("project_id", projectId);
            writer.WriteString("node_id", config.Node);
            writer.WriteString("region", config.Region);
            writer.WriteNumber("step", step);
            writer.WriteNumber("bucket", bucket);
            writer.WriteStartArray("cells");
            foreach (var ((database, group), values) in cells.OrderBy(static pair => pair.Key.Database, StringComparer.Ordinal).ThenBy(static pair => pair.Key.Group, StringComparer.Ordinal))
            {
                writer.WriteStartArray();
                writer.WriteStringValue(database);
                writer.WriteStringValue(group);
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

    private static readonly FieldDefinition[] PartFields =
    [
        new("part", FieldType.Whole, Required: false),
        new("parts", FieldType.Whole, Required: false),
    ];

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
            .. PartFields,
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
