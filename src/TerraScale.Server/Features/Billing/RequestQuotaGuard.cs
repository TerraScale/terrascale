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

        string? pathProjectId = null;
        if (route.HasProjectId)
        {
            pathProjectId = request.RouteValues.TryGetValue("projectId", out var rv) && rv is string existing && existing.Length > 0
                ? existing
                : route.PathValue.AsSpan(1)[route.ProjectId].ToString();
        }

        var accessTask = auth.DecideProjectAccessAsync(context, pathProjectId, context.RequestAborted);
        if (!accessTask.IsCompletedSuccessfully)
        {
            return EnforceQuotaAfterAccessAsync(context, accessTask, route.IsBatchWrite);
        }

        return ContinueAfterAccess(context, accessTask.Result, route.IsBatchWrite);
    }

    private async Task EnforceQuotaAfterAccessAsync(HttpContext context, ValueTask<ProjectAccessOutcome> pendingAccess, bool batch)
    {
        var access = await pendingAccess;
        await ContinueAfterAccess(context, access, batch);
    }

    private Task ContinueAfterAccess(HttpContext context, ProjectAccessOutcome access, bool batch)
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

        var quotaTask = store.CheckMonthlyRequestQuotaAsync(project.OwnerId, project.Id, context.RequestAborted);
        if (!quotaTask.IsCompletedSuccessfully)
        {
            return EnforceQuotaAfterQuotaAsync(context, project, quotaTask, batch);
        }

        return ContinueAfterQuota(context, project, quotaTask.Result, batch);
    }

    private async Task EnforceQuotaAfterQuotaAsync(HttpContext context, ProjectInfo project, ValueTask<QuotaCheckOutcome> pendingQuota, bool batch)
    {
        var quota = await pendingQuota;
        await ContinueAfterQuota(context, project, quota, batch);
    }

    private Task ContinueAfterQuota(HttpContext context, ProjectInfo project, QuotaCheckOutcome quota, bool batch)
    {
        var rejection = PlanQuotaHttp.QuotaDenial(quota, project.Id, logger);
        if (rejection is null && IsStorageWriteRequest(context.Request))
        {
            var storageTask = store.CheckStorageQuotaCachedAsync(project.OwnerId, context.RequestAborted);
            if (!storageTask.IsCompletedSuccessfully)
            {
                return EnforceQuotaAfterStorageAsync(context, project, quota, storageTask, batch);
            }

            rejection = PlanQuotaHttp.QuotaDenial(storageTask.Result, project.Id, logger);
        }

        return FinalizeQuotaDecision(context, project, quota, rejection, batch);
    }

    private async Task EnforceQuotaAfterStorageAsync(
        HttpContext context,
        ProjectInfo project,
        QuotaCheckOutcome quota,
        ValueTask<QuotaCheckOutcome> pendingStorage,
        bool batch)
    {
        var storage = await pendingStorage;
        var rejection = PlanQuotaHttp.QuotaDenial(storage, project.Id, logger);
        await FinalizeQuotaDecision(context, project, quota, rejection, batch);
    }

    private Task FinalizeQuotaDecision(HttpContext context, ProjectInfo project, QuotaCheckOutcome quota, AccessDenied? rejection, bool batch)
    {
        if (rejection is null && quota is QuotaAvailable available)
        {
            if (batch)
            {
                if (available.Operations is { } operations)
                {
                    var refill = operations.RefillAsync(project.Id, TerraScale.Engine.DocumentEngine.MaxBulkDocuments, context.RequestAborted);
                    if (!refill.IsCompletedSuccessfully)
                    {
                        return FinalizeBatchQuotaSlowAsync(context, project, operations, refill);
                    }

                    if (!refill.Result)
                    {
                        rejection = PlanQuotaHttp.QuotaDenial(new BillingStorageError("Regional operation allowance unavailable."), project.Id, logger);
                    }
                }

                context.Features.Set(available.Operations);
            }
            else if (available.Operations is { } allowance && context.Features.Get<OperationAllowance>() is null)
            {
                if (allowance.TryReserve(1))
                {
                    context.Features.Set(allowance);
                }
                else
                {
                    return FinalizeSingleQuotaSlowAsync(context, project, quota);
                }
            }
        }

        return CompleteQuotaDecision(context, rejection);
    }

    private async Task FinalizeBatchQuotaSlowAsync(HttpContext context, ProjectInfo project, OperationAllowance operations, ValueTask<bool> pendingRefill)
    {
        AccessDenied? rejection = null;
        if (!await pendingRefill)
        {
            rejection = PlanQuotaHttp.QuotaDenial(new BillingStorageError("Regional operation allowance unavailable."), project.Id, logger);
        }

        context.Features.Set(operations);
        await CompleteQuotaDecision(context, rejection);
    }

    private async Task FinalizeSingleQuotaSlowAsync(HttpContext context, ProjectInfo project, QuotaCheckOutcome quota)
    {
        var rejection = PlanQuotaHttp.QuotaDenial(await OperationAllowance.ReserveSingleAsync(context, project.Id, quota), project.Id, logger);
        await CompleteQuotaDecision(context, rejection);
    }

    private Task CompleteQuotaDecision(HttpContext context, AccessDenied? rejection)
    {
        if (rejection is not { } denied)
        {
            return next(context);
        }

        context.Response.Headers.CacheControl = "no-store";
        return RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message).ExecuteAsync(context);
    }

    private static bool IsStorageWriteRequest(HttpRequest request)
    {
        if (!HttpMethods.IsPost(request.Method) && !HttpMethods.IsPut(request.Method) && !HttpMethods.IsPatch(request.Method))
        {
            return false;
        }

        var route = ProjectAccessPolicy.For(request.HttpContext).Route;
        if (route.StartsWith("/databases/{database}/channels/", StringComparison.Ordinal))
        {
            return false;
        }
        if (route.StartsWith("/databases/{database}/queues/", StringComparison.Ordinal))
        {
            return route.EndsWith("/send", StringComparison.Ordinal) || route.EndsWith("/batch", StringComparison.Ordinal)
                || route.EndsWith("/configure", StringComparison.Ordinal);
        }
        return (route == "/databases" || route.StartsWith("/databases/", StringComparison.Ordinal))
            && !route.EndsWith("/query", StringComparison.Ordinal)
            && !route.EndsWith("/search", StringComparison.Ordinal)
            && !route.EndsWith("/vector-search", StringComparison.Ordinal)
            && !route.EndsWith("/aggregate", StringComparison.Ordinal)
            && !route.EndsWith("/live", StringComparison.Ordinal)
            && !route.EndsWith("/evict", StringComparison.Ordinal)
            && !route.EndsWith("/hydrate", StringComparison.Ordinal)
            && !route.EndsWith("/bulk/delete", StringComparison.Ordinal);
    }

    private static bool HasCredentials(HttpRequest request) =>
        request.Headers.Authorization.Count > 0 || request.Cookies.ContainsKey(RequestAuth.SessionCookieName);
}
