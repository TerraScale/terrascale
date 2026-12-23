using TerraScale.Endpoints;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Features.Projects.Members;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Webhooks;

public readonly union RotateWebhookSecretResult(
    RotatedWebhookSecretResponse,
    ApiUnauthorized,
    ApiForbidden,
    ApiNotFound,
    ApiConflict,
    ApiServiceUnavailable,
    ApiInternalError);

public sealed class RotateWebhookSecretEndpoint(RequestAuth auth, AuditStore audit, CredentialAuthors authors, WebhookService? webhooks = null)
    : EndpointWithoutRequest<RotateWebhookSecretResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/webhooks/{webhookId}/rotate-secret");
        Alias("/webhooks/{webhookId}/rotate-secret");
        AuthenticateInHandler();
        Tags(WebhookEndpointSupport.Tag);
        Summary("Rotate webhook secret");
        Description("Issues a new signing secret; the previous one stays valid for a grace period. Requires the admin scope for API keys. API keys may omit /projects/{projectId}; the project is inferred from the key.");
    }

    public override async ValueTask<RotateWebhookSecretResult> HandleAsync(CancellationToken cancellationToken)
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
            AuthorizedProjectAccess project => await RotateAsync(webhooks, project.Project.Id, cancellationToken),
        };
    }

    private async ValueTask<RotateWebhookSecretResult> RotateAsync(WebhookService webhooks, string projectId, CancellationToken cancellationToken)
    {
        var webhookId = WebhookEndpointSupport.RouteValue(HttpContext, "webhookId");
        var author = await authors.OfCallerAsync(HttpContext, projectId, cancellationToken);
        return author switch
        {
            CredentialAuthor rotatedBy => await RotateSecretAsync(webhooks, projectId, webhookId, rotatedBy, cancellationToken),
            NoCredentialAuthor => await RotateSecretAsync(webhooks, projectId, webhookId, null, cancellationToken),
            CredentialAuthorDenied denied => new ApiForbidden(denied.Message, MemberCredentialOffboarding.RemovalReason),
            SystemStorageError failure => WebhookEndpointSupport.StorageError(new WebhookStorageFailure(failure.Message)),
        };
    }

    private async ValueTask<RotateWebhookSecretResult> RotateSecretAsync(
        WebhookService webhooks,
        string projectId,
        string webhookId,
        CredentialAuthor? rotatedBy,
        CancellationToken cancellationToken)
    {
        var rotated = await webhooks.RotateSecretAsync(projectId, webhookId, rotatedBy, cancellationToken);
        return rotated switch
        {
            RotatedWebhookSecretResponse response => await audit.RecordedAsync(HttpContext, response, projectId, AuditActions.WebhookSecretRotated, AuditTargets.Webhook, webhookId),
            WebhookNotFound missing => WebhookEndpointSupport.NotFound(missing),
            WebhookStorageFailure failure => WebhookEndpointSupport.StorageError(failure),
        };
    }
}
