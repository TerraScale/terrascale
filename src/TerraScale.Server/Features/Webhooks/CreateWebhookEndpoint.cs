using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Webhooks;

public readonly union CreateWebhookResult(
    ApiCreated<CreatedWebhookResponse>,
    ApiBadRequest,
    ApiConflict,
    ApiUnauthorized,
    ApiForbidden,
    ApiNotFound,
    ApiServiceUnavailable,
    ApiInternalError);

public sealed class CreateWebhookEndpoint(RequestAuth auth, WebhookService? webhooks = null)
    : Endpoint<CreateWebhookRequest, CreateWebhookResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/webhooks");
        Alias("/webhooks");
        AuthenticateInHandler();
        Tags(WebhookEndpointSupport.Tag);
        Summary("Create webhook");
        Description("Subscribes a URL to project events; the signing secret is returned once. Requires the admin scope for API keys. API keys may omit /projects/{projectId}; the project is inferred from the key.");
    }

    public override async ValueTask<CreateWebhookResult> HandleAsync(CreateWebhookRequest request, CancellationToken cancellationToken)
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
            AuthorizedProjectAccess project => await CreateAsync(webhooks, project.Project.Id, request, cancellationToken),
        };
    }

    private static async ValueTask<CreateWebhookResult> CreateAsync(
        WebhookService webhooks,
        string projectId,
        CreateWebhookRequest request,
        CancellationToken cancellationToken)
    {
        var created = await webhooks.CreateAsync(projectId, request, cancellationToken);
        return created switch
        {
            CreatedWebhookResponse response => new ApiCreated<CreatedWebhookResponse>(
                $"/projects/{response.ProjectId}/webhooks/{response.Id}",
                response),
            WebhookInvalid invalid => WebhookEndpointSupport.Invalid(invalid),
            WebhookLimitExceeded limit => new ApiConflict(limit.Message, "webhook_limit_exceeded"),
            WebhookStorageFailure failure => WebhookEndpointSupport.StorageError(failure),
        };
    }
}
