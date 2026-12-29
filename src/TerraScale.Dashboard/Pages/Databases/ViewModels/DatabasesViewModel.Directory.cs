using TerraScale.Dashboard.Pages.Databases.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Databases.ViewModels;

public readonly record struct DatabaseLookupFound(DatabaseInfo Info);

public readonly record struct DatabaseLookupMissing;

public readonly union DatabaseLookup(DatabaseLookupFound, DatabaseLookupMissing, ApiFailure);

internal sealed record DirectoryResolution(DatabasesContent Content, DatabasesQuery Effective, DashboardError? Notice, DashboardError? Error)
{
    public DashboardPreferenceState? Preferences { get; init; }
}

public sealed partial class DatabasesViewModel
{
    private static readonly DashboardError StaleDatabase = new(
        "Database not found",
        "That database was deleted or you no longer have access. Showing the directory instead.",
        StatusCodes.Status404NotFound,
        DashboardTones.Info,
        ApiErrorCodes.DatabaseNotFound);

    private static DashboardError DeletedDatabase(string database) => new(
        "Database deleted",
        $"{database} was deleted. Showing the directory instead.",
        StatusCodes.Status404NotFound,
        DashboardTones.Info,
        ApiErrorCodes.DatabaseNotFound);

    private static readonly DashboardError StaleTenant = new(
        "Tenant not found",
        "That tenant no longer exists or is outside your access. Showing all tenants instead.",
        StatusCodes.Status404NotFound,
        DashboardTones.Info,
        "tenant_not_found");

    private static readonly DashboardError StaleCursor = new(
        "Page expired",
        "That page of results is no longer available. Showing the first page.",
        StatusCodes.Status400BadRequest,
        DashboardTones.Info,
        ApiErrorCodes.ValidationError);

    private async Task<DirectoryResolution> ResolveAsync(
        TerraScaleClient sdk,
        string projectId,
        WorkspaceView view,
        DatabasesQuery query,
        bool interactive,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (query.Database.Length > 0)
        {
            return await LookupAsync(sdk, projectId, query.Database, cancellationToken) switch
            {
                DatabaseLookupFound found => await OpenAsync(sdk, projectId, query, found.Info, null, interactive, now, cancellationToken),
                DatabaseLookupMissing => await DirectoryAsync(sdk, projectId, view, query.Directory(), interactive, now, cancellationToken) with { Notice = StaleDatabase },
                ApiFailure failure => await DirectoryAsync(sdk, projectId, view, query.Directory(), interactive, now, cancellationToken) with
                {
                    Effective = query,
                    Error = DashboardErrorMapper.Map(failure),
                },
            };
        }

        return await DirectoryAsync(sdk, projectId, view, query, interactive, now, cancellationToken);
    }

    private async Task<DirectoryResolution> DirectoryAsync(
        TerraScaleClient sdk,
        string projectId,
        WorkspaceView view,
        DatabasesQuery query,
        bool interactive,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (query.View == DatabasesViews.Schemas)
        {
            var schemas = await SchemaVersionsLoader.LoadAsync(sdk, projectId, view, cancellationToken);
            return new DirectoryResolution(new SchemaListing(schemas), query, null, null);
        }

        if (query.View == DatabasesViews.Tenants && query.Tenant.Length > 0)
        {
            return await TenantAsync(sdk, projectId, query, interactive, now, cancellationToken);
        }

        if (query.View == DatabasesViews.Tenants && query.AcrossTenants)
        {
            return await AcrossAsync(sdk, projectId, query, cancellationToken);
        }

        if (query.View == DatabasesViews.Tenants)
        {
            return await TenantListAsync(sdk, projectId, query, cancellationToken);
        }

        var matchesTask = query.Search.Length > 0 && query.IsFirstPage
            ? MatchesAsync(sdk.Tenancy(projectId), query.Search, cancellationToken)
            : Task.FromResult<DirectoryMatches?>(null);
        var (page, effective, notice) = await PageAsync(sdk, projectId, query, null, cancellationToken);
        return new DirectoryResolution(new StandardListing(page) { Matches = await matchesTask }, effective, notice, null);
    }

    private static async Task<DirectoryMatches?> MatchesAsync(TenancyClient tenancy, string search, CancellationToken cancellationToken)
    {
        var tenantsTask = tenancy.ListTenantsAsync(new TenantDirectoryQuery(search, null, DatabasesRoutes.MatchLimit, null), cancellationToken);
        var databasesTask = tenancy.ListDatabaseDirectoryAsync(
            new DatabaseDirectoryQuery(Search: search, Limit: DatabasesRoutes.MatchLimit, AcrossTenants: true),
            cancellationToken);
        var tenants = await tenantsTask switch
        {
            TenantListResponse list => new TenantMatches(list.Items, list.NextCursor is not null, null),
            ApiFailure failure when Quiet(failure) => null,
            ApiFailure failure => new TenantMatches([], false, DashboardErrorMapper.Map(failure)),
        };
        var databases = await databasesTask switch
        {
            DatabaseDirectoryPage page => PageOf(page),
            ApiFailure failure when Quiet(failure) => null,
            ApiFailure failure => DirectoryPage.Failed(DashboardErrorMapper.Map(failure)),
        };
        return tenants is null && databases is null ? null : new DirectoryMatches(tenants, databases);
    }

    private static bool Quiet(ApiFailure failure) =>
        failure.StatusCode is StatusCodes.Status401Unauthorized or StatusCodes.Status403Forbidden or StatusCodes.Status404NotFound or StatusCodes.Status409Conflict;

    private static async Task<DirectoryResolution> AcrossAsync(TerraScaleClient sdk, string projectId, DatabasesQuery query, CancellationToken cancellationToken)
    {
        var tenancy = sdk.Tenancy(projectId);
        var outcome = await tenancy.ListDatabaseDirectoryAsync(AcrossQuery(query, Blank(query.Cursor)), cancellationToken);
        if (outcome is ApiFailure { Code: ApiErrorCodes.ValidationError } && query.Cursor.Length > 0)
        {
            var retried = await tenancy.ListDatabaseDirectoryAsync(AcrossQuery(query, null), cancellationToken);
            return new DirectoryResolution(new TenantListing([], null, null) { Databases = PageOf(retried) }, query with { Cursor = string.Empty }, StaleCursor, null);
        }

        return new DirectoryResolution(new TenantListing([], null, null) { Databases = PageOf(outcome) }, query, null, null);
    }

    private static DatabaseDirectoryQuery AcrossQuery(DatabasesQuery query, string? cursor) => new(
        Search: Blank(query.Search),
        Environment: Blank(query.Filters.Environment),
        Service: Blank(query.Filters.Service),
        Limit: DatabasesRoutes.PageSize,
        Cursor: cursor,
        AcrossTenants: true,
        Template: Blank(query.Filters.Template),
        Version: query.Filters.Version,
        State: Blank(query.Filters.State));

    private static async Task<DirectoryResolution> TenantListAsync(TerraScaleClient sdk, string projectId, DatabasesQuery query, CancellationToken cancellationToken)
    {
        var tenancy = sdk.Tenancy(projectId);
        var first = await tenancy.ListTenantsAsync(new TenantDirectoryQuery(Blank(query.Search), Blank(query.Type), DatabasesRoutes.PageSize, Blank(query.Cursor)), cancellationToken);
        if (first is ApiFailure { Code: ApiErrorCodes.ValidationError } && query.Cursor.Length > 0)
        {
            var retried = await tenancy.ListTenantsAsync(new TenantDirectoryQuery(Blank(query.Search), Blank(query.Type), DatabasesRoutes.PageSize, null), cancellationToken);
            return new DirectoryResolution(TenantsOf(retried), query with { Cursor = string.Empty, Tenant = string.Empty }, StaleCursor, null);
        }

        return new DirectoryResolution(TenantsOf(first), query with { Tenant = string.Empty }, null, null);
    }

    private async Task<DirectoryResolution> TenantAsync(TerraScaleClient sdk, string projectId, DatabasesQuery query, bool interactive, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var tenancy = sdk.Tenancy(projectId);
        var tenantTask = tenancy.GetTenantAsync(query.Tenant, cancellationToken);
        var templatesTask = TemplatesAsync(tenancy, cancellationToken);
        var pageTask = PageAsync(sdk, projectId, query, query.Tenant, cancellationToken);
        var tenantOutcome = await tenantTask;
        var (page, effective, notice) = await pageTask;
        var templates = await templatesTask;
        return tenantOutcome switch
        {
            TenantInfo tenant when !query.Overview && page.Error is null && page.Rows.Count == 1 && page.NextCursor is null && query.Search.Length == 0 && query.IsFirstPage =>
                await OpenAsync(sdk, projectId, effective, page.Rows[0].Info, new TenantContext(tenant, false, templates), interactive, now, cancellationToken),
            TenantInfo tenant => new DirectoryResolution(new TenantDatabases(tenant, page, templates), effective, notice, null),
            ApiFailure { StatusCode: StatusCodes.Status404NotFound } => await TenantListAsync(sdk, projectId, query with { Tenant = string.Empty, Search = string.Empty, Cursor = string.Empty, Overview = false }, cancellationToken) with { Notice = StaleTenant },
            ApiFailure failure => await TenantListAsync(sdk, projectId, query with { Tenant = string.Empty, Overview = false }, cancellationToken) with
            {
                Effective = query,
                Error = DashboardErrorMapper.Map(failure),
            },
        };
    }

    private sealed record TenantContext(TenantInfo Tenant, bool HasSiblings, IReadOnlyList<SchemaTemplateInfo> Templates);

    private async Task<DirectoryResolution> OpenAsync(
        TerraScaleClient sdk,
        string projectId,
        DatabasesQuery query,
        DatabaseInfo info,
        TenantContext? known,
        bool interactive,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var detailTask = DetailAsync(sdk, projectId, info.Name, query.Collection, query.Range, now, cancellationToken);
        var recentTask = interactive ? RecordRecentAsync(sdk, projectId, info.Name, cancellationToken) : null;
        var context = info.Tenant is { } binding
            ? known ?? await TenantContextAsync(sdk, projectId, binding.TenantId, cancellationToken)
            : null;
        var detail = await detailTask;
        DashboardPreferenceState? recent = null;
        if (recentTask is not null)
        {
            if (recentTask.IsCompletedSuccessfully)
            {
                recent = await recentTask;
            }
            else
            {
                _ = recentTask.ContinueWith(static _ => { }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }

        var cleared = query with { Search = string.Empty, Cursor = string.Empty, Type = string.Empty, AcrossTenants = false, Filters = DirectoryFilters.None, Overview = false };
        var effective = info.Tenant is { } owner
            ? cleared with { View = DatabasesViews.Tenants, Tenant = owner.TenantId, Database = info.Name }
            : cleared with { View = DatabasesViews.Standard, Tenant = string.Empty, Database = info.Name };
        return new DirectoryResolution(
            new DatabaseOpened(info, detail, context?.Tenant, context?.HasSiblings ?? false, context?.Templates ?? []),
            effective,
            null,
            null)
        {
            Preferences = recent,
        };
    }

    private static async Task<TenantContext?> TenantContextAsync(TerraScaleClient sdk, string projectId, string tenantId, CancellationToken cancellationToken)
    {
        var tenancy = sdk.Tenancy(projectId);
        var tenantTask = tenancy.GetTenantAsync(tenantId, cancellationToken);
        var siblingsTask = tenancy.ListDatabaseDirectoryAsync(new DatabaseDirectoryQuery(TenantId: tenantId, Limit: 2), cancellationToken);
        var templates = await TemplatesAsync(tenancy, cancellationToken);
        var siblings = await siblingsTask switch
        {
            DatabaseDirectoryPage page => page.Items.Count > 1 || page.NextCursor is not null,
            ApiFailure => true,
        };
        return await tenantTask switch
        {
            TenantInfo tenant => new TenantContext(tenant, siblings, templates),
            ApiFailure => null,
        };
    }

    private static async Task<(DirectoryPage Page, DatabasesQuery Effective, DashboardError? Notice)> PageAsync(
        TerraScaleClient sdk,
        string projectId,
        DatabasesQuery query,
        string? tenantId,
        CancellationToken cancellationToken)
    {
        var tenancy = sdk.Tenancy(projectId);
        var outcome = await tenancy.ListDatabaseDirectoryAsync(DirectoryQuery(query, tenantId, Blank(query.Cursor)), cancellationToken);
        if (outcome is ApiFailure { Code: ApiErrorCodes.ValidationError } && query.Cursor.Length > 0)
        {
            var retried = await tenancy.ListDatabaseDirectoryAsync(DirectoryQuery(query, tenantId, null), cancellationToken);
            return (PageOf(retried), query with { Cursor = string.Empty }, StaleCursor);
        }

        return (PageOf(outcome), query, null);
    }

    private static DatabaseDirectoryQuery DirectoryQuery(DatabasesQuery query, string? tenantId, string? cursor) =>
        new(Search: Blank(query.Search), TenantId: tenantId, Limit: DatabasesRoutes.PageSize, Cursor: cursor);

    private static DirectoryPage PageOf(ListDatabaseDirectoryOutcome outcome) => outcome switch
    {
        DatabaseDirectoryPage page => PageOf(page),
        ApiFailure failure => DirectoryPage.Failed(DashboardErrorMapper.Map(failure)),
    };

    private static DirectoryPage PageOf(DatabaseDirectoryPage page) =>
        new([.. page.Items.Select(static entry => new DirectoryRow(entry))], page.NextCursor, page.Total, null);

    private static TenantListing TenantsOf(ListTenantsOutcome outcome) => outcome switch
    {
        TenantListResponse list => new TenantListing(list.Items, list.NextCursor, null),
        ApiFailure failure => new TenantListing([], null, DashboardErrorMapper.Map(failure)),
    };

    private static async Task<DatabaseLookup> LookupAsync(TerraScaleClient sdk, string projectId, string database, CancellationToken cancellationToken) =>
        await sdk.Tenancy(projectId).ResolveDatabasesAsync([database], cancellationToken) switch
        {
            DatabaseDirectoryPage page => page.Items.Select(static entry => entry.Database).FirstOrDefault(info => string.Equals(info.Name, database, StringComparison.Ordinal)) is { } info
                ? new DatabaseLookupFound(info)
                : new DatabaseLookupMissing(),
            ApiFailure { StatusCode: StatusCodes.Status404NotFound } => new DatabaseLookupMissing(),
            ApiFailure { Code: ApiErrorCodes.InsufficientRole } => await ReadAsync(sdk, projectId, database, cancellationToken),
            ApiFailure failure => failure,
        };

    private static async Task<DatabaseLookup> ReadAsync(TerraScaleClient sdk, string projectId, string database, CancellationToken cancellationToken) =>
        await sdk.Database(projectId, database).GetDetailsAsync(cancellationToken) switch
        {
            DatabaseDetails details => new DatabaseLookupFound(new DatabaseInfo(details.Id, details.ProjectId, details.Name, details.CreatedAt)
            {
                Tenant = details.Tenant,
                Regions = details.Regions,
            }),
            ApiFailure { StatusCode: StatusCodes.Status404NotFound } => new DatabaseLookupMissing(),
            ApiFailure failure => failure,
        };

    private static async Task<IReadOnlyList<SchemaTemplateInfo>> TemplatesAsync(TenancyClient tenancy, CancellationToken cancellationToken) =>
        await tenancy.ListSchemaTemplatesAsync(new PageOptions(100), cancellationToken) switch
        {
            SchemaTemplateList list => [.. list.Items.OrderBy(static t => t.Name, StringComparer.Ordinal).ThenByDescending(static t => t.Version)],
            ApiFailure => [],
        };

    private static async Task<DashboardPreferenceState?> RecordRecentAsync(TerraScaleClient sdk, string projectId, string database, CancellationToken cancellationToken)
    {
        try
        {
            return await sdk.Projects.RecordRecentDatabaseAsync(projectId, database, cancellationToken) switch
            {
                DashboardPreferenceState state => state,
                ApiFailure => null,
            };
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (ObjectDisposedException)
        {
            return null;
        }
    }

    private static async Task<TenancyState> TenancyAsync(TerraScaleClient sdk, string projectId, CancellationToken cancellationToken) =>
        await sdk.Tenancy(projectId).GetSettingsAsync(cancellationToken) switch
        {
            TenancySettings settings => new TenancyState(settings, null),
            ApiFailure failure => new TenancyState(null, DashboardErrorMapper.Map(failure)),
        };

    private static async Task<DirectoryPreferences> PreferencesAsync(TerraScaleClient sdk, string projectId, CancellationToken cancellationToken)
    {
        var stateTask = sdk.Projects.GetDashboardPreferencesAsync(projectId, cancellationToken);
        var viewsTask = sdk.Projects.ListDirectoryViewsAsync(projectId, cancellationToken);
        var state = await stateTask switch
        {
            DashboardPreferenceState found => found,
            ApiFailure => null,
        };
        var views = await viewsTask switch
        {
            DirectoryViewList list => list,
            ApiFailure => null,
        };
        return new DirectoryPreferences(state, views);
    }

    private static async Task<DirectoryCapacity> CapacityAsync(TerraScaleClient sdk, string projectId, CancellationToken cancellationToken) =>
        await sdk.Projects.GetDatabaseCapacityAsync(projectId, cancellationToken) switch
        {
            DatabaseCapacity quota => new DirectoryCapacity(quota),
            ApiFailure => new DirectoryCapacity((DatabaseCapacity?)null),
        };

    private static DatabasesQuery ApplyDefault(DatabasesQuery query, DirectoryView? saved) => saved switch
    {
        { Filter.TenantId: { Length: > 0 } tenant } => query with
        {
            View = DatabasesViews.Tenants,
            Tenant = tenant,
            Search = saved.Filter.Search ?? string.Empty,
            ExplicitView = true,
        },
        { Filter.Search: { Length: > 0 } search } => query with { View = DatabasesViews.Standard, Search = search, ExplicitView = true },
        _ => query,
    };

    private static string? Blank(string value) => value.Length > 0 ? value : null;
}
