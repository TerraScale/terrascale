using TerraScale.Endpoints;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Features.Projects.Members;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Webhooks;

public readonly union UpdateWebhookResult(
    WebhookInfo,
    ApiBadRequest,
    ApiUnauthorized,
    ApiForbidden,
    ApiNotFound,
    ApiConflict,
    ApiServiceUnavailable,
    ApiInternalError);

public sealed class UpdateWebhookEndpoint(RequestAuth auth, AuditStore audit, CredentialAuthors authors, WebhookService? webhooks = null)
    : Endpoint<UpdateWebhookRequest, UpdateWebhookResult>
{
    public override void Configure()
    {
        Patch("/projects/{projectId}/webhooks/{webhookId}");
        Alias("/webhooks/{webhookId}");
        AuthenticateInHandler();
        Tags(WebhookEndpointSupport.Tag);
        Summary("Update webhook");
        Description("Changes a webhook's URL, events, description or enabled flag. The database of a database webhook cannot be changed, and its events stay limited to document, collection, backup and database.deleted events. Requires the admin scope for API keys. API keys may omit /projects/{projectId}; the project is inferred from the key.");
    }

    public override async ValueTask<UpdateWebhookResult> HandleAsync(UpdateWebhookRequest request, CancellationToken cancellationToken)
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
            AuthorizedProjectAccess project => await UpdateAsync(webhooks, project.Project.Id, request, cancellationToken),
        };
    }

    private async ValueTask<UpdateWebhookResult> UpdateAsync(
        WebhookService webhooks,
        string projectId,
        UpdateWebhookRequest request,
        CancellationToken cancellationToken)
    {
        var webhookId = WebhookEndpointSupport.RouteValue(HttpContext, "webhookId");
        var author = await authors.OfCallerAsync(HttpContext, projectId, cancellationToken);
        return author switch
        {
            CredentialAuthor updatedBy => await ApplyUpdateAsync(webhooks, projectId, webhookId, request, updatedBy, cancellationToken),
            NoCredentialAuthor => await ApplyUpdateAsync(webhooks, projectId, webhookId, request, null, cancellationToken),
            CredentialAuthorDenied denied => new ApiForbidden(denied.Message, MemberCredentialOffboarding.RemovalReason),
            SystemStorageError failure => WebhookEndpointSupport.StorageError(new WebhookStorageFailure(failure.Message)),
        };
    }

    private async ValueTask<UpdateWebhookResult> ApplyUpdateAsync(
        WebhookService webhooks,
        string projectId,
        string webhookId,
        UpdateWebhookRequest request,
        CredentialAuthor? updatedBy,
        CancellationToken cancellationToken)
    {
        var updated = await webhooks.UpdateAsync(projectId, webhookId, request, cancellationToken, updatedBy);
        return updated switch
        {
            WebhookInfo info => await audit.RecordedAsync(
                HttpContext,
                info,
                projectId,
                AuditActions.WebhookUpdated,
                AuditTargets.Webhook,
                info.Id,
                ChangeDetails(request, info)),
            WebhookInvalid invalid => WebhookEndpointSupport.Invalid(invalid),
            WebhookNotFound missing => WebhookEndpointSupport.NotFound(missing),
            WebhookStorageFailure failure => WebhookEndpointSupport.StorageError(failure),
        };
    }

    private static Dictionary<string, string> ChangeDetails(UpdateWebhookRequest request, WebhookInfo info)
    {
        var fields = new List<string>(4);
        if (request.Url is not null)
        {
            fields.Add("url");
        }

        if (request.Events is not null)
        {
            fields.Add("events");
        }

        if (request.Enabled is not null)
        {
            fields.Add("enabled");
        }

        if (request.Description is not null)
        {
            fields.Add("description");
        }

        return AuditStore.Details(
            ("host", WebhookEndpointSupport.HostOf(info.Url)),
            ("fields", string.Join(',', fields)),
            ("enabled", info.Enabled ? "true" : "false"),
            ("events", request.Events is null ? null : string.Join(',', info.Events)));
    }
}
