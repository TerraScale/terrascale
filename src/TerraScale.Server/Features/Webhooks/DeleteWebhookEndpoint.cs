using TerraScale.Endpoints;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Webhooks;

public readonly union DeleteWebhookResult(
    DeletedResponse,
    ApiUnauthorized,
    ApiForbidden,
    ApiNotFound,
    ApiConflict,
    ApiServiceUnavailable,
    ApiInternalError);

public sealed class DeleteWebhookEndpoint(RequestAuth auth, AuditStore audit, WebhookService? webhooks = null)
    : EndpointWithoutRequest<DeleteWebhookResult>
{
    public override void Configure()
    {
        Delete("/projects/{projectId}/webhooks/{webhookId}");
        Alias("/webhooks/{webhookId}");
        AuthenticateInHandler();
        Tags(WebhookEndpointSupport.Tag);
        Summary("Delete webhook");
        Description("Deletes a webhook and stops its deliveries. Requires the admin scope for API keys. API keys may omit /projects/{projectId}; the project is inferred from the key.");
    }

    public override async ValueTask<DeleteWebhookResult> HandleAsync(CancellationToken cancellationToken)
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
            AuthorizedProjectAccess project => await DeleteAsync(webhooks, project.Project.Id, cancellationToken),
        };
    }

    private async ValueTask<DeleteWebhookResult> DeleteAsync(WebhookService webhooks, string projectId, CancellationToken cancellationToken)
    {
        var webhookId = WebhookEndpointSupport.RouteValue(HttpContext, "webhookId");
        var host = await webhooks.GetAsync(projectId, webhookId, cancellationToken) switch
        {
            WebhookInfo info => WebhookEndpointSupport.HostOf(info.Url),
            WebhookNotFound => null,
            WebhookStorageFailure => null,
        };
        var deleted = await webhooks.DeleteAsync(projectId, webhookId, cancellationToken);
        return deleted switch
        {
            DeletedResponse response => await audit.RecordedAsync(
                HttpContext,
                response,
                projectId,
                AuditActions.WebhookDeleted,
                AuditTargets.Webhook,
                webhookId,
                AuditStore.Details(("host", host))),
            WebhookNotFound missing => WebhookEndpointSupport.NotFound(missing),
            WebhookStorageFailure failure => WebhookEndpointSupport.StorageError(failure),
        };
    }
}
