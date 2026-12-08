using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

public sealed partial class RequestQuotaGuard(
    RequestDelegate next,
    BillingStore store,
    RequestAuth auth,
    ILogger<RequestQuotaGuard> logger)
{
    private const string ProjectsPrefix = "/projects/";
    private const int MaxProjectIdLength = 64;

    private static readonly string[] BillableInferredRoots = ["/databases", "/buckets", "/webhooks", "/events"];

    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var pathProjectId = MeteredProjectId(context.Request);
        if (pathProjectId is null && !IsProjectInferredRoute(context.Request))
        {
            return next(context);
        }

        var accessTask = auth.DecideProjectAccessAsync(context, pathProjectId, context.RequestAborted);
        if (accessTask.IsCompletedSuccessfully)
        {
            return HandleAccess(context, accessTask.Result);
        }

        return InvokeSlowAsync(context, accessTask);
    }

    private async Task InvokeSlowAsync(HttpContext context, ValueTask<ProjectAccessOutcome> pendingAccess)
    {
        var access = await pendingAccess;
        await HandleAccess(context, access);
    }

    private Task HandleAccess(HttpContext context, ProjectAccessOutcome access)
    {
        var project = access switch
        {
            AuthorizedProjectAccess granted => granted.Project,
            AccessDenied => null,
        };
        if (project is null || PlatformIdentity.IsPlatformProject(project.Id))
        {
            return next(context);
        }

        if (IsCachedQuotaAllowed(context.Request, project.OwnerId, project.Id))
        {
            return next(context);
        }

        return EnforceQuotaAsync(context, project.OwnerId, project.Id);
    }

    private bool IsCachedQuotaAllowed(HttpRequest request, string ownerId, string projectId)
    {
        if (!store.TryGetCachedMonthlyRequestQuota(ownerId, projectId, out var reqQuota) || reqQuota is not QuotaAvailable)
        {
            return false;
        }

        if (!IsStorageWriteRequest(request))
        {
            return true;
        }

        return store.TryGetCachedStorageQuota(ownerId, out var storageQuota) && storageQuota is QuotaAvailable;
    }

    private async Task EnforceQuotaAsync(HttpContext context, string ownerId, string projectId)
    {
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

    private static bool IsNonBillableSegment(ReadOnlySpan<char> resource, string segment) =>
        resource.StartsWith(segment, StringComparison.OrdinalIgnoreCase)
        && (resource.Length == segment.Length || resource[segment.Length] == '/');

    private static bool IsStorageWriteRequest(HttpRequest request)
    {
        if (!HttpMethods.IsPost(request.Method) && !HttpMethods.IsPut(request.Method) && !HttpMethods.IsPatch(request.Method))
        {
            return false;
        }

        var path = (request.Path.Value ?? string.Empty).AsSpan().TrimEnd('/');
        if (!IsDatabaseResourcePath(path))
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

    private static bool IsDatabaseResourcePath(ReadOnlySpan<char> path)
    {
        Span<Range> segments = stackalloc Range[5];
        var count = path.Split(segments, '/', StringSplitOptions.RemoveEmptyEntries);
        if (count < 2)
        {
            return false;
        }

        if (path[segments[0]].Equals("projects", StringComparison.OrdinalIgnoreCase))
        {
            return count >= 4 && path[segments[2]].Equals("databases", StringComparison.OrdinalIgnoreCase);
        }

        return path[segments[0]].Equals("databases", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasCredentials(HttpRequest request) =>
        request.Headers.Authorization.Count > 0 || request.Cookies.ContainsKey(RequestAuth.SessionCookieName);

    private IResult? LogQuotaFailure(string projectId, BillingStorageError failure)
    {
        LogQuotaLookupFailed(logger, projectId, failure.Message);
        return null;
    }

    [LoggerMessage(EventId = 7609, Level = LogLevel.Warning, Message = "Monthly request quota check for project {ProjectId} failed open: {Reason}")]
    private static partial void LogQuotaLookupFailed(ILogger logger, string projectId, string reason);
}
