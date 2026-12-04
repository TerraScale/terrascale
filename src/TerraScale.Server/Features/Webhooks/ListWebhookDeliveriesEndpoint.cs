using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Webhooks;

public readonly union ListWebhookDeliveriesResult(
    WebhookDeliveryListResponse,
    ApiUnauthorized,
    ApiForbidden,
    ApiNotFound,
    ApiServiceUnavailable,
    ApiInternalError);

public sealed class ListWebhookDeliveriesEndpoint(RequestAuth auth, WebhookService? webhooks = null)
    : EndpointWithoutRequest<ListWebhookDeliveriesResult>
{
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
            AuthorizedProjectAccess project => await ListAsync(webhooks, project.Project.Id, cancellationToken),
        };
    }

    private async ValueTask<ListWebhookDeliveriesResult> ListAsync(WebhookService webhooks, string projectId, CancellationToken cancellationToken)
    {
        var webhookId = WebhookEndpointSupport.RouteValue(HttpContext, "webhookId");
        var listed = await webhooks.ListDeliveriesAsync(projectId, webhookId, cancellationToken);
        return listed switch
        {
            WebhookDeliveryListResponse response => response,
            WebhookNotFound missing => WebhookEndpointSupport.NotFound(missing),
            WebhookStorageFailure failure => WebhookEndpointSupport.StorageError(failure),
        };
    }
}
