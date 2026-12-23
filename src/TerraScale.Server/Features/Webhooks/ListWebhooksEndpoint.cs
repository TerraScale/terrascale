using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Webhooks;

public readonly union ListWebhooksResult(
    WebhookListResponse,
    ApiUnauthorized,
    ApiForbidden,
    ApiNotFound,
    ApiConflict,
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
                ApiConflict conflict => conflict,
            },
            AuthorizedProjectAccess project => await ListAsync(webhooks, project.Project, cancellationToken),
        };
    }

    private async ValueTask<ListWebhooksResult> ListAsync(WebhookService webhooks, ProjectInfo project, CancellationToken cancellationToken)
    {
        var listed = await webhooks.ListAsync(project.Id, cancellationToken);
        return listed switch
        {
            WebhookListResponse response => await VisibleAsync(response, project, cancellationToken),
            WebhookStorageFailure failure => WebhookEndpointSupport.StorageError(failure),
        };
    }

    private async ValueTask<WebhookListResponse> VisibleAsync(WebhookListResponse response, ProjectInfo project, CancellationToken cancellationToken)
    {
        if (await auth.ResolveCallerAsync(HttpContext, cancellationToken) is not AuthenticatedApiKey key
            || (key.TenantAccess.IsAll && key.ReachesProjectDatabases))
        {
            return response;
        }

        var visible = new List<WebhookInfo>(response.Webhooks.Count);
        foreach (var webhook in response.Webhooks)
        {
            var reachable = webhook.Database is not { Length: > 0 } database
                ? key.ReachesProjectDatabases
                : await auth.AuthorizeDatabaseScopeAsync(HttpContext, project, database, cancellationToken) switch
                {
                    OrdinaryDatabaseScope => true,
                    TenantAccessGranted => true,
                    AccessDenied => false,
                };
            if (reachable)
            {
                visible.Add(webhook);
            }
        }

        return new WebhookListResponse(visible);
    }
}
