using TerraScale.Dashboard.Pages.Explorer.Models;
using TerraScale.Dashboard.Pages.Explorer.ViewModels;
using TerraScale.Dashboard.Pages.Explorer.Views;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Explorer.Endpoints;

public sealed class ExplorerEditorEndpoint(DashboardTabScopes scopes) : EndpointWithoutRequest<DatastarResponse>
{
    public override void Configure()
    {
        Get(ExplorerRoutes.EditorRoute);
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers.CacheControl = "no-store";
        var state = ExplorerState.From(WorkspaceView.FromRequest(HttpContext, ExplorerRoutes.Key));
        var documentId = DashboardUrls.Query(HttpContext, ExplorerRoutes.DocumentQuery);
        return scopes.RespondAsync(HttpContext, ExplorerRoutes.Key, scope => LoadAsync(scope, state, documentId, cancellationToken), cancellationToken);
    }

    private static async ValueTask<DatastarResponse> LoadAsync(DashboardTabScope scope, ExplorerState state, string documentId, CancellationToken cancellationToken)
    {
        if (scope.ProjectId is not { Length: > 0 } projectId)
        {
            return WorkspaceResponses.Invalid("Select or create a project first.");
        }

        if (state.Collection.Length == 0 || !ExplorerRoutes.IsTarget(state) || !ExplorerRoutes.IsDocumentId(documentId))
        {
            return WorkspaceResponses.Invalid(ExplorerRoutes.TargetProblem);
        }

        return await ExplorerWrites.EditorAsync(scope.Client, projectId, state, documentId, cancellationToken) switch
        {
            ExplorerEditorState editor => DatastarResults.Stream((writer, ct) => ExplorerRenderer.PatchEditorAsync(writer, projectId, state, editor, ct)),
            ExplorerEditorUnavailable unavailable => DatastarResults.Patch<ExplorerEditorMissing>(
                DashboardResponses.Parameters(
                    (nameof(ExplorerEditorMissing.Collection), state.Collection),
                    (nameof(ExplorerEditorMissing.DocumentId), documentId),
                    (nameof(ExplorerEditorMissing.Message), unavailable.Message)),
                $"#{ExplorerVersion.EditorId(state.Collection, documentId)}",
                DatastarPatchMode.Replace),
        };
    }
}
