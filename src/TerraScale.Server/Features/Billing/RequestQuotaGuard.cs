using TerraScale.Server.Features.Projects.Members;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

public sealed partial class RequestQuotaGuard(
    BillingStore store,
    RequestAuth auth,
    ProjectTeamStore team,
    ILogger<RequestQuotaGuard> logger) : IMiddleware
{
    private const string ProjectsPrefix = "/projects/";
    private const int MaxProjectIdLength = 64;

    private static readonly string[] BillableInferredRoots = ["/databases", "/buckets", "/webhooks", "/events"];

    public async Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(next);
        var pathProjectId = MeteredProjectId(context.Request);
        var metered = pathProjectId is not null || IsProjectInferredRoute(context.Request)
            ? await AuthorizedProjectAsync(context, pathProjectId)
            : null;
        if (metered is not { } target || PlatformIdentity.IsPlatformProject(target.ProjectId))
        {
            await next(context);
            return;
        }

        var quota = await store.CheckMonthlyRequestQuotaAsync(target.OwnerId, target.ProjectId, context.RequestAborted);
        var rejection = quota switch
        {
            QuotaAvailable => null,
            PlanLimitExceeded exceeded => PlanQuotaHttp.Exceeded(exceeded),
            BillingStorageError failure => LogQuotaFailure(target.ProjectId, failure),
        };
        if (rejection is null && IsStorageWriteRequest(context.Request))
        {
            var storageQuota = await store.CheckStorageQuotaCachedAsync(target.OwnerId, context.RequestAborted);
            rejection = storageQuota switch
            {
                QuotaAvailable => null,
                PlanLimitExceeded exceeded => PlanQuotaHttp.Exceeded(exceeded),
                BillingStorageError failure => LogQuotaFailure(target.ProjectId, failure),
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

    private readonly record struct MeteredProject(string ProjectId, string OwnerId);

    private async ValueTask<MeteredProject?> AuthorizedProjectAsync(HttpContext context, string? pathProjectId)
    {
        var caller = await auth.ResolveCallerAsync(context, context.RequestAborted);
        return caller switch
        {
            UnauthorizedCaller => null,
            AuthenticatedApiKey key when pathProjectId is null || string.Equals(key.ProjectId, pathProjectId, StringComparison.Ordinal) =>
                await OwnedProjectAsync(key.ProjectId, context.RequestAborted),
            AuthenticatedApiKey => null,
            AuthenticatedUser user when pathProjectId is { } projectId => await MemberProjectAsync(projectId, user.UserId, context.RequestAborted),
            AuthenticatedUser => null,
        };
    }

    private async ValueTask<MeteredProject?> OwnedProjectAsync(string projectId, CancellationToken cancellationToken)
    {
        var owner = await store.ResolveProjectOwnerAsync(projectId, cancellationToken);
        return owner switch
        {
            ProjectOwner found => new MeteredProject(projectId, found.OwnerId),
            BillingNotFound => null,
            BillingStorageError failure => LogOwnerFailure(projectId, failure),
        };
    }

    private async ValueTask<MeteredProject?> MemberProjectAsync(string projectId, string userId, CancellationToken cancellationToken)
    {
        if (await OwnedProjectAsync(projectId, cancellationToken) is not { } project)
        {
            return null;
        }

        if (string.Equals(project.OwnerId, userId, StringComparison.Ordinal))
        {
            return project;
        }

        var membership = await team.GetMembershipAsync(projectId, userId, cancellationToken);
        return membership switch
        {
            ProjectMembership { Role: not ProjectRole.None } => project,
            ProjectMembership => null,
            ProjectNonMember => null,
            SystemStorageError failure => LogOwnerFailure(projectId, new BillingStorageError(failure.Message)),
        };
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

    private MeteredProject? LogOwnerFailure(string projectId, BillingStorageError failure)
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
