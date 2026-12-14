using TerraScale.Server.Features.Analytics;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

public sealed class RequestQuotaGuard(
    RequestDelegate next,
    BillingStore store,
    RequestAuth auth,
    ILogger<RequestQuotaGuard> logger)
{
    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var request = context.Request;
        if (HttpMethods.IsDelete(request.Method)
            || HttpMethods.IsOptions(request.Method)
            || !HasCredentials(request)
            || !MetricsRoute.TryParseFast(request.Path, out var route)
            || !EndpointGroups.IsBillable(route.EndpointGroup))
        {
            return next(context);
        }

        var pathProjectId = route.HasProjectId ? route.PathValue.AsSpan(1)[route.ProjectId].ToString() : null;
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
        if (!store.TryGetCachedMonthlyRequestQuota(ownerId, projectId, out var reqQuota) || reqQuota is not QuotaAvailable available)
        {
            return false;
        }

        request.HttpContext.Features.Set(available.Operations);
        if (!IsStorageWriteRequest(request))
        {
            return true;
        }

        return store.TryGetCachedStorageQuota(ownerId, out var storageQuota) && storageQuota is QuotaAvailable;
    }

    private async Task EnforceQuotaAsync(HttpContext context, string ownerId, string projectId)
    {
        var quota = await store.CheckMonthlyRequestQuotaAsync(ownerId, projectId, context.RequestAborted);
        var rejection = PlanQuotaHttp.QuotaDenial(quota, projectId, logger);
        if (rejection is null && IsStorageWriteRequest(context.Request))
        {
            var storageQuota = await store.CheckStorageQuotaCachedAsync(ownerId, context.RequestAborted);
            rejection = PlanQuotaHttp.QuotaDenial(storageQuota, projectId, logger);
        }

        if (rejection is not { } denied)
        {
            if (quota is QuotaAvailable available)
            {
                context.Features.Set(available.Operations);
            }

            await next(context);
            return;
        }

        context.Response.Headers.CacheControl = "no-store";
        await RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message).ExecuteAsync(context);
    }

    private static bool IsStorageWriteRequest(HttpRequest request)
    {
        if (!HttpMethods.IsPost(request.Method) && !HttpMethods.IsPut(request.Method) && !HttpMethods.IsPatch(request.Method))
        {
            return false;
        }

        var route = ProjectAccessPolicy.For(request.HttpContext).Route;
        return (route == "/databases" || route.StartsWith("/databases/", StringComparison.Ordinal))
            && !route.EndsWith("/query", StringComparison.Ordinal)
            && !route.EndsWith("/search", StringComparison.Ordinal)
            && !route.EndsWith("/aggregate", StringComparison.Ordinal)
            && !route.EndsWith("/live", StringComparison.Ordinal)
            && !route.EndsWith("/evict", StringComparison.Ordinal)
            && !route.EndsWith("/hydrate", StringComparison.Ordinal)
            && !route.EndsWith("/bulk/delete", StringComparison.Ordinal);
    }

    private static bool HasCredentials(HttpRequest request) =>
        request.Headers.Authorization.Count > 0 || request.Cookies.ContainsKey(RequestAuth.SessionCookieName);
}
