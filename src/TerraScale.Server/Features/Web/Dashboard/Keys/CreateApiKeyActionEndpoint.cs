using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Features.Web.WebShared;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Web.Dashboard.Keys;

public sealed class CreateApiKeyActionEndpoint(RequestAuth auth, SystemStore systemStore, DocumentEngine engine) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post("/app/_/keys");
        AuthenticateInHandler();
        Tags("Web");
        ProducesSse();
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var session = await WebSession.ResolveUserAsync(auth, HttpContext, cancellationToken);
        KeysResponse response = session switch
        {
            AuthenticatedUser user => await ReadAndCreateAsync(user, cancellationToken),
            UnauthorizedCaller unauthorized => new KeysLoginRedirect(unauthorized.Reason),
        };
        return KeysWorkspace.ToResult(response);
    }

    private async ValueTask<KeysResponse> ReadAndCreateAsync(AuthenticatedUser user, CancellationToken cancellationToken)
    {
        var signals = await KeysWorkspace.ReadSignalsAsync(HttpContext, cancellationToken);
        return signals switch
        {
            KeysSignals values => await ScopeAndCreateAsync(user, values, cancellationToken),
            InvalidSignalPayload invalid => KeysWorkspace.FailureScreen(
                new KeysScopeFailure(invalid.Message),
                new KeysToast("error", invalid.Message)),
        };
    }

    private async ValueTask<KeysResponse> ScopeAndCreateAsync(AuthenticatedUser user, KeysSignals values, CancellationToken cancellationToken)
    {
        var scope = await KeysWorkspace.ResolveScopeAsync(
            auth,
            systemStore,
            HttpContext,
            user,
            values.ActiveProjectId,
            allowFallback: false,
            cancellationToken);
        return scope switch
        {
            ProjectInfo project => await CreateAsync(project, values.NewKeyName, cancellationToken),
            UnauthorizedCaller unauthorized => new KeysLoginRedirect(unauthorized.Reason),
            KeysScopeFailure failure => KeysWorkspace.FailureScreen(failure, new KeysToast("error", failure.Message)),
        };
    }

    private async ValueTask<KeysScreen> CreateAsync(ProjectInfo project, string name, CancellationToken cancellationToken)
    {
        var created = await systemStore.CreateApiKeyAsync(project.Id, name, cancellationToken);
        return created switch
        {
            CreatedApiKeyResponse key => await ReloadAsync(
                project,
                new KeysReveal(key, null),
                new KeysToast("ok", $"API key '{key.Key.Name}' created. Copy the secret now."),
                resetKeyForm: true,
                cancellationToken),
            SystemValidation invalid => await ReloadAsync(project, KeysReveal.None, new KeysToast("error", invalid.Message), resetKeyForm: false, cancellationToken),
            SystemStorageError error => await ReloadAsync(project, KeysReveal.None, new KeysToast("error", error.Message), resetKeyForm: false, cancellationToken),
        };
    }

    private ValueTask<KeysScreen> ReloadAsync(
        ProjectInfo project,
        KeysReveal reveal,
        KeysToast toast,
        bool resetKeyForm,
        CancellationToken cancellationToken) =>
        KeysWorkspace.LoadScreenAsync(systemStore, engine, project, reveal, toast, resetKeyForm, resetOAuthForm: false, cancellationToken);
}
