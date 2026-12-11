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

    public async ValueTask<AuditStoreInitOutcome> InitializeAsync(CancellationToken cancellationToken)
    {
        var outcome = await engine.CreateCollectionAsync(SystemStore.SystemDb, Definition(), cancellationToken);
        return outcome switch
        {
            CollectionDefinition => new AuditStoreReady(Collection),
            CollectionAlreadyExists => new AuditStoreReady(Collection),
            EngineValidationFailure v => new SystemStorageError($"System schema invalid for '{Collection}': {v.Message}"),
            StorageFailure s => new SystemStorageError($"System storage failed for '{Collection}': {s.Detail}"),
        };
    }

    public async ValueTask RecordAsync(
        HttpContext context,
        string projectId,
        string action,
        string targetType,
        string targetId,
        IReadOnlyDictionary<string, string>? metadata = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        var caller = await auth.ResolveCallerAsync(context, CancellationToken.None);
        var (actorType, actorId, actorLabel) = caller switch
        {
            AuthenticatedUser user => (AuditActors.User, user.UserId, user.Email),
            AuthenticatedApiKey key => (AuditActors.ApiKey, key.KeyId, key.Prefix is { Length: > 0 } prefix ? $"{prefix}…" : key.Name),
            UnauthorizedCaller => (AuditActors.System, AuditActors.System, AuditActors.System),
        };
        await InsertAsync(context, projectId, action, targetType, targetId, metadata, actorType, actorId, actorLabel);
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

        var inserted = await engine.InsertDocumentAsync(
            SystemStore.SystemDb,
            Collection,
            SystemDocuments.BuildJson(values),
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

        return CursorPagination.Parse(query.Limit ?? DefaultLimit, query.Cursor) switch
        {
            PageRequest page => await QueryAsync(projectId, query.Action, page, includeIp, cancellationToken),
            PageRequestInvalid invalid => new AuditQueryInvalid(invalid.Message),
        };
    }

    private async ValueTask<AuditPageOutcome> QueryAsync(
        string projectId,
        string? action,
        PageRequest page,
        bool includeIp,
        CancellationToken cancellationToken)
    {
        var filter = new FilterNode(FilterOperator.Eq, "project_id", SystemDocuments.ToElement(projectId));
        if (action is { Length: > 0 })
        {
            filter = new FilterNode(
                FilterOperator.And,
                Children: [filter, new FilterNode(FilterOperator.Eq, "action", SystemDocuments.ToElement(action))]);
        }

        var res = await engine.QueryAsync(
            SystemStore.SystemDb,
            Collection,
            new QueryRequest(
                Where: filter,
                Sort: [new SortSpec("created_at", SortDirection.Desc), new SortSpec("id", SortDirection.Desc)],
                Limit: page.Limit,
                Offset: page.Offset),
            cancellationToken);
        return res switch
        {
            QueryResponse r => new ItemPage<AuditLogEntry>(
                [.. r.Items.Select(doc => ToEntry(doc, includeIp))],
                CursorPagination.NextCursor(page, r.Items.Count, r.Total)),
            CollectionNotFound nf => new SystemStorageError($"Collection '{nf.Name}' is missing; call InitializeAsync first."),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<int> PruneOldEntriesAsync(DateTimeOffset cutoff, CancellationToken cancellationToken)
    {
        var filter = new FilterNode(FilterOperator.Lt, "created_at", SystemDocuments.ToElement(SystemDocuments.Timestamp(cutoff)));
        var res = await engine.QueryAsync(
            SystemStore.SystemDb,
            Collection,
            new QueryRequest(Where: filter, Sort: [new SortSpec("created_at")], Limit: 500, IncludeTotal: false),
            cancellationToken);
        if (res is not QueryResponse page)
        {
            return 0;
        }

        var removed = 0;
        for (var i = 0; i < page.Items.Count; i++)
        {
            var deleted = await engine.DeleteDocumentAsync(SystemStore.SystemDb, Collection, page.Items[i].Id, cancellationToken);
            if (deleted is DocumentDeleted)
            {
                removed++;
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
        ]);

    [LoggerMessage(EventId = 8100, Level = LogLevel.Warning, Message = "Audit record {Action} for project {ProjectId} was not stored: {Detail}")]
    private static partial void LogRecordFailed(ILogger logger, string action, string projectId, string detail);
}
