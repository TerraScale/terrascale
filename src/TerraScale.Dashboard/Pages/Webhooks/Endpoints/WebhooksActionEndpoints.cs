using TerraScale.Dashboard.Pages.Webhooks.Models;
using TerraScale.Dashboard.Pages.Webhooks.ViewModels;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Webhooks.Endpoints;

public abstract class WebhookActionEndpoint(DashboardTabScopes scopes, WebhooksViewModel viewModel) : ConsoleCommandEndpoint(scopes)
{
    protected override string TabKey => WebhooksRoutes.Key;

    protected IReadOnlyList<string> Events =>
        [.. ConsoleActions.FormValues(HttpContext, "events").Where(static name => WebhooksRoutes.Events.Contains(name, StringComparer.Ordinal))];

    protected override ValueTask RenderTabAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken) =>
        WebhooksRenderer.RenderAsync(viewModel, writer, scope, view, null, cancellationToken);
}

public sealed class CreateWebhookActionEndpoint(DashboardTabScopes scopes, WebhooksViewModel viewModel) : WebhookActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "create";

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        WebhooksViewModel.CreateAsync(scope.Client, projectId, new CreateWebhookInput(form["url"], form["description"], Events, form["startDisabled"] != "true", form["database"] is { Length: > 0 } database ? database : null), cancellationToken);

    protected override async ValueTask RenderTabAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken)
    {
        await base.RenderTabAsync(writer, scope, view, cancellationToken);
        await writer.ExecuteScriptAsync(
            $"const dialog = document.getElementById({DashboardJson.JsString(WebhooksRoutes.CreateSlideOverId)}); if (dialog) {{ dialog.querySelector('form')?.reset(); if (dialog.open) dialog.close(); }}",
            autoRemove: true,
            cancellationToken);
    }
}

public sealed class UpdateWebhookActionEndpoint(DashboardTabScopes scopes, WebhooksViewModel viewModel) : WebhookActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "update";

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        WebhooksViewModel.UpdateAsync(scope.Client, projectId, new UpdateWebhookInput(form["target"], form["url"], form["description"], Events), cancellationToken);

    protected override async ValueTask RenderTabAsync(DatastarWriter writer, DashboardTabScope scope, WorkspaceView view, CancellationToken cancellationToken)
    {
        await base.RenderTabAsync(writer, scope, view, cancellationToken);
        await writer.ExecuteScriptAsync(
            $"const dialog = document.getElementById({DashboardJson.JsString(WebhooksRoutes.EditSlideOverId)}); if (dialog && dialog.open) dialog.close();",
            autoRemove: true,
            cancellationToken);
    }
}

public sealed class ToggleWebhookActionEndpoint(DashboardTabScopes scopes, WebhooksViewModel viewModel) : WebhookActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "toggle";

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        WebhooksViewModel.ToggleAsync(scope.Client, projectId, form["target"], form["enabled"], cancellationToken);
}

public sealed class TestWebhookActionEndpoint(DashboardTabScopes scopes, WebhooksViewModel viewModel) : WebhookActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "test";

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        WebhooksViewModel.TestAsync(scope.Client, projectId, form["target"], cancellationToken);
}

public sealed class RedeliverWebhookActionEndpoint(DashboardTabScopes scopes, WebhooksViewModel viewModel) : WebhookActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "redeliver";

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        WebhooksViewModel.RedeliverAsync(scope.Client, projectId, form["target"], form["deliveryId"], form.Raw("destination"), cancellationToken);
}

public sealed class RotateWebhookSecretActionEndpoint(DashboardTabScopes scopes, WebhooksViewModel viewModel) : WebhookActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "rotate-secret";

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        WebhooksViewModel.RotateSecretAsync(scope.Client, projectId, form["target"], cancellationToken);
}

public sealed class DeleteWebhookActionEndpoint(DashboardTabScopes scopes, WebhooksViewModel viewModel) : WebhookActionEndpoint(scopes, viewModel)
{
    protected override string ActionPath => "delete";

    protected override ValueTask<ConsoleCommandOutcome> CommandAsync(DashboardTabScope scope, string projectId, DashboardForm form, CancellationToken cancellationToken) =>
        WebhooksViewModel.DeleteAsync(scope.Client, projectId, form["target"], form.Raw("destination"), form["confirmName"], cancellationToken);
}
