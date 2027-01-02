using System.Buffers.Text;
using System.Globalization;
using System.Text;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects.Audit;

public sealed partial class AuditStore(DocumentEngine engine, RequestAuth auth, TimeProvider timeProvider, ILogger<AuditStore> logger) : IServerInitializer
{
    public const string Collection = "audit_logs";

    async ValueTask<StartupOutcome> IServerInitializer.InitializeServerAsync(CancellationToken cancellationToken) =>
        await InitializeAsync(cancellationToken) switch
        {
            AuditStoreReady => new StartupReady(),
            SystemStorageError failure => new StartupFailed("Audit store", failure.Message),
        };
    public const int DefaultLimit = 50;
    public const int MaxLimit = 200;
    public const int MaxActionLength = 64;
    public const int MaxLabelLength = 254;
    public const int MaxMetadataEntries = 16;
    public const int MaxMetadataValueLength = 256;

    private const string ProjectsCollection = "projects";
    private const string ActionIndex = "audit_project_action_created";
    private const int PruneQueryLimit = 500;
    private const int PruneChunkSize = 250;
    private const int MaxPrunePerPass = 2_000;
    private static readonly string[] IdOnlySelect = ["id"];

    public async ValueTask<AuditStoreInitOutcome> InitializeAsync(CancellationToken cancellationToken)
    {
        var outcome = await engine.CreateCollectionAsync(SystemStore.SystemDb, Definition(), cancellationToken);
        return outcome switch
        {
            CollectionDefinition => new AuditStoreReady(Collection),
            CollectionAlreadyExists => await EnsureActionIndexAsync(cancellationToken),
            EngineValidationFailure v => new SystemStorageError($"System schema invalid for '{Collection}': {v.Message}"),
            StorageFailure s => new SystemStorageError($"System storage failed for '{Collection}': {s.Detail}"),
        };
    }

    private async ValueTask<AuditStoreInitOutcome> EnsureActionIndexAsync(CancellationToken cancellationToken)
    {
        if (await HasActionIndexAsync(cancellationToken))
        {
            return new AuditStoreReady(Collection);
        }

        var created = await engine.CreateIndexAsync(
            SystemStore.SystemDb,
            Collection,
            new CreateIndexRequest(ActionIndex, ["project_id", "action", "created_at"]),
            cancellationToken);
        var failure = created switch
        {
            CollectionDefinition => null,
            CollectionNotFound nf => $"collection '{nf.Name}' is missing",
            EngineValidationFailure v => v.Message,
            UniqueConstraintFailure u => u.Detail,
            ForeignKeyFailure fk => fk.Detail,
            StorageFailure s => s.Detail,
        };
        if (failure is not null && !await HasActionIndexAsync(cancellationToken))
        {
            LogActionIndexNotBuilt(logger, failure);
        }

        return new AuditStoreReady(Collection);
    }

    private async ValueTask<bool> HasActionIndexAsync(CancellationToken cancellationToken) =>
        await engine.GetCollectionAsync(SystemStore.SystemDb, Collection, cancellationToken) switch
        {
            CollectionDefinition definition => definition.Indexes.Any(static index => string.Equals(index.Name, ActionIndex, StringComparison.Ordinal)),
            CollectionNotFound => false,
            StorageFailure => false,
        };

    public async ValueTask RecordAsync(
        HttpContext context,
        string projectId,
        string action,
        string targetType,
        string targetId,
        IReadOnlyDictionary<string, string>? metadata = null)
    {
        var (actorType, actorId, actorLabel) = await ActorAsync(context);
        await InsertAsync(context, projectId, action, targetType, targetId, metadata, actorType, actorId, actorLabel);
    }

    public async ValueTask RecordManyAsync(
        HttpContext context,
        string projectId,
        string action,
        string targetType,
        IReadOnlyList<string> targetIds)
    {
        if (targetIds.Count == 0)
        {
            return;
        }

        var (actorType, actorId, actorLabel) = await ActorAsync(context);
        var payloads = new List<ReadOnlyMemory<byte>>(targetIds.Count);
        for (var i = 0; i < targetIds.Count; i++)
        {
            payloads.Add(JsonSerializer.SerializeToUtf8Bytes(
                BuildEntry(context, projectId, action, targetType, targetIds[i], metadata: null, actorType, actorId, actorLabel),
                ServerJson.Options));
        }

        var inserted = await engine.InsertBatchUtf8Async(SystemStore.SystemDb, Collection, payloads, cancellationToken: CancellationToken.None);
        var failure = inserted switch
        {
            TransactionResponse => null,
            CollectionNotFound nf => $"collection '{nf.Name}' is missing",
            DocumentNotFound dnf => $"document '{dnf.Id}' vanished",
            EngineValidationFailure v => v.Message,
            UniqueConstraintFailure u => u.Detail,
            ForeignKeyFailure fk => fk.Detail,
            StorageFailure s => s.Detail,
        };
        if (failure is not null)
        {
            LogRecordFailed(logger, action, projectId, failure);
        }
    }

    public async ValueTask<JsonElement> EntryAsync(HttpContext context, string projectId, string action, string targetType, string targetId)
    {
        var (actorType, actorId, actorLabel) = await ActorAsync(context);
        return BuildEntry(context, projectId, action, targetType, targetId, null, actorType, actorId, actorLabel);
    }

    private async ValueTask<(string Type, string Id, string Label)> ActorAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return await auth.ResolveCallerAsync(context, CancellationToken.None) switch
        {
            AuthenticatedUser user => (AuditActors.User, user.UserId, user.Email),
            AuthenticatedApiKey key => (AuditActors.ApiKey, key.KeyId, AuditActors.KeyLabel(key.Name)),
            UnauthorizedCaller => (AuditActors.System, AuditActors.System, AuditActors.System),
        };
    }

    internal async ValueTask<IResult> RecordedOperatorAsync(
        HttpContext context,
        IResult result,
        string projectId,
        string action,
        string targetType,
        string targetId,
        string actor)
    {
        await InsertAsync(context, projectId, action, targetType, targetId, Details(("operator", actor)), AuditActors.System, AuditActors.System, actor);
        return result;
    }

    private JsonElement BuildEntry(
        HttpContext context,
        string projectId,
        string action,
        string targetType,
        string targetId,
        IReadOnlyDictionary<string, string>? metadata,
        string actorType,
        string actorId,
        string actorLabel)
    {
        var values = new Dictionary<string, object?>
        {
            ["project_id"] = projectId,
            ["actor_type"] = actorType,
            ["actor_id"] = actorId,
            ["actor_label"] = Truncate(actorLabel, MaxLabelLength),
            ["action"] = action,
            ["target_type"] = targetType,
            ["target_id"] = Truncate(targetId, MaxLabelLength),
            ["created_at"] = SystemDocuments.Timestamp(timeProvider.GetUtcNow()),
        };
        if (Sanitize(metadata) is { Count: > 0 } clean)
        {
            values["metadata_json"] = JsonSerializer.Serialize(clean, ServerJson.Options);
        }

        if (context.Connection.RemoteIpAddress is { } ip)
        {
            values["ip_address"] = ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4().ToString() : ip.ToString();
        }

        return SystemDocuments.BuildJson(values);
    }

    private async ValueTask InsertAsync(
        HttpContext context,
        string projectId,
        string action,
        string targetType,
        string targetId,
        IReadOnlyDictionary<string, string>? metadata,
        string actorType,
        string actorId,
        string actorLabel)
    {
        var inserted = await engine.InsertDocumentAsync(
            SystemStore.SystemDb,
            Collection,
            BuildEntry(context, projectId, action, targetType, targetId, metadata, actorType, actorId, actorLabel),
            cancellationToken: CancellationToken.None);
        var failure = inserted switch
        {
            StoredDocument => null,
            CollectionNotFound nf => $"collection '{nf.Name}' is missing",
            DocumentNotFound dnf => $"document '{dnf.Id}' vanished",
            EngineValidationFailure v => v.Message,
            UniqueConstraintFailure u => u.Detail,
            ForeignKeyFailure fk => fk.Detail,
            StorageFailure s => s.Detail,
        };
        if (failure is not null)
        {
            LogRecordFailed(logger, action, projectId, failure);
        }
    }

    public async ValueTask<T> RecordedAsync<T>(
        HttpContext context,
        T result,
        string projectId,
        string action,
        string targetType,
        string targetId,
        IReadOnlyDictionary<string, string>? metadata = null)
    {
        await RecordAsync(context, projectId, action, targetType, targetId, metadata);
        return result;
    }

    public static Dictionary<string, string> Details(params ReadOnlySpan<(string Key, string? Value)> entries)
    {
        var details = new Dictionary<string, string>(entries.Length, StringComparer.Ordinal);
        foreach (var (key, value) in entries)
        {
            if (value is { Length: > 0 })
            {
                details[key] = value;
            }
        }

        return details;
    }

    public async ValueTask<AuditPageOutcome> ListAsync(string projectId, AuditLogQuery query, bool includeIp, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Limit is < 1 or > MaxLimit)
        {
            return new AuditQueryInvalid($"limit must be an integer between 1 and {MaxLimit}.");
        }

        if (query.Action is { } action && (action.Length is 0 or > MaxActionLength || !action.All(IsActionChar)))
        {
            return new AuditQueryInvalid($"action must be 1-{MaxActionLength} characters of a-z, 0-9, '.' or '_'.");
        }

        string[]? actionPrefixes = null;
        if (query.ActionPrefix is { } rawPrefixes)
        {
            var parsed = rawPrefixes.Split(',', StringSplitOptions.TrimEntries);
            if (parsed.Length is 0 or > 8)
            {
                return new AuditQueryInvalid("actionPrefix must list between 1 and 8 prefixes.");
            }

            for (var i = 0; i < parsed.Length; i++)
            {
                var prefix = parsed[i];
                if (prefix.Length is 0 or > MaxActionLength || !prefix.All(IsActionChar))
                {
                    return new AuditQueryInvalid($"actionPrefix entries must be 1-{MaxActionLength} characters of a-z, 0-9, '.' or '_'.");
                }
            }

            actionPrefixes = parsed;
        }

        var boundary = OlderThan(query.Cursor);
        return CursorPagination.Parse(query.Limit ?? DefaultLimit, boundary is null ? query.Cursor : null) switch
        {
            PageRequest page => await QueryAsync(projectId, query.Action, actionPrefixes, boundary, page, includeIp, cancellationToken),
            PageRequestInvalid invalid => new AuditQueryInvalid(invalid.Message),
        };
    }

    private static FilterNode? OlderThan(string? cursor)
    {
        Span<byte> bytes = stackalloc byte[64];
        if (cursor is not { Length: > 0 and <= 64 }
            || !Base64Url.IsValid(cursor)
            || !Base64Url.TryDecodeFromChars(cursor, bytes, out var written))
        {
            return null;
        }

        var text = Encoding.ASCII.GetString(bytes[..written]);
        var separator = text.IndexOf(':');
        if (separator <= 0
            || !long.TryParse(text.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            || ticks > DateTimeOffset.MaxValue.UtcTicks)
        {
            return null;
        }

        var id = text[(separator + 1)..];
        if (id.Length != 26 || !Ulid.TryParse(id, out var parsed) || parsed.ToString() != id)
        {
            return null;
        }

        var timestamp = SystemDocuments.ToElement(SystemDocuments.Timestamp(new DateTimeOffset(ticks, TimeSpan.Zero)));
        return new FilterNode(FilterOperator.Or, Children:
        [
            new FilterNode(FilterOperator.Lt, "created_at", timestamp),
            new FilterNode(FilterOperator.And, Children:
            [
                new FilterNode(FilterOperator.Eq, "created_at", timestamp),
                new FilterNode(FilterOperator.Lt, "id", SystemDocuments.ToElement(id)),
            ]),
        ]);
    }

    private static ItemPage<AuditLogEntry> ToPage(QueryResponse response, int limit, bool includeIp) =>
        ToPage([.. response.Items.Select(doc => ToEntry(doc, includeIp))], limit);

    private static ItemPage<AuditLogEntry> ToPage(List<AuditLogEntry> entries, int limit)
    {
        AuditLogEntry[] items = [.. entries.Take(limit)];
        var next = entries.Count > limit
            ? Base64Url.EncodeToString(Encoding.ASCII.GetBytes(FormattableString.Invariant($"{items[^1].CreatedAt.UtcTicks}:{items[^1].Id}")))
            : null;
        return new ItemPage<AuditLogEntry>(items, next);
    }

    private async ValueTask<AuditPageOutcome> QueryAsync(
        string projectId,
        string? action,
        string[]? actionPrefixes,
        FilterNode? boundary,
        PageRequest page,
        bool includeIp,
        CancellationToken cancellationToken)
    {
        if (actionPrefixes is { Length: > 0 } && page.Offset == 0)
        {
            return await QueryPrefixedAsync(projectId, actionPrefixes, boundary, page, includeIp, cancellationToken).ConfigureAwait(false);
        }

        var filter = new FilterNode(FilterOperator.Eq, "project_id", SystemDocuments.ToElement(projectId));
        if (action is { Length: > 0 })
        {
            filter = new FilterNode(
                FilterOperator.And,
                Children: [filter, new FilterNode(FilterOperator.Eq, "action", SystemDocuments.ToElement(action))]);
        }

        if (actionPrefixes is { Length: > 0 })
        {
            var prefixFilter = actionPrefixes.Length == 1
                ? PrefixRange(actionPrefixes[0])
                : new FilterNode(
                    FilterOperator.Or,
                    Children: [.. actionPrefixes.Select(static prefix => PrefixRange(prefix))]);
            filter = new FilterNode(FilterOperator.And, Children: [filter, prefixFilter]);
        }

        if (boundary is not null)
        {
            filter = new FilterNode(FilterOperator.And, Children: [filter, boundary]);
        }

        var res = await engine.QueryAsync(
            SystemStore.SystemDb,
            Collection,
            new QueryRequest(
                Where: filter,
                Sort: [new SortSpec("created_at", SortDirection.Desc), new SortSpec("id", SortDirection.Desc)],
                Limit: page.Limit + 1,
                Offset: page.Offset,
                IncludeTotal: false),
            cancellationToken);
        return res switch
        {
            QueryResponse r => ToPage(r, page.Limit, includeIp),
            CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' is missing; call InitializeAsync first."),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<AuditPageOutcome> QueryPrefixedAsync(
        string projectId,
        string[] actionPrefixes,
        FilterNode? boundary,
        PageRequest page,
        bool includeIp,
        CancellationToken cancellationToken)
    {
        var merged = new Dictionary<string, AuditLogEntry>(StringComparer.Ordinal);
        foreach (var prefix in actionPrefixes)
        {
            List<FilterNode> children =
            [
                new FilterNode(FilterOperator.Eq, "project_id", SystemDocuments.ToElement(projectId)),
                PrefixRange(prefix),
            ];
            if (boundary is not null)
            {
                children.Add(boundary);
            }

            var filter = new FilterNode(FilterOperator.And, Children: children);
            var res = await engine.QueryAsync(
                SystemStore.SystemDb,
                Collection,
                new QueryRequest(
                    Where: filter,
                    Sort: [new SortSpec("created_at", SortDirection.Desc), new SortSpec("id", SortDirection.Desc)],
                    Limit: page.Limit + 1,
                    Offset: 0,
                    IncludeTotal: false),
                cancellationToken);
            switch (res)
            {
                case QueryResponse response:
                    foreach (var document in response.Items)
                    {
                        var entry = ToEntry(document, includeIp);
                        merged.TryAdd(entry.Id, entry);
                    }

                    break;
                case CollectionNotFound nf:
                    return new SystemStorageError($"Collection '{nf.Name}' is missing; call InitializeAsync first.");
                case EngineValidationFailure invalid:
                    return new SystemStorageError(invalid.Message);
                case StorageFailure failure:
                    return new SystemStorageError(failure.Detail);
            }
        }

        var ordered = merged.Values
            .OrderByDescending(static entry => entry.CreatedAt)
            .ThenByDescending(static entry => entry.Id, StringComparer.Ordinal)
            .ToList();
        return ToPage(ordered, page.Limit);
    }

    private static FilterNode PrefixRange(string prefix) =>
        new(
            FilterOperator.And,
            Children:
            [
                new FilterNode(FilterOperator.Gte, "action", SystemDocuments.ToElement(prefix)),
                new FilterNode(FilterOperator.Lt, "action", SystemDocuments.ToElement(PrefixUpperBound(prefix))),
            ]);

    private static string PrefixUpperBound(string prefix) =>
        string.Create(prefix.Length, prefix, static (span, value) =>
        {
            value.AsSpan().CopyTo(span);
            span[^1] = (char)(span[^1] + 1);
        });

    public async ValueTask<int> PruneOldEntriesAsync(DateTimeOffset cutoff, CancellationToken cancellationToken)
    {
        var filter = new FilterNode(FilterOperator.Lt, "created_at", SystemDocuments.ToElement(SystemDocuments.Timestamp(cutoff)));
        var removed = 0;
        while (removed < MaxPrunePerPass)
        {
            var limit = Math.Min(PruneQueryLimit, MaxPrunePerPass - removed);
            var res = await engine.QueryAsync(
                SystemStore.SystemDb,
                Collection,
                new QueryRequest(Where: filter, Sort: [new SortSpec("created_at")], Select: IdOnlySelect, Limit: limit, IncludeTotal: false),
                cancellationToken);
            if (res is not QueryResponse { Items: { Count: > 0 } items })
            {
                break;
            }

            var batchDeleted = 0;
            foreach (var chunk in items.Chunk(PruneChunkSize))
            {
                var ids = new string[chunk.Length];
                for (var i = 0; i < chunk.Length; i++)
                {
                    ids[i] = chunk[i].Id;
                }

                var deleted = await engine.DeleteManyAsync(
                    SystemStore.SystemDb,
                    Collection,
                    new BulkDeleteRequest(new FilterNode(FilterOperator.In, "id", JsonSerializer.SerializeToElement(ids, ServerJson.Options))),
                    cancellationToken);
                var affected = deleted switch
                {
                    BulkWriteResponse response => response.Affected,
                    BulkWriteLimitExceeded or CollectionNotFound or EngineValidationFailure or UniqueConstraintFailure or ForeignKeyFailure or StorageFailure => -1,
                };
                if (affected <= 0)
                {
                    return removed + batchDeleted;
                }

                batchDeleted += affected;
            }

            removed += batchDeleted;
            if (items.Count < limit)
            {
                break;
            }
        }

        return removed;
    }

    private static AuditLogEntry ToEntry(StoredDocument doc, bool includeIp) =>
        new(
            doc.Id,
            SystemDocuments.ReadRequiredString(doc, "project_id"),
            SystemDocuments.ReadRequiredString(doc, "actor_type"),
            SystemDocuments.ReadRequiredString(doc, "actor_id"),
            SystemDocuments.ReadRequiredString(doc, "actor_label"),
            SystemDocuments.ReadRequiredString(doc, "action"),
            SystemDocuments.ReadRequiredString(doc, "target_type"),
            SystemDocuments.ReadRequiredString(doc, "target_id"),
            SystemDocuments.ReadTimestamp(doc, "created_at") ?? doc.CreatedAt,
            RedactMetadata(ReadMetadata(SystemDocuments.ReadString(doc, "metadata_json")), includeIp),
            includeIp ? SystemDocuments.ReadString(doc, "ip_address") : null);

    private static Dictionary<string, string>? RedactMetadata(Dictionary<string, string>? metadata, bool includeSensitive)
    {
        if (metadata is null || includeSensitive)
        {
            return metadata;
        }

        metadata.Remove("email");
        return metadata.Count == 0 ? null : metadata;
    }

    private static Dictionary<string, string>? ReadMetadata(string? json)
    {
        if (json is not { Length: > 0 })
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(json, ServerJson.Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static Dictionary<string, string>? Sanitize(IReadOnlyDictionary<string, string>? metadata)
    {
        if (metadata is not { Count: > 0 })
        {
            return null;
        }

        var clean = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in metadata)
        {
            if (clean.Count >= MaxMetadataEntries)
            {
                break;
            }

            if (key.Length is > 0 and <= MaxActionLength && value is not null)
            {
                clean[key] = Truncate(value, MaxMetadataValueLength);
            }
        }

        return clean;
    }

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];

    private static bool IsActionChar(char c) => c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '.' or '_';

    private static CreateCollectionRequest Definition() => new(
        Collection,
        CollectionMode.Schema,
        [
            new FieldDefinition("project_id", FieldType.Ref, Required: true, RefCollection: ProjectsCollection, OnDelete: OnDeleteAction.Cascade),
            new FieldDefinition("actor_type", FieldType.Text, Required: true),
            new FieldDefinition("actor_id", FieldType.Text, Required: true),
            new FieldDefinition("actor_label", FieldType.Text, Required: true),
            new FieldDefinition("action", FieldType.Text, Required: true),
            new FieldDefinition("target_type", FieldType.Text, Required: true),
            new FieldDefinition("target_id", FieldType.Text, Required: true),
            new FieldDefinition("metadata_json", FieldType.Text),
            new FieldDefinition("ip_address", FieldType.Text),
            new FieldDefinition("created_at", FieldType.DateTime, Required: true),
        ],
        [
            new IndexDefinition("audit_project_created", ["project_id", "created_at"]),
            new IndexDefinition(ActionIndex, ["project_id", "action", "created_at"]),
        ]);

    [LoggerMessage(EventId = 8109, Level = LogLevel.Warning, Message = "The audit index by action could not be built; lists filtered by action stay slow until the next start: {Detail}")]
    private static partial void LogActionIndexNotBuilt(ILogger logger, string detail);

    [LoggerMessage(EventId = 8100, Level = LogLevel.Warning, Message = "Audit record {Action} for project {ProjectId} was not stored: {Detail}")]
    private static partial void LogRecordFailed(ILogger logger, string action, string projectId, string detail);
}
