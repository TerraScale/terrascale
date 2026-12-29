using Microsoft.Extensions.Primitives;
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
            || HttpMethods.IsDelete(request.Method)
            || !HasCredentials(request)
            || ParsedDatabaseRouteFeature.GetOrParse(context) is not { } route
            || !EndpointGroups.IsBillable(route.EndpointGroup)
            || (route.IsBatchWrite && HttpMethods.IsPost(request.Method)
                && route.PathValue.AsSpan().TrimEnd('/').EndsWith("/bulk/delete", StringComparison.OrdinalIgnoreCase))
            || (request.Headers.ContainsKey(DashboardOptions.ConsoleHeader)
                && RequestMetricsMiddleware.IsReadOnly(request, route) && dashboard?.IsConsoleInternal(context) == true))
        {
            return next(context);
        }

        var pathProjectId = route.GetProjectId(request);
        var accessTask = auth.DecideProjectAccessAsync(context, pathProjectId, context.RequestAborted);
        if (!accessTask.IsCompletedSuccessfully)
        {
            return EnforceQuotaAfterAccessAsync(context, route, accessTask);
        }

        return ContinueAfterAccess(context, route, accessTask.Result);
    }

    private async Task EnforceQuotaAfterAccessAsync(HttpContext context, ParsedDatabaseRouteFeature route, ValueTask<ProjectAccessOutcome> pendingAccess)
    {
        var access = await pendingAccess;
        await ContinueAfterAccess(context, route, access);
    }

    private Task ContinueAfterAccess(HttpContext context, ParsedDatabaseRouteFeature route, ProjectAccessOutcome access)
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

        if (store.TryGetCachedMonthlyRequestQuota(project.OwnerId, project.Id, out var cachedQuota))
        {
            return ContinueAfterQuota(context, route, project, cachedQuota);
        }

        var quotaTask = store.CheckMonthlyRequestQuotaAsync(project.OwnerId, project.Id, context.RequestAborted);
        if (!quotaTask.IsCompletedSuccessfully)
        {
            return EnforceQuotaAfterQuotaAsync(context, route, project, quotaTask);
        }

        return ContinueAfterQuota(context, route, project, quotaTask.Result);
    }

    private async Task EnforceQuotaAfterQuotaAsync(HttpContext context, ParsedDatabaseRouteFeature route, ProjectInfo project, ValueTask<QuotaCheckOutcome> pendingQuota)
    {
        var quota = await pendingQuota;
        await ContinueAfterQuota(context, route, project, quota);
    }

    private Task ContinueAfterQuota(HttpContext context, ParsedDatabaseRouteFeature route, ProjectInfo project, QuotaCheckOutcome quota)
    {
        var rejection = PlanQuotaHttp.QuotaDenial(store.MarkAssignedPlan(project.OwnerId, project.Id, quota), project.Id, logger);
        if (rejection is null && IsStorageWriteRequest(context.Request, route))
        {
            if (store.TryGetCachedStorageQuota(project.OwnerId, project.Id, out var cachedStorage))
            {
                rejection = PlanQuotaHttp.QuotaDenial(store.MarkAssignedPlan(project.OwnerId, project.Id, cachedStorage), project.Id, logger);
            }
            else
            {
                var storageTask = store.CheckStorageQuotaCachedAsync(project.OwnerId, project.Id, context.RequestAborted);
                if (!storageTask.IsCompletedSuccessfully)
                {
                    return EnforceQuotaAfterStorageAsync(context, route, project, quota, storageTask);
                }

                rejection = PlanQuotaHttp.QuotaDenial(store.MarkAssignedPlan(project.OwnerId, project.Id, storageTask.Result), project.Id, logger);
            }
        }

        return FinalizeQuotaDecision(context, route, project, quota, rejection);
    }

    private async Task EnforceQuotaAfterStorageAsync(
        HttpContext context,
        ParsedDatabaseRouteFeature route,
        ProjectInfo project,
        QuotaCheckOutcome quota,
        ValueTask<QuotaCheckOutcome> pendingStorage)
    {
        var storage = await pendingStorage;
        var rejection = PlanQuotaHttp.QuotaDenial(store.MarkAssignedPlan(project.OwnerId, project.Id, storage), project.Id, logger);
        await FinalizeQuotaDecision(context, route, project, quota, rejection);
    }

    private Task FinalizeQuotaDecision(HttpContext context, ParsedDatabaseRouteFeature route, ProjectInfo project, QuotaCheckOutcome quota, AccessDenied? rejection)
    {
        if (rejection is null && quota is QuotaAvailable available)
        {
            if (route.IsBatchWrite)
            {
                if (available.Operations is { } operations)
                {
                    var refill = operations.RefillAsync(project.Id, TerraScale.Engine.DocumentEngine.MaxBulkDocuments, context.RequestAborted);
                    if (!refill.IsCompletedSuccessfully)
                    {
                        return FinalizeBatchQuotaSlowAsync(context, route, project, operations, refill);
                    }

                    if (!refill.Result)
                    {
                        if (!operations.HasRemaining)
                        {
                            rejection = PlanQuotaHttp.QuotaDenial(new BillingStorageError("Regional operation allowance unavailable."), project.Id, logger);
                        }
                        else
                        {
                            context.Features.Set(BatchReservation.Unconfirmed);
                        }
                    }
                }

                OperationAllowance.Set(context, route, available.Operations);
            }
            else if (available.Operations is { } allowance && OperationAllowance.Get(context, route) is null)
            {
                if (allowance.TryReserve(1))
                {
                    OperationAllowance.Set(context, route, allowance);
                }
                else
                {
                    return FinalizeSingleQuotaSlowAsync(context, project, quota);
                }
            }
        }

        return CompleteQuotaDecision(context, rejection);
    }

    private async Task FinalizeBatchQuotaSlowAsync(
        HttpContext context,
        ParsedDatabaseRouteFeature route,
        ProjectInfo project,
        OperationAllowance operations,
        ValueTask<bool> pendingRefill)
    {
        AccessDenied? rejection = null;
        if (!await pendingRefill)
        {
            if (!operations.HasRemaining)
            {
                rejection = PlanQuotaHttp.QuotaDenial(new BillingStorageError("Regional operation allowance unavailable."), project.Id, logger);
            }
            else
            {
                context.Features.Set(BatchReservation.Unconfirmed);
            }
        }

        OperationAllowance.Set(context, route, operations);
        await CompleteQuotaDecision(context, rejection);
    }

    private async Task FinalizeSingleQuotaSlowAsync(HttpContext context, ProjectInfo project, QuotaCheckOutcome quota)
    {
        var rejection = PlanQuotaHttp.QuotaDenial(store.MarkAssignedPlan(project.OwnerId, project.Id, await OperationAllowance.ReserveSingleAsync(context, project.Id, quota)), project.Id, logger);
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

    private static bool IsStorageWriteRequest(HttpRequest request, ParsedDatabaseRouteFeature route)
    {
        var method = request.Method;
        if (HttpMethods.IsPost(method))
        {
            if (route.IsReadOnlyPostPath)
            {
                return false;
            }
        }
        else if (!HttpMethods.IsPut(method) && !HttpMethods.IsPatch(method))
        {
            return false;
        }

        var policyRoute = ProjectAccessPolicy.For(request.HttpContext).Route;
        if (policyRoute.StartsWith("/databases/{database}/channels/", StringComparison.Ordinal))
        {
            return false;
        }
        if (policyRoute.StartsWith("/databases/{database}/queues/", StringComparison.Ordinal))
        {
            return policyRoute == "/databases/{database}/queues/{queue}"
                || policyRoute.EndsWith("/send", StringComparison.Ordinal)
                || policyRoute.EndsWith("/batch", StringComparison.Ordinal)
                || policyRoute.EndsWith("/replay", StringComparison.Ordinal);
        }
        return (policyRoute == "/databases" || policyRoute.StartsWith("/databases/", StringComparison.Ordinal))
            && !policyRoute.EndsWith("/evict", StringComparison.Ordinal)
            && !policyRoute.EndsWith("/hydrate", StringComparison.Ordinal)
            && !policyRoute.EndsWith("/bulk/delete", StringComparison.Ordinal);
    }

    private static bool HasCredentials(HttpRequest request)
    {
        var authHeader = request.Headers.Authorization;
        if (authHeader.Count > 0)
        {
            return !IsEdgeReadBearer(authHeader);
        }

        return request.Headers.Cookie.Count > 0 && request.Cookies.ContainsKey(RequestAuth.SessionCookieName);
    }

    private static bool IsEdgeReadBearer(StringValues values)
    {
        if (values.Count != 1 || values[0] is not { Length: > 0 } header)
        {
            return false;
        }

        var span = header.AsSpan().TrimStart();
        if (!span.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var token = span["Bearer ".Length..].TrimStart();
        return token.StartsWith(EdgeReadToken.Version, StringComparison.Ordinal)
            && token.Length > EdgeReadToken.Version.Length
            && token[EdgeReadToken.Version.Length] == '.';
    }
}
