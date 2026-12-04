using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Webhooks;

public readonly union DeleteWebhookResult(
    DeletedResponse,
    ApiUnauthorized,
    ApiForbidden,
    ApiNotFound,
    ApiServiceUnavailable,
    ApiInternalError);

public sealed class DeleteWebhookEndpoint(RequestAuth auth, WebhookService? webhooks = null)
    : EndpointWithoutRequest<DeleteWebhookResult>
{
    public override void Configure()
    {
        Delete("/projects/{projectId}/webhooks/{webhookId}");
        AuthenticateInHandler();
        Tags(WebhookEndpointSupport.Tag);
    }

    public override async ValueTask<DeleteWebhookResult> HandleAsync(CancellationToken cancellationToken)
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
            AuthorizedProjectAccess project => await DeleteAsync(webhooks, project.Project.Id, cancellationToken),
        };
    }

    private async ValueTask<DeleteWebhookResult> DeleteAsync(WebhookService webhooks, string projectId, CancellationToken cancellationToken)
    {
        var webhookId = WebhookEndpointSupport.RouteValue(HttpContext, "webhookId");
        var deleted = await webhooks.DeleteAsync(projectId, webhookId, cancellationToken);
        return deleted switch
        {
            DeletedResponse response => response,
            WebhookNotFound missing => WebhookEndpointSupport.NotFound(missing),
            WebhookStorageFailure failure => WebhookEndpointSupport.StorageError(failure),
        };
    }
}
