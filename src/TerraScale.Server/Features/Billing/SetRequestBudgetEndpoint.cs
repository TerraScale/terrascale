using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

public sealed class SetRequestBudgetEndpoint(RequestAuth auth, BillingStore billing) : Endpoint<SetRequestBudget, IResult>
{
    public override void Configure()
    {
        Post("/billing/request-budget");
        AuthenticateInHandler();
        Tags("Billing");
        Summary("Authorize or stop a capped database operation budget");
        Description("Eligible active Pro accounts only. Hobby must upgrade to Pro for extra operations. Supply the current UTC period, plan and rate returned by billing/usage. Set capCents to zero to stop. Stripe automatically bills actual extra operations up to the authorized cap on the next invoice after UTC month end. Stopping preserves accrued charges. Budgets never renew.");
        Produces<RequestBudget>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status500InternalServerError);
    }

    public override async ValueTask<IResult> HandleAsync(SetRequestBudget request, CancellationToken cancellationToken) =>
        await auth.ResolveCallerAsync(HttpContext, cancellationToken) switch
        {
            AuthenticatedUser user => await billing.SetBudgetAsync(user.UserId, request, cancellationToken) switch
            {
                RequestBudget budget => Results.Json(budget, ServerJson.Options),
                BudgetRejected rejected => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", rejected.Reason),
                BillingStorageError error => PlanQuotaHttp.StorageFailure(error),
            },
            AuthenticatedApiKey => RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, "forbidden", "User session required."),
            UnauthorizedCaller denied => RequestAuth.ErrorResult(StatusCodes.Status401Unauthorized, "unauthorized", denied.Reason),
        };
}
