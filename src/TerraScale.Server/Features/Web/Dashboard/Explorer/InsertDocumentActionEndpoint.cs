using System.Text.Json;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Web.WebShared;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Web.Dashboard.Explorer;

public sealed class InsertDocumentActionEndpoint(RequestAuth auth, SystemStore systemStore, DocumentEngine engine)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post("/app/_/explorer/documents");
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
        var scope = await ExplorerHelper.ResolveScopeAsync(
            auth,
            systemStore,
            HttpContext,
            ExplorerHelper.ScopeFromSignals(signals),
            cancellationToken);
        return scope switch
        {
            ExplorerScope resolved => await ParseAsync(resolved, signals, cancellationToken),
            ExplorerSignInRequired => ExplorerHelper.LoginRedirect(),
            ExplorerRejected rejected => ExplorerHelper.Toast("error", rejected.Message),
            null => ExplorerHelper.LoginRedirect(),
        };
    }

    private async ValueTask<IResult> ParseAsync(ExplorerScope scope, JsonElement signals, CancellationToken cancellationToken)
    {
        var parsed = WebSignals.ParseElement(WebSignals.GetRawString(signals, "docJson"));
        return parsed switch
        {
            JsonElement { ValueKind: JsonValueKind.Object } payload => await InsertAsync(scope, signals, payload, cancellationToken),
            JsonElement => ExplorerHelper.Toast("error", "Document JSON must be an object."),
            InvalidSignalPayload invalid => ExplorerHelper.Toast("error", $"Invalid document JSON: {invalid.Message}"),
            null => ExplorerHelper.Toast("error", "Document JSON is missing."),
        };
    }

    private async ValueTask<IResult> InsertAsync(
        ExplorerScope scope,
        JsonElement signals,
        JsonElement payload,
        CancellationToken cancellationToken)
    {
        var outcome = await engine.InsertDocumentAsync(scope.EngineKey, scope.Collection, payload, cancellationToken: cancellationToken);
        return outcome switch
        {
            StoredDocument document => await RefreshAsync(scope, signals, document, cancellationToken),
            CollectionNotFound notFound => ExplorerHelper.Toast("error", ExplorerHelper.Describe(notFound)),
            DocumentNotFound notFound => ExplorerHelper.Toast("error", ExplorerHelper.Describe(notFound)),
            EngineValidationFailure validation => ExplorerHelper.Toast("error", validation.Message),
            UniqueConstraintFailure unique => ExplorerHelper.Toast("error", ExplorerHelper.Describe(unique)),
            ForeignKeyFailure foreignKey => ExplorerHelper.Toast("error", ExplorerHelper.Describe(foreignKey)),
            StorageFailure storage => ExplorerHelper.Toast("error", ExplorerHelper.Describe(storage)),
            null => ExplorerHelper.Toast("error", "The insert returned no result."),
        };
    }

    private async ValueTask<IResult> RefreshAsync(
        ExplorerScope scope,
        JsonElement signals,
        StoredDocument document,
        CancellationToken cancellationToken)
    {
        var refreshed = await ExplorerHelper.RunAsync(engine, scope, ExplorerHelper.RefreshRequest(signals), cancellationToken);
        var html = ExplorerTemplates.Results(scope, refreshed);
        var signalsJson = ExplorerHelper.EditorResetSignals(signals, resetOffset: true);
        var message = $"Document created: {document.Id}";
        return DatastarSse.Stream(async (sse, token) =>
        {
            await DatastarSse.PatchSignalsAsync(sse, signalsJson, cancellationToken: token);
            await DatastarSse.PatchElementsAsync(sse, html, cancellationToken: token);
            await DatastarSse.PatchToastAsync(sse, "ok", message, token);
        });
    }
}
