using System.Globalization;
using System.Text;
using System.Text.Json;
using TerraScale.Endpoints;
using TerraScale.Functions.Hosting;
using TerraScale.Functions.Runtime;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Projects;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Functions.Api;

public static class HttpTriggerEndpoints
{
    public const int MaxRequestBytes = 1024 * 1024;
    private static readonly string[] SupportedMethods = ["GET", "HEAD", "POST", "PUT", "PATCH", "DELETE", "OPTIONS"];
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private static readonly HashSet<string> StrippedRequestHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "cookie", "set-cookie", "authorization", "proxy-authorization", "x-api-key",
        "host", "connection", "keep-alive", "transfer-encoding", "upgrade", "expect",
        "te", "trailer", "forwarded", "origin", "referer",
    };

    private static readonly HashSet<string> AllowedResponseHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "etag", "retry-after", "x-terrascale-invocation", "x-terrascale-version",
    };

    public static WebApplication MapFunctionsHttp(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        app.MapMethods("/fn/{projectId}/{function}", SupportedMethods, HandleAsync)
            .AllowAnonymous()
            .WithTags("Functions")
            .WithSummary("Invoke HTTP function")
            .WithMetadata(FunctionsRoute.Instance)
            .ExcludeFromDescription();
        app.MapMethods("/fn/{projectId}/{function}/{**path}", SupportedMethods, HandleAsync)
            .AllowAnonymous()
            .WithTags("Functions")
            .WithSummary("Invoke HTTP function")
            .WithMetadata(FunctionsRoute.Instance)
            .ExcludeFromDescription();
        return app;
    }

    private static async Task<IResult> HandleAsync(
        HttpContext httpContext,
        FunctionsSettings settings,
        FunctionsKillSwitch killSwitch,
        FunctionService functions,
        FunctionDeployments deployments,
        FunctionInvoker invoker,
        FunctionPlacement placement,
        SystemStore system,
        FeatureGateStore features,
        RequestAuth auth,
        CancellationToken cancellationToken)
    {
        ApplyStrictHeaders(httpContext.Response, attachment: false);
        if (!settings.Enabled)
        {
            return JsonError(httpContext.Response, StatusCodes.Status404NotFound, "not_found", "Function not found.");
        }

        if (killSwitch.IsActive())
        {
            httpContext.Response.Headers.RetryAfter = "30";
            return JsonError(httpContext.Response, StatusCodes.Status503ServiceUnavailable, "functions_unavailable", "Functions are temporarily stopped on this server.");
        }

        var projectId = httpContext.Request.RouteValues["projectId"] as string ?? string.Empty;
        var functionName = httpContext.Request.RouteValues["function"] as string ?? string.Empty;
        var rawPath = httpContext.Request.RouteValues["path"] as string ?? string.Empty;
        var requestPath = "/" + rawPath.TrimStart('/');
        if (rawPath.Contains("..", StringComparison.Ordinal) || rawPath.Any(static c => char.IsControl(c)))
        {
            return JsonError(httpContext.Response, StatusCodes.Status400BadRequest, "invalid_path", "The request path is not valid.");
        }

        if (!FunctionNames.IsFunction(functionName))
        {
            return JsonError(httpContext.Response, StatusCodes.Status404NotFound, "not_found", "Function not found.");
        }

        var projectFound = await system.GetProjectAsync(projectId, cancellationToken).ConfigureAwait(false);
        if (projectFound is not ProjectInfo project)
        {
            return projectFound is SystemStorageError
                ? JsonError(httpContext.Response, StatusCodes.Status503ServiceUnavailable, "storage_unavailable", "Functions are temporarily unavailable.")
                : JsonError(httpContext.Response, StatusCodes.Status404NotFound, "not_found", "Function not found.");
        }

        switch (await PlatformFeatures.CheckAsync(features, PlatformFeatures.Functions, project.OwnerId, cancellationToken).ConfigureAwait(false))
        {
            case PlatformFeatureEnabled:
                break;
            case PlatformFeatureDisabled:
                return JsonError(httpContext.Response, StatusCodes.Status404NotFound, "not_found", "Function not found.");
            case SystemStorageError:
                return JsonError(httpContext.Response, StatusCodes.Status503ServiceUnavailable, "feature_unavailable", "Functions are temporarily unavailable.");
        }

        if (await functions.FindAsync(project.Id, functionName, false, cancellationToken).ConfigureAwait(false) is not FunctionRecord fn)
        {
            return JsonError(httpContext.Response, StatusCodes.Status404NotFound, "not_found", "Function not found.");
        }

        if (await deployments.DeploymentAsync(project.Id, fn.Name, FunctionNames.Production, cancellationToken).ConfigureAwait(false) is not DeploymentRecord deployment
            || deployment.ActiveVersionId is not { } versionId
            || deployment.TriggersPaused)
        {
            return JsonError(httpContext.Response, StatusCodes.Status404NotFound, "not_found", "Function not found.");
        }

        if (await functions.VersionAsync(fn, versionId, cancellationToken).ConfigureAwait(false) is not VersionRecord version)
        {
            return JsonError(httpContext.Response, StatusCodes.Status404NotFound, "not_found", "Function not found.");
        }

        var method = httpContext.Request.Method.ToUpperInvariant();
        var handler = MatchHandler(version.Handlers, method, requestPath);
        if (handler is null || deployment.PausedTriggers.Contains(handler.Name, StringComparer.Ordinal))
        {
            return JsonError(httpContext.Response, StatusCodes.Status404NotFound, "handler_not_found", "No HTTP handler matches this method and path.");
        }

        var caller = await AuthorizeAsync(httpContext, auth, project, handler.Access, cancellationToken).ConfigureAwait(false);
        if (caller is UnauthorizedAccess denied)
        {
            return JsonError(httpContext.Response, denied.Status, denied.Code, denied.Message);
        }

        var callerLabel = caller is AllowedCaller allowed ? allowed.Label : "public";
        var body = await ReadBodyAsync(httpContext.Request, cancellationToken).ConfigureAwait(false);
        if (body is null)
        {
            return JsonError(httpContext.Response, StatusCodes.Status413PayloadTooLarge, "payload_too_large", $"The request body is larger than {MaxRequestBytes} bytes.");
        }

        switch (await placement.PlaceAsync(httpContext, project.Id, fn.Name, FunctionNames.Production, body, cancellationToken).ConfigureAwait(false))
        {
            case RunHere:
                break;
            case AnsweredElsewhere:
                return Results.Empty;
            case FunctionProblem problem:
                return JsonError(httpContext.Response, problem.Status, problem.Code, problem.Message);
        }

        var query = httpContext.Request.Query
            .SelectMany(static pair => pair.Value.Select(v => new KeyValuePair<string, string>(pair.Key, v ?? string.Empty)))
            .ToList();
        var headers = SanitizeRequestHeaders(httpContext.Request.Headers);
        var httpEvent = new HttpEvent(method, requestPath, query, headers, body, callerLabel);
        var eventJson = JsonSerializer.SerializeToElement(new { method, path = requestPath, queryCount = query.Count, bodyBytes = body.Length }, ServerJson.Options);
        var outcome = await invoker.InvokeAsync(
            new InvokeRequest(project.Id, project.OwnerId, fn.Name, handler.Name, FunctionNames.Production, "http", httpEvent, eventJson, false, null, 0, callerLabel),
            cancellationToken).ConfigureAwait(false);
        if (outcome is not InvokeCompleted done)
        {
            return outcome switch
            {
                FunctionProblem problem => JsonError(httpContext.Response, problem.Status, problem.Code, problem.Message),
                InvokeCompleted => JsonError(httpContext.Response, StatusCodes.Status500InternalServerError, "function_failed", "The function could not be answered."),
            };
        }

        return WriteSafeResponse(httpContext.Response, method, done);
    }

    private static HandlerRecord? MatchHandler(IReadOnlyList<HandlerRecord> handlers, string method, string path)
    {
        HandlerRecord? best = null;
        var bestLength = -1;
        foreach (var handler in handlers)
        {
            if (handler.Trigger != "http" || string.IsNullOrEmpty(handler.Path))
            {
                continue;
            }

            if (handler.Methods is { Count: > 0 } methods && !methods.Contains(method, StringComparer.OrdinalIgnoreCase))
            {
                continue;
            }

            var declared = handler.Path == "/" ? "/" : handler.Path.TrimEnd('/');
            var normalized = path == "/" ? "/" : path.TrimEnd('/');
            var matched = declared == "/"
                || string.Equals(normalized, declared, StringComparison.Ordinal)
                || normalized.StartsWith(declared + "/", StringComparison.Ordinal);
            if (matched && declared.Length > bestLength)
            {
                best = handler;
                bestLength = declared.Length;
            }
        }

        return best;
    }

    private static List<KeyValuePair<string, string>> SanitizeRequestHeaders(IHeaderDictionary source)
    {
        var headers = new List<KeyValuePair<string, string>>();
        foreach (var (name, values) in source)
        {
            if (StrippedRequestHeaders.Contains(name)
                || name.StartsWith("x-terrascale-", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("x-forwarded-", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("cf-", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            headers.Add(new(name.ToLowerInvariant(), values.ToString()));
        }

        return headers;
    }

    private static async ValueTask<HttpAuthResult> AuthorizeAsync(HttpContext context, RequestAuth auth, ProjectInfo project, string access, CancellationToken ct)
    {
        if (access == "public")
        {
            return new AllowedCaller("public");
        }

        if (RequestAuth.ExtractBearerToken(context) is null)
        {
            return new UnauthorizedAccess(StatusCodes.Status401Unauthorized, "unauthorized", "Send an API key or a user token in the Authorization header.");
        }

        var caller = await auth.ResolveCallerAsync(context, ct).ConfigureAwait(false);
        switch (caller)
        {
            case AuthenticatedApiKey key:
                if (key.ProjectId != project.Id)
                {
                    return new UnauthorizedAccess(StatusCodes.Status403Forbidden, "forbidden", "This API key belongs to another project.");
                }

                if ((key.Scopes & ApiKeyScopes.FunctionsInvoke) != ApiKeyScopes.FunctionsInvoke)
                {
                    return new UnauthorizedAccess(StatusCodes.Status403Forbidden, "forbidden", "This API key needs the functions:invoke scope.");
                }

                return new AllowedCaller("key:" + key.KeyId);
            case AuthenticatedUser user:
                if (!await auth.CanUserReadProjectAsync(project.Id, user.UserId, ct).ConfigureAwait(false))
                {
                    return new UnauthorizedAccess(StatusCodes.Status403Forbidden, "forbidden", "You do not have access to this project.");
                }

                return new AllowedCaller("user:" + user.UserId);
            case UnauthorizedCaller:
                return new UnauthorizedAccess(StatusCodes.Status401Unauthorized, "unauthorized", access == "signed_in" ? "Sign in to call this function." : "Provide an API key with functions:invoke.");
        }

        return new UnauthorizedAccess(StatusCodes.Status401Unauthorized, "unauthorized", "Authentication required.");
    }

    private static async ValueTask<byte[]?> ReadBodyAsync(HttpRequest request, CancellationToken ct)
    {
        if (request.ContentLength is > MaxRequestBytes)
        {
            return null;
        }

        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, ct).ConfigureAwait(false)) > 0)
        {
            if (buffer.Length + read > MaxRequestBytes)
            {
                return null;
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static SafeHttpBodyResult WriteSafeResponse(HttpResponse response, string method, InvokeCompleted done)
    {
        if (done.Status is >= 300 and <= 399)
        {
            return JsonError(response, StatusCodes.Status502BadGateway, "redirect_not_allowed", "HTTP redirects are disabled on the shared domain; use a separate TS_FUNCTIONS_DOMAIN.");
        }

        var mediaType = ParseMediaType(done.ContentType);
        var isJson = string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase);
        var isText = string.Equals(mediaType, "text/plain", StringComparison.OrdinalIgnoreCase);
        if (!isJson && !isText)
        {
            return JsonError(response, StatusCodes.Status502BadGateway, "content_type_not_allowed", "Only application/json and text/plain responses are allowed on the shared domain; HTML and other browser content require a separate TS_FUNCTIONS_DOMAIN.");
        }

        if (done.Body.Length > 0 && isJson && !IsValidJson(done.Body.Span))
        {
            return JsonError(response, StatusCodes.Status502BadGateway, "invalid_json_response", "The handler declared application/json but returned invalid JSON.");
        }

        if (done.Body.Length > 0 && isText && !IsValidUtf8(done.Body.Span))
        {
            return JsonError(response, StatusCodes.Status502BadGateway, "invalid_text_response", "The handler declared text/plain but returned invalid UTF-8.");
        }

        foreach (var (name, value) in done.Headers)
        {
            if (AllowedResponseHeaders.Contains(name))
            {
                response.Headers[name] = value;
            }
        }

        response.Headers[InvokeAnswer.InvocationHeader] = done.Detail.Id;
        response.Headers[InvokeAnswer.VersionHeader] = done.Detail.Version.Number.ToString(CultureInfo.InvariantCulture);
        ApplyStrictHeaders(response, attachment: isText);
        var contentType = isJson ? "application/json; charset=utf-8" : "text/plain; charset=utf-8";
        var status = done.Status is >= 200 and <= 599 ? done.Status : StatusCodes.Status200OK;
        return new SafeHttpBodyResult(status, contentType, method == "HEAD" || status is 204 or 304 ? ReadOnlyMemory<byte>.Empty : done.Body);
    }

    private static string ParseMediaType(string contentType)
    {
        var semi = contentType.IndexOf(';', StringComparison.Ordinal);
        return (semi >= 0 ? contentType[..semi] : contentType).Trim();
    }

    private static bool IsValidJson(ReadOnlySpan<byte> bytes)
    {
        try
        {
            var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = 64 });
            while (reader.Read())
            {
            }

            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsValidUtf8(ReadOnlySpan<byte> bytes)
    {
        try
        {
            _ = StrictUtf8.GetCharCount(bytes);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    private static void ApplyStrictHeaders(HttpResponse response, bool attachment)
    {
        var headers = response.Headers;
        headers.Remove("Set-Cookie");
        headers.Remove("Location");
        headers.Remove("Refresh");
        headers.Remove("Access-Control-Allow-Credentials");
        headers.XContentTypeOptions = "nosniff";
        headers.ContentSecurityPolicy = "default-src 'none'; sandbox; frame-ancestors 'none'";
        headers.XFrameOptions = "DENY";
        headers["Referrer-Policy"] = "no-referrer";
        headers["Cross-Origin-Resource-Policy"] = "same-origin";
        headers["X-Robots-Tag"] = "noindex, nofollow, noarchive";
        headers.CacheControl = "no-store";
        if (attachment)
        {
            headers.ContentDisposition = "attachment; filename=\"response.txt\"";
        }
    }

    private static SafeHttpBodyResult JsonError(HttpResponse response, int status, string code, string message)
    {
        ApplyStrictHeaders(response, attachment: false);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new ApiError(code, message), ServerJson.Options);
        return new SafeHttpBodyResult(status, "application/json; charset=utf-8", bytes, code);
    }

    private sealed record AllowedCaller(string Label);

    private sealed record UnauthorizedAccess(int Status, string Code, string Message);

    private readonly union HttpAuthResult(AllowedCaller, UnauthorizedAccess);

    private sealed class SafeHttpBodyResult(int status, string contentType, ReadOnlyMemory<byte> body, string? code = null) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            if (code is not null)
            {
                RequestErrorContext.SetCode(httpContext, code);
            }

            httpContext.Response.StatusCode = status;
            httpContext.Response.ContentType = contentType;
            httpContext.Response.ContentLength = body.Length;
            if (!body.IsEmpty)
            {
                await httpContext.Response.Body.WriteAsync(body, httpContext.RequestAborted).ConfigureAwait(false);
            }
        }
    }
}
