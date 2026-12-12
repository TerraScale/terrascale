using TerraScale.Ui.Components;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Ui.Runtime;

public sealed record DashboardError(string Title, string Message, int StatusCode, string Tone, string Code, string? RequestId)
{
    public bool NeedsAdminRole => StatusCode == StatusCodes.Status403Forbidden && string.Equals(Code, "insufficient_role", StringComparison.Ordinal);
}

public static class DashboardErrorMapper
{
    public static DashboardError Map(ApiFailure failure) => failure switch
    {
        ValidationFailed v => new("Check the details", v.Message, StatusCodes.Status400BadRequest, DashboardTones.Warn, v.Code, v.RequestId),
        Unauthorized u => new(
            "Sign in required",
            u.Code == ApiErrorCodes.InvalidCredentials ? "The email or password is incorrect." : u.Message,
            StatusCodes.Status401Unauthorized,
            DashboardTones.Danger,
            u.Code,
            u.RequestId),
        PlanLimitExceeded p => new("Plan limit reached", $"{p.Message} Upgrade your plan from Billing to continue.", StatusCodes.Status402PaymentRequired, DashboardTones.Warn, p.Code, p.RequestId),
        Forbidden f => new("Access denied", f.Message, StatusCodes.Status403Forbidden, DashboardTones.Danger, f.Code, f.RequestId),
        NotFound n => new("Not found", n.Message, StatusCodes.Status404NotFound, DashboardTones.Warn, n.Code, n.RequestId),
        Conflict { Code: ApiErrorCodes.BackupConflict } c => new("Backup conflict", c.Message, StatusCodes.Status409Conflict, DashboardTones.Warn, c.Code, c.RequestId),
        Conflict c => new("Already exists", c.Message, StatusCodes.Status409Conflict, DashboardTones.Warn, c.Code, c.RequestId),
        PayloadTooLarge p => new("Too large", p.Message, StatusCodes.Status413PayloadTooLarge, DashboardTones.Warn, p.Code, p.RequestId),
        RateLimited r => new("Slow down", RetryMessage("Too many attempts.", r.RetryAfterSeconds), StatusCodes.Status429TooManyRequests, DashboardTones.Warn, r.Code, r.RequestId),
        ServiceUnavailable s => new("Temporarily unavailable", RetryMessage(s.Message, s.RetryAfterSeconds), StatusCodes.Status503ServiceUnavailable, DashboardTones.Danger, s.Code, s.RequestId),
        ServerFailure s => new("Something went wrong", s.Message, StatusCodes.Status502BadGateway, DashboardTones.Danger, s.Code, s.RequestId),
        UnexpectedResponse u => new("Unexpected response", u.Message, StatusCodes.Status502BadGateway, DashboardTones.Danger, u.Code, u.RequestId),
        TransportFailure t => new("Cannot reach the TerraScale API", t.Message, StatusCodes.Status503ServiceUnavailable, DashboardTones.Danger, "transport_failure", null),
        RequestTimedOut t => new("The TerraScale API timed out", t.Message, StatusCodes.Status504GatewayTimeout, DashboardTones.Danger, "timeout", null),
    };

    public static DatastarResponse Toast(ApiFailure failure)
    {
        var error = Map(failure);
        return DashboardResponses.Toast(error.Tone, error.Message, error.Title);
    }

    public static DatastarResponse Banner(ApiFailure failure, string selector)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(selector);
        var error = Map(failure);
        return DatastarResults.Patch<ErrorBanner>(
            new Dictionary<string, object?>(StringComparer.Ordinal) { [nameof(ErrorBanner.Error)] = error },
            selector,
            DatastarPatchMode.Inner);
    }

    private static string RetryMessage(string message, int? retryAfterSeconds) =>
        retryAfterSeconds is { } seconds && seconds > 0 ? $"{message} Try again in {seconds}s." : message;
}
