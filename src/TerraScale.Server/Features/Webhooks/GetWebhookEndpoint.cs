using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Webhooks;

public readonly union GetWebhookResult(
    WebhookInfo,
    ApiUnauthorized,
    ApiForbidden,
    ApiNotFound,
    ApiConflict,
    ApiServiceUnavailable,
    ApiInternalError);

public sealed class GetWebhookEndpoint(RequestAuth auth, WebhookService? webhooks = null)
    : EndpointWithoutRequest<GetWebhookResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/webhooks/{webhookId}");
        Alias("/webhooks/{webhookId}");
        AuthenticateInHandler();
        Tags(WebhookEndpointSupport.Tag);
        Summary("Get webhook");
        Description("Returns a webhook's URL, events, status and database (null for project-wide webhooks). Requires the admin scope for API keys. API keys may omit /projects/{projectId}; the project is inferred from the key.");
    }

    public override async ValueTask<GetWebhookResult> HandleAsync(CancellationToken cancellationToken)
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
            AuthorizedProjectAccess project => await GetAsync(webhooks, project.Project.Id, cancellationToken),
        };
    }

    private async ValueTask<GetWebhookResult> GetAsync(WebhookService webhooks, string projectId, CancellationToken cancellationToken)
    {
        var webhookId = WebhookEndpointSupport.RouteValue(HttpContext, "webhookId");
        var found = await webhooks.GetAsync(projectId, webhookId, cancellationToken);
        return found switch
        {
            WebhookInfo info => info,
            WebhookNotFound missing => WebhookEndpointSupport.NotFound(missing),
            WebhookStorageFailure failure => WebhookEndpointSupport.StorageError(failure),
        };
    }
}
