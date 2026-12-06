using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

public static class BillingRegistration
{
    extension(WebApplication app)
    {
        public WebApplication UseTerraScaleRequestQuota()
        {
            var guard = new RequestQuotaGuard(
                app.Services.GetRequiredService<BillingStore>(),
                app.Services.GetRequiredService<RequestAuth>(),
                app.Services.GetRequiredService<ILoggerFactory>().CreateLogger<RequestQuotaGuard>());
            app.Use((context, next) => guard.InvokeAsync(context, next));
            return app;
        }
    }
}

public sealed partial class RequestQuotaGuard(BillingStore store, RequestAuth auth, ILogger<RequestQuotaGuard> logger)
{
    private const string ProjectsPrefix = "/projects/";
    private const int MaxProjectIdLength = 64;

    private static readonly string[] BillableInferredRoots = ["/databases", "/buckets", "/webhooks", "/events"];

    public async Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        var projectId = MeteredProjectId(context.Request)
            ?? (IsProjectInferredRoute(context.Request) ? await InferredProjectIdAsync(context) : null);
        if (projectId is null)
        {
            await next(context);
            return;
        }

        var owner = await store.ResolveProjectOwnerAsync(projectId, context.RequestAborted);
        var ownerId = owner switch
        {
            ProjectOwner found => found.OwnerId,
            BillingNotFound => null,
            BillingStorageError failure => LogOwnerFailure(projectId, failure),
        };
        if (ownerId is null)
        {
            await next(context);
            return;
        }

        var quota = await store.CheckMonthlyRequestQuotaAsync(ownerId, projectId, context.RequestAborted);
        var rejection = quota switch
        {
            QuotaAvailable => null,
            PlanLimitExceeded exceeded => PlanQuotaHttp.Exceeded(exceeded),
            BillingStorageError failure => LogQuotaFailure(projectId, failure),
        };
        if (rejection is null && IsStorageWriteRequest(context.Request))
        {
            var storageQuota = await store.CheckStorageQuotaCachedAsync(ownerId, context.RequestAborted);
            rejection = storageQuota switch
            {
                QuotaAvailable => null,
                PlanLimitExceeded exceeded => PlanQuotaHttp.Exceeded(exceeded),
                BillingStorageError failure => LogQuotaFailure(projectId, failure),
            };
        }

        if (rejection is null)
        {
            await next(context);
            return;
        }

        context.Response.Headers.CacheControl = "no-store";
        await rejection.ExecuteAsync(context);
    }

    public static string? MeteredProjectId(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (HttpMethods.IsDelete(request.Method) || HttpMethods.IsOptions(request.Method) || !HasCredentials(request))
        {
            return null;
        }

        var path = request.Path.Value;
        if (path is null || !path.StartsWith(ProjectsPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var rest = path.AsSpan(ProjectsPrefix.Length);
        var slash = rest.IndexOf('/');
        if (slash <= 0 || slash > MaxProjectIdLength)
        {
            return null;
        }

        var resource = rest[(slash + 1)..];
        if (resource.IsEmpty
            || IsNonBillableSegment(resource, "usage")
            || IsNonBillableSegment(resource, "analytics")
            || IsNonBillableSegment(resource, "metrics"))
        {
            return null;
        }

        var projectId = rest[..slash];
        foreach (var ch in projectId)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('_' or '-'))
            {
                return null;
            }
        }

        return projectId.ToString();
    }

    public static bool IsProjectInferredRoute(HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (HttpMethods.IsDelete(request.Method) || HttpMethods.IsOptions(request.Method) || !HasCredentials(request))
        {
            return false;
        }

        var path = request.Path.Value;
        return path is not null && Array.Exists(BillableInferredRoots, root => IsResourceRoot(path, root));
    }

    private static bool IsResourceRoot(string path, string root) =>
        path.StartsWith(root, StringComparison.OrdinalIgnoreCase)
        && (path.Length == root.Length || path[root.Length] == '/');

    private async ValueTask<string?> InferredProjectIdAsync(HttpContext context)
    {
        var caller = await auth.ResolveCallerAsync(context, context.RequestAborted);
        return caller switch
        {
            AuthenticatedApiKey key => key.ProjectId,
            AuthenticatedUser => null,
            UnauthorizedCaller => null,
        };
    }

    private static bool IsNonBillableSegment(ReadOnlySpan<char> resource, string segment) =>
        resource.StartsWith(segment, StringComparison.OrdinalIgnoreCase)
        && (resource.Length == segment.Length || resource[segment.Length] == '/');

    private static bool IsStorageWriteRequest(HttpRequest request)
    {
        if (!HttpMethods.IsPost(request.Method) && !HttpMethods.IsPut(request.Method) && !HttpMethods.IsPatch(request.Method))
        {
            return false;
        }

        var path = (request.Path.Value ?? string.Empty).TrimEnd('/');
        var segments = ApiKeyScopePolicy.ResourceSegments(path);
        if (segments.Length < 2 || !string.Equals(segments[0], "databases", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return !path.EndsWith("/query", StringComparison.OrdinalIgnoreCase)
            && !path.EndsWith("/search", StringComparison.OrdinalIgnoreCase)
            && !path.EndsWith("/aggregate", StringComparison.OrdinalIgnoreCase)
            && !path.EndsWith("/live", StringComparison.OrdinalIgnoreCase)
            && !path.EndsWith("/evict", StringComparison.OrdinalIgnoreCase)
            && !path.EndsWith("/hydrate", StringComparison.OrdinalIgnoreCase)
            && !path.EndsWith("/bulk/delete", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasCredentials(HttpRequest request) =>
        request.Headers.Authorization.Count > 0 || request.Cookies.ContainsKey(RequestAuth.SessionCookieName);

    private string? LogOwnerFailure(string projectId, BillingStorageError failure)
    {
        LogQuotaLookupFailed(logger, projectId, failure.Message);
        return null;
    }

    private IResult? LogQuotaFailure(string projectId, BillingStorageError failure)
    {
        LogQuotaLookupFailed(logger, projectId, failure.Message);
        return null;
    }

    [LoggerMessage(EventId = 7601, Level = LogLevel.Warning, Message = "Monthly request quota check for project {ProjectId} failed open: {Reason}")]
    private static partial void LogQuotaLookupFailed(ILogger logger, string projectId, string reason);
}
