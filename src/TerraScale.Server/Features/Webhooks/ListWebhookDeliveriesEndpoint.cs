using System.Globalization;
using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Webhooks;

public readonly union ListWebhookDeliveriesResult(
    WebhookDeliveryListResponse,
    ApiBadRequest,
    ApiUnauthorized,
    ApiForbidden,
    ApiNotFound,
    ApiServiceUnavailable,
    ApiInternalError);

public readonly union ListDeliveriesLimitOutcome(int, ApiBadRequest);

public sealed class ListWebhookDeliveriesEndpoint(RequestAuth auth, WebhookService? webhooks = null)
    : EndpointWithoutRequest<ListWebhookDeliveriesResult>
{
    public const int DefaultLimit = 50;

    public override void Configure()
    {
        Get("/projects/{projectId}/webhooks/{webhookId}/deliveries");
        AuthenticateInHandler();
        Tags(WebhookEndpointSupport.Tag);
    }

    public override async ValueTask<ListWebhookDeliveriesResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (webhooks is null)
        {
            return WebhookEndpointSupport.Unavailable();
        }

        var projectId = WebhookEndpointSupport.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => WebhookEndpointSupport.From(denied) switch
            {
                ApiUnauthorized unauthorized => unauthorized,
                ApiForbidden forbidden => forbidden,
                ApiNotFound notFound => notFound,
                ApiInternalError error => error,
            },
            AuthorizedProjectAccess project => ParseLimit(HttpContext.Request.Query.TryGetValue("limit", out var raw) ? raw.ToString() : null) switch
            {
                int limit => await ListAsync(webhooks, project.Project.Id, limit, cancellationToken),
                ApiBadRequest invalid => invalid,
            },
        };
    }

    public static ListDeliveriesLimitOutcome ParseLimit(string? raw)
    {
        if (raw is null || raw.Trim().Length == 0)
        {
            return DefaultLimit;
        }

        if (!int.TryParse(raw.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var parsed))
        {
            return new ApiBadRequest("limit must be an integer between 1 and 100.", "invalid_limit");
        }

        return parsed <= 0
            ? new ApiBadRequest("limit must be an integer between 1 and 100.", "invalid_limit")
            : Math.Min(parsed, WebhookStore.MaxDeliveriesListed);
    }

    private async ValueTask<ListWebhookDeliveriesResult> ListAsync(WebhookService webhooks, string projectId, int limit, CancellationToken cancellationToken)
    {
        var webhookId = WebhookEndpointSupport.RouteValue(HttpContext, "webhookId");
        var before = HttpContext.Request.Query.TryGetValue("before", out var cursor) && cursor.ToString() is { Length: > 0 } raw ? raw : null;
        var listed = await webhooks.ListDeliveriesAsync(projectId, webhookId, limit, cancellationToken, before);
        return listed switch
        {
            WebhookDeliveryListResponse response => response,
            WebhookNotFound missing => WebhookEndpointSupport.NotFound(missing),
            WebhookStorageFailure failure => WebhookEndpointSupport.StorageError(failure),
        };
    }
}
