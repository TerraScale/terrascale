using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Webhooks;

public readonly union WebhookAccessFailure(ApiUnauthorized, ApiForbidden, ApiNotFound, ApiInternalError);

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

        return new ApiInternalError(denied.Error.Message, denied.Error.Code);
    }

    public static ApiNotFound NotFound(WebhookNotFound missing) => new(missing.Message, "webhook_not_found");

    public static ApiInternalError StorageError(WebhookStorageFailure failure) => new(failure.Message, "storage_error");

    public static ApiBadRequest Invalid(WebhookInvalid invalid) => new(invalid.Message, "validation_error");
}
