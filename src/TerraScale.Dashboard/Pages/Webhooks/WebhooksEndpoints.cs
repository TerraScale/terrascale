using System.Globalization;
using TerraScale.Dashboard.Pages.Keys;
using TerraScale.Dashboard.Runtime;
using TerraScale.Endpoints;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Pages.Webhooks;

public sealed class WebhooksTabEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : EndpointWithoutRequest<DatastarResponse>
{
    public override void Configure()
    {
        Get("/app/_/tabs/webhooks");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken) =>
        scopes.RespondAsync(HttpContext, WebhooksView.Key, scope =>
        {
            WebhooksView.Remember(HttpContext, scope);
            return ValueTask.FromResult(WebhooksView.Fragment(scope, timeProvider.GetUtcNow()));
        }, cancellationToken);
}

public sealed class WebhooksStreamEndpoint(DashboardTabScopes scopes, DashboardLiveFeed live, TimeProvider timeProvider)
    : EndpointWithoutRequest<DatastarResponse>
{
    public override void Configure()
    {
        Get("/app/_/stream/webhooks");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken) =>
        scopes.RespondAsync(HttpContext, WebhooksView.Key, scope =>
        {
            WebhooksView.Remember(HttpContext, scope);
            return ValueTask.FromResult(live.Stream(
                scope.ProjectId,
                (writer, trigger, ct) => WebhooksView.RenderAsync(writer, scope, trigger, timeProvider.GetUtcNow(), ct),
                WebhooksView.Relevant));
        }, cancellationToken);
}

public sealed class WebhookDeliveriesEndpoint(DashboardTabScopes scopes) : EndpointWithoutRequest<DatastarResponse>
{
    public override void Configure()
    {
        Get("/app/_/webhooks/deliveries");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken) =>
        scopes.RespondAsync(HttpContext, WebhooksView.Key, scope => ConsoleActions.WithProject(scope, projectId => LoadAsync(scope, projectId, cancellationToken)), cancellationToken);

    private async ValueTask<DatastarResponse> LoadAsync(DashboardTabScope scope, string projectId, CancellationToken cancellationToken)
    {
        var webhookId = DashboardUrls.Query(HttpContext, WebhooksView.WebhookQuery);
        if (webhookId.Length == 0)
        {
            return DashboardResponses.Toast(DashboardTones.Warn, "Choose a webhook to inspect.", "Webhook required");
        }

        var client = scope.Client.Webhooks(projectId);
        return await client.GetAsync(webhookId, cancellationToken) switch
        {
            WebhookInfo webhook => await PanelAsync(scope, client, projectId, webhook, cancellationToken),
            ApiFailure failure => DashboardErrorMapper.Toast(failure),
        };
    }

    private static async ValueTask<DatastarResponse> PanelAsync(
        DashboardTabScope scope,
        WebhooksClient client,
        string projectId,
        WebhookInfo webhook,
        CancellationToken cancellationToken)
    {
        WebhooksView.Select(scope, webhook.Id);
        var model = await WebhooksView.LoadDeliveriesAsync(client, projectId, webhook, cancellationToken);
        return DatastarResults.Patch<WebhookDeliveriesPanel>(
            DashboardResponses.Parameters((nameof(WebhookDeliveriesPanel.Model), model)),
            WebhooksView.DeliveriesSelector,
            DatastarPatchMode.Inner);
    }
}

public sealed class CreateWebhookActionEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : EndpointWithoutRequest<DatastarResponse>
{
    public override void Configure()
    {
        Post("/app/_/webhooks/create");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken) =>
        scopes.RespondAsync(HttpContext, WebhooksView.Key, scope => ConsoleActions.WithProject(scope, projectId => CreateAsync(scope, projectId, cancellationToken)), cancellationToken);

    private async ValueTask<DatastarResponse> CreateAsync(DashboardTabScope scope, string projectId, CancellationToken cancellationToken)
    {
        var form = await DashboardForm.ReadAsync(HttpContext, cancellationToken);
        var url = form["url"];
        var description = form["description"];
        var events = ConsoleActions.FormValues(HttpContext, "events").Where(name => WebhooksView.Events.Contains(name, StringComparer.Ordinal)).ToArray();
        if (!Uri.TryCreate(url, UriKind.Absolute, out var parsed) || parsed.Scheme is not ("http" or "https"))
        {
            return DashboardResponses.Toast(DashboardTones.Warn, "Enter an absolute http or https endpoint URL.", "Endpoint URL required");
        }

        if (events.Length == 0)
        {
            return DashboardResponses.Toast(DashboardTones.Warn, "Subscribe to at least one event.", "Events required");
        }

        var request = new CreateWebhookRequest(url, events, description.Length > 0 ? description : null, true);
        return await scope.Client.Webhooks(projectId).CreateAsync(request, cancellationToken) switch
        {
            CreatedWebhookResponse created => Created(scope, created),
            ApiFailure failure => DashboardErrorMapper.Toast(failure),
        };
    }

    private DatastarResponse Created(DashboardTabScope scope, CreatedWebhookResponse created)
    {
        WebhooksView.Select(scope, created.Id);
        var reveal = new SecretReveal(
            "Webhook created",
            "Verify the X-TerraScale-Signature header on every delivery with this signing secret.",
            "Signing secret",
            created.Secret,
            [new SecretDetail("Endpoint", created.Url), new SecretDetail("Events", string.Join(", ", created.Events))]);
        return ConsoleActions.Then(
            WebhooksView.Fragment(scope, timeProvider.GetUtcNow()).Then(reveal.PatchAsync),
            DashboardTones.Ok,
            $"Webhook {created.Id} is live. Send a test ping to check it.",
            "Webhook created");
    }
}

public sealed class ToggleWebhookActionEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : EndpointWithoutRequest<DatastarResponse>
{
    public override void Configure()
    {
        Post("/app/_/webhooks/toggle");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken) =>
        scopes.RespondAsync(HttpContext, WebhooksView.Key, scope => ConsoleActions.WithProject(scope, projectId => ToggleAsync(scope, projectId, cancellationToken)), cancellationToken);

    private async ValueTask<DatastarResponse> ToggleAsync(DashboardTabScope scope, string projectId, CancellationToken cancellationToken)
    {
        var form = await DashboardForm.ReadAsync(HttpContext, cancellationToken);
        var webhookId = form["webhookId"];
        if (webhookId.Length == 0 || !bool.TryParse(form["enabled"], out var enabled))
        {
            return DashboardResponses.Toast(DashboardTones.Warn, "Choose a webhook and whether it should be enabled.", "Webhook required");
        }

        return await scope.Client.Webhooks(projectId).UpdateAsync(webhookId, new UpdateWebhookRequest(Enabled: enabled), cancellationToken) switch
        {
            WebhookInfo updated => ConsoleActions.Then(
                WebhooksView.Fragment(scope, timeProvider.GetUtcNow()),
                DashboardTones.Ok,
                updated.Enabled ? $"{updated.Url} receives events again." : $"{updated.Url} is paused.",
                updated.Enabled ? "Webhook enabled" : "Webhook disabled"),
            ApiFailure failure => DashboardErrorMapper.Toast(failure),
        };
    }
}

public sealed class TestWebhookActionEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : EndpointWithoutRequest<DatastarResponse>
{
    public override void Configure()
    {
        Post("/app/_/webhooks/test");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken) =>
        scopes.RespondAsync(HttpContext, WebhooksView.Key, scope => ConsoleActions.WithProject(scope, projectId => TestAsync(scope, projectId, cancellationToken)), cancellationToken);

    private async ValueTask<DatastarResponse> TestAsync(DashboardTabScope scope, string projectId, CancellationToken cancellationToken)
    {
        var form = await DashboardForm.ReadAsync(HttpContext, cancellationToken);
        var webhookId = form["webhookId"];
        if (webhookId.Length == 0)
        {
            return DashboardResponses.Toast(DashboardTones.Warn, "Choose the webhook to test.", "Webhook required");
        }

        WebhooksView.Select(scope, webhookId);
        return await scope.Client.Webhooks(projectId).TestAsync(webhookId, cancellationToken) switch
        {
            WebhookDeliveryInfo delivery => ConsoleActions.Then(
                WebhooksView.Fragment(scope, timeProvider.GetUtcNow()),
                WebhooksView.StatusTone(delivery.Status),
                Describe(delivery),
                $"Test ping {delivery.Status}"),
            ApiFailure failure => DashboardErrorMapper.Toast(failure),
        };
    }

    private static string Describe(WebhookDeliveryInfo delivery)
    {
        var code = delivery.LastStatusCode is { } status ? $"HTTP {status.ToString(CultureInfo.InvariantCulture)}" : "no HTTP response";
        var duration = delivery.LastDurationMs is { } ms ? $" in {ms.ToString(CultureInfo.InvariantCulture)} ms" : string.Empty;
        var failure = delivery.LastError is { Length: > 0 } error ? $" · {error}" : string.Empty;
        return $"Attempt {delivery.AttemptCount.ToString(CultureInfo.InvariantCulture)}/{delivery.MaxAttempts.ToString(CultureInfo.InvariantCulture)}: {code}{duration}{failure}";
    }
}

public sealed class DeleteWebhookActionEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : EndpointWithoutRequest<DatastarResponse>
{
    public override void Configure()
    {
        Post("/app/_/webhooks/delete");
        AllowAnonymous();
        Tags("Dashboard");
        Metadata(new ExcludeFromDescriptionAttribute());
    }

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken) =>
        scopes.RespondAsync(HttpContext, WebhooksView.Key, scope => ConsoleActions.WithProject(scope, projectId => DeleteAsync(scope, projectId, cancellationToken)), cancellationToken);

    private async ValueTask<DatastarResponse> DeleteAsync(DashboardTabScope scope, string projectId, CancellationToken cancellationToken)
    {
        var form = await DashboardForm.ReadAsync(HttpContext, cancellationToken);
        var webhookId = form["webhookId"];
        if (webhookId.Length == 0)
        {
            return DashboardResponses.Toast(DashboardTones.Warn, "Choose the webhook to delete.", "Webhook required");
        }

        return await scope.Client.Webhooks(projectId).DeleteAsync(webhookId, cancellationToken) switch
        {
            WebhookDeletedResponse => Deleted(scope, webhookId),
            ApiFailure failure => DashboardErrorMapper.Toast(failure),
        };
    }

    private DatastarResponse Deleted(DashboardTabScope scope, string webhookId)
    {
        if (string.Equals(ViewSelections.Get(scope, WebhooksView.WebhookQuery), webhookId, StringComparison.Ordinal))
        {
            WebhooksView.Select(scope, null);
        }

        return ConsoleActions.Then(WebhooksView.Fragment(scope, timeProvider.GetUtcNow()), DashboardTones.Ok, "The webhook was deleted.", "Webhook deleted");
    }
}
