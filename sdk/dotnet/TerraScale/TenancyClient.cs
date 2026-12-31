using System.Globalization;

namespace TerraScale;

public sealed partial class TenancyClient
{
    private readonly SdkTransport _transport;
    private readonly string _path;

    internal TenancyClient(SdkTransport transport, string projectId)
    {
        _transport = transport;
        ProjectId = projectId;
        _path = ProjectsClient.ProjectPath(projectId);
    }

    public string ProjectId { get; }

    public Task<GetTenancySettingsOutcome> GetSettingsAsync(CancellationToken cancellationToken = default) =>
        _transport.GetAsync<TenancySettings, GetTenancySettingsOutcome>(
            $"{_path}/tenancy",
            SdkWireJsonContext.Default.TenancySettings,
            static body => body,
            cancellationToken);

    public Task<UpdateTenancySettingsOutcome> UpdateSettingsAsync(TenancySettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return _transport.SendBodyAsync<TenancySettings, TenancySettings, UpdateTenancySettingsOutcome>(
            HttpMethod.Put,
            $"{_path}/tenancy",
            settings,
            SdkWireJsonContext.Default.TenancySettings,
            SdkWireJsonContext.Default.TenancySettings,
            static body => body,
            cancellationToken);
    }

    public Task<ListTenantsOutcome> ListTenantsAsync(TenantDirectoryQuery? query = null, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<TenantListResponse, ListTenantsOutcome>(
            SdkPath.WithQuery(
                $"{_path}/tenants",
                ("search", query?.Search),
                ("type", query?.Type),
                ("limit", Number(query?.Limit)),
                ("cursor", query?.Cursor)),
            SdkWireJsonContext.Default.TenantListResponse,
            static body => body,
            cancellationToken);

    public Task<EnsureTenantOutcome> EnsureTenantAsync(EnsureTenantRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<EnsureTenantRequest, TenantInfo, EnsureTenantOutcome>(
            HttpMethod.Post,
            $"{_path}/tenants",
            request,
            SdkWireJsonContext.Default.EnsureTenantRequest,
            SdkWireJsonContext.Default.TenantInfo,
            static body => body,
            cancellationToken);
    }

    public Task<EnsureTenantOutcome> EnsureTenantAsync(
        string type,
        string externalId,
        string displayName,
        IReadOnlyDictionary<string, string>? attributes = null,
        CancellationToken cancellationToken = default) =>
        EnsureTenantAsync(new EnsureTenantRequest(type, externalId, displayName, attributes), cancellationToken);

    public Task<GetTenantOutcome> GetPersonalTenantAsync(string app, string userId, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<TenantInfo, GetTenantOutcome>(
            $"{_path}/apps/{SdkPath.Segment(app)}/users/{SdkPath.Segment(userId)}/tenant",
            SdkWireJsonContext.Default.TenantInfo,
            static body => body,
            cancellationToken);

    public Task<GetTenantOutcome> GetTenantAsync(string tenantId, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<TenantInfo, GetTenantOutcome>(
            TenantPath(tenantId),
            SdkWireJsonContext.Default.TenantInfo,
            static body => body,
            cancellationToken);

    public Task<DeleteTenantOutcome> DeleteTenantAsync(string tenantId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(tenantId);
        return _transport.DeleteAsync<DeletedResponse, DeleteTenantOutcome>(
            TenantPath(tenantId),
            SdkWireJsonContext.Default.DeletedResponse,
            static body => body,
            cancellationToken);
    }

    public Task<EnsureTenantDatabaseOutcome> EnsureTenantDatabaseAsync(
        string tenantId,
        TenantDatabaseSpec spec,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(spec);
        return _transport.SendBodyAsync<TenantDatabaseSpec, DatabaseInfo, EnsureTenantDatabaseOutcome>(
            HttpMethod.Post,
            $"{TenantPath(tenantId)}/databases",
            spec,
            SdkWireJsonContext.Default.TenantDatabaseSpec,
            SdkWireJsonContext.Default.DatabaseInfo,
            static body => body,
            cancellationToken);
    }

    public async Task<ProvisionTenantDatabaseOutcome> ProvisionTenantDatabaseAsync(
        EnsureTenantRequest tenant,
        TenantDatabaseSpec database,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        ArgumentNullException.ThrowIfNull(database);
        var ensured = await EnsureTenantAsync(tenant, cancellationToken).ConfigureAwait(false);
        return ensured switch
        {
            TenantInfo info => await AttachAsync(info, database, cancellationToken).ConfigureAwait(false),
            ApiFailure failure => failure,
        };
    }

    public Task<ListDatabaseDirectoryOutcome> ListDatabaseDirectoryAsync(DatabaseDirectoryQuery? query = null, CancellationToken cancellationToken = default)
    {
        if (query is { AcrossTenants: true, TenantId: { Length: > 0 } })
        {
            throw new ArgumentException("AcrossTenants cannot be combined with TenantId.", nameof(query));
        }
        return _transport.GetAsync<DatabaseDirectoryPage, ListDatabaseDirectoryOutcome>(
            SdkPath.WithQuery(
                $"{_path}/database-directory",
                ("search", query?.Search),
                ("tenantId", query?.TenantId),
                ("environment", query?.Environment),
                ("service", query?.Service),
                ("limit", Number(query?.Limit)),
                ("cursor", query?.Cursor),
                ("acrossTenants", query is { AcrossTenants: true } ? "true" : null),
                ("template", query?.Template),
                ("version", Number(query?.Version)),
                ("state", query?.State),
                ("onlyRevisions", query is { OnlyRevisions: true } ? "true" : null)),
            SdkWireJsonContext.Default.DatabaseDirectoryPage,
            static body => body,
            cancellationToken);
    }

    public Task<ListSchemaTemplatesOutcome> ListSchemaTemplatesAsync(PageOptions page = default, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<SchemaTemplateList, ListSchemaTemplatesOutcome>(
            ProjectsClient.WithPage($"{_path}/schema-templates", page),
            SdkWireJsonContext.Default.SchemaTemplateList,
            static body => body,
            cancellationToken);

    public Task<ReadSchemaTemplateOutcome> GetSchemaTemplateAsync(string template, int version, CancellationToken cancellationToken = default) =>
        _transport.GetAsync<SchemaTemplateInfo, ReadSchemaTemplateOutcome>(
            $"{_path}/schema-templates/{SdkPath.Segment(template)}/{Number(version)}",
            SdkWireJsonContext.Default.SchemaTemplateInfo,
            static body => body,
            cancellationToken);

    public Task<CreateSchemaTemplateOutcome> CreateSchemaTemplateAsync(SchemaTemplateRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<SchemaTemplateRequest, SchemaTemplateInfo, CreateSchemaTemplateOutcome>(
            HttpMethod.Post,
            $"{_path}/schema-templates",
            request,
            SdkWireJsonContext.Default.SchemaTemplateRequest,
            SdkWireJsonContext.Default.SchemaTemplateInfo,
            static body => body,
            cancellationToken);
    }

    public Task<RolloutSchemaOutcome> RolloutSchemaAsync(SchemaRolloutRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return _transport.SendBodyAsync<SchemaRolloutRequest, SchemaRolloutResult, RolloutSchemaOutcome>(
            HttpMethod.Post,
            $"{_path}/schema-rollouts",
            request,
            SdkWireJsonContext.Default.SchemaRolloutRequest,
            SdkWireJsonContext.Default.SchemaRolloutResult,
            static body => body,
            cancellationToken);
    }

    public Task<RolloutSchemaOutcome> PreviewSchemaRolloutAsync(
        string template,
        int version,
        IReadOnlyList<string> databases,
        CancellationToken cancellationToken = default) =>
        RolloutSchemaAsync(new SchemaRolloutRequest(template, version, databases, Preview: true), cancellationToken);

    public Task<RolloutSchemaOutcome> ApplySchemaRolloutAsync(
        string template,
        int version,
        IReadOnlyList<string> databases,
        CancellationToken cancellationToken = default) =>
        RolloutSchemaAsync(new SchemaRolloutRequest(template, version, databases, Preview: false), cancellationToken);

    public DatabaseClient Database(DatabaseInfo database)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentException.ThrowIfNullOrEmpty(database.Name);
        return new DatabaseClient(_transport, database.ProjectId is { Length: > 0 } projectId ? projectId : ProjectId, database.Name);
    }

    private async Task<ProvisionTenantDatabaseOutcome> AttachAsync(TenantInfo tenant, TenantDatabaseSpec database, CancellationToken cancellationToken)
    {
        var attached = await EnsureTenantDatabaseAsync(tenant.Id, database, cancellationToken).ConfigureAwait(false);
        return attached switch
        {
            DatabaseInfo info => new ProvisionedTenantDatabase(tenant, info),
            ApiFailure failure => failure,
        };
    }

    private string TenantPath(string tenantId) => $"{_path}/tenants/{SdkPath.Segment(tenantId)}";

    private static string? Number(int? value) => value?.ToString(CultureInfo.InvariantCulture);
}
