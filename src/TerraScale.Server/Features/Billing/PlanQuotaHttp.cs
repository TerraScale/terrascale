using System.Globalization;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

public static partial class PlanQuotaHttp
{
    public static IResult PersonalProject() =>
        RequestAuth.ErrorResult(
            StatusCodes.Status402PaymentRequired,
            "plan_limit_exceeded",
            "Personal Projects are owner-only. Create a separate project on a paid plan to invite teammates.");

    public static IResult Exceeded(PlanLimitExceeded exceeded)
    {
        var denied = LimitDenied(exceeded);
        return RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message);
    }

    internal static AccessDenied? QuotaDenial(QuotaCheckOutcome quota, string projectId, ILogger logger) =>
        quota switch
        {
            QuotaAvailable => null,
            PlanLimitExceeded exceeded => LimitDenied(exceeded),
            BillingStorageError failure => LogQuotaFailure(logger, projectId, failure),
        };

    private static AccessDenied LimitDenied(PlanLimitExceeded exceeded) =>
        new(StatusCodes.Status402PaymentRequired, new ApiError(
            "plan_limit_exceeded",
            exceeded switch
            {
                { Resource: BillingStore.MonthlyRequestsResource, AssignedPlan: true } => string.Create(CultureInfo.InvariantCulture,
                    $"This project has used the {exceeded.Limit:N0} database operations its assigned {PlanName(exceeded.PlanSlug)} plan includes this UTC month. The plan is assigned without billing, so no extra operations can be bought. Operations resume at the start of the next UTC month."),
                { Resource: BillingStore.StorageResource } => StorageText(exceeded),
                { Resource: BillingStore.ProjectsResource, PlanSlug: "free" } =>
                    "Free includes one owner-only Personal Project. Upgrade to a paid plan to create team projects and invite collaborators.",
                { Resource: BillingStore.MonthlyRequestsResource, PlanSlug: "free" } =>
                    "Free has reached its monthly database operation allowance. Upgrade or wait for the next UTC month.",
                { Resource: BillingStore.MonthlyRequestsResource, PlanSlug: "hobby" } =>
                    "Hobby has reached its monthly database operation allowance. Upgrade to Pro or wait for the next UTC month.",
                { Resource: BillingStore.MonthlyRequestsResource, PlanSlug: "pro" } =>
                    "Pro has reached its database operation limit. Check your spending cap in Billing or wait for the next UTC month.",
                _ => string.Create(CultureInfo.InvariantCulture,
                    $"The '{exceeded.PlanSlug}' plan allows {exceeded.Limit} {exceeded.Resource}. {exceeded.Used} already in use. Upgrade your plan to continue."),
            }));

    private static string StorageText(PlanLimitExceeded exceeded) =>
        string.Create(CultureInfo.InvariantCulture,
            $"This project has reached the {Size(exceeded.Limit)} storage limit of {(exceeded.AssignedPlan ? "its assigned" : "the")} {PlanName(exceeded.PlanSlug)} plan. Reads, deletes and bulk deletes still work. Delete files, documents or backups to free space")
        + exceeded switch
        {
            { AssignedPlan: true } => ". The plan is assigned without billing, so more storage cannot be bought.",
            { PlanSlug: "free" or "hobby" } => ", or upgrade the plan for more storage.",
            { PlanSlug: "pro", Limit: < PlanInfo.ProMaxAuthorizedStorageBytes } => ", or, with a Stripe Pro subscription, authorize extra storage in Billing up to 500 GiB in total.",
            _ => ".",
        };

    private static string Size(long bytes) =>
        bytes >= 1_073_741_824L
            ? string.Create(CultureInfo.InvariantCulture, $"{bytes / 1_073_741_824d:0.##} GiB")
            : string.Create(CultureInfo.InvariantCulture, $"{bytes / 1_048_576d:0.##} MiB");

    private static string PlanName(string slug) => slug switch
    {
        "free" => "Free",
        "hobby" => "Hobby",
        "pro" => "Pro",
        "enterprise" => "Enterprise",
        "scale" => "Scale",
        _ => slug,
    };

    private static AccessDenied? LogQuotaFailure(ILogger logger, string projectId, BillingStorageError failure)
    {
        LogQuotaLookupFailed(logger, projectId, failure.Message);
        return new AccessDenied(StatusCodes.Status503ServiceUnavailable, new ApiError(
            "quota_unavailable", "We could not confirm the remaining allowance. Try again shortly."));
    }

    [LoggerMessage(EventId = 7609, Level = LogLevel.Warning, Message = "Quota check for project {ProjectId} failed: {Reason}")]
    private static partial void LogQuotaLookupFailed(ILogger logger, string projectId, string reason);

    public static IResult StorageFailure(BillingStorageError failure) =>
        RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", failure.Message);
}
