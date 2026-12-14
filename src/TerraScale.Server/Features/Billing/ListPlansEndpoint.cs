using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

public sealed class ListPlansEndpoint(BillingStore billingStore, ServerConfig config) : EndpointWithoutRequest<IResult>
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

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var plans = await billingStore.ListPlansAsync(cancellationToken);
        var readCdn = config.EdgeReadAuthEnabled
            ? new FreeReadCdnPolicy(config.ReadCdnTtlSeconds, config.ReadCdnSwrSeconds, config.EdgeReadTokenTtlSeconds)
            : null;
        var usageBilling = config.AutomaticUsageBilling ? "stripe" : config.PreviewUsageBilling ? "preview" : "off";
        return plans switch
        {
            IReadOnlyList<PlanInfo> items => Results.Json(new PlanListResponse(items.Where(static plan => plan.Slug != "scale")
                .Select(plan => plan with
                {
                    FreeReadCdn = readCdn,
                    UsageBilling = plan.Slug is "pro" or "enterprise" ? usageBilling : null,
                }).ToArray()), ServerJson.Options),
            BillingStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }
}
