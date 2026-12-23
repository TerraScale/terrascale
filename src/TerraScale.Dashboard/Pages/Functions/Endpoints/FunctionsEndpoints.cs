using TerraScale.Dashboard.Pages.Functions.Models;
using TerraScale.Dashboard.Pages.Functions.ViewModels;
using TerraScale.Dashboard.Pages.Functions.Views;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Functions.Endpoints;

public sealed class FunctionsTabEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live) : WorkspaceTabEndpoint(scopes, live)
{
    protected override string TabKey => FunctionsRoutes.Key;

    protected override ValueTask RenderAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken) =>
        RenderFunctionsAsync(writer, scope, view, cancellationToken);

    internal static async ValueTask RenderFunctionsAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken)
    {
        if (scope.ProjectId is not { Length: > 0 })
        {
            await ConsoleActions.PatchNoProjectAsync(writer, scope.Tab, cancellationToken);
            return;
        }

        switch (await FunctionsViewModel.LoadAsync(scope, view, cancellationToken))
        {
            case FunctionPageModel page:
                await DashboardResponses.PatchTabAsync<FunctionPage>(writer, DashboardResponses.Parameters((nameof(FunctionPage.Model), page)), cancellationToken);
                break;
            case FunctionsListModel list:
                await DashboardResponses.PatchTabAsync<FunctionsList>(writer, DashboardResponses.Parameters((nameof(FunctionsList.Model), list)), cancellationToken);
                break;
        }
    }
}

public abstract class FunctionsCommandEndpoint(DashboardTabScopes scopes) : ConsoleCommandEndpoint(scopes)
{
    protected override string TabKey => FunctionsRoutes.Key;

    protected override ValueTask RenderTabAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken) =>
        FunctionsTabEndpoint.RenderFunctionsAsync(writer, scope, view, cancellationToken);
}

public sealed class CreateFunctionActionEndpoint(DashboardTabScopes scopes) : FunctionsCommandEndpoint(scopes)
{
    protected override string ActionPath => FunctionsRoutes.CreateAction;

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        FunctionsViewModel.CreateAsync(scope.Client, projectId, form, cancellationToken);
}

public sealed class ActivateFunctionActionEndpoint(DashboardTabScopes scopes) : FunctionsCommandEndpoint(scopes)
{
    protected override string ActionPath => FunctionsRoutes.ActivateAction;

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        FunctionsViewModel.ActivateAsync(scope.Client, projectId, form, cancellationToken);
}

public sealed class DeleteFunctionActionEndpoint(DashboardTabScopes scopes) : FunctionsCommandEndpoint(scopes)
{
    protected override string ActionPath => FunctionsRoutes.DeleteAction;

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        FunctionsViewModel.DeleteAsync(scope.Client, projectId, form, cancellationToken);
}

public sealed class TestFunctionActionEndpoint(DashboardTabScopes scopes) : FunctionsCommandEndpoint(scopes)
{
    protected override string ActionPath => FunctionsRoutes.TestAction;

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        FunctionsViewModel.TestAsync(scope.Client, projectId, form, cancellationToken);
}

public sealed class DeployFunctionActionEndpoint(DashboardTabScopes scopes, DashboardSdkFactory sdk, TimeProvider clock) : FunctionsCommandEndpoint(scopes)
{
    protected override string ActionPath => FunctionsRoutes.DeployAction;

    protected override async ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken)
    {
        var files = HttpContext.Request.HasFormContentType
            ? (await HttpContext.Request.ReadFormAsync(cancellationToken)).Files
            : new FormFileCollection();
        return await FunctionsViewModel.DeployAsync(sdk.ForUpload(HttpContext), clock, projectId, form, files, cancellationToken);
    }
}

public sealed class FunctionDataAccessActionEndpoint(DashboardTabScopes scopes) : FunctionsCommandEndpoint(scopes)
{
    protected override string ActionPath => FunctionsRoutes.DataAccessAction;

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        FunctionsViewModel.ChangeDataAccessAsync(scope.Client, projectId, form, cancellationToken);
}
