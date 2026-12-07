using TerraScale.Dashboard.Pages.Webhooks.Models;
using TerraScale.Dashboard.Pages.Webhooks.ViewModels;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Webhooks.Endpoints;

public abstract class WebhookActionEndpoint(DashboardTabScopes scopes, WebhooksViewModel viewModel) : EndpointWithoutRequest<DatastarResponse>
{
    protected abstract string ActionPath { get; }

    public override void Configure()
    {
        Post($"/app/_/webhooks/{ActionPath}");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken) =>
        scopes.RespondAsync(
            HttpContext,
            WebhooksRoutes.Key,
            scope => ConsoleActions.WithProject(scope, projectId => RunAsync(scope, projectId, cancellationToken)),
            cancellationToken);

    protected abstract ValueTask<WebhookCommandOutcome> ExecuteAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        string? selectedId,
        CancellationToken cancellationToken);

    protected static IReadOnlyList<string> EventsOf(HttpContext context) =>
        [.. ConsoleActions.FormValues(context, "events").Where(static name => WebhooksRoutes.Events.Contains(name, StringComparer.Ordinal))];

    private async ValueTask<DatastarResponse> RunAsync(DashboardTabScope scope, string projectId, CancellationToken cancellationToken)
    {
        var form = await DashboardForm.ReadAsync(HttpContext, cancellationToken);
        var outcome = await ExecuteAsync(scope, projectId, form, WebhooksRequest.SelectedOf(HttpContext), cancellationToken);
        return outcome switch
        {
            WebhookRevealed revealed => PatchRevealed(scope, revealed),
            WebhookMutated mutated => ConsoleActions.Then(
                WebhooksRenderer.Fragment(viewModel, scope, mutated.SelectedId),
                mutated.Tone,
                mutated.Message,
                mutated.Title),
            WebhookValidationFailed invalid => DashboardResponses.Toast(DashboardTones.Warn, invalid.Message, invalid.Title),
            WebhookApiFailed failed => DashboardErrorMapper.Toast(failed.Failure),
        };
    }

    private DatastarResponse PatchRevealed(DashboardTabScope scope, WebhookRevealed revealed)
    {
        var patched = WebhooksRenderer.Fragment(viewModel, scope, revealed.SelectedId).Then(revealed.Reveal.PatchAsync);
        if (revealed.ResetFormId is { Length: > 0 } formId)
        {
            patched = DashboardResponses.ThenReset(patched, formId);
        }

        return ConsoleActions.Then(patched, revealed.Tone, revealed.Message, revealed.Title);
    }
}

public sealed class CreateWebhookActionEndpoint(DashboardTabScopes scopes, WebhooksViewModel viewModel) : WebhookActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "create";

    protected override ValueTask<WebhookCommandOutcome> ExecuteAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        string? selectedId,
        CancellationToken cancellationToken) =>
        WebhooksViewModel.CreateAsync(scope.Client, projectId, new CreateWebhookInput(form["url"], form["description"], EventsOf(HttpContext)), cancellationToken);
}

public sealed class UpdateWebhookActionEndpoint(DashboardTabScopes scopes, WebhooksViewModel viewModel) : WebhookActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "update";

    protected override ValueTask<WebhookCommandOutcome> ExecuteAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        string? selectedId,
        CancellationToken cancellationToken) =>
        WebhooksViewModel.UpdateAsync(
            scope.Client,
            projectId,
            new UpdateWebhookInput(form["target"], form["url"], form["description"], EventsOf(HttpContext)),
            cancellationToken);
}

public sealed class ToggleWebhookActionEndpoint(DashboardTabScopes scopes, WebhooksViewModel viewModel) : WebhookActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "toggle";

    protected override ValueTask<WebhookCommandOutcome> ExecuteAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        string? selectedId,
        CancellationToken cancellationToken) =>
        WebhooksViewModel.ToggleAsync(scope.Client, projectId, form["target"], form["enabled"], selectedId, cancellationToken);
}

public sealed class TestWebhookActionEndpoint(DashboardTabScopes scopes, WebhooksViewModel viewModel) : WebhookActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "test";

    protected override ValueTask<WebhookCommandOutcome> ExecuteAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        string? selectedId,
        CancellationToken cancellationToken) =>
        WebhooksViewModel.TestAsync(scope.Client, projectId, form["target"], cancellationToken);
}

public sealed class RedeliverWebhookActionEndpoint(DashboardTabScopes scopes, WebhooksViewModel viewModel) : WebhookActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "redeliver";

    protected override ValueTask<WebhookCommandOutcome> ExecuteAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        string? selectedId,
        CancellationToken cancellationToken) =>
        WebhooksViewModel.RedeliverAsync(scope.Client, projectId, form["target"], form["deliveryId"], cancellationToken);
}

public sealed class RotateWebhookSecretActionEndpoint(DashboardTabScopes scopes, WebhooksViewModel viewModel) : WebhookActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "rotate-secret";

    protected override ValueTask<WebhookCommandOutcome> ExecuteAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        string? selectedId,
        CancellationToken cancellationToken) =>
        WebhooksViewModel.RotateSecretAsync(scope.Client, projectId, form["target"], selectedId, cancellationToken);
}

public sealed class DeleteWebhookActionEndpoint(DashboardTabScopes scopes, WebhooksViewModel viewModel) : WebhookActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "delete";

    protected override ValueTask<WebhookCommandOutcome> ExecuteAsync(
        DashboardTabScope scope,
        string projectId,
        DashboardForm form,
        string? selectedId,
        CancellationToken cancellationToken) =>
        WebhooksViewModel.DeleteAsync(scope.Client, projectId, form["target"], selectedId, cancellationToken);
}
