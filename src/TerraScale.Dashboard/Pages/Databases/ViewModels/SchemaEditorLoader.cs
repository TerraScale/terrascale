using TerraScale.Dashboard.Runtime;
using TerraScale.Dashboard.Pages.Databases.Models;

namespace TerraScale.Dashboard.Pages.Databases.ViewModels;

public sealed record SchemaEditorContext(
    string ProjectId,
    string Database,
    string? Tenant,
    IReadOnlyList<CollectionDefinition> Collections,
    CollectionDefinition? Selected,
    bool Cold,
    DashboardError? LoadError,
    bool ReadOnly)
{
    public const string EditAction = "schema/edit";
    public const string ApplyAction = "schema/apply";
    public const string ElementId = "databases-schema";

    public string EditUrl => ConsoleActions.Url(DatabasesRoutes.Key, EditAction, ProjectId);

    public string ApplyUrl => ConsoleActions.Url(DatabasesRoutes.Key, ApplyAction, ProjectId);

    public string CollectionUrl(string collection) => $"{DatabasesRoutes.SelectUrl(ProjectId, Database, collection, Tenant)}#db-schema";

    public string CollectionFragment(string collection) => DatabasesRoutes.FragmentUrl(ProjectId, Database, collection, Tenant);

    public string DocumentsUrl(string collection) => DatabasesRoutes.DocumentsUrl(ProjectId, Database, collection, Tenant);

    public const string DraftPrefix = "ts-schema-draft:";

    public string UserId { get; init; } = string.Empty;

    public string StorageKey(string collection) => DraftKey(UserId, ProjectId, Database, collection);

    public static string DraftKey(string userId, string projectId, string database, string collection) => $"{DraftPrefix}{userId}:{projectId}:{database}:{collection}";

    public string StoragePrefix => $"{DraftPrefix}{UserId}:{ProjectId}:{Database}:";

    public static SchemaEditorContext From(DatabasesModel model, DatabaseDetail detail)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(detail);
        var tenant = model.Selected is { Tenant: { } binding } selected && string.Equals(selected.Name, detail.Name, StringComparison.Ordinal) ? binding.TenantId : null;
        return new SchemaEditorContext(
            model.ProjectId,
            detail.Name,
            tenant,
            detail.Collections,
            detail.Selected,
            detail.Cold,
            detail.CollectionsError,
            !model.CanEditSchema)
        {
            UserId = model.UserId,
        };
    }
}

public static class SchemaEditorLoader
{
    public static async ValueTask<SchemaEditorContext> LoadAsync(
        TerraScaleClient sdk,
        string userId,
        string projectId,
        string database,
        string tenant,
        string collection,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        var listedTask = sdk.Database(projectId, database).ListCollectionsAsync(cancellationToken);
        var projectTask = sdk.Projects.GetProjectAsync(projectId, cancellationToken);
        await Task.WhenAll(listedTask, projectTask);
        var readOnly = await projectTask switch
        {
            ProjectInfo project => !DatabasesModel.CanEdit(project.Role),
            ApiFailure => false,
        };
        var tenantId = tenant.Length > 0 ? tenant : null;
        return await listedTask switch
        {
            IReadOnlyList<CollectionDefinition> collections => new SchemaEditorContext(
                projectId,
                database,
                tenantId,
                collections,
                collections.FirstOrDefault(item => string.Equals(item.Name, collection, StringComparison.Ordinal)),
                false,
                null,
                readOnly)
            {
                UserId = userId,
            },
            ApiFailure failure => new SchemaEditorContext(projectId, database, tenantId, [], null, false, DashboardErrorMapper.Map(failure), readOnly)
            {
                UserId = userId,
            },
        };
    }
}
