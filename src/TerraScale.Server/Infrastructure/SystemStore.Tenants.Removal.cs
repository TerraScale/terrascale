using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Features.Tenancy;

namespace TerraScale.Server.Infrastructure;

public sealed record TenantDatabaseNames(IReadOnlyList<string> Names, long Total);

public readonly record struct TenantRecordRemoved;

public readonly union TenantDatabaseNamesOutcome(TenantDatabaseNames, SystemStorageError);

public readonly union TenantIdOutcome(string, SystemStorageError);

public readonly union TenantRecordRemovalOutcome(TenantRecordRemoved, SystemNotFound, SystemStorageError);

public sealed partial class SystemStore
{
    internal const string UsedTenantIdsCol = "used_tenant_ids";
    internal const int MaxListedTenantDatabases = 100;

    internal const string AppRemovalsCol = TerraScale.Ui.Runtime.HostingCollections.AppRemovals;

    private async ValueTask<StartupOutcome> EnsureUsedTenantIdsAsync(CancellationToken cancellationToken)
    {
        var ready = await EnsureTenancyCollectionAsync(new CreateCollectionRequest(AppRemovalsCol, CollectionMode.Schema,
            [
                new FieldDefinition("project_id", FieldType.Text, Required: true, MaxLength: 128),
                new FieldDefinition("tenant_id", FieldType.Text, MaxLength: 128),
            ]), cancellationToken);
        if (ready is StartupFailed failed) { return failed; }
        return await EnsureTenancyCollectionAsync(
            new CreateCollectionRequest(
                UsedTenantIdsCol,
                CollectionMode.Schema,
                [new FieldDefinition("project_id", FieldType.Ref, Required: true, RefCollection: ProjectsCol, OnDelete: OnDeleteAction.Cascade)]),
            cancellationToken);
    }

    internal static TransactionOperation AppRemoval(string projectId, string? tenantId = null) =>
        new(TransactionOpKind.Upsert, AppRemovalsCol, tenantId is null ? "p_" + projectId : "t_" + projectId + "_" + tenantId,
            BuildJson(new Dictionary<string, object?> { ["project_id"] = projectId, ["tenant_id"] = tenantId }));

    internal async ValueTask<TenantLookupOutcome> FindTenantAsync(string projectId, string type, string externalId, CancellationToken cancellationToken) =>
        await GetTenantAsync(projectId, TenantIdentity.TenantId(projectId, type, externalId), cancellationToken) switch
        {
            TenantInfo first => first,
            SystemStorageError error => error,
            SystemNotFound => await FindLaterTenantAsync(projectId, type, externalId, cancellationToken),
        };

    internal async ValueTask<TenantLookupOutcome> FindPersonalTenantAsync(string projectId, string externalId, CancellationToken cancellationToken)
    {
        var firstId = TenantIdentity.TenantId(projectId, TenancyRules.PersonType, externalId);
        if (authCache.FindTenant(projectId, firstId) is { } cached)
        {
            return cached;
        }

        var epoch = authCache.Epoch;
        return await FindTenantAsync(projectId, TenancyRules.PersonType, externalId, cancellationToken) switch
        {
            TenantInfo found => authCache.RememberTenant(found, epoch),
            SystemNotFound notFound => notFound,
            SystemStorageError error => error,
        };
    }

    internal async ValueTask<TenantIdOutcome> NewTenantIdAsync(string projectId, string type, string externalId, CancellationToken cancellationToken)
    {
        var firstId = TenantIdentity.TenantId(projectId, type, externalId);
        return await engine.GetDocumentAsync(SystemDb, UsedTenantIdsCol, firstId, cancellationToken: cancellationToken) switch
        {
            StoredDocument => TenantIdentity.LaterTenantId(),
            DocumentNotFound => firstId,
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    internal async ValueTask<TenantDatabaseNamesOutcome> ListTenantDatabaseNamesAsync(string projectId, string tenantId, CancellationToken cancellationToken) =>
        await engine.QueryAsync(
            SystemDb,
            DatabasesCol,
            new QueryRequest(
                Where: new FilterNode(FilterOperator.And, Children: [EqFilter("project_id", projectId), EqFilter("tenant_id", tenantId)]),
                Sort: [new SortSpec("name")],
                Limit: MaxListedTenantDatabases,
                IncludeTotal: true),
            cancellationToken) switch
        {
            QueryResponse page => new TenantDatabaseNames([.. page.Items.Select(static doc => GetString(doc, "name"))], page.Total),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };

    internal async ValueTask<TenantRecordRemovalOutcome> RemoveTenantRecordAsync(TenantInfo tenant, JsonElement auditEntry, CancellationToken cancellationToken)
    {
        var firstId = TenantIdentity.TenantId(tenant.ProjectId, tenant.Type, tenant.ExternalId);
        List<TransactionOperation> operations =
        [
            new(TransactionOpKind.Upsert, UsedTenantIdsCol, firstId, BuildJson(new Dictionary<string, object?> { ["project_id"] = tenant.ProjectId })),
            AppRemoval(tenant.ProjectId, tenant.Id),
            new(TransactionOpKind.Delete, TenantsCol, tenant.Id),
            new(TransactionOpKind.Delete, PersonalTenantJobs.JobsCollection, firstId, IfExists: true),
            new(TransactionOpKind.Create, AuditStore.Collection, null, auditEntry),
        ];
        return await engine.ExecuteTransactionAsync(SystemDb, new TransactionRequest(operations, ReturnDocuments: false), cancellationToken) switch
        {
            TransactionResponse => new TenantRecordRemoved(),
            DocumentNotFound => new SystemNotFound($"Tenant '{tenant.Id}' not found."),
            ForeignKeyFailure => new SystemNotFound($"Tenant '{tenant.Id}' not found."),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<TenantLookupOutcome> FindLaterTenantAsync(string projectId, string type, string externalId, CancellationToken cancellationToken) =>
        await engine.QueryAsync(
            SystemDb,
            TenantsCol,
            new QueryRequest(
                Where: new FilterNode(FilterOperator.And, Children: [EqFilter("project_id", projectId), EqFilter("type", type), EqFilter("external_id", externalId)]),
                Limit: 1,
                IncludeTotal: false),
            cancellationToken) switch
        {
            QueryResponse { Items: [var doc, ..] } => ToTenantInfo(doc),
            QueryResponse => new SystemNotFound("Tenant not found."),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
}
