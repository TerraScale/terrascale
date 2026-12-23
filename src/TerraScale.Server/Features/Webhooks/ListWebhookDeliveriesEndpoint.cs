using System.ComponentModel;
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
    ApiConflict,
    ApiServiceUnavailable,
    ApiInternalError);

public readonly union ListDeliveriesLimitOutcome(int, ApiBadRequest);

public sealed record ListWebhookDeliveriesRequest(
    [property: Description("Deliveries per page as an integer, 1-100 (default 50).")] string? Limit = null,
    [property: Description("Delivery id from the previous page's nextCursor; returns older deliveries.")] string? Before = null);

public sealed class ListWebhookDeliveriesEndpoint(RequestAuth auth, WebhookService? webhooks = null)
    : Endpoint<ListWebhookDeliveriesRequest, ListWebhookDeliveriesResult>
{
    public const int DefaultLimit = 50;

    public override void Configure()
    {
        Get("/projects/{projectId}/webhooks/{webhookId}/deliveries");
        Alias("/webhooks/{webhookId}/deliveries");
        AuthenticateInHandler();
        Tags(WebhookEndpointSupport.Tag);
        Summary("List webhook deliveries");
        Description("Lists a webhook's delivery attempts, newest first; page with limit and before. Requires the admin scope for API keys. API keys may omit /projects/{projectId}; the project is inferred from the key.");
    }

    public override async ValueTask<ListWebhookDeliveriesResult> HandleAsync(ListWebhookDeliveriesRequest request, CancellationToken cancellationToken)
    {
        if (webhooks is null)
        {
            return WebhookEndpointSupport.Unavailable();
        }

        var projectId = WebhookEndpointSupport.RouteValue(HttpContext, "projectId");
        var access = await WebhookEndpointSupport.AuthorizeWebhookAsync(auth, HttpContext, projectId, webhooks, cancellationToken);
        return access switch
        {
            AccessDenied denied => WebhookEndpointSupport.From(denied) switch
            {
                ApiUnauthorized unauthorized => unauthorized,
                ApiForbidden forbidden => forbidden,
                ApiNotFound notFound => notFound,
                ApiInternalError error => error,
                ApiConflict conflict => conflict,
            },
            AuthorizedProjectAccess project => ParseLimit(request.Limit) switch
            {
                int limit => await ListAsync(webhooks, project.Project.Id, limit, request.Before, cancellationToken),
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

    private async ValueTask<ListWebhookDeliveriesResult> ListAsync(
        WebhookService webhooks,
        string projectId,
        int limit,
        string? before,
        CancellationToken cancellationToken)
    {
        var webhookId = WebhookEndpointSupport.RouteValue(HttpContext, "webhookId");
        var listed = await webhooks.ListDeliveriesAsync(projectId, webhookId, limit, cancellationToken, before is { Length: > 0 } ? before : null);
        return listed switch
        {
            WebhookDeliveryListResponse response => response,
            WebhookNotFound missing => WebhookEndpointSupport.NotFound(missing),
            WebhookStorageFailure failure => WebhookEndpointSupport.StorageError(failure),
        };
    }
}
