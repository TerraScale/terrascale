using TerraScale.Dashboard.Pages.Keys.Models;
using TerraScale.Dashboard.Pages.Keys.ViewModels;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Keys.Endpoints;

public abstract class KeysActionEndpoint(DashboardTabScopes scopes, KeysViewModel viewModel) : EndpointWithoutRequest<DatastarResponse>
{
    protected abstract string ActionPath { get; }

    protected KeysViewModel ViewModel => viewModel;

    public override void Configure()
    {
        Post($"/app/_/keys/{ActionPath}");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken) =>
        scopes.RespondAsync(
            HttpContext,
            KeysRoutes.Key,
            scope => ConsoleActions.WithProject(scope, projectId => RunAsync(scope, projectId, cancellationToken)),
            cancellationToken);

    protected abstract ValueTask<KeysCommandOutcome> ExecuteAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken);

    private async ValueTask<DatastarResponse> RunAsync(DashboardTabScope scope, string projectId, CancellationToken cancellationToken)
    {
        var form = await DashboardForm.ReadAsync(HttpContext, cancellationToken);
        var outcome = await ExecuteAsync(scope, projectId, form, cancellationToken);
        return outcome switch
        {
            KeysRevealed revealed => PatchRevealed(scope, revealed),
            KeysMutated mutated => PatchMutated(scope, mutated),
            KeysValidationFailed invalid => DashboardResponses.Toast(DashboardTones.Warn, invalid.Message, invalid.Title),
            KeysApiFailed failed => DashboardErrorMapper.Toast(failed.Failure),
        };
    }

    private DatastarResponse PatchRevealed(DashboardTabScope scope, KeysRevealed revealed)
    {
        var patched = KeysRenderer.Fragment(viewModel, scope).Then(revealed.Reveal.PatchAsync);
        if (revealed.ResetFormId is { Length: > 0 } formId)
        {
            patched = DashboardResponses.ThenReset(patched, formId);
        }

        return ConsoleActions.Then(patched, revealed.Tone, revealed.Message, revealed.Title);
    }

    private DatastarResponse PatchMutated(DashboardTabScope scope, KeysMutated mutated)
    {
        var patched = KeysRenderer.Fragment(viewModel, scope);
        if (mutated.ResetFormId is { Length: > 0 } formId)
        {
            patched = DashboardResponses.ThenReset(patched, formId);
        }

        return ConsoleActions.Then(patched, mutated.Tone, mutated.Message, mutated.Title);
    }
}

public sealed class CreateApiKeyActionEndpoint(DashboardTabScopes scopes, KeysViewModel viewModel) : KeysActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "api-keys/create";

    protected override ValueTask<KeysCommandOutcome> ExecuteAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken) =>
        ViewModel.CreateApiKeyAsync(
            scope.Client,
            projectId,
            new CreateApiKeyInput(form["name"], ConsoleActions.FormValues(HttpContext, "scopes"), form["expiresInDays"]),
            cancellationToken);
}

public sealed class RotateApiKeyActionEndpoint(DashboardTabScopes scopes, KeysViewModel viewModel) : KeysActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "api-keys/rotate";

    protected override ValueTask<KeysCommandOutcome> ExecuteAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken) =>
        KeysViewModel.RotateApiKeyAsync(scope.Client, projectId, form["keyId"], cancellationToken);
}

public sealed class RevokeApiKeyActionEndpoint(DashboardTabScopes scopes, KeysViewModel viewModel) : KeysActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "api-keys/revoke";

    protected override ValueTask<KeysCommandOutcome> ExecuteAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken) =>
        KeysViewModel.RevokeApiKeyAsync(scope.Client, projectId, form["keyId"], cancellationToken);
}

public sealed class CreateOAuthClientActionEndpoint(DashboardTabScopes scopes, KeysViewModel viewModel) : KeysActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "oauth/create";

    protected override ValueTask<KeysCommandOutcome> ExecuteAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken) =>
        KeysViewModel.CreateOAuthClientAsync(
            scope.Client,
            projectId,
            new CreateOAuthClientInput(form["name"], form.Raw("redirectUris"), ConsoleActions.FormValues(HttpContext, "scopes"), form["clientType"]),
            cancellationToken);
}

public sealed class UpdateOAuthClientActionEndpoint(DashboardTabScopes scopes, KeysViewModel viewModel) : KeysActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "oauth/update";

    protected override ValueTask<KeysCommandOutcome> ExecuteAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken) =>
        KeysViewModel.UpdateOAuthClientAsync(
            scope.Client,
            projectId,
            new UpdateOAuthClientInput(form["clientId"], form["name"], form.Raw("redirectUris")),
            cancellationToken);
}

public sealed class RotateOAuthSecretActionEndpoint(DashboardTabScopes scopes, KeysViewModel viewModel) : KeysActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "oauth/rotate-secret";

    protected override ValueTask<KeysCommandOutcome> ExecuteAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken) =>
        KeysViewModel.RotateOAuthSecretAsync(scope.Client, projectId, form["clientId"], cancellationToken);
}

public sealed class DeleteOAuthClientActionEndpoint(DashboardTabScopes scopes, KeysViewModel viewModel) : KeysActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "oauth/delete";

    protected override ValueTask<KeysCommandOutcome> ExecuteAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        CancellationToken cancellationToken) =>
        KeysViewModel.DeleteOAuthClientAsync(scope.Client, projectId, form["clientId"], cancellationToken);
}
