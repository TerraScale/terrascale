using TerraScale.Dashboard.Pages.Databases.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Databases.ViewModels;

public static class SchemaVersionJobsLoader
{
    public static async Task<SchemaJobsView> LoadAsync(TenancyClient tenancy, SchemaVersionsState state, SchemaTemplateInfo? selected, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tenancy);
        ArgumentNullException.ThrowIfNull(state);
        var selector = selected is null ? null : SelectorAsync(tenancy, Request(state, selected.Name, selected.Version), ct);
        var (items, next, error) = await HistoryAsync(tenancy, state.JobCursor, ct);
        return new SchemaJobsView(items, next, selector is null ? null : await selector, error);
    }

    public static async Task<(IReadOnlyList<SchemaRolloutJob> Items, string? Next, DashboardError? Error)> HistoryAsync(TenancyClient tenancy, string cursor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tenancy);
        ArgumentNullException.ThrowIfNull(cursor);
        return await tenancy.ListSchemaRolloutJobsAsync(new PageOptions(SchemaVersionsRoutes.JobsPageSize, cursor.Length > 0 ? cursor : null), ct) switch
        {
            SchemaRolloutJobPage page => (page.Items, page.NextCursor, null),
            ApiFailure failure => ([], null, DashboardErrorMapper.Map(failure)),
        };
    }

    public static SchemaRolloutJobRequest Request(SchemaVersionsState state, string template, int version, bool preview = true)
    {
        ArgumentNullException.ThrowIfNull(state);
        return new SchemaRolloutJobRequest(
            template,
            version,
            Optional(state.SelectorEnvironment),
            Optional(state.SelectorService),
            Optional(state.SelectorName),
            state.SelectorFrom,
            preview);
    }

    private static async Task<SchemaSelectorPreview> SelectorAsync(TenancyClient tenancy, SchemaRolloutJobRequest request, CancellationToken ct)
    {
        var query = new DatabaseDirectoryQuery(
            request.Name,
            Environment: request.Environment,
            Service: request.Service,
            Limit: SchemaVersionsRoutes.SelectorSample,
            AcrossTenants: true,
            Template: request.Template,
            Version: request.FromVersion);
        return await tenancy.ListDatabaseDirectoryAsync(query, ct) switch
        {
            DatabaseDirectoryPage page => new SchemaSelectorPreview(
                request,
                [.. page.Items.Where(static entry => !entry.Database.IsPlatform)],
                page.Total,
                page.NextCursor is not null,
                null),
            ApiFailure failure => new SchemaSelectorPreview(request, [], null, false, DashboardErrorMapper.Map(failure)),
        };
    }

    private static string? Optional(string value) => value.Length > 0 ? value : null;
}
