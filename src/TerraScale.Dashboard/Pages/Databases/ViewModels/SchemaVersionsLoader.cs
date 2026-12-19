using TerraScale.Dashboard.Pages.Databases.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Databases.ViewModels;

public static class SchemaVersionsLoader
{
    public static Task<SchemaVersionsModel> LoadAsync(TerraScaleClient sdk, string projectId, WorkspaceView view, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(view);
        return LoadAsync(sdk, projectId, SchemaVersionsState.From(view), null, ct);
    }

    internal static async Task<SchemaVersionsModel> LoadAsync(
        TerraScaleClient sdk,
        string projectId,
        SchemaVersionsState state,
        SchemaDraftView? draft,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentException.ThrowIfNullOrEmpty(projectId);
        ArgumentNullException.ThrowIfNull(state);
        var tenancy = sdk.Tenancy(projectId);
        var failures = new List<ApiFailure>();
        var tenantTask = state.Tenant.Length > 0 ? tenancy.GetTenantAsync(state.Tenant, ct) : null;
        var listedTask = tenancy.ListSchemaTemplatesAsync(new PageOptions(SchemaVersionsRoutes.VersionsPageSize, Optional(state.Page)), ct);
        var sourcesTask = state.Section == SchemaVersionsRoutes.AuthorSection
            ? SchemaSourcesAsync(tenancy, state.Tenant, ct)
            : null;
        var pilotMatchesTask = state.Section == SchemaVersionsRoutes.RolloutSection && state.TenantSearch.Length > 0
            ? tenancy.ListTenantsAsync(new TenantDirectoryQuery(state.TenantSearch, Limit: SchemaVersionsRoutes.TenantMatches), ct)
            : null;
        var pilotDirectoryTask = state.Section == SchemaVersionsRoutes.RolloutSection
            ? tenancy.ListDatabaseDirectoryAsync(
                new DatabaseDirectoryQuery(
                    Optional(state.DbSearch),
                    Optional(state.Tenant),
                    Limit: SchemaVersionsRoutes.DirectoryPageSize,
                    Cursor: Optional(state.DbCursor),
                    AcrossTenants: state.AcrossTenants),
                ct)
            : null;
        var listed = await listedTask;
        var page = listed switch
        {
            SchemaTemplateList list => list,
            ApiFailure failure => Fail(failures, failure, new SchemaTemplateList([])),
        };
        var rows = Rows(page.Items, string.IsNullOrEmpty(state.Page));
        var selected = state.HasVersion
            ? await FindAsync(tenancy, page.Items, state.Name, state.Version ?? 0, failures, ct)
            : state.Section == SchemaVersionsRoutes.AuthorSection || page.Items.Count == 0 ? null : page.Items[0];
        var activeTenant = tenantTask is null ? null : (await tenantTask) switch
        {
            TenantInfo info => info,
            ApiFailure failure => Fail<TenantInfo?>(failures, failure, null),
        };
        var model = new SchemaVersionsModel(projectId, state, rows, page.NextCursor, selected, null, null, null, [], null, activeTenant);
        model = state.Section switch
        {
            SchemaVersionsRoutes.AuthorSection when draft is not null => model with { Draft = draft, SchemaSources = await sourcesTask! },
            SchemaVersionsRoutes.AuthorSection => await AuthorAsync(sdk, model, sourcesTask!, failures, ct),
            SchemaVersionsRoutes.RolloutSection => model with { Pilot = await BuildPilotAsync(pilotMatchesTask, pilotDirectoryTask!, activeTenant) },
            SchemaVersionsRoutes.JobsSection => model with { Jobs = await SchemaVersionJobsLoader.LoadAsync(tenancy, state, selected, ct) },
            string => model,
        };
        return failures.Count > 0 ? model with { Error = DashboardErrorMapper.Map(failures[0]) } : model;
    }

    public static SchemaDraftView DraftView(SchemaTemplateRequest template, int active, int revision, string source, string? notice = null, string? jsonError = null, bool jsonMode = false)
    {
        ArgumentNullException.ThrowIfNull(template);
        var bounded = template.Collections.Count == 0 ? 0 : Math.Clamp(active, 0, template.Collections.Count - 1);
        return new SchemaDraftView(template, bounded, revision, source, SchemaDraftRules.Check(template), notice, jsonError, jsonMode);
    }

    public static IReadOnlyList<SchemaVersionRow> Rows(IReadOnlyList<SchemaTemplateInfo> items, bool firstPage)
    {
        ArgumentNullException.ThrowIfNull(items);
        var rows = new SchemaVersionRow[items.Count];
        for (var index = 0; index < items.Count; index++)
        {
            var item = items[index];
            var latest = index == 0 ? firstPage : !string.Equals(item.Name, items[index - 1].Name, StringComparison.Ordinal);
            rows[index] = new SchemaVersionRow(item, latest);
        }

        return rows;
    }

    private static async Task<IReadOnlyList<DatabaseInfo>> SchemaSourcesAsync(TenancyClient tenancy, string tenant, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tenancy);
        return await tenancy.ListDatabaseDirectoryAsync(new DatabaseDirectoryQuery(TenantId: Optional(tenant), Limit: SchemaVersionsRoutes.DirectoryPageSize), ct) switch
        {
            DatabaseDirectoryPage directory => [.. directory.Items.Where(static entry => !entry.Database.IsPlatform).Select(static entry => entry.Database)],
            ApiFailure => [],
        };
    }

    private static async Task<SchemaVersionsModel> AuthorAsync(
        TerraScaleClient sdk,
        SchemaVersionsModel model,
        Task<IReadOnlyList<DatabaseInfo>> sources,
        List<ApiFailure> failures,
        CancellationToken ct)
    {
        var state = model.State;
        var draftName = SchemaDraftRules.IsName(state.Name) ? state.Name : "app";
        var (template, source) = state.Base switch
        {
            SchemaVersionsRoutes.VersionBase when model.Selected is { } selected => (
                new SchemaTemplateRequest(selected.Name, model.NextVersion(selected.Name), selected.Collections),
                $"Copy of {selected.Name} v{selected.Version}"),
            string preset when preset.StartsWith(SchemaVersionsRoutes.PresetBase, StringComparison.Ordinal)
                && SchemaVersionPresets.Create(preset[SchemaVersionsRoutes.PresetBase.Length..]) is { } created => (
                created with { Version = model.NextVersion(created.Name) },
                $"Preset {created.Name}"),
            string database when database.StartsWith(SchemaVersionsRoutes.DatabaseBase, StringComparison.Ordinal)
                && database.Length > SchemaVersionsRoutes.DatabaseBase.Length => await CaptureAsync(
                    sdk,
                    model.ProjectId,
                    database[SchemaVersionsRoutes.DatabaseBase.Length..],
                    draftName,
                    model.NextVersion(draftName),
                    failures,
                    ct),
            string => (SchemaDraftRules.Blank(draftName, model.NextVersion(draftName)), "New template"),
        };
        return model with { Draft = DraftView(template, 0, 1, source), SchemaSources = await sources };
    }

    public static async Task<(SchemaTemplateRequest Template, string Source)> CaptureAsync(
        TerraScaleClient sdk,
        string projectId,
        string database,
        string name,
        int version,
        List<ApiFailure> failures,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentNullException.ThrowIfNull(failures);
        if (!SchemaDraftRules.IsName(database))
        {
            return (SchemaDraftRules.Blank(name, version), "New template");
        }

        return await sdk.Database(projectId, database).ListCollectionsAsync(ct) switch
        {
            IReadOnlyList<CollectionDefinition> collections when collections.Count > 0 => (
                SchemaDraftRules.FromCollections(name, version, collections),
                $"Captured from {database}"),
            IReadOnlyList<CollectionDefinition> => (SchemaDraftRules.Blank(name, version), $"{database} has no collections yet"),
            ApiFailure failure => (Fail(failures, failure, SchemaDraftRules.Blank(name, version)), "New template"),
        };
    }

    private static async Task<SchemaPilotView> BuildPilotAsync(
        Task<ListTenantsOutcome>? matches,
        Task<ListDatabaseDirectoryOutcome> directory,
        TenantInfo? scoped)
    {
        var failures = new List<ApiFailure>();
        IReadOnlyList<TenantInfo> found = matches is null ? [] : (await matches) switch
        {
            TenantListResponse list => list.Items,
            ApiFailure failure => Fail<IReadOnlyList<TenantInfo>>(failures, failure, []),
        };
        var page = (await directory) switch
        {
            DatabaseDirectoryPage listed => listed,
            ApiFailure failure => Fail(failures, failure, new DatabaseDirectoryPage([])),
        };
        return new SchemaPilotView(
            scoped,
            found,
            [.. page.Items.Where(static entry => !entry.Database.IsPlatform)],
            page.NextCursor,
            page.Total,
            failures.Count > 0 ? DashboardErrorMapper.Map(failures[0]) : null);
    }

    public static async Task<SchemaTemplateInfo?> FindAsync(
        TenancyClient tenancy,
        IReadOnlyList<SchemaTemplateInfo> loaded,
        string name,
        int version,
        List<ApiFailure> failures,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tenancy);
        ArgumentNullException.ThrowIfNull(loaded);
        ArgumentNullException.ThrowIfNull(failures);
        if (Match(loaded, name, version) is { } hit)
        {
            return hit;
        }

        if (!SchemaDraftRules.IsName(name) || version < 1)
        {
            return null;
        }

        return await tenancy.GetSchemaTemplateAsync(name, version, ct) switch
        {
            SchemaTemplateInfo item => item,
            ApiFailure failure => Fail<SchemaTemplateInfo?>(failures, failure, null),
        };
    }

    private static SchemaTemplateInfo? Match(IReadOnlyList<SchemaTemplateInfo> items, string name, int version) =>
        items.FirstOrDefault(item => item.Version == version && string.Equals(item.Name, name, StringComparison.Ordinal));

    private static T Fail<T>(List<ApiFailure> failures, ApiFailure failure, T fallback)
    {
        failures.Add(failure);
        return fallback;
    }

    private static string? Optional(string value) => value.Length > 0 ? value : null;
}
