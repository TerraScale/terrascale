using System.Globalization;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

public static partial class PlanQuotaHttp
{
    public static IResult PersonalProject() =>
        RequestAuth.ErrorResult(
            StatusCodes.Status402PaymentRequired,
            "plan_limit_exceeded",
            "Personal Projects are owner-only on every plan, so nobody can be invited to this one. To work with teammates, create a team project and invite them there. On Free, team projects need a paid plan.");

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

    internal static ApiError LimitError(PlanLimitExceeded exceeded) => LimitDenied(exceeded).Error;

    private static AccessDenied LimitDenied(PlanLimitExceeded exceeded) =>
        new(StatusCodes.Status402PaymentRequired, new ApiError(
            "plan_limit_exceeded",
            exceeded switch
            {
                { Resource: BillingStore.MonthlyRequestsResource, AssignedPlan: true } => string.Create(CultureInfo.InvariantCulture,
                    $"This project has used the {exceeded.Limit:N0} database operations its assigned {PlanName(exceeded.PlanSlug)} plan includes this UTC month. The plan is assigned without billing, so no extra operations can be bought. Operations resume at the start of the next UTC month. ") + ChangeHint(exceeded),
                { Resource: BillingStore.StorageResource } => StorageText(exceeded),
                { AssignedPlan: true } => AssignedText(exceeded),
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
        (exceeded.AssignedPlan
            ? $"This project has reached the {Size(exceeded.Limit)} storage limit of its assigned {PlanName(exceeded.PlanSlug)} plan."
            : $"Your projects together have reached the {Size(exceeded.Limit)} storage limit of the {PlanName(exceeded.PlanSlug)} plan.")
        + " Reads, deletes and bulk deletes still work. Delete files, documents or backups to free space"
        + exceeded switch
        {
            { AssignedPlan: true } => ". The plan is assigned without billing, so more storage cannot be bought. " + ChangeHint(exceeded),
            { PlanSlug: "free" or "hobby" } => ", or upgrade the plan for more storage.",
            { PlanSlug: "pro", Limit: < PlanInfo.ProMaxAuthorizedStorageBytes } => ", or, with a Stripe Pro subscription, authorize extra storage in Billing up to 500 GiB in total.",
            { Limit: >= PlanInfo.ProMaxAuthorizedStorageBytes } => ". This is the most storage the plan can hold, so no more can be added. To talk about your needs, write to " + SupportEmail + ".",
            _ => ".",
        };

    internal const string SupportEmail = "support@terrascale.tech";

    private static string ChangeHint(PlanLimitExceeded exceeded) =>
        exceeded.PlatformOwned
            ? "Only the platform owner can change the assigned plan, in Admin."
            : "To change the assigned plan, contact TerraScale support at " + SupportEmail + ".";

    private static string AssignedText(PlanLimitExceeded exceeded) =>
        exceeded.Resource switch
        {
            BillingStore.BucketsResource =>
                string.Create(CultureInfo.InvariantCulture, $"This project has the {exceeded.Limit} buckets its assigned {PlanName(exceeded.PlanSlug)} plan allows. Existing buckets and files still work. Delete a bucket to create another."),
            BillingStore.DatabasesResource =>
                string.Create(CultureInfo.InvariantCulture, $"This project has the {exceeded.Limit} databases its assigned {PlanName(exceeded.PlanSlug)} plan allows. Existing databases still work. Delete a database to create another."),
            BillingStore.ProjectsResource =>
                string.Create(CultureInfo.InvariantCulture, $"The assigned {PlanName(exceeded.PlanSlug)} plan of this project does not include team members. The project and its data still work for the owner."),
            "regions_per_database" =>
                string.Create(CultureInfo.InvariantCulture, $"The assigned {PlanName(exceeded.PlanSlug)} plan of this project allows {exceeded.Limit} regions per database and {exceeded.Used} were requested. Choose {exceeded.Limit} or fewer regions."),
            _ =>
                string.Create(CultureInfo.InvariantCulture, $"This project has reached the {exceeded.Limit} {exceeded.Resource} limit of its assigned {PlanName(exceeded.PlanSlug)} plan."),
        } + " The plan is assigned without billing, so nothing can be bought for it. " + ChangeHint(exceeded);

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
