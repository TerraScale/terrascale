using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Webhooks;

public readonly union ListWebhooksResult(
    WebhookListResponse,
    ApiUnauthorized,
    ApiForbidden,
    ApiNotFound,
    ApiServiceUnavailable,
    ApiInternalError);

public sealed class ListWebhooksEndpoint(RequestAuth auth, WebhookService? webhooks = null)
    : EndpointWithoutRequest<ListWebhooksResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/webhooks");
        Alias("/webhooks");
        AuthenticateInHandler();
        Tags(WebhookEndpointSupport.Tag);
        Summary("List webhooks");
        Description("Lists the project's webhooks, project-wide and database webhooks alike; each includes its database or null. Requires the admin scope for API keys. API keys may omit /projects/{projectId}; the project is inferred from the key.");
    }

    public override async ValueTask<ListWebhooksResult> HandleAsync(CancellationToken cancellationToken)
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

    private static async ValueTask<ListWebhooksResult> ListAsync(WebhookService webhooks, string projectId, CancellationToken cancellationToken)
    {
        var listed = await webhooks.ListAsync(projectId, cancellationToken);
        return listed switch
        {
            WebhookListResponse response => response,
            WebhookStorageFailure failure => WebhookEndpointSupport.StorageError(failure),
        };
    }
}
