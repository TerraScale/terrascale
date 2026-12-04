using System.Text.Json;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Features.Web.WebShared;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Web.Dashboard.Explorer;

public sealed class QueryDocumentsActionEndpoint(RequestAuth auth, SystemStore systemStore, DocumentEngine engine)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post("/app/_/explorer/query");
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
            ExplorerScope resolved => await RunAsync(resolved, signals, cancellationToken),
            ExplorerSignInRequired => ExplorerHelper.LoginRedirect(),
            ExplorerRejected rejected => ExplorerHelper.Toast("error", rejected.Message),
            null => ExplorerHelper.LoginRedirect(),
        };
    }

    private async ValueTask<IResult> RunAsync(ExplorerScope scope, JsonElement signals, CancellationToken cancellationToken)
    {
        var outcome = await ExplorerHelper.RunAsync(engine, scope, ExplorerHelper.BuildRequest(signals), cancellationToken);
        var html = ExplorerTemplates.Results(scope, outcome);
        return DatastarSse.Stream(async (sse, token) =>
        {
            await DatastarSse.PatchElementsAsync(sse, html, cancellationToken: token);
            await ExplorerHelper.ToastForAsync(sse, outcome, token);
        });
    }
}
