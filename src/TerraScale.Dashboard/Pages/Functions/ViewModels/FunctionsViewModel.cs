using TerraScale.Dashboard.Pages.Functions.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Functions.ViewModels;

internal static partial class FunctionsViewModel
{
    private const int PageSize = 50;

    internal readonly union FunctionsPage(FunctionPageModel, FunctionsListModel);

    internal static async ValueTask<FunctionsPage> LoadAsync(DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken)
    {
        var projectId = scope.RequireProjectId;
        var name = view[FunctionsRoutes.FunctionQuery];
        if (FunctionsRoutes.IsValidName(name))
        {
            var page = await LoadFunctionAsync(scope.Client, projectId, scope.InitialProject, name, view, cancellationToken);
            return page with
            {
                RetryUrl = page.Url(page.View, ("cursor", view["cursor"]), ("handler", view["handler"]), ("status", view["status"]),
                    ("trigger", view["trigger"]), ("ver", view["ver"]), ("inv", view["inv"]), ("range", view["range"])),
            };
        }

        var filter = new FunctionsListFilter(view["q"], FunctionsQuery.Health(view["health"]), FunctionsQuery.Trigger(view["trigger"]), view[FunctionsRoutes.DatabaseQuery]);
        return await LoadListAsync(scope.Client, projectId, scope.InitialProject, filter, view["cursor"] is { Length: > 0 } cursor ? cursor : null, cancellationToken);
    }

    internal readonly record struct Access(bool CanDeploy, bool CanManage, bool CanInvoke);

    internal static async ValueTask<FunctionsListModel> LoadListAsync(
        TerraScaleClient client, string projectId, ProjectInfo? initialProject, FunctionsListFilter filter, string? cursor, CancellationToken cancellationToken)
    {
        var accessTask = AccessAsync(client, projectId, initialProject, cancellationToken).AsTask();
        var listTask = client.Functions.ListAsync(
            projectId,
            new FunctionListFilter(filter.Health, filter.Trigger, filter.Query.Length > 0 ? filter.Query : null, Database: filter.Database.Length > 0 ? filter.Database : null),
            cursor,
            PageSize,
            cancellationToken);
        await Task.WhenAll(accessTask, listTask);
        return await accessTask switch
        {
            DashboardError error => new FunctionsListModel(projectId, false, false, [], null, filter, error, cursor),
            Access access => await listTask switch
            {
                ItemPage<FunctionSummary> page => new FunctionsListModel(projectId, access.CanDeploy, access.CanManage, page.Items, page.NextCursor, filter, Cursor: cursor) { MissingRegions = page.MissingRegions },
                ApiFailure failure => new FunctionsListModel(projectId, access.CanDeploy, access.CanManage, [], null, filter, DashboardErrorMapper.Map(failure), cursor),
            },
        };
    }

    internal static async ValueTask<FunctionPageModel> LoadFunctionAsync(
        TerraScaleClient client, string projectId, ProjectInfo? initialProject, string name, WorkspaceView view, CancellationToken cancellationToken)
    {
        var page = FunctionsRoutes.ParseView(view[FunctionsRoutes.ViewQuery]);
        var environment = view[FunctionsRoutes.EnvironmentQuery] is { Length: > 0 } env ? env : FunctionsRoutes.Production;
        var accessTask = AccessAsync(client, projectId, initialProject, cancellationToken).AsTask();
        var detailTask = client.Functions.GetAsync(projectId, name, cancellationToken);
        await Task.WhenAll(accessTask, detailTask);
        var accessOutcome = await accessTask;
        if (accessOutcome is DashboardError accessError)
        {
            return new FunctionPageModel(projectId, name, page, environment, false, false, false, null, NoViewData.Instance, accessError);
        }

        var access = accessOutcome switch
        {
            Access granted => granted,
            DashboardError => default,
        };
        return await detailTask switch
        {
            FunctionDetail detail => new FunctionPageModel(
                projectId, name, page, environment, access.CanDeploy, access.CanManage, access.CanInvoke, detail,
                await LoadViewAsync(client, projectId, detail, page, environment, view, cancellationToken)),
            ApiFailure failure => new FunctionPageModel(
                projectId, name, page, environment, access.CanDeploy, access.CanManage, access.CanInvoke, null, NoViewData.Instance, DashboardErrorMapper.Map(failure)),
        };
    }

    private static async ValueTask<AccessOutcome> AccessAsync(TerraScaleClient client, string projectId, ProjectInfo? initialProject, CancellationToken cancellationToken)
    {
        if (initialProject?.Id == projectId)
        {
            return AccessOf(initialProject);
        }

        return await client.Projects.GetProjectAsync(projectId, cancellationToken) switch
        {
            ProjectInfo project => AccessOf(project),
            ApiFailure failure => DashboardErrorMapper.Map(failure),
        };
    }

    private static Access AccessOf(ProjectInfo project) => project.Role switch
    {
        ProjectRoles.Owner or ProjectRoles.Admin => new Access(true, true, true),
        ProjectRoles.Member => new Access(false, false, true),
        _ => new Access(false, false, false),
    };

    internal readonly union AccessOutcome(Access, DashboardError);
}
