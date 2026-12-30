using System.Globalization;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Engine.Schema;
using TerraScale.Hosting;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting;

internal sealed class AppDomainStore(DocumentEngine engine, HostingDatabase database) : IServerInitializer
{
    internal const string Routes = "hosted_domains";
    internal const string Claims = "hosted_domain_claims";
    internal const string TenantField = "tenant_id";
    private const int PageSize = 1000;
    private const int MaxLoaded = 50_000;

    public int Order => 11;

    public async ValueTask<StartupOutcome> InitializeServerAsync(CancellationToken cancellationToken)
    {
        var project = database.LinkProjects
            ? new FieldDefinition("project_id", FieldType.Ref, Required: true, RefCollection: SystemStore.ProjectsCol, OnDelete: OnDeleteAction.Cascade)
            : new FieldDefinition("project_id", FieldType.Text, Required: true);
        CreateCollectionRequest[] definitions =
        [
            new(
                Routes,
                CollectionMode.Schema,
                [
                    project,
                    new FieldDefinition("host", FieldType.Text, Required: true, MinLength: 3, MaxLength: 255),
                    new FieldDefinition("path", FieldType.Text, Required: true, MinLength: 1, MaxLength: 1024),
                    new FieldDefinition("app", FieldType.Text, Required: true, MinLength: 1, MaxLength: 32),
                    new FieldDefinition("token", FieldType.Text, Required: true, MinLength: 40, MaxLength: 40),
                    new FieldDefinition(TenantField, FieldType.Text, MaxLength: 128),
                ],
                [
                    new IndexDefinition("hosted_domains_route", ["project_id", "host", "path"], Unique: true),
                    new IndexDefinition("hosted_domains_host", ["host"]),
                ]),
            new(
                Claims,
                CollectionMode.Schema,
                [
                    project,
                    new FieldDefinition("host", FieldType.Text, Required: true, Unique: true, MinLength: 3, MaxLength: 255),
                    new FieldDefinition("token", FieldType.Text, Required: true, MinLength: 40, MaxLength: 40),
                    new FieldDefinition(TenantField, FieldType.Text, MaxLength: 128),
                ],
                [new IndexDefinition("hosted_domain_claims_project", ["project_id"])]),
        ];
        foreach (var definition in definitions)
        {
            var created = await engine.CreateCollectionAsync(database.DatabaseKey, definition, cancellationToken);
            if (created is EngineValidationFailure or StorageFailure)
            {
                return new StartupFailed("App domains", "Could not create the app domain collections.");
            }
        }
        if (!await EnsureTenantFieldAsync(Routes, cancellationToken).ConfigureAwait(false)
            || !await EnsureTenantFieldAsync(Claims, cancellationToken).ConfigureAwait(false))
        {
            return new StartupFailed("App domains", "Could not add tenant_id to the app domain collection.");
        }
        return new StartupReady();
    }

    private async ValueTask<bool> EnsureTenantFieldAsync(string collection, CancellationToken cancellationToken)
    {
        var existing = await engine.GetCollectionAsync(database.DatabaseKey, collection, cancellationToken).ConfigureAwait(false);
        var present = existing switch
        {
            CollectionDefinition definition => definition.Fields.Any(static f => string.Equals(f.Name, TenantField, StringComparison.Ordinal)),
            CollectionNotFound or StorageFailure => (bool?)null,
        };
        if (present is null)
        {
            return false;
        }
        if (present.Value)
        {
            return true;
        }
        return await engine.AddFieldAsync(
            database.DatabaseKey,
            collection,
            new FieldDefinition(TenantField, FieldType.Text, MaxLength: 128),
            cancellationToken).ConfigureAwait(false) switch
        {
            CollectionDefinition => true,
            CollectionNotFound or EngineValidationFailure or UniqueConstraintFailure or ForeignKeyFailure or StorageFailure => false,
        };
    }

    internal async ValueTask<AppDomainSetOutcome> ListProjectAsync(string projectId, CancellationToken cancellationToken, bool includeClaims = true)
    {
        var where = Eq("project_id", projectId);
        return await QueryAllAsync(Routes, where, ReadRecord, AppDomainRules.MaxPerProject * 4, cancellationToken) is { } records
            ? includeClaims ? await ClaimsForAsync(records, cancellationToken) : new AppDomainSet(records, [])
            : AppDomainError.Storage();
    }

    internal async ValueTask<AppDomainSetOutcome> ListAllAsync(CancellationToken cancellationToken)
    {
        var records = await QueryAllAsync(Routes, null, ReadRecord, MaxLoaded, cancellationToken);
        var claims = records is null ? null : await QueryAllAsync(Claims, null, ReadClaim, MaxLoaded, cancellationToken);
        return records is not null && claims is not null ? new AppDomainSet(records, claims) : AppDomainError.Storage();
    }

    internal async ValueTask<AppDomainRecordOutcome> GetAsync(string projectId, string id, CancellationToken cancellationToken)
    {
        if (id is not { Length: 32 } || !Identifiers.IsValidDocumentId(id))
        {
            return AppDomainError.Missing();
        }
        return await engine.GetDocumentAsync(database.DatabaseKey, Routes, id, cancellationToken: cancellationToken) switch
        {
            StoredDocument document when ReadRecord(document) is { } record =>
                record.ProjectId == projectId ? record : AppDomainError.Missing(),
            StoredDocument => AppDomainError.Storage(),
            DocumentNotFound => AppDomainError.Missing(),
            CollectionNotFound or EngineValidationFailure or StorageFailure => AppDomainError.Storage(),
        };
    }

    internal async ValueTask<AppDomainRecordOutcome> InsertAsync(
        string projectId, string host, string path, string app, string token, string? tenantId, CancellationToken cancellationToken)
    {
        var id = AppDomainRules.RecordId(projectId, host, path);
        var fields = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["project_id"] = projectId,
            ["host"] = host,
            ["path"] = path,
            ["app"] = app,
            ["token"] = token,
        };
        if (tenantId is not null)
        {
            fields[TenantField] = tenantId;
        }
        var payload = JsonSerializer.SerializeToElement(fields, HostingJson.Options);
        return await engine.InsertDocumentAsync(database.DatabaseKey, Routes, payload, id, cancellationToken) switch
        {
            StoredDocument document when ReadRecord(document) is { } record => record,
            StoredDocument => AppDomainError.Storage(),
            UniqueConstraintFailure => AppDomainError.Exists(),
            ForeignKeyFailure => AppDomainError.Missing(),
            CollectionNotFound or DocumentNotFound or EngineValidationFailure or StorageFailure => AppDomainError.Storage(),
        };
    }

    internal async ValueTask<AppDomainRecordOutcome> UpdateTenantAsync(
        AppDomainRecord record, string? tenantId, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.SerializeToElement(
            new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                [TenantField] = tenantId,
            },
            HostingJson.Options);
        return await engine.UpdateDocumentConditionalAsync(
            database.DatabaseKey, Routes, record.Id, payload, partial: true, Stamp(record.UpdatedAt), cancellationToken) switch
        {
            StoredDocument document when ReadRecord(document) is { } updated => updated,
            StoredDocument => AppDomainError.Storage(),
            DocumentNotFound => AppDomainError.Missing(),
            PreconditionFailed or UniqueConstraintFailure => AppDomainError.Changed(),
            ForeignKeyFailure => AppDomainError.Missing(),
            CollectionNotFound or EngineValidationFailure or StorageFailure => AppDomainError.Storage(),
        };
    }

    internal async ValueTask<AppDomainWriteOutcome> DeleteAsync(AppDomainRecord record, CancellationToken cancellationToken) =>
        await engine.DeleteDocumentConditionalAsync(database.DatabaseKey, Routes, record.Id, Stamp(record.UpdatedAt), cancellationToken) switch
        {
            DocumentDeleted => new AppDomainDone(),
            DocumentNotFound => AppDomainError.Missing(),
            PreconditionFailed => AppDomainError.Changed(),
            CollectionNotFound or EngineValidationFailure or ForeignKeyFailure or StorageFailure => AppDomainError.Storage(),
        };

    internal async ValueTask<AppDomainClaimLookup> GetClaimAsync(string host, CancellationToken cancellationToken) =>
        await engine.GetDocumentAsync(database.DatabaseKey, Claims, AppDomainRules.ClaimId(host), cancellationToken: cancellationToken) switch
        {
            StoredDocument document when ReadClaim(document) is { } claim && claim.Host == host => claim,
            StoredDocument => AppDomainError.Storage(),
            DocumentNotFound => new AppDomainNoClaim(),
            CollectionNotFound or EngineValidationFailure or StorageFailure => AppDomainError.Storage(),
        };

    internal async ValueTask<AppDomainClaimOutcome> ClaimAsync(
        string host, string projectId, string token, AppDomainClaim? previous, CancellationToken cancellationToken)
    {
        var id = AppDomainRules.ClaimId(host);
        var fields = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["project_id"] = projectId,
            ["host"] = host,
            ["token"] = token,
        };
        var payload = JsonSerializer.SerializeToElement(fields, HostingJson.Options);
        if (previous is null)
        {
            return await engine.InsertDocumentAsync(database.DatabaseKey, Claims, payload, id, cancellationToken) switch
            {
                StoredDocument document when ReadClaim(document) is { } claim => claim,
                StoredDocument => AppDomainError.Storage(),
                UniqueConstraintFailure => AppDomainError.Changed(),
                ForeignKeyFailure => AppDomainError.Missing(),
                CollectionNotFound or DocumentNotFound or EngineValidationFailure or StorageFailure => AppDomainError.Storage(),
            };
        }
        return await engine.UpdateDocumentConditionalAsync(
            database.DatabaseKey, Claims, id, payload, partial: false, Stamp(previous.UpdatedAt), cancellationToken) switch
        {
            StoredDocument document when ReadClaim(document) is { } claim => claim,
            StoredDocument => AppDomainError.Storage(),
            DocumentNotFound or PreconditionFailed or UniqueConstraintFailure => AppDomainError.Changed(),
            ForeignKeyFailure => AppDomainError.Missing(),
            CollectionNotFound or EngineValidationFailure or StorageFailure => AppDomainError.Storage(),
        };
    }

    internal async ValueTask<AppDomainWriteOutcome> ReleaseAsync(AppDomainClaim claim, CancellationToken cancellationToken) =>
        await engine.DeleteDocumentConditionalAsync(database.DatabaseKey, Claims, claim.Id, Stamp(claim.UpdatedAt), cancellationToken) switch
        {
            DocumentDeleted or DocumentNotFound => new AppDomainDone(),
            PreconditionFailed => AppDomainError.Changed(),
            CollectionNotFound or EngineValidationFailure or ForeignKeyFailure or StorageFailure => AppDomainError.Storage(),
        };

    private async ValueTask<AppDomainSetOutcome> ClaimsForAsync(List<AppDomainRecord> records, CancellationToken cancellationToken)
    {
        var claims = new List<AppDomainClaim>();
        foreach (var host in records.Select(static record => record.Host).Distinct(StringComparer.Ordinal))
        {
            switch (await GetClaimAsync(host, cancellationToken))
            {
                case AppDomainClaim claim:
                    claims.Add(claim);
                    break;
                case AppDomainError error:
                    return error;
            }
        }
        return new AppDomainSet(records, claims);
    }

    private async ValueTask<List<T>?> QueryAllAsync<T>(
        string collection, FilterNode? where, Func<StoredDocument, T?> read, int max, CancellationToken cancellationToken)
        where T : class
    {
        var items = new List<T>();
        string? cursor = null;
        do
        {
            var request = new QueryRequest(Where: where, Sort: [new SortSpec("id")], Limit: PageSize, Cursor: cursor, IncludeTotal: false);
            switch (await engine.QueryAsync(database.DatabaseKey, collection, request, cancellationToken))
            {
                case QueryResponse page:
                    foreach (var document in page.Items)
                    {
                        if (read(document) is not { } item)
                        {
                            return null;
                        }
                        items.Add(item);
                    }
                    if (items.Count > max)
                    {
                        return null;
                    }
                    cursor = page.Items.Count == PageSize ? page.NextCursor : null;
                    break;
                default:
                    return null;
            }
        }
        while (cursor is not null);
        return items;
    }

    private static FilterNode Eq(string field, string value) =>
        new(FilterOperator.Eq, field, JsonSerializer.SerializeToElement(value, HostingJson.Options));

    private static string Stamp(DateTimeOffset value) => value.ToString("O", CultureInfo.InvariantCulture);

    private static AppDomainRecord? ReadRecord(StoredDocument document) =>
        Text(document, "project_id") is { } projectId && AppOrigins.IsValidProjectId(projectId)
        && Text(document, "host") is { } host && Text(document, "path") is { } path
        && Text(document, "app") is { } app && AppOrigins.IsValidName(app)
        && Text(document, "token") is { } token && AppDomainRules.IsToken(token)
        && document.Id == AppDomainRules.RecordId(projectId, host, path)
            ? new AppDomainRecord(document.Id, projectId, host, path, app, token, document.CreatedAt, document.UpdatedAt, OptionalText(document, TenantField))
            : null;

    private static AppDomainClaim? ReadClaim(StoredDocument document) =>
        Text(document, "project_id") is { } projectId && AppOrigins.IsValidProjectId(projectId)
        && Text(document, "host") is { } host && Text(document, "token") is { } token && AppDomainRules.IsToken(token)
        && document.Id == AppDomainRules.ClaimId(host)
            ? new AppDomainClaim(document.Id, host, projectId, token, document.UpdatedAt, document.UpdatedAt)
            : null;

    private static string? Text(StoredDocument document, string field) =>
        document.Data.TryGetValue(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? OptionalText(StoredDocument document, string field) =>
        Text(document, field) is { Length: > 0 } value ? value : null;
}
