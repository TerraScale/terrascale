using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

public sealed class SetStorageBudgetEndpoint(RequestAuth auth, BillingStore billing) : Endpoint<SetStorageBudget, IResult>
{
    public override void Configure()
    {
        Post("/billing/storage-budget");
        AuthenticateInHandler();
        Tags("Billing");
        Summary("Authorize, change or stop extra Pro storage");
        Description("Eligible active Pro accounts only. Supply the plan and rateCentsPerGiBMonth returned by billing/usage and the total extra GiB to allow above the included storage. Pro storage cannot exceed 500 GiB in total. Set extraGiB to zero to stop. The authorization stays in effect until changed, stopped or the Pro subscription ends, and is never raised automatically. Stripe bills the hourly-averaged GiB stored above the included amount, up to the authorized extra, on the next invoice after UTC month end. You cannot lower the limit below what you already store; delete data first. Data is never deleted when an authorization ends. The operation budget never pays for storage.");
        Produces<StorageBudget>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status500InternalServerError);
    }

    public override async ValueTask<IResult> HandleAsync(SetStorageBudget request, CancellationToken cancellationToken) =>
        await auth.ResolveCallerAsync(HttpContext, cancellationToken) switch
        {
            AuthenticatedUser user => await billing.SetStorageBudgetAsync(user.UserId, request, cancellationToken) switch
            {
                StorageBudget budget => Results.Json(budget, ServerJson.Options),
                BudgetRejected rejected => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", rejected.Reason),
                BillingStorageError error => PlanQuotaHttp.StorageFailure(error),
            },
            AuthenticatedApiKey => RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, "forbidden", "User session required."),
            UnauthorizedCaller denied => RequestAuth.ErrorResult(StatusCodes.Status401Unauthorized, "unauthorized", denied.Reason),
        };
}
