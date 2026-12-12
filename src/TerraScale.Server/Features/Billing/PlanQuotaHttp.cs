using System.Globalization;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Billing;

public static class PlanQuotaHttp
{
    public static IResult PersonalProject() =>
        RequestAuth.ErrorResult(
            StatusCodes.Status402PaymentRequired,
            "plan_limit_exceeded",
            "Personal Projects are owner-only. Create a separate project on a paid plan to invite teammates.");

    public static IResult Exceeded(PlanLimitExceeded exceeded) =>
        RequestAuth.ErrorResult(
            StatusCodes.Status402PaymentRequired,
            "plan_limit_exceeded",
            string.Create(
                CultureInfo.InvariantCulture,
                $"The '{exceeded.PlanSlug}' plan allows {exceeded.Limit} {exceeded.Resource}; {exceeded.Used} already in use. Upgrade your plan to continue."));

    public static IResult StorageFailure(BillingStorageError failure) =>
        RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "storage_error", failure.Message);
}
