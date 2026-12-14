using TerraScale.Server.Features.Analytics;
using TerraScale.Server.Infrastructure;
using TerraScale.Ui.Runtime;

namespace TerraScale.Server.Features.Billing;

public sealed class RequestQuotaGuard(
    RequestDelegate next,
    BillingStore store,
    RequestAuth auth,
    ILogger<RequestQuotaGuard> logger,
    DashboardOptions? dashboard = null)
{
    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var request = context.Request;
        if (HttpMethods.IsOptions(request.Method)
            || !HasCredentials(request)
            || !MetricsRoute.TryParseFast(request.Path, out var route)
            || !EndpointGroups.IsBillable(route.EndpointGroup)
            || (request.Headers.ContainsKey(DashboardOptions.ConsoleHeader)
                && RequestMetricsMiddleware.IsReadOnly(request) && dashboard?.IsConsoleInternal(context) == true))
        {
            return next(context);
        }

        var pathProjectId = route.HasProjectId ? route.PathValue.AsSpan(1)[route.ProjectId].ToString() : null;
        return EnforceQuotaAsync(context, pathProjectId, route.IsBatchWrite);
    }

    private async Task EnforceQuotaAsync(HttpContext context, string? pathProjectId, bool batch)
    {
        var access = await auth.DecideProjectAccessAsync(context, pathProjectId, context.RequestAborted);
        var project = access switch
        {
            AuthorizedProjectAccess granted => granted.Project,
            AccessDenied => null,
        };
        if (project is null || PlatformIdentity.IsPlatformProject(project.Id))
        {
            await next(context);
            return;
        }

        var quota = await store.CheckMonthlyRequestQuotaAsync(project.OwnerId, project.Id, context.RequestAborted);
        var rejection = PlanQuotaHttp.QuotaDenial(quota, project.Id, logger);
        if (rejection is null && IsStorageWriteRequest(context.Request))
        {
            var storage = await store.CheckStorageQuotaCachedAsync(project.OwnerId, context.RequestAborted);
            rejection = PlanQuotaHttp.QuotaDenial(storage, project.Id, logger);
        }

        if (rejection is null && quota is QuotaAvailable available)
        {
            if (batch)
            {
                if (available.Operations is { } operations
                    && !await operations.RefillAsync(project.Id, TerraScale.Engine.DocumentEngine.MaxBulkDocuments, context.RequestAborted))
                {
                    rejection = PlanQuotaHttp.QuotaDenial(new BillingStorageError("Regional operation allowance unavailable."), project.Id, logger);
                }
                context.Features.Set(available.Operations);
            }
            else
            {
                rejection = PlanQuotaHttp.QuotaDenial(await OperationAllowance.ReserveSingleAsync(context, project.Id, quota), project.Id, logger);
            }
        }

        if (rejection is not { } denied)
        {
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
