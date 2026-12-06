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

    public override ValueTask<DatastarResponse> HandleAsync(CancellationToken cancellationToken)
    {
        var query = HttpContext.Request.Query;
        return scopes.RespondAsync(
            HttpContext,
            WebhooksView.Key,
            scope => ValueTask.FromResult(WebhooksView.Fragment(scope, WebhooksView.SelectedOf(HttpContext), timeProvider.GetUtcNow())
                .Then(async (writer, ct) =>
                {
                    await DashboardResponses.RepointStreamAsync(writer, DashboardTabs.StreamUrl(WebhooksView.Key, scope.ProjectId, query), ct);
                    await DashboardResponses.TabLoadedAsync(writer, ct);
                })),
            cancellationToken);
    }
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
        scopes.RespondStreamAsync(HttpContext, WebhooksView.Key, scope =>
        {
            var selected = WebhooksView.SelectedOf(HttpContext);
            return ValueTask.FromResult(live.Stream(
                scope,
                (writer, trigger, ct) => WebhooksView.RenderAsync(writer, scope, selected, trigger, timeProvider.GetUtcNow(), ct),
                WebhooksView.Relevant));
        }, cancellationToken);
}

public abstract class WebhookActionEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : EndpointWithoutRequest<DatastarResponse>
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
            WebhooksView.Key,
            scope => ConsoleActions.WithProject(scope, projectId => RunAsync(scope, projectId, cancellationToken)),
            cancellationToken);

    protected abstract ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope,
        WebhooksClient client,
        DashboardForm form,
        string? selected,
        CancellationToken cancellationToken);

    protected DatastarResponse Fragment(DashboardTabScope scope, string? selected) =>
        WebhooksView.Fragment(scope, selected, timeProvider.GetUtcNow());

    protected DatastarResponse Done(DashboardTabScope scope, string? selected, string tone, string message, string title) =>
        ConsoleActions.Then(Fragment(scope, selected), tone, message, title);

    protected static DatastarResponse Required(string message) =>
        DashboardResponses.Toast(DashboardTones.Warn, message, "Webhook required");

    protected static IReadOnlyList<string> EventsOf(HttpContext context) =>
        [.. ConsoleActions.FormValues(context, "events").Where(name => WebhooksView.Events.Contains(name, StringComparer.Ordinal))];

    protected static bool IsEndpointUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var parsed) && parsed.Scheme is "http" or "https";

    private async ValueTask<DatastarResponse> RunAsync(DashboardTabScope scope, string projectId, CancellationToken cancellationToken)
    {
        var form = await DashboardForm.ReadAsync(HttpContext, cancellationToken);
        return await ExecuteAsync(scope, scope.Client.Webhooks(projectId), form, WebhooksView.SelectedOf(HttpContext), cancellationToken);
    }
}

public sealed class CreateWebhookActionEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : WebhookActionEndpoint(scopes, timeProvider)
{
    protected override string ActionPath => "create";

    protected override async ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope,
        WebhooksClient client,
        DashboardForm form,
        string? selected,
        CancellationToken cancellationToken)
    {
        var url = form["url"];
        var description = form["description"];
        var events = EventsOf(HttpContext);
        if (!IsEndpointUrl(url))
        {
            return DashboardResponses.Toast(DashboardTones.Warn, "Enter an absolute http or https endpoint URL.", "Endpoint URL required");
        }

        if (events.Count == 0)
        {
            return DashboardResponses.Toast(DashboardTones.Warn, "Subscribe to at least one event.", "Events required");
        }

        var request = new CreateWebhookRequest(url, events, description.Length > 0 ? description : null, true);
        return await client.CreateAsync(request, cancellationToken) switch
        {
            CreatedWebhookResponse created => Created(scope, created),
            ApiFailure failure => DashboardErrorMapper.Toast(failure),
        };
    }

    private DatastarResponse Created(DashboardTabScope scope, CreatedWebhookResponse created)
    {
        var reveal = new SecretReveal(
            "Webhook created",
            "Verify the X-TerraScale-Signature header on every delivery with this signing secret.",
            "Signing secret",
            created.Secret,
            [new SecretDetail("Webhook ID", created.Id), new SecretDetail("Endpoint", created.Url), new SecretDetail("Events", string.Join(", ", created.Events))]);
        return ConsoleActions.Then(
            DashboardResponses.ThenReset(Fragment(scope, created.Id).Then(reveal.PatchAsync), WebhooksView.CreateFormId),
            DashboardTones.Ok,
            $"Webhook {created.Id} is live. Send a test ping to check it.",
            "Webhook created");
    }
}

public sealed class UpdateWebhookActionEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : WebhookActionEndpoint(scopes, timeProvider)
{
    protected override string ActionPath => "update";

    protected override async ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope,
        WebhooksClient client,
        DashboardForm form,
        string? selected,
        CancellationToken cancellationToken)
    {
        var webhookId = form["target"];
        var url = form["url"];
        var events = EventsOf(HttpContext);
        if (webhookId.Length == 0)
        {
            return Required("Choose the webhook to edit.");
        }

        if (!IsEndpointUrl(url))
        {
            return DashboardResponses.Toast(DashboardTones.Warn, "Enter an absolute http or https endpoint URL.", "Endpoint URL required");
        }

        if (events.Count == 0)
        {
            return DashboardResponses.Toast(DashboardTones.Warn, "Subscribe to at least one event.", "Events required");
        }

        var request = new UpdateWebhookRequest(Url: url, Events: events, Description: form["description"]);
        return await client.UpdateAsync(webhookId, request, cancellationToken) switch
        {
            WebhookInfo updated => Done(scope, updated.Id, DashboardTones.Ok, $"{updated.Url} now receives {updated.Events.Count} event types.", "Webhook updated"),
            ApiFailure failure => DashboardErrorMapper.Toast(failure),
        };
    }
}

public sealed class ToggleWebhookActionEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : WebhookActionEndpoint(scopes, timeProvider)
{
    protected override string ActionPath => "toggle";

    protected override async ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope,
        WebhooksClient client,
        DashboardForm form,
        string? selected,
        CancellationToken cancellationToken)
    {
        var webhookId = form["target"];
        if (webhookId.Length == 0 || !bool.TryParse(form["enabled"], out var enabled))
        {
            return Required("Choose a webhook and whether it should be enabled.");
        }

        return await client.UpdateAsync(webhookId, new UpdateWebhookRequest(Enabled: enabled), cancellationToken) switch
        {
            WebhookInfo updated => Done(
                scope,
                selected,
                DashboardTones.Ok,
                updated.Enabled ? $"{updated.Url} receives events again." : $"{updated.Url} is paused.",
                updated.Enabled ? "Webhook enabled" : "Webhook disabled"),
            ApiFailure failure => DashboardErrorMapper.Toast(failure),
        };
    }
}

public sealed class TestWebhookActionEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : WebhookActionEndpoint(scopes, timeProvider)
{
    protected override string ActionPath => "test";

    protected override async ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope,
        WebhooksClient client,
        DashboardForm form,
        string? selected,
        CancellationToken cancellationToken)
    {
        var webhookId = form["target"];
        if (webhookId.Length == 0)
        {
            return Required("Choose the webhook to test.");
        }

        return await client.TestAsync(webhookId, cancellationToken) switch
        {
            WebhookDeliveryInfo delivery => Done(scope, webhookId, WebhooksView.StatusTone(delivery.Status), WebhookDeliveryText.Describe(delivery), $"Test ping {delivery.Status}"),
            ApiFailure failure => DashboardErrorMapper.Toast(failure),
        };
    }
}

public sealed class RedeliverWebhookActionEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : WebhookActionEndpoint(scopes, timeProvider)
{
    protected override string ActionPath => "redeliver";

    protected override async ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope,
        WebhooksClient client,
        DashboardForm form,
        string? selected,
        CancellationToken cancellationToken)
    {
        var webhookId = form["target"];
        var deliveryId = form["deliveryId"];
        if (webhookId.Length == 0 || deliveryId.Length == 0)
        {
            return Required("Choose the delivery to send again.");
        }

        return await client.RedeliverAsync(webhookId, deliveryId, cancellationToken) switch
        {
            WebhookDeliveryInfo delivery => Done(scope, webhookId, WebhooksView.StatusTone(delivery.Status), WebhookDeliveryText.Describe(delivery), $"Redelivery {delivery.Status}"),
            ApiFailure failure => DashboardErrorMapper.Toast(failure),
        };
    }
}

public sealed class RotateWebhookSecretActionEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : WebhookActionEndpoint(scopes, timeProvider)
{
    protected override string ActionPath => "rotate-secret";

    protected override async ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope,
        WebhooksClient client,
        DashboardForm form,
        string? selected,
        CancellationToken cancellationToken)
    {
        var webhookId = form["target"];
        if (webhookId.Length == 0)
        {
            return Required("Choose the webhook whose secret should rotate.");
        }

        return await client.RotateSecretAsync(webhookId, cancellationToken) switch
        {
            RotatedWebhookSecret rotated => Rotated(scope, selected, rotated),
            ApiFailure failure => DashboardErrorMapper.Toast(failure),
        };
    }

    private DatastarResponse Rotated(DashboardTabScope scope, string? selected, RotatedWebhookSecret rotated)
    {
        var reveal = new SecretReveal(
            "Webhook secret rotated",
            "Deliveries are now signed with this secret. The previous secret keeps verifying until it expires, so roll it out to your receiver now.",
            "Signing secret",
            rotated.Secret,
            [
                new SecretDetail("Webhook ID", rotated.Id),
                new SecretDetail("Prefix", rotated.SecretPrefix),
                new SecretDetail("Previous secret expires", DashboardFormat.Date(rotated.PreviousSecretExpiresAt)),
            ]);
        return ConsoleActions.Then(
            Fragment(scope, selected).Then(reveal.PatchAsync),
            DashboardTones.Ok,
            $"New deliveries for {rotated.Id} use {rotated.SecretPrefix}….",
            "Secret rotated");
    }
}

public sealed class DeleteWebhookActionEndpoint(DashboardTabScopes scopes, TimeProvider timeProvider) : WebhookActionEndpoint(scopes, timeProvider)
{
    protected override string ActionPath => "delete";

    protected override async ValueTask<DatastarResponse> ExecuteAsync(
        DashboardTabScope scope,
        WebhooksClient client,
        DashboardForm form,
        string? selected,
        CancellationToken cancellationToken)
    {
        var webhookId = form["target"];
        if (webhookId.Length == 0)
        {
            return Required("Choose the webhook to delete.");
        }

        return await client.DeleteAsync(webhookId, cancellationToken) switch
        {
            WebhookDeletedResponse => Done(
                scope,
                string.Equals(selected, webhookId, StringComparison.Ordinal) ? null : selected,
                DashboardTones.Ok,
                "The webhook was deleted.",
                "Webhook deleted"),
            ApiFailure failure => DashboardErrorMapper.Toast(failure),
        };
    }
}

public static class WebhookDeliveryText
{
    public static string Describe(WebhookDeliveryInfo delivery)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        var code = delivery.LastStatusCode is { } status ? $"HTTP {status.ToString(CultureInfo.InvariantCulture)}" : "no HTTP response";
        var duration = delivery.LastDurationMs is { } ms ? $" in {ms.ToString(CultureInfo.InvariantCulture)} ms" : string.Empty;
        var failure = delivery.LastError is { Length: > 0 } error ? $" · {error}" : string.Empty;
        return $"Attempt {delivery.AttemptCount.ToString(CultureInfo.InvariantCulture)}/{delivery.MaxAttempts.ToString(CultureInfo.InvariantCulture)}: {code}{duration}{failure}";
    }
}
