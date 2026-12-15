using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Webhooks;

public sealed partial class WebhookStore(DocumentEngine engine, ILogger<WebhookStore> logger, RevokedCredentials revoked) : IServerInitializer
{
    private readonly ConcurrentDictionary<string, byte> _malformedWarned = new(StringComparer.Ordinal);

    async ValueTask<StartupOutcome> IServerInitializer.InitializeServerAsync(CancellationToken cancellationToken) =>
        await InitializeAsync(cancellationToken) switch
        {
            WebhookStoreReady => new StartupReady(),
            WebhookStorageFailure failure => new StartupFailed("Webhooks", failure.Message),
        };
    public const string WebhooksCollection = "webhooks";

    public const string SubscribedAtField = "subscribed_at";

    public const string DatabaseField = "database";

    public const string DeliveriesCollection = "webhook_deliveries";

    public const int MaxUrlLength = WebhookSsrfGuard.MaxUrlLength;

    public const int MaxDescriptionLength = 512;

    public const int MaxListed = 200;

    public const string RecentDeliveriesIndex = "webhook_deliveries_recent";

    public const string PruneDeliveriesIndex = "webhook_deliveries_prune";

    public const string OpenDeliveriesIndex = "webhook_deliveries_open";

    public const int CacheCapacity = BoundedLruCache<WebhookRecord[]>.DefaultCapacity;

    private readonly Lock _cacheGate = new();
    private readonly BoundedLruCache<WebhookRecord[]> _cache = new(CacheCapacity);
    private readonly BoundedLruCache<WebhookRecord> _byIdCache = new(CacheCapacity);
    private readonly ConcurrentDictionary<string, string> _revealedSecrets = new(StringComparer.Ordinal);
    private long _cacheVersion;

    public async ValueTask<WebhookStoreInitOutcome> InitializeAsync(CancellationToken cancellationToken)
    {
        var webhooks = await EnsureAsync(WebhooksDefinition(), cancellationToken)
            ?? await EnsureFieldsAsync(WebhooksDefinition(), cancellationToken);
        if (webhooks is { } webhooksFailure)
        {
            return webhooksFailure;
        }

        var deliveries = await EnsureAsync(DeliveriesDefinition(), cancellationToken)
            ?? await EnsureFieldsAsync(DeliveriesDefinition(), cancellationToken);
        if (deliveries is { } deliveriesFailure)
        {
            return deliveriesFailure;
        }

        if (await EnsureDeliveryIndexesAsync(cancellationToken) is { } indexFailure)
        {
            return indexFailure;
        }

        InvalidateAll();
        return new WebhookStoreReady(2);
    }

    private async ValueTask<WebhookStorageFailure?> EnsureDeliveryIndexesAsync(CancellationToken cancellationToken)
    {
        foreach (var index in DeliveryIndexes())
        {
            if (await EnsureIndexAsync(DeliveriesCollection, index, cancellationToken) is { } indexFailure)
            {
                return indexFailure;
            }
        }

        return null;
    }

    public bool TryGetCached(string projectId, out WebhookRecord[] records) => _cache.TryGet(projectId, out records);

    public bool TryGetCachedById(string webhookId, [NotNullWhen(true)] out WebhookRecord? record)
    {
        if (_byIdCache.TryGet(webhookId, out var found) && !revoked.IsWebhookRevoked(webhookId))
        {
            record = found;
            return true;
        }

        record = null;
        return false;
    }

    public bool TryGetRevealedSecret(string secretEnc, [NotNullWhen(true)] out string? secret) =>
        _revealedSecrets.TryGetValue(secretEnc, out secret);

    public void CacheRevealedSecret(string secretEnc, string secret)
    {
        lock (_cacheGate)
        {
            if (_revealedSecrets.Count >= CacheCapacity * 2)
            {
                _revealedSecrets.Clear();
            }

            _revealedSecrets[secretEnc] = secret;
        }
    }

    public void Invalidate(string projectId)
    {
        lock (_cacheGate)
        {
            _cacheVersion++;
            _cache.Remove(projectId);
            _byIdCache.Clear();
            _revealedSecrets.Clear();
        }
    }

    public void InvalidateAll()
    {
        lock (_cacheGate)
        {
            _cacheVersion++;
            _cache.Clear();
            _byIdCache.Clear();
            _revealedSecrets.Clear();
        }
    }

    public async ValueTask<WebhookRecordsOutcome> GetProjectWebhooksAsync(string projectId, CancellationToken cancellationToken)
    {
        if (_cache.TryGet(projectId, out var cached))
        {
            return await ActiveCachedAsync(cached, cancellationToken);
        }

        long version;
        lock (_cacheGate)
        {
            version = _cacheVersion;
        }

        var listed = await ListWebhookRecordsAsync(projectId, cancellationToken);
        return listed switch
        {
            IReadOnlyList<WebhookRecord> records => CacheProject(projectId, version, records),
            WebhookStorageFailure failure => failure,
        };
    }

    private async ValueTask<WebhookRecordsOutcome> ActiveCachedAsync(WebhookRecord[] cached, CancellationToken cancellationToken)
    {
        await revoked.WhenLoadedAsync(cancellationToken);
        for (var i = 0; i < cached.Length; i++)
        {
            if (IsRevoked(cached[i]))
            {
                return cached.Where(record => !IsRevoked(record)).ToArray();
            }
        }

        return cached;
    }

    public async ValueTask<WebhookRecordOutcome> InsertWebhookAsync(
        string projectId,
        string url,
        WebhookSecret secret,
        IReadOnlyList<string> events,
        bool enabled,
        string? description,
        string? database,
        CredentialAuthor? createdBy,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(secret);
        ArgumentNullException.ThrowIfNull(events);
        var values = new Dictionary<string, object?>
        {
            ["project_id"] = projectId,
            ["url"] = url,
            ["secret_enc"] = secret.Encrypted,
            ["secret_prefix"] = secret.Prefix,
            ["events"] = events,
            ["enabled"] = enabled,
        };
        StampListening(values, null, events);
        if (!string.IsNullOrEmpty(description))
        {
            values["description"] = description;
        }

        if (!string.IsNullOrEmpty(database))
        {
            values[DatabaseField] = database;
        }

        if (createdBy is { } author)
        {
            values[CredentialAttribution.Field] = author.Actor;
            author.WriteTo(values);
        }

        var inserted = await engine.InsertDocumentAsync(
            SystemStore.SystemDb,
            WebhooksCollection,
            SystemDocuments.BuildJson(values),
            cancellationToken: cancellationToken);
        Invalidate(projectId);
        return inserted switch
        {
            StoredDocument document => await ResolveAsync(document.Id, cancellationToken),
            CollectionNotFound nf => new WebhookStorageFailure($"Collection '{nf.Name}' is missing; call InitializeAsync first."),
            DocumentNotFound dnf => new WebhookStorageFailure($"Webhook '{dnf.Id}' vanished during insert."),
            EngineValidationFailure v => new WebhookStorageFailure(v.Message),
            UniqueConstraintFailure u => new WebhookStorageFailure(u.Detail),
            ForeignKeyFailure => new WebhookNotFound($"Project '{projectId}' not found."),
            StorageFailure s => new WebhookStorageFailure(s.Detail),
        };
    }

    public ValueTask<WebhookRecordOutcome> GetWebhookAsync(string webhookId, CancellationToken cancellationToken) =>
        ReadWebhookAsync(webhookId, false, cancellationToken);

    public ValueTask<WebhookRecordOutcome> GetWebhookWithListeningAsync(string webhookId, CancellationToken cancellationToken) =>
        ReadWebhookAsync(webhookId, true, cancellationToken);

    private async ValueTask<WebhookRecordOutcome> ReadWebhookAsync(string webhookId, bool resolveListening, CancellationToken cancellationToken)
    {
        if (!Identifiers.IsValidDocumentId(webhookId))
        {
            return new WebhookNotFound($"Webhook '{webhookId}' not found.");
        }

        if (resolveListening)
        {
            return await UnlessRevokedAsync(await ResolveAsync(webhookId, cancellationToken), cancellationToken);
        }

        if (_byIdCache.TryGet(webhookId, out var cached))
        {
            return await UnlessRevokedAsync(cached, cancellationToken);
        }

        long version;
        lock (_cacheGate)
        {
            version = _cacheVersion;
        }

        var found = await engine.GetDocumentAsync(SystemStore.SystemDb, WebhooksCollection, webhookId, cancellationToken: cancellationToken);
        var outcome = found switch
        {
            StoredDocument document => await UnlessRevokedAsync(ToWebhook(document, null, false), cancellationToken),
            DocumentNotFound => new WebhookNotFound($"Webhook '{webhookId}' not found."),
            CollectionNotFound => new WebhookNotFound($"Webhook '{webhookId}' not found."),
            EngineValidationFailure => new WebhookNotFound($"Webhook '{webhookId}' not found."),
            StorageFailure s => new WebhookStorageFailure(s.Detail),
        };
        if (outcome is WebhookRecord record)
        {
            CacheById(version, record);
        }

        return outcome;
    }

    public ValueTask<WebhookRecordsOutcome> ListWebhookRecordsAsync(string projectId, CancellationToken cancellationToken) =>
        ListMatchingWebhookRecordsAsync(Eq("project_id", projectId), cancellationToken);

    public async ValueTask<WebhookRecordsOutcome> ListAllWebhookRecordsAsync(CancellationToken cancellationToken)
    {
        long version;
        lock (_cacheGate)
        {
            version = _cacheVersion;
        }

        var listed = await ListMatchingWebhookRecordsAsync(null, cancellationToken);
        if (listed is IReadOnlyList<WebhookRecord> records)
        {
            CacheAll(version, records);
        }

        return listed;
    }

    private async ValueTask<WebhookRecordsOutcome> ListMatchingWebhookRecordsAsync(FilterNode? where, CancellationToken cancellationToken)
    {
        var records = new List<WebhookRecord>();
        var offset = 0;
        while (true)
        {
            var listed = await engine.QueryAsync(
                SystemStore.SystemDb,
                WebhooksCollection,
                new QueryRequest(Where: where, Sort: [new SortSpec("id")], Select: IdOnlySelect, Limit: MaxListed, Offset: offset, IncludeTotal: false),
                cancellationToken);
            (WebhookRecordsOutcome Page, int Listed) step = listed switch
            {
                QueryResponse response => (await ResolveAsync([.. response.Items.Select(static item => item.Id)], cancellationToken), response.Items.Count),
                CollectionNotFound => (Array.Empty<WebhookRecord>(), 0),
                EngineValidationFailure v => (new WebhookStorageFailure(v.Message), 0),
                StorageFailure s => (new WebhookStorageFailure(s.Detail), 0),
            };
            var page = step.Page;
            var items = page switch
            {
                IReadOnlyList<WebhookRecord> found => found,
                WebhookStorageFailure => null,
            };
            if (items is null)
            {
                return page;
            }

            records.AddRange(items);
            offset += step.Listed;
            if (step.Listed < MaxListed)
            {
                return await ActiveOnlyAsync(records, cancellationToken);
            }
        }
    }

    private async ValueTask<WebhookRecordOutcome> UnlessRevokedAsync(WebhookRecordOutcome outcome, CancellationToken cancellationToken) => outcome switch
    {
        WebhookRecord record => await UnlessRevokedAsync(record, cancellationToken),
        WebhookNotFound notFound => notFound,
        WebhookStorageFailure failure => failure,
    };

    private async ValueTask<WebhookRecordOutcome> UnlessRevokedAsync(WebhookRecord record, CancellationToken cancellationToken)
    {
        await revoked.WhenLoadedAsync(cancellationToken);
        return IsRevoked(record) ? new WebhookNotFound($"Webhook '{record.Id}' not found.") : record;
    }

    private async ValueTask<WebhookRecordsOutcome> ActiveOnlyAsync(List<WebhookRecord> records, CancellationToken cancellationToken)
    {
        await revoked.WhenLoadedAsync(cancellationToken);
        return records.Where(record => !IsRevoked(record)).ToArray();
    }

    private bool IsRevoked(WebhookRecord record)
    {
        if (!revoked.IsWebhookRevoked(record.Id))
        {
            return false;
        }

        revoked.Sweep(new WebhookSweep(record.Id));
        return true;
    }

    public async ValueTask<WebhookCountOutcome> CountWebhooksAsync(string projectId, CancellationToken cancellationToken)
    {
        var listed = await ListWebhookRecordsAsync(projectId, cancellationToken);
        return listed switch
        {
            IReadOnlyList<WebhookRecord> records => (long)records.Count,
            WebhookStorageFailure failure => failure,
        };
    }

    public async ValueTask<RevokedEraseOutcome> EraseRevokedWebhookAsync(string webhookId, CancellationToken cancellationToken)
    {
        if (!revoked.IsWebhookRevoked(webhookId) || !Identifiers.IsValidDocumentId(webhookId))
        {
            return false;
        }

        var found = await engine.GetDocumentAsync(SystemStore.SystemDb, WebhooksCollection, webhookId, cancellationToken: cancellationToken);
        var projectId = found switch
        {
            StoredDocument document => ToWebhook(document, null, false).ProjectId,
            DocumentNotFound => null,
            CollectionNotFound => null,
            EngineValidationFailure => null,
            StorageFailure => null,
        };
        if (found is StorageFailure readFailure)
        {
            return new SystemStorageError(readFailure.Detail);
        }

        if (projectId is null)
        {
            return false;
        }

        var deleted = await DeleteWebhookAsync(projectId, webhookId, cancellationToken);
        return deleted switch
        {
            DeletedResponse => true,
            WebhookNotFound => false,
            WebhookStorageFailure failure => new SystemStorageError(failure.Message),
        };
    }

    public ValueTask<WebhookRecordOutcome> UpdateWebhookAsync(
        WebhookRecord current,
        Dictionary<string, object?> changes,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(current);
        return UpdateWebhookAsync(current, changes, current.Events, false, cancellationToken);
    }

    public async ValueTask<WebhookRecordOutcome> UpdateWebhookAsync(
        WebhookRecord current,
        Dictionary<string, object?> changes,
        IReadOnlyList<string> events,
        bool restartListening,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(current);
        ArgumentNullException.ThrowIfNull(changes);
        ArgumentNullException.ThrowIfNull(events);
        var webhookId = current.Id;
        StampListening(changes, restartListening ? null : current, events);
        var updated = await engine.UpdateDocumentAsync(
            SystemStore.SystemDb,
            WebhooksCollection,
            webhookId,
            SystemDocuments.BuildJson(changes),
            partial: true,
            cancellationToken: cancellationToken);
        Invalidate(current.ProjectId);
        return updated switch
        {
            StoredDocument document => await ResolveAsync(document.Id, cancellationToken),
            DocumentNotFound => new WebhookNotFound($"Webhook '{webhookId}' not found."),
            CollectionNotFound => new WebhookNotFound($"Webhook '{webhookId}' not found."),
            EngineValidationFailure v => new WebhookStorageFailure(v.Message),
            UniqueConstraintFailure u => new WebhookStorageFailure(u.Detail),
            ForeignKeyFailure fk => new WebhookStorageFailure(fk.Detail),
            StorageFailure s => new WebhookStorageFailure(s.Detail),
        };
    }

    public async ValueTask<WebhookDeleteOutcome> DeleteWebhookAsync(string projectId, string webhookId, CancellationToken cancellationToken)
    {
        var deleted = await engine.DeleteDocumentAsync(SystemStore.SystemDb, WebhooksCollection, webhookId, cancellationToken);
        Invalidate(projectId);
        return deleted switch
        {
            DocumentDeleted => new DeletedResponse(webhookId),
            DocumentNotFound => new WebhookNotFound($"Webhook '{webhookId}' not found."),
            CollectionNotFound => new WebhookNotFound($"Webhook '{webhookId}' not found."),
            ForeignKeyFailure fk => new WebhookStorageFailure(fk.Detail),
            StorageFailure s => new WebhookStorageFailure(s.Detail),
        };
    }

    private WebhookRecordsOutcome CacheProject(string projectId, long version, IReadOnlyList<WebhookRecord> records)
    {
        WebhookRecord[] snapshot = [.. records];
        lock (_cacheGate)
        {
            if (version == _cacheVersion)
            {
                _cache.Set(projectId, snapshot);
                for (var i = 0; i < snapshot.Length; i++)
                {
                    _byIdCache.Set(snapshot[i].Id, snapshot[i]);
                }
            }
        }

        return snapshot;
    }

    private void CacheById(long version, WebhookRecord record)
    {
        lock (_cacheGate)
        {
            if (version == _cacheVersion)
            {
                _byIdCache.Set(record.Id, record);
            }
        }
    }

    private void CacheAll(long version, IReadOnlyList<WebhookRecord> records)
    {
        var grouped = new Dictionary<string, List<WebhookRecord>>(StringComparer.Ordinal);
        for (var i = 0; i < records.Count; i++)
        {
            var record = records[i];
            if (!grouped.TryGetValue(record.ProjectId, out var list))
            {
                list = [];
                grouped[record.ProjectId] = list;
            }

            list.Add(record);
        }

        lock (_cacheGate)
        {
            if (version != _cacheVersion)
            {
                return;
            }

            foreach (var (projectId, list) in grouped)
            {
                _cache.Set(projectId, [.. list]);
            }

            for (var i = 0; i < records.Count; i++)
            {
                _byIdCache.Set(records[i].Id, records[i]);
            }
        }
    }

    private async ValueTask<WebhookStorageFailure?> EnsureAsync(CreateCollectionRequest request, CancellationToken cancellationToken)
    {
        var created = await engine.CreateCollectionAsync(SystemStore.SystemDb, request, cancellationToken);
        return created switch
        {
            CollectionDefinition => null,
            CollectionAlreadyExists => null,
            EngineValidationFailure v => new WebhookStorageFailure($"Invalid {request.Name} schema: {v.Message}"),
            StorageFailure s => new WebhookStorageFailure(s.Detail),
        };
    }

    private async ValueTask<WebhookStorageFailure?> EnsureFieldsAsync(CreateCollectionRequest request, CancellationToken cancellationToken)
    {
        var existing = await engine.GetCollectionAsync(SystemStore.SystemDb, request.Name, cancellationToken);
        if (existing is not CollectionDefinition definition)
        {
            return null;
        }

        foreach (var field in request.Fields ?? [])
        {
            if (definition.Fields.Any(candidate => string.Equals(candidate.Name, field.Name, StringComparison.Ordinal)))
            {
                continue;
            }

            var added = await engine.AddFieldAsync(SystemStore.SystemDb, request.Name, field with { Required = false }, cancellationToken);
            var failure = added switch
            {
                CollectionDefinition => null,
                CollectionNotFound nf => new WebhookStorageFailure($"Collection '{nf.Name}' is missing."),
                EngineValidationFailure v => (WebhookStorageFailure?)new WebhookStorageFailure($"Adding {request.Name}.{field.Name} failed: {v.Message}"),
                UniqueConstraintFailure u => new WebhookStorageFailure(u.Detail),
                ForeignKeyFailure fk => new WebhookStorageFailure(fk.Detail),
                StorageFailure s => new WebhookStorageFailure(s.Detail),
            };
            if (failure is not null)
            {
                return failure;
            }
        }

        return null;
    }

    private async ValueTask<WebhookStorageFailure?> EnsureIndexAsync(string collection, IndexDefinition index, CancellationToken cancellationToken)
    {
        var existing = await engine.GetCollectionAsync(SystemStore.SystemDb, collection, cancellationToken);
        var present = existing switch
        {
            CollectionDefinition definition => definition.Indexes.Any(candidate => string.Equals(candidate.Name, index.Name, StringComparison.Ordinal)),
            CollectionNotFound => false,
            StorageFailure => false,
        };
        if (present)
        {
            return null;
        }

        var created = await engine.CreateIndexAsync(SystemStore.SystemDb, collection, new CreateIndexRequest(index.Name, index.Fields, index.Unique), cancellationToken);
        return created switch
        {
            CollectionDefinition => null,
            CollectionNotFound nf => new WebhookStorageFailure($"Collection '{nf.Name}' is missing."),
            EngineValidationFailure v => new WebhookStorageFailure($"Invalid {index.Name} index: {v.Message}"),
            UniqueConstraintFailure u => new WebhookStorageFailure(u.Detail),
            ForeignKeyFailure fk => new WebhookStorageFailure(fk.Detail),
            StorageFailure s => new WebhookStorageFailure(s.Detail),
        };
    }

    private static IndexDefinition[] DeliveryIndexes() =>
    [
        new IndexDefinition(RecentDeliveriesIndex, ["webhook_id", "id"]),
        new IndexDefinition(PruneDeliveriesIndex, ["status", "updatedAt"]),
        new IndexDefinition(OpenDeliveriesIndex, ["origin_node", "status", "webhook_id", "next_attempt_at"]),
    ];

    private static CreateCollectionRequest WebhooksDefinition() => new(
        WebhooksCollection,
        CollectionMode.Schema,
        [
            new FieldDefinition("project_id", FieldType.Ref, Required: true, RefCollection: "projects", OnDelete: OnDeleteAction.Cascade),
            new FieldDefinition("url", FieldType.Text, Required: true, MaxLength: MaxUrlLength),
            new FieldDefinition("secret_enc", FieldType.Text, Required: true),
            new FieldDefinition("secret_prefix", FieldType.Text, Required: true),
            new FieldDefinition("events", FieldType.Json, Required: true),
            new FieldDefinition("enabled", FieldType.Bool, Required: true),
            new FieldDefinition("description", FieldType.Text, MaxLength: MaxDescriptionLength),
            new FieldDefinition("previous_secret_enc", FieldType.Text),
            new FieldDefinition("previous_secret_expires_at", FieldType.DateTime),
            new FieldDefinition(CredentialAttribution.Field, FieldType.Text),
            new FieldDefinition(CredentialAuthor.UserField, FieldType.Text),
            new FieldDefinition(CredentialAuthor.GrantField, FieldType.Text),
            new FieldDefinition(CredentialAuthor.ActorField, FieldType.Text),
            new FieldDefinition(SubscribedAtField, FieldType.Json),
            new FieldDefinition(ListeningField, FieldType.Json),
            new FieldDefinition(DatabaseField, FieldType.Text, MaxLength: 63),
        ],
        [
            new IndexDefinition("webhooks_project", ["project_id"]),
        ]);

    private static CreateCollectionRequest DeliveriesDefinition() => new(
        DeliveriesCollection,
        CollectionMode.Schema,
        [
            new FieldDefinition("webhook_id", FieldType.Ref, Required: true, RefCollection: WebhooksCollection, OnDelete: OnDeleteAction.Cascade),
            new FieldDefinition("project_id", FieldType.Ref, Required: true, RefCollection: "projects", OnDelete: OnDeleteAction.Cascade),
            new FieldDefinition("origin_node", FieldType.Text, Required: true),
            new FieldDefinition("event_id", FieldType.Text, Required: true),
            new FieldDefinition("event_type", FieldType.Text, Required: true),
            new FieldDefinition("payload", FieldType.Text, Required: true),
            new FieldDefinition(
                "status",
                FieldType.Text,
                Required: true,
                AllowedValues:
                [
                    WebhookDeliveryStatus.Pending,
                    WebhookDeliveryStatus.Retrying,
                    WebhookDeliveryStatus.Delivered,
                    WebhookDeliveryStatus.Failed,
                ]),
            new FieldDefinition("attempt_count", FieldType.Whole),
            new FieldDefinition("max_attempts", FieldType.Whole),
            new FieldDefinition("next_attempt_at", FieldType.DateTime),
            new FieldDefinition("last_status_code", FieldType.Whole),
            new FieldDefinition("last_error", FieldType.Text),
            new FieldDefinition("last_duration_ms", FieldType.Whole),
            new FieldDefinition("delivered_at", FieldType.DateTime),
            new FieldDefinition("lease_owner", FieldType.Text),
            new FieldDefinition("lease_until", FieldType.DateTime),
        ],
        [
            new IndexDefinition("webhook_deliveries_webhook", ["webhook_id"]),
            new IndexDefinition("webhook_deliveries_due", ["origin_node", "status", "next_attempt_at"]),
            .. DeliveryIndexes(),
        ]);

    public static string FormatTimestamp(DateTimeOffset value) =>
        value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffffffZ", CultureInfo.InvariantCulture);

    private static FilterNode Eq(string field, string value) =>
        new(FilterOperator.Eq, field, SystemDocuments.ToElement(value));

    private WebhookRecord ToWebhook(StoredDocument document, DocumentVersion? version, bool resolved)
    {
        var events = ReadJsonField(document, "events", out var eventsMalformed) is { } eventsElement
            ? ReadStringArray(eventsElement, ref eventsMalformed)
            : [];
        var listening = resolved ? ReadListening(document, version, out var listeningMalformed) : NotResolved(out listeningMalformed);
        if ((eventsMalformed || listeningMalformed) && _malformedWarned.TryAdd(document.Id, 0))
        {
            LogMalformedWebhook(logger, document.Id, eventsMalformed ? "events" : ListeningField);
        }

        return new WebhookRecord(
            document.Id,
            SystemDocuments.ReadRequiredString(document, "project_id"),
            SystemDocuments.ReadRequiredString(document, "url"),
            SystemDocuments.ReadRequiredString(document, "secret_enc"),
            SystemDocuments.ReadRequiredString(document, "secret_prefix"),
            events,
            ReadBool(document, "enabled"),
            SystemDocuments.ReadString(document, "description"),
            document.CreatedAt,
            document.UpdatedAt)
        {
            Database = SystemDocuments.ReadString(document, DatabaseField),
            PreviousSecretEnc = SystemDocuments.ReadString(document, "previous_secret_enc"),
            PreviousSecretExpiresAt = SystemDocuments.ReadTimestamp(document, "previous_secret_expires_at"),
            CreatedBy = SystemDocuments.ReadString(document, CredentialAttribution.Field),
            Author = CredentialAuthor.Read(document, CredentialAttribution.Field),
            ListeningHlc = listening,
            LastWriteHlc = version?.Hlc ?? WebhookListening.FromTime(document.UpdatedAt),
        };
    }

    private static JsonElement? ReadJsonField(StoredDocument document, string field, out bool malformed)
    {
        malformed = false;
        if (!document.Data.TryGetValue(field, out var element) || element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return null;
        }

        if (element.ValueKind != JsonValueKind.String)
        {
            return element;
        }

        if (TryParseJson(element.GetString() ?? string.Empty) is { } parsed)
        {
            return parsed;
        }

        malformed = true;
        return null;
    }

    private static JsonElement? TryParseJson(string raw)
    {
        try
        {
            using var parsed = JsonDocument.Parse(raw);
            return parsed.RootElement.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string[] ReadStringArray(JsonElement element, ref bool malformed)
    {
        if (element.ValueKind != JsonValueKind.Array)
        {
            malformed = true;
            return [];
        }

        var items = new List<string>(element.GetArrayLength());
        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } value)
            {
                items.Add(value);
            }
        }

        return [.. items];
    }

    [LoggerMessage(EventId = 7617, Level = LogLevel.Warning, Message = "Webhook {WebhookId} has a malformed {Field} value; it is read as absent")]
    private static partial void LogMalformedWebhook(ILogger logger, string webhookId, string field);

    private static bool ReadBool(StoredDocument document, string field) =>
        document.Data.TryGetValue(field, out var element)
        && (element.ValueKind == JsonValueKind.True
            || (element.ValueKind == JsonValueKind.Number && element.TryGetInt64(out var number) && number != 0));

    private static long? ReadNullableLong(StoredDocument document, string field) =>
        document.Data.TryGetValue(field, out var element)
        && element.ValueKind == JsonValueKind.Number
        && element.TryGetInt64(out var value)
            ? value
            : null;
}
