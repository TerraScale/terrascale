using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Webhooks;

public readonly union TestWebhookResult(
    WebhookDeliveryInfo,
    ApiUnauthorized,
    ApiForbidden,
    ApiNotFound,
    ApiConflict,
    ApiRateLimited,
    ApiServiceUnavailable,
    ApiInternalError);

public sealed class TestWebhookEndpoint(RequestAuth auth, WebhookService? webhooks = null)
    : EndpointWithoutRequest<TestWebhookResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/webhooks/{webhookId}/test");
        Alias("/webhooks/{webhookId}/test");
        AuthenticateInHandler();
        Tags(WebhookEndpointSupport.Tag);
        Summary("Send test webhook");
        Description("Sends a signed test event to the webhook URL and records the delivery. Requires the admin scope for API keys. API keys may omit /projects/{projectId}; the project is inferred from the key.");
    }

    public override async ValueTask<TestWebhookResult> HandleAsync(CancellationToken cancellationToken)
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
            AuthorizedProjectAccess project => await TestAsync(webhooks, project.Project.Id, cancellationToken),
        };
    }

    private async ValueTask<TestWebhookResult> TestAsync(WebhookService webhooks, string projectId, CancellationToken cancellationToken)
    {
        var webhookId = WebhookEndpointSupport.RouteValue(HttpContext, "webhookId");
        var tested = await webhooks.TestAsync(projectId, webhookId, cancellationToken);
        return tested switch
        {
            WebhookDeliveryInfo delivery => delivery,
            WebhookNotFound missing => WebhookEndpointSupport.NotFound(missing),
            WebhookRateLimited limited => new ApiRateLimited(limited.RetryAfter, limited.Message, "webhook_ping_rate_limited"),
            WebhookStorageFailure failure => WebhookEndpointSupport.StorageError(failure),
        };
    }
}
