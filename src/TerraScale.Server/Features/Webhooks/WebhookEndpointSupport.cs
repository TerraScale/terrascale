using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Webhooks;

public readonly union WebhookAccessFailure(ApiUnauthorized, ApiForbidden, ApiNotFound, ApiConflict, ApiInternalError);

public static class WebhookEndpointSupport
{
    public const string Tag = "Webhooks";

    public static ApiServiceUnavailable Unavailable() =>
        new("Webhooks are not enabled on this node.", "feature_unavailable");

    public static string? HostOf(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var parsed) ? parsed.Host : null;

    public static string RouteValue(HttpContext context, string key) =>
        context.Request.RouteValues.TryGetValue(key, out var value) && value?.ToString() is { } text ? text : string.Empty;

    public static WebhookAccessFailure From(AccessDenied denied)
    {
        if (denied.StatusCode == StatusCodes.Status401Unauthorized)
        {
            return new ApiUnauthorized(denied.Error.Message, denied.Error.Code);
        }

        if (denied.StatusCode == StatusCodes.Status403Forbidden)
        {
            return new ApiForbidden(denied.Error.Message, denied.Error.Code);
        }

        if (denied.StatusCode == StatusCodes.Status404NotFound)
        {
            return new ApiNotFound(denied.Error.Message, denied.Error.Code);
        }

        if (denied.StatusCode == StatusCodes.Status409Conflict)
        {
            return new ApiConflict(denied.Error.Message, denied.Error.Code);
        }

        return new ApiInternalError(denied.Error.Message, denied.Error.Code);
    }

    public static async ValueTask<ProjectAccessOutcome> AuthorizeWebhookAsync(
        RequestAuth auth,
        HttpContext context,
        string projectId,
        WebhookService webhooks,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(auth);
        ArgumentNullException.ThrowIfNull(webhooks);
        var access = await auth.AuthorizeProjectAsync(context, projectId, cancellationToken);
        if (access is not AuthorizedProjectAccess granted
            || await auth.ResolveCallerAsync(context, cancellationToken) is not AuthenticatedApiKey key
            || (key.TenantAccess.IsAll && key.ReachesProjectDatabases))
        {
            return access;
        }

        var found = await webhooks.GetAsync(granted.Project.Id, RouteValue(context, "webhookId"), cancellationToken);
        if (found is not WebhookInfo webhook)
        {
            return access;
        }

        if (webhook.Database is not { Length: > 0 } database)
        {
            return key.ReachesProjectDatabases ? access : RequestAuth.ProjectDatabasesDenied(context.TraceIdentifier);
        }

        return await auth.AuthorizeDatabaseScopeAsync(context, granted.Project, database, cancellationToken) switch
        {
            OrdinaryDatabaseScope => access,
            TenantAccessGranted => access,
            AccessDenied denied => denied,
        };
    }

    public static ApiNotFound NotFound(WebhookNotFound missing) => new(missing.Message, "webhook_not_found");

    public static ApiInternalError StorageError(WebhookStorageFailure failure) => new(failure.Message, "storage_error");

    public static ApiBadRequest Invalid(WebhookInvalid invalid) => new(invalid.Message, "validation_error");
}
