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
        Description("Lists the available billing plans with prices and limits. No authentication.");
        Produces<PlanListResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status500InternalServerError);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var plans = await billingStore.ListPlansAsync(cancellationToken);
        return plans switch
        {
            IReadOnlyList<PlanInfo> items => Results.Json(new PlanListResponse(items.Where(static plan => plan.Slug != "scale")
                .Select(plan => plan.Slug is "pro" or "enterprise" ? plan with
                {
                    UsageBilling = config.AutomaticUsageBilling ? "stripe" : config.PreviewUsageBilling ? "preview" : "off",
                } : plan).ToArray()), ServerJson.Options),
            BillingStorageError s => RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", s.Message),
        };
    }
}
