using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Engine.Storage;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class FeatureGateStore(DocumentEngine engine, SystemStore systemStore) : IDisposable
{
    internal ValueTask<bool> IsPlatformOwnerAsync(string userId, CancellationToken cancellationToken) =>
        systemStore.IsVerifiedPlatformOwnerAsync(userId, cancellationToken);
    internal const string Collection = "auth_features";
    private const int MaxSettings = 500;
    private const string DefaultScope = "";
    private const string Project = "project_id";
    private const string Key = "feature_key";
    private const string Tenant = "tenant_id";
    private const string Enabled = "enabled";
    private const string Parent = "default_id";
    private readonly KeyedGatePool _writes = new();

    internal static CreateCollectionRequest Definition() => new(
        Collection,
        CollectionMode.Schema,
        [
            new FieldDefinition(Project, FieldType.Ref, Required: true, RefCollection: SystemStore.ProjectsCol, OnDelete: OnDeleteAction.Cascade),
            new FieldDefinition(Key, FieldType.Text, Required: true, MinLength: 1, MaxLength: 64),
            new FieldDefinition(Tenant, FieldType.Text, Required: true, MaxLength: 128),
            new FieldDefinition(Parent, FieldType.Ref, RefCollection: Collection, OnDelete: OnDeleteAction.Cascade),
            new FieldDefinition(Enabled, FieldType.Bool, Required: true),
        ],
        [new IndexDefinition("project_feature_scope", [Project, Key, Tenant], Unique: true)]);

    public void Dispose() => _writes.Dispose();

    public async ValueTask<FeatureDecisionOutcome> EvaluateAsync(
        string projectId,
        string key,
        string? tenantId,
        CancellationToken cancellationToken)
    {
        if (Validate(projectId, key, tenantId) is { } invalid)
        {
            return new SystemStorageError(invalid.Message);
        }

        var scope = tenantId is null
            ? Eq(Tenant, DefaultScope)
            : new FilterNode(FilterOperator.In, Tenant, JsonSerializer.SerializeToElement(new[] { DefaultScope, tenantId }, ServerJson.Options));
        var where = new FilterNode(FilterOperator.And, Children: [Eq(Project, projectId), Eq(Key, key), scope]);
        var query = new QueryRequest(Where: where, Sort: [new SortSpec(Tenant, SortDirection.Desc)], Limit: 1, IncludeTotal: false);
        var result = await engine.QueryAsync(SystemStore.SystemDb, Collection, query, cancellationToken);
        return result switch
        {
            QueryResponse { Items: [var row] } => new FeatureDecision(key, IsEnabled(row), IsDefault(row) ? "default" : "tenant"),
            QueryResponse => new FeatureDecision(key, PlatformIdentity.IsPlatformProject(projectId) && !PlatformFeatures.Restricted(key), "missing"),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    internal async ValueTask<ProductGrantsOutcome> ProductsAsync(string userId, CancellationToken cancellationToken)
    {
        var where = new FilterNode(FilterOperator.And, Children:
        [
            Eq(Project, PlatformIdentity.ProjectId),
            new FilterNode(FilterOperator.In, Key, JsonSerializer.SerializeToElement(new[] { PlatformFeatures.Apps, PlatformFeatures.Containers, PlatformFeatures.Registry }, ServerJson.Options)),
            new FilterNode(FilterOperator.In, Tenant, JsonSerializer.SerializeToElement(new[] { DefaultScope, userId }, ServerJson.Options)),
        ]);
        var query = new QueryRequest(Where: where, Sort: [new SortSpec(Tenant, SortDirection.Desc)], Limit: 6, IncludeTotal: false);
        return await engine.QueryAsync(SystemStore.SystemDb, Collection, query, cancellationToken) switch
        {
            QueryResponse page => ResolveProducts(page.Items),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private static ProductGrants ResolveProducts(IReadOnlyList<StoredDocument> rows)
    {
        bool Granted(string key) => rows.FirstOrDefault(row => SystemDocuments.ReadRequiredString(row, Key) == key) is { } row
            ? IsEnabled(row)
            : !PlatformFeatures.Restricted(key);

        var containers = Granted(PlatformFeatures.Containers);
        return new ProductGrants(Granted(PlatformFeatures.Apps), containers, containers && Granted(PlatformFeatures.Registry));
    }

    internal async ValueTask<FeatureListOutcome> ListAsync(string projectId, CancellationToken cancellationToken)
    {
        var query = new QueryRequest(
            Where: Eq(Project, projectId),
            Sort: [new SortSpec(Key), new SortSpec(Tenant)],
            Limit: 1000);
        var result = await engine.QueryAsync(SystemStore.SystemDb, Collection, query, cancellationToken);
        return result switch
        {
            QueryResponse page when page.Total > page.Items.Count => new SystemStorageError("Feature settings exceed the project read limit."),
            QueryResponse page => ToList(page.Items),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private static FeatureList ToList(IReadOnlyList<StoredDocument> rows)
    {
        var items = new List<FeatureDefinition>();
        foreach (var group in rows.GroupBy(static row => SystemDocuments.ReadRequiredString(row, Key), StringComparer.Ordinal))
        {
            var overrides = group.Where(static row => !IsDefault(row))
                .Select(static row => new FeatureOverride(SystemDocuments.ReadRequiredString(row, Tenant), IsEnabled(row)));
            items.Add(new FeatureDefinition(group.Key, IsEnabled(group.First()), [.. overrides]));
        }

        return new FeatureList(items);
    }

    internal async ValueTask<FeatureChangeOutcome> SetAsync(
        string projectId,
        string key,
        string? tenantId,
        bool enabled,
        bool createOnly,
        TransactionOperation auditOperation,
        CancellationToken cancellationToken)
    {
        if (Validate(projectId, key, tenantId) is { } invalid)
        {
            return invalid;
        }

        await using var lease = await _writes.AcquireAsync(projectId, cancellationToken);
        var count = await engine.CountDocumentsAsync(SystemStore.SystemDb, Collection, Eq(Project, projectId), cancellationToken);
        return count switch
        {
            long total => await SaveAsync(projectId, key, tenantId ?? DefaultScope, enabled, createOnly, total >= MaxSettings, auditOperation, cancellationToken),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<FeatureChangeOutcome> SaveAsync(
        string projectId,
        string key,
        string scope,
        bool enabled,
        bool createOnly,
        bool atCapacity,
        TransactionOperation auditOperation,
        CancellationToken cancellationToken)
    {
        var id = SettingId(projectId, key, scope);
        var payload = SystemDocuments.BuildJson(new Dictionary<string, object?>
        {
            [Project] = projectId,
            [Key] = key,
            [Tenant] = scope,
            [Parent] = scope == DefaultScope ? null : SettingId(projectId, key, DefaultScope),
            [Enabled] = enabled,
        });
        if (atCapacity && createOnly)
        {
            return new SystemValidation($"A project can have at most {MaxSettings} feature defaults and overrides combined.");
        }

        var kind = createOnly
            ? TransactionOpKind.Create
            : atCapacity
                ? TransactionOpKind.Update
                : TransactionOpKind.Upsert;
        var featureOperation = new TransactionOperation(kind, Collection, id, payload);
        var result = await engine.ExecuteTransactionAsync(
            SystemStore.SystemDb,
            new TransactionRequest([featureOperation, auditOperation]),
            cancellationToken);
        return result switch
        {
            TransactionResponse => new FeatureChange(true),
            DocumentNotFound when atCapacity => new SystemValidation($"A project can have at most {MaxSettings} feature defaults and overrides combined."),
            DocumentNotFound nf => new SystemStorageError(nf.Id),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            UniqueConstraintFailure when createOnly => new FeatureAlreadyExists(),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            ForeignKeyFailure when scope != DefaultScope => new SystemValidation("Set a project default before adding a tenant override."),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    internal async ValueTask<FeatureChangeOutcome> DeleteAsync(
        string projectId,
        string key,
        string? tenantId,
        TransactionOperation auditOperation,
        CancellationToken cancellationToken)
    {
        if (Validate(projectId, key, tenantId) is { } invalid)
        {
            return invalid;
        }

        await using var lease = await _writes.AcquireAsync(projectId, cancellationToken);
        var id = SettingId(projectId, key, tenantId ?? DefaultScope);
        var result = await engine.ExecuteTransactionAsync(
            SystemStore.SystemDb,
            new TransactionRequest([new TransactionOperation(TransactionOpKind.Delete, Collection, id), auditOperation]),
            cancellationToken);
        return result switch
        {
            TransactionResponse => new FeatureChange(true),
            DocumentNotFound => new FeatureChange(false),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    internal static SystemValidation? Validate(string projectId, string key, string? tenantId)
    {
        if (key is not { Length: > 0 and <= 64 } || !char.IsAsciiLetterOrDigit(key[0]) || !key.All(IsKeyChar))
        {
            return new SystemValidation("Feature keys must be 1-64 ASCII letters, digits, dots, underscores or hyphens and start with a letter or digit.");
        }

        if (tenantId is not null && (tenantId.Length is 0 or > 128 || !char.IsAsciiLetterOrDigit(tenantId[0]) || !tenantId.All(static c => IsKeyChar(c) || c == ':')))
        {
            return new SystemValidation("tenantId must be 1-128 ASCII letters, digits, dots, underscores, hyphens or colons and start with a letter or digit.");
        }

        if (PlatformIdentity.IsPlatformProject(projectId))
        {
            if (!PlatformFeatures.Restricted(key) && key is not (PlatformFeatures.Apps or PlatformFeatures.Functions or PlatformFeatures.Signups or PlatformFeatures.Checkout or PlatformFeatures.Projects or PlatformFeatures.Databases or PlatformFeatures.Webhooks))
            {
                return new SystemValidation("Choose a built-in platform feature.");
            }
            if (key == PlatformFeatures.Signups && tenantId is not null)
            {
                return new SystemValidation("Account registration only supports a global default.");
            }
        }

        return null;
    }

    private static bool IsKeyChar(char value) => char.IsAsciiLetterOrDigit(value) || value is '.' or '_' or '-';

    private static bool IsEnabled(StoredDocument row) => row.Data[Enabled].ValueKind == JsonValueKind.True;

    private static bool IsDefault(StoredDocument row) => SystemDocuments.ReadString(row, Tenant) == DefaultScope;

    private static FilterNode Eq(string field, string value) => new(FilterOperator.Eq, field, SystemDocuments.ToElement(value));

    private static string SettingId(string projectId, string key, string scope) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{projectId}/{key}/{scope}")));
}
