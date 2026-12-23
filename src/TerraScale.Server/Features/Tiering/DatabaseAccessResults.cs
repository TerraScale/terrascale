using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Tiering;

public readonly union DatabaseAccessFailure(ApiUnauthorized, ApiForbidden, ApiNotFound, ApiConflict, ApiInternalError);

public static class DatabaseAccessResults
{
    public static DatabaseAccessFailure From(AccessDenied denied)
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

    public static ApiServiceUnavailable FeatureUnavailable(string feature) =>
        new($"{feature} is not enabled on this node.", "feature_unavailable");
}
