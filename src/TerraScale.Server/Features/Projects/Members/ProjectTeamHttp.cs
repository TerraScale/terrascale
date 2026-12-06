using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects.Members;

public static class ProjectTeamHttp
{
    public const string Tag = "Team";

    public static string RouteValue(HttpContext context, string key)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Request.RouteValues.TryGetValue(key, out var value) && value?.ToString() is { } text ? text : string.Empty;
    }

    public static IResult Denied(AccessDenied denied) =>
        RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message);

    public static IResult InsufficientRole(string message) =>
        RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, "insufficient_role", message);

    public static IResult OwnerImmutable(string message) =>
        RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, "owner_immutable", message);

    public static IResult InvalidRole() =>
        RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", $"role must be one of {ProjectRoles.AssignableDescription}.");

    public static IResult MemberNotFound(string userId) =>
        RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "member_not_found", $"User '{userId}' is not a member of this project.");

    public static IResult Json<T>(T value, int statusCode = StatusCodes.Status200OK) =>
        Results.Json(value, ServerJson.Options, statusCode: statusCode);
}
