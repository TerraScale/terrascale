using TerraScale.Endpoints;
using TerraScale.Server.Features.Analytics;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

public sealed class ListPlansEndpoint(BillingStore billingStore) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/billing/plans");
        AllowAnonymous();
        Tags("Billing");
        Summary("List plans");
        Description("Lists prices, limits and the freeReadCdn policy shared by all hosted plans. Bulk writes count one operation per affected document. Transactions count one per committed item. Other database requests count once. CDN hits and non-database tasks are free. maxMonthlyRequests is the included operation count. maxDatabasesPerProject is -1 for unlimited databases. No authentication.");
        Produces<PlanListResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status500InternalServerError);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var task = billingStore.GetPublicPlansJsonAsync(cancellationToken);
        if (task.IsCompletedSuccessfully)
        {
            return ValueTask.FromResult(ToResult(task.Result));
        }

        return AwaitResultAsync(task);
    }

    private async ValueTask<IResult> AwaitResultAsync(ValueTask<PublicPlansOutcome> task) =>
        ToResult(await task);

    private IResult ToResult(PublicPlansOutcome outcome)
    {
        if (outcome is CachedAnalyticsJson)
        {
            HttpContext.Response.Headers.CacheControl = "public, max-age=300, stale-while-revalidate=600";
            HttpContext.Response.Headers.Vary = "Accept-Encoding";
        }

        return outcome switch
        {
            CachedAnalyticsJson json => json,
            BillingStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }
}
