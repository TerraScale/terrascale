using System.Text.Json;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Features.Web.WebShared;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Web.Dashboard.Explorer;

public sealed class DeleteDocumentActionEndpoint(RequestAuth auth, SystemStore systemStore, DocumentEngine engine)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/app/_/explorer/documents/{id}");
        AuthenticateInHandler();
        Tags("Web");
        ProducesSse();
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var signalsOutcome = await ExplorerHelper.ReadSignalsAsync(HttpContext, cancellationToken);
        return signalsOutcome switch
        {
            JsonElement signals => await ResolveAsync(signals, cancellationToken),
            InvalidSignalPayload invalid => ExplorerHelper.Toast("error", invalid.Message),
            null => ExplorerHelper.Toast("error", "Missing signals payload."),
        };
    }

    private async ValueTask<IResult> ResolveAsync(JsonElement signals, CancellationToken cancellationToken)
    {
        var fromSignals = ExplorerHelper.ScopeFromSignals(signals);
        var request = new ExplorerScopeRequest(
            ExplorerHelper.Pick(WebSession.QueryValue(HttpContext, "projectId"), fromSignals.ProjectId),
            ExplorerHelper.Pick(WebSession.QueryValue(HttpContext, "database"), fromSignals.Database),
            ExplorerHelper.Pick(WebSession.QueryValue(HttpContext, "collection"), fromSignals.Collection));
        var scope = await ExplorerHelper.ResolveScopeAsync(auth, systemStore, HttpContext, request, cancellationToken);
        return scope switch
        {
            ExplorerScope resolved => await DeleteAsync(resolved, signals, cancellationToken),
            ExplorerSignInRequired => ExplorerHelper.LoginRedirect(),
            ExplorerRejected rejected => ExplorerHelper.Toast("error", rejected.Message),
            null => ExplorerHelper.LoginRedirect(),
        };
    }

    private async ValueTask<IResult> DeleteAsync(ExplorerScope scope, JsonElement signals, CancellationToken cancellationToken)
    {
        var id = WebSession.RouteValue(HttpContext, "id");
        if (id.Length == 0)
        {
            return ExplorerHelper.Toast("error", "Document id is missing.");
        }

        var outcome = await engine.DeleteDocumentAsync(scope.EngineKey, scope.Collection, id, cancellationToken);
        return outcome switch
        {
            DocumentDeleted deleted => await RefreshAsync(scope, signals, deleted, cancellationToken),
            CollectionNotFound notFound => ExplorerHelper.Toast("error", ExplorerHelper.Describe(notFound)),
            DocumentNotFound notFound => ExplorerHelper.Toast("error", ExplorerHelper.Describe(notFound)),
            ForeignKeyFailure foreignKey => ExplorerHelper.Toast("error", ExplorerHelper.Describe(foreignKey)),
            StorageFailure storage => ExplorerHelper.Toast("error", ExplorerHelper.Describe(storage)),
            null => ExplorerHelper.Toast("error", "The delete returned no result."),
        };
    }

    private async ValueTask<IResult> RefreshAsync(
        ExplorerScope scope,
        JsonElement signals,
        DocumentDeleted deleted,
        CancellationToken cancellationToken)
    {
        var refreshed = await ExplorerHelper.RunAsync(engine, scope, ExplorerHelper.RefreshRequest(signals), cancellationToken);
        var html = ExplorerTemplates.Results(scope, refreshed);
        var signalsJson = WebSignals.GetString(signals, "editDocId") == deleted.Id
            ? ExplorerHelper.EditorResetSignals(signals, resetOffset: true)
            : ExplorerHelper.OffsetSignals(0);
        var message = $"Document deleted: {deleted.Id}";
        return DatastarSse.Stream(async (sse, token) =>
        {
            await DatastarSse.PatchSignalsAsync(sse, signalsJson, cancellationToken: token);
            await DatastarSse.PatchElementsAsync(sse, html, cancellationToken: token);
            await DatastarSse.PatchToastAsync(sse, "ok", message, token);
        });
    }
}
