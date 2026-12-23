using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Webhooks;

public readonly union RedeliverWebhookDeliveryResult(
    WebhookDeliveryInfo,
    ApiUnauthorized,
    ApiForbidden,
    ApiNotFound,
    ApiConflict,
    ApiServiceUnavailable,
    ApiInternalError);

public sealed class RedeliverWebhookDeliveryEndpoint(RequestAuth auth, WebhookService? webhooks = null)
    : EndpointWithoutRequest<RedeliverWebhookDeliveryResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/webhooks/{webhookId}/deliveries/{deliveryId}/redeliver");
        Alias("/webhooks/{webhookId}/deliveries/{deliveryId}/redeliver");
        AuthenticateInHandler();
        Tags(WebhookEndpointSupport.Tag);
        Summary("Redeliver webhook event");
        Description("Queues a past delivery to be sent again. Requires the admin scope for API keys. API keys may omit /projects/{projectId}; the project is inferred from the key.");
    }

    public override async ValueTask<RedeliverWebhookDeliveryResult> HandleAsync(CancellationToken cancellationToken)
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
            AuthorizedProjectAccess project => await RedeliverAsync(webhooks, project.Project.Id, cancellationToken),
        };
    }

    private async ValueTask<RedeliverWebhookDeliveryResult> RedeliverAsync(WebhookService webhooks, string projectId, CancellationToken cancellationToken)
    {
        var webhookId = WebhookEndpointSupport.RouteValue(HttpContext, "webhookId");
        var deliveryId = WebhookEndpointSupport.RouteValue(HttpContext, "deliveryId");
        var redelivered = await webhooks.RedeliverAsync(projectId, webhookId, deliveryId, cancellationToken);
        return redelivered switch
        {
            WebhookDeliveryInfo delivery => delivery,
            WebhookNotFound missing => WebhookEndpointSupport.NotFound(missing),
            WebhookInvalid invalid => new ApiConflict(invalid.Message, "delivery_in_progress"),
            WebhookStorageFailure failure => WebhookEndpointSupport.StorageError(failure),
        };
    }
}
