using System.Globalization;
using Microsoft.Net.Http.Headers;

namespace TerraScale.Endpoints;

public sealed record ApiErrorBody(
    string Code,
    string Message,
    string? RequestId = null,
    IReadOnlyDictionary<string, string[]>? Errors = null);

public sealed record ApiCreated<T>(string Location, T Value) : IEndpointResponse<ApiCreated<T>>
{
    static void IEndpointResponse<ApiCreated<T>>.DescribeResponses(Action<Type?, int, string?> addProduces)
    {
        ArgumentNullException.ThrowIfNull(addProduces);
        addProduces(typeof(T), StatusCodes.Status201Created, "application/json");
    }

    public Task ExecuteAsync(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        var response = httpContext.Response;
        response.StatusCode = StatusCodes.Status201Created;
        response.Headers.Location = Location;
        return response.WriteAsJsonAsync(Value, EndpointJson.GetTypeInfo<T>(httpContext.RequestServices), contentType: null);
    }
}

public sealed record ApiNoContent : IEndpointResponse<ApiNoContent>
{
    static void IEndpointResponse<ApiNoContent>.DescribeResponses(Action<Type?, int, string?> addProduces)
    {
        ArgumentNullException.ThrowIfNull(addProduces);
        addProduces(null, StatusCodes.Status204NoContent, null);
    }

    public Task ExecuteAsync(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        httpContext.Response.StatusCode = StatusCodes.Status204NoContent;
        return Task.CompletedTask;
    }
}

public sealed record ApiRedirect(string Location, bool Permanent = false, bool PreserveMethod = false) : IEndpointResponse<ApiRedirect>
{
    public int StatusCode => (Permanent, PreserveMethod) switch
    {
        (false, false) => StatusCodes.Status302Found,
        (false, true) => StatusCodes.Status307TemporaryRedirect,
        (true, false) => StatusCodes.Status301MovedPermanently,
        (true, true) => StatusCodes.Status308PermanentRedirect,
    };

    static void IEndpointResponse<ApiRedirect>.DescribeResponses(Action<Type?, int, string?> addProduces)
    {
        ArgumentNullException.ThrowIfNull(addProduces);
        addProduces(null, StatusCodes.Status302Found, null);
    }

    public Task ExecuteAsync(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ArgumentException.ThrowIfNullOrWhiteSpace(Location);
        httpContext.Response.StatusCode = StatusCode;
        httpContext.Response.Headers.Location = Location;
        return Task.CompletedTask;
    }
}

public sealed record ApiBadRequest(string Message = "The request is invalid.", string Code = "bad_request") : IEndpointResponse<ApiBadRequest>
{
    static void IEndpointResponse<ApiBadRequest>.DescribeResponses(Action<Type?, int, string?> addProduces) =>
        ApiErrors.Describe(addProduces, StatusCodes.Status400BadRequest);

    public Task ExecuteAsync(HttpContext httpContext) =>
        ApiErrors.WriteAsync(httpContext, StatusCodes.Status400BadRequest, Code, Message);
}

public sealed record ApiUnauthorized(string Message = "Authentication is required.", string Code = "unauthorized", string? Challenge = null)
    : IEndpointResponse<ApiUnauthorized>
{
    static void IEndpointResponse<ApiUnauthorized>.DescribeResponses(Action<Type?, int, string?> addProduces) =>
        ApiErrors.Describe(addProduces, StatusCodes.Status401Unauthorized);

    public Task ExecuteAsync(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        if (Challenge is { Length: > 0 } challenge)
        {
            httpContext.Response.Headers.WWWAuthenticate = challenge;
        }

        return ApiErrors.WriteAsync(httpContext, StatusCodes.Status401Unauthorized, Code, Message);
    }
}

public sealed record ApiForbidden(string Message = "The caller is not allowed to perform this operation.", string Code = "forbidden")
    : IEndpointResponse<ApiForbidden>
{
    static void IEndpointResponse<ApiForbidden>.DescribeResponses(Action<Type?, int, string?> addProduces) =>
        ApiErrors.Describe(addProduces, StatusCodes.Status403Forbidden);

    public Task ExecuteAsync(HttpContext httpContext) =>
        ApiErrors.WriteAsync(httpContext, StatusCodes.Status403Forbidden, Code, Message);
}

public sealed record ApiNotFound(string Message = "The resource was not found.", string Code = "not_found") : IEndpointResponse<ApiNotFound>
{
    static void IEndpointResponse<ApiNotFound>.DescribeResponses(Action<Type?, int, string?> addProduces) =>
        ApiErrors.Describe(addProduces, StatusCodes.Status404NotFound);

    public Task ExecuteAsync(HttpContext httpContext) =>
        ApiErrors.WriteAsync(httpContext, StatusCodes.Status404NotFound, Code, Message);
}

public sealed record ApiConflict(string Message = "The request conflicts with the current state.", string Code = "conflict")
    : IEndpointResponse<ApiConflict>
{
    static void IEndpointResponse<ApiConflict>.DescribeResponses(Action<Type?, int, string?> addProduces) =>
        ApiErrors.Describe(addProduces, StatusCodes.Status409Conflict);

    public Task ExecuteAsync(HttpContext httpContext) =>
        ApiErrors.WriteAsync(httpContext, StatusCodes.Status409Conflict, Code, Message);
}

public sealed record ApiPayloadTooLarge(string Message = "The request payload is too large.", string Code = "payload_too_large")
    : IEndpointResponse<ApiPayloadTooLarge>
{
    static void IEndpointResponse<ApiPayloadTooLarge>.DescribeResponses(Action<Type?, int, string?> addProduces) =>
        ApiErrors.Describe(addProduces, StatusCodes.Status413PayloadTooLarge);

    public Task ExecuteAsync(HttpContext httpContext) =>
        ApiErrors.WriteAsync(httpContext, StatusCodes.Status413PayloadTooLarge, Code, Message);
}

public sealed record ApiUnsupportedMediaType(string Message = "The request media type is not supported.", string Code = "unsupported_media_type")
    : IEndpointResponse<ApiUnsupportedMediaType>
{
    static void IEndpointResponse<ApiUnsupportedMediaType>.DescribeResponses(Action<Type?, int, string?> addProduces) =>
        ApiErrors.Describe(addProduces, StatusCodes.Status415UnsupportedMediaType);

    public Task ExecuteAsync(HttpContext httpContext) =>
        ApiErrors.WriteAsync(httpContext, StatusCodes.Status415UnsupportedMediaType, Code, Message);
}

public sealed record ApiUnprocessableEntity(string Message = "The request could not be processed.", string Code = "unprocessable_entity")
    : IEndpointResponse<ApiUnprocessableEntity>
{
    static void IEndpointResponse<ApiUnprocessableEntity>.DescribeResponses(Action<Type?, int, string?> addProduces) =>
        ApiErrors.Describe(addProduces, StatusCodes.Status422UnprocessableEntity);

    public Task ExecuteAsync(HttpContext httpContext) =>
        ApiErrors.WriteAsync(httpContext, StatusCodes.Status422UnprocessableEntity, Code, Message);
}

public sealed record ApiRateLimited(TimeSpan RetryAfter, string Message = "Too many requests.", string Code = "rate_limited")
    : IEndpointResponse<ApiRateLimited>
{
    static void IEndpointResponse<ApiRateLimited>.DescribeResponses(Action<Type?, int, string?> addProduces) =>
        ApiErrors.Describe(addProduces, StatusCodes.Status429TooManyRequests);

    public Task ExecuteAsync(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ApiErrors.SetRetryAfter(httpContext.Response, RetryAfter);
        return ApiErrors.WriteAsync(httpContext, StatusCodes.Status429TooManyRequests, Code, Message);
    }
}

public sealed record ApiServiceUnavailable(
    string Message = "The service is temporarily unavailable.",
    string Code = "service_unavailable",
    TimeSpan? RetryAfter = null) : IEndpointResponse<ApiServiceUnavailable>
{
    static void IEndpointResponse<ApiServiceUnavailable>.DescribeResponses(Action<Type?, int, string?> addProduces) =>
        ApiErrors.Describe(addProduces, StatusCodes.Status503ServiceUnavailable);

    public Task ExecuteAsync(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        if (RetryAfter is { } retryAfter)
        {
            ApiErrors.SetRetryAfter(httpContext.Response, retryAfter);
        }

        return ApiErrors.WriteAsync(httpContext, StatusCodes.Status503ServiceUnavailable, Code, Message);
    }
}

public sealed record ApiInternalError(string Message = "An unexpected error occurred.", string Code = "internal_error")
    : IEndpointResponse<ApiInternalError>
{
    static void IEndpointResponse<ApiInternalError>.DescribeResponses(Action<Type?, int, string?> addProduces) =>
        ApiErrors.Describe(addProduces, StatusCodes.Status500InternalServerError);

    public Task ExecuteAsync(HttpContext httpContext) =>
        ApiErrors.WriteAsync(httpContext, StatusCodes.Status500InternalServerError, Code, Message);
}

public sealed record ApiGatewayTimeout(string Message = "The request timed out.", string Code = "gateway_timeout")
    : IEndpointResponse<ApiGatewayTimeout>
{
    static void IEndpointResponse<ApiGatewayTimeout>.DescribeResponses(Action<Type?, int, string?> addProduces) =>
        ApiErrors.Describe(addProduces, StatusCodes.Status504GatewayTimeout);

    public Task ExecuteAsync(HttpContext httpContext) =>
        ApiErrors.WriteAsync(httpContext, StatusCodes.Status504GatewayTimeout, Code, Message);
}

internal static class ApiErrors
{
    internal static void Describe(Action<Type?, int, string?> addProduces, int statusCode)
    {
        ArgumentNullException.ThrowIfNull(addProduces);
        addProduces(typeof(ApiErrorBody), statusCode, "application/json");
    }

    internal const string ValidationCode = "validation_error";
    internal const string UnsupportedMediaTypeCode = "unsupported_media_type";

    internal static Task WriteAsync(HttpContext httpContext, int statusCode, string code, string message) =>
        WriteAsync(httpContext, statusCode, code, message, errors: null);

    internal static Task WriteAsync(
        HttpContext httpContext,
        int statusCode,
        string code,
        string message,
        IReadOnlyDictionary<string, string[]>? errors)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        RequestErrorContext.SetCode(httpContext, code);
        httpContext.Response.StatusCode = statusCode;
        return httpContext.Response.WriteAsJsonAsync(
            new ApiErrorBody(code, message, httpContext.TraceIdentifier, errors),
            EndpointJson.GetTypeInfo<ApiErrorBody>(httpContext.RequestServices),
            contentType: null);
    }

    internal static void SetRetryAfter(HttpResponse response, TimeSpan retryAfter)
    {
        var seconds = Math.Max(0L, (long)Math.Ceiling(retryAfter.TotalSeconds));
        response.Headers[HeaderNames.RetryAfter] = seconds.ToString(CultureInfo.InvariantCulture);
    }
}
