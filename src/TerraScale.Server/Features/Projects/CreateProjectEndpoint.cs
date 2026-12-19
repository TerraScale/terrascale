using TerraScale.Endpoints;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Infrastructure;
using TerraScale.Ui.Runtime;

namespace TerraScale.Server.Features.Projects;

public sealed class CreateProjectEndpoint(RequestAuth auth, FeatureGateStore features, SystemStore systemStore, BillingStore billingStore) : Endpoint<CreateProjectRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects");
        AuthenticateInHandler();
        Tags("Projects");
        Summary("Create project");
        Description("Creates a project owned by the signed-in user. Requires a user session.");
        Produces<ProjectInfo>(StatusCodes.Status201Created);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status402PaymentRequired);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    public override async ValueTask<IResult> HandleAsync(CreateProjectRequest request, CancellationToken cancellationToken)
    {
        var caller = await auth.ResolveCallerAsync(HttpContext, cancellationToken);
        return caller switch
        {
            AuthenticatedUser user => await PlatformFeatures.RunAsync(
                features, PlatformFeatures.Projects, user.UserId, () => CheckQuotaAsync(user.UserId, request.Name, FirstRunContract.Requested(HttpContext.Request.Headers), cancellationToken), cancellationToken),
            AuthenticatedApiKey => RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, "forbidden", "User session required to create projects."),
            UnauthorizedCaller u => RequestAuth.ErrorResult(StatusCodes.Status401Unauthorized, "unauthorized", u.Reason),
        };
    }

    private async ValueTask<IResult> CheckQuotaAsync(string ownerId, string? name, bool firstRun, CancellationToken cancellationToken)
    {
        if (name is null)
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", "name is required.");
        }

        using var gate = await billingStore.AcquireOwnerQuotaGateAsync(ownerId, cancellationToken);
        return await billingStore.PersonalProjectAsync(ownerId, cancellationToken) switch
        {
            BillingNotFound => await billingStore.CheckProjectQuotaAsync(ownerId, cancellationToken) switch
            {
                QuotaAvailable => await CreateForOwnerAsync(ownerId, name, true, cancellationToken),
                PlanLimitExceeded exceeded => PlanQuotaHttp.Exceeded(exceeded),
                BillingStorageError error => PlanQuotaHttp.StorageFailure(error),
            },
            string when firstRun => RequestAuth.ErrorResult(StatusCodes.Status409Conflict, FirstRunContract.ProjectExistsCode, "Your Personal Project already exists."),
            string => await billingStore.CheckProjectQuotaAsync(ownerId, cancellationToken) switch
            {
                QuotaAvailable => await CreateForOwnerAsync(ownerId, name, false, cancellationToken),
                PlanLimitExceeded exceeded => PlanQuotaHttp.Exceeded(exceeded),
                BillingStorageError error => PlanQuotaHttp.StorageFailure(error),
            },
            BillingStorageError error => PlanQuotaHttp.StorageFailure(error),
        };
    }

    private async ValueTask<IResult> CreateForOwnerAsync(string ownerId, string name, bool personal, CancellationToken cancellationToken)
    {
        var res = await systemStore.CreateProjectAsync(ownerId, name, personal, cancellationToken);
        return res switch
        {
            ProjectInfo p => Results.Json(p, ServerJson.Options, statusCode: StatusCodes.Status201Created),
            SystemConflict c => RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "conflict", c.Message),
            SystemValidation v => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", v.Message),
            SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
        };
    }
}
