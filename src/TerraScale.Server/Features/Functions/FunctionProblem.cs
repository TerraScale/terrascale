using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Functions;

public sealed record FunctionProblem(int Status, string Code, string Message, TimeSpan? RetryAfter = null)
{
    public static FunctionProblem NotFound(string code, string message) => new(StatusCodes.Status404NotFound, code, message);

    public static FunctionProblem Invalid(string message) => new(StatusCodes.Status400BadRequest, "validation_error", message);

    public static FunctionProblem Conflict(string code, string message) => new(StatusCodes.Status409Conflict, code, message);

    public static FunctionProblem Storage(StoreFailed failed) =>
        new(StatusCodes.Status503ServiceUnavailable, "functions_unavailable", "Function storage is not available on this server: " + failed.Message, TimeSpan.FromSeconds(2));

    public static FunctionProblem FunctionMissing(string name) => NotFound("function_not_found", $"The function {name} does not exist in this project.");

    public static FunctionProblem VersionMissing(string version) => NotFound("version_not_found", $"The version {version} does not exist for this function.");

    public static FunctionProblem EnvironmentMissing(string name) => NotFound("environment_not_found", $"The environment {name} does not exist in this project.");

    public static FunctionProblem HandlerMissing(string name) => NotFound("handler_not_found", $"The active version has no handler {name}.");

    public static FunctionProblem Of<T>(FunctionResult<T> result)
        where T : notnull => result switch
    {
        FunctionProblem problem => problem,
        T => new(StatusCodes.Status500InternalServerError, "internal_error", "The server reached an unexpected state."),
    };

    public static FunctionProblem PlanLimit(string message) => new(StatusCodes.Status402PaymentRequired, "plan_limit_exceeded", message);

    public IResult ToResult()
    {
        var result = RequestAuth.ErrorResult(Status, Code, Message);
        return RetryAfter is { } retry ? new RetryAfterResult(result, retry) : result;
    }

    private sealed class RetryAfterResult(IResult inner, TimeSpan retryAfter) : IResult
    {
        public Task ExecuteAsync(HttpContext httpContext)
        {
            ArgumentNullException.ThrowIfNull(httpContext);
            httpContext.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);
            return inner.ExecuteAsync(httpContext);
        }
    }
}

public readonly union FunctionResult<T>(T, FunctionProblem);

public sealed record FunctionCaller(string ProjectId, string OwnerId, CreatorRecord Creator, ApiKeyScopes? KeyScopes, string? Role, string PlanSlug, bool ReachesProjectDatabases);
