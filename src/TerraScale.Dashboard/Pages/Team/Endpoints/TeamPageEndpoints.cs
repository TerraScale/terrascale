using TerraScale.Dashboard.Pages.Team.Models;
using TerraScale.Dashboard.Pages.Team.ViewModels;
using TerraScale.Dashboard.Pages.Team.Views;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Team.Endpoints;

internal static class TeamRenderer
{
    public static DatastarResponse Fragment(TeamViewModel viewModel, DashboardTabScope scope, string action) =>
        DatastarResults.Stream((writer, cancellationToken) => RenderAsync(viewModel, writer, scope, action, null, cancellationToken));

    public static async ValueTask RenderAsync(
        TeamViewModel viewModel,
        DatastarWriter writer,
        DashboardTabScope scope,
        string action,
        DashboardLiveEvent? trigger,
        CancellationToken cancellationToken)
    {
        if (scope.ProjectId is not { Length: > 0 } projectId)
        {
            await ConsoleActions.PatchNoProjectAsync(writer, scope.Tab, cancellationToken);
            return;
        }

        var model = await viewModel.LoadAsync(scope.Client, projectId, scope.User.Id, action, trigger, cancellationToken);
        await DashboardResponses.PatchTabAsync<TeamTab>(writer, DashboardResponses.Parameters((nameof(TeamTab.Model), model)), cancellationToken);
    }
}

public sealed class TeamTabEndpoint(DashboardTabScopes scopes, TeamViewModel viewModel) : EndpointWithoutRequest<DatastarResponse>
{
    public override void Configure()
    {
        Get("/app/_/tabs/team");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken) =>
        scopes.RespondAsync(
            HttpContext,
            TeamRoutes.Key,
            scope => ValueTask.FromResult(TeamRenderer.Fragment(viewModel, scope, TeamRequest.ActionOf(HttpContext))),
            cancellationToken);
}

public sealed class TeamStreamEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, TeamViewModel viewModel)
    : EndpointWithoutRequest<DatastarResponse>
{
    public override void Configure()
    {
        Get("/app/_/stream/team");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken) =>
        scopes.RespondStreamAsync(HttpContext, TeamRoutes.Key, scope =>
        {
            var action = TeamRequest.ActionOf(HttpContext);
            return ValueTask.FromResult(live.Stream(
                scope,
                (writer, trigger, ct) => TeamRenderer.RenderAsync(viewModel, writer, scope, action, trigger, ct),
                TeamRoutes.Relevant));
        }, cancellationToken);
}
