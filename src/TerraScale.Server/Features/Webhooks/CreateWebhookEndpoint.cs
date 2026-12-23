using TerraScale.Endpoints;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Features.Projects.Members;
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

public sealed class CreateWebhookEndpoint(RequestAuth auth, FeatureGateStore features, AuditStore audit, CredentialAuthors authors, WebhookService? webhooks = null)
    : Endpoint<CreateWebhookRequest, CreateWebhookResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/webhooks");
        Alias("/webhooks");
        AuthenticateInHandler();
        Tags(WebhookEndpointSupport.Tag);
        Summary("Create webhook");
        Description("Subscribes a URL to project events; the signing secret is returned once. Set database to an existing database name to receive only that database's document, collection, backup and database.deleted events; other events are rejected for database webhooks and the database cannot be changed later. Omit it to receive events from the whole project except tenant databases, which need a webhook scoped to that database and a project admin API key or a signed-in project Admin or Owner. Requires the admin scope for API keys. API keys may omit /projects/{projectId}; the project is inferred from the key.");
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
                ApiConflict conflict => conflict,
            },
            AuthorizedProjectAccess project => await PlatformFeatures.CheckAsync(features, PlatformFeatures.Webhooks, project.Project.OwnerId, cancellationToken) switch
            {
                PlatformFeatureEnabled => await AuthorizeScopeAsync(webhooks, project.Project, request, cancellationToken),
                PlatformFeatureDisabled => new ApiForbidden("This feature is currently disabled.", "feature_disabled"),
                SystemStorageError => new ApiServiceUnavailable("Feature availability could not be checked.", "feature_unavailable"),
            },
        };
    }

    private async ValueTask<CreateWebhookResult> AuthorizeScopeAsync(
        WebhookService webhooks,
        ProjectInfo project,
        CreateWebhookRequest? request,
        CancellationToken cancellationToken)
    {
        if (request is null || request.Database?.Trim() is not { Length: > 0 } database)
        {
            return await auth.ResolveCallerAsync(HttpContext, cancellationToken) is AuthenticatedApiKey { ReachesProjectDatabases: false }
                ? new ApiForbidden("This API key reaches only tenant databases, so it cannot create a project-wide webhook.", "project_databases_denied")
                : await CreateAsync(webhooks, project.Id, request, cancellationToken);
        }

        var scope = await auth.AuthorizeDatabaseScopeAsync(HttpContext, project, database, cancellationToken);
        return scope switch
        {
            OrdinaryDatabaseScope => await CreateAsync(webhooks, project.Id, request, cancellationToken),
            TenantAccessGranted => await CreateAsync(webhooks, project.Id, request, cancellationToken),
            AccessDenied denied => WebhookEndpointSupport.From(denied) switch
            {
                ApiUnauthorized unauthorized => unauthorized,
                ApiForbidden forbidden => forbidden,
                ApiNotFound notFound => notFound,
                ApiInternalError error => error,
                ApiConflict conflict => conflict,
            },
        };
    }

    private async ValueTask<CreateWebhookResult> CreateAsync(
        WebhookService webhooks,
        string projectId,
        CreateWebhookRequest? request,
        CancellationToken cancellationToken)
    {
        var author = await authors.OfCallerAsync(HttpContext, projectId, cancellationToken);
        return author switch
        {
            CredentialAuthor createdBy => await CreateWebhookAsync(webhooks, projectId, request, createdBy, cancellationToken),
            NoCredentialAuthor => await CreateWebhookAsync(webhooks, projectId, request, null, cancellationToken),
            CredentialAuthorDenied denied => new ApiForbidden(denied.Message, MemberCredentialOffboarding.RemovalReason),
            SystemStorageError failure => WebhookEndpointSupport.StorageError(new WebhookStorageFailure(failure.Message)),
        };
    }

    private async ValueTask<CreateWebhookResult> CreateWebhookAsync(
        WebhookService webhooks,
        string projectId,
        CreateWebhookRequest? request,
        CredentialAuthor? createdBy,
        CancellationToken cancellationToken)
    {
        var created = await webhooks.CreateAsync(projectId, request, createdBy, cancellationToken);
        return created switch
        {
            CreatedWebhookResponse response => await audit.RecordedAsync(
                HttpContext,
                new ApiCreated<CreatedWebhookResponse>($"/projects/{response.ProjectId}/webhooks/{response.Id}", response),
                response.ProjectId,
                AuditActions.WebhookCreated,
                AuditTargets.Webhook,
                response.Id,
                AuditStore.Details(("host", WebhookEndpointSupport.HostOf(response.Url)))),
            WebhookInvalid invalid => WebhookEndpointSupport.Invalid(invalid),
            WebhookDatabaseNotFound missing => new ApiNotFound(missing.Message, "database_not_found"),
            WebhookLimitExceeded limit => new ApiConflict(limit.Message, "webhook_limit_exceeded"),
            WebhookStorageFailure failure => WebhookEndpointSupport.StorageError(failure),
        };
    }
}
