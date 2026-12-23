using System.Globalization;
using TerraScale.Ui.Components;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Ui.Runtime;

public sealed record DashboardError(string Title, string Message, int StatusCode, string Tone, string Code)
{
    public int? RetryAfterSeconds { get; init; }

    public bool NeedsAdminRole => StatusCode == StatusCodes.Status403Forbidden && string.Equals(Code, "insufficient_role", StringComparison.Ordinal);
}

public static class DashboardErrorMapper
{
    public static DashboardError Map(ApiFailure failure) => failure switch
    {
        ValidationFailed v => new(v.Code == ApiErrorCodes.InvalidMfaCode ? WrongCodeTitle : "Check the details", Describe(v.Code, SafeValidationMessage(v.Message)), StatusCodes.Status400BadRequest, DashboardTones.Warn, v.Code),
        Unauthorized u => new(UnauthorizedTitle(u.Code), Describe(u.Code, "Sign in again to continue."), StatusCodes.Status401Unauthorized, DashboardTones.Danger, u.Code),
        PlanLimitExceeded p => new("Plan limit reached", p.Message, StatusCodes.Status402PaymentRequired, DashboardTones.Warn, p.Code),
        Forbidden { Code: SignInMethodDisabled } f => new("Sign-in method turned off", "This sign-in method is turned off. Sign in with your email and password, or reset your password if you don’t have one.", StatusCodes.Status403Forbidden, DashboardTones.Warn, f.Code),
        Forbidden { Code: ApiErrorCodes.InvalidMfaCode } f => new(WrongCodeTitle, WrongCodeMessage, StatusCodes.Status403Forbidden, DashboardTones.Warn, f.Code),
        Forbidden { Code: ApiErrorCodes.InvalidCredentials or InvalidPassword } f => new("Wrong password", WrongPasswordMessage, StatusCodes.Status403Forbidden, DashboardTones.Warn, f.Code),
        Forbidden f => new("Access denied", Describe(f.Code, "You don’t have permission to do this."), StatusCodes.Status403Forbidden, DashboardTones.Danger, f.Code),
        NotFound n => new("Not found", "The requested item is unavailable. Refresh the page and try again.", StatusCodes.Status404NotFound, DashboardTones.Warn, n.Code),
        Conflict c => new(c.Code is ApiErrorCodes.UniqueViolation or ApiErrorCodes.CollectionExists ? "Already exists" : "Couldn’t save changes", Describe(c.Code, "Check for an existing item or refresh to see the latest changes."), StatusCodes.Status409Conflict, DashboardTones.Warn, c.Code),
        PayloadTooLarge p => new("Too large", "Reduce the size of your upload or request and try again.", StatusCodes.Status413PayloadTooLarge, DashboardTones.Warn, p.Code),
        RateLimited { Code: ApiErrorCodes.FunctionsProjectBusy } r => new("Functions at the plan limit", RetryMessage("This project is already running as many functions at once as its plan allows.", r.RetryAfterSeconds), StatusCodes.Status429TooManyRequests, DashboardTones.Warn, r.Code),
        RateLimited r => new("Slow down", RetryMessage("Too many attempts.", r.RetryAfterSeconds), StatusCodes.Status429TooManyRequests, DashboardTones.Warn, r.Code) { RetryAfterSeconds = r.RetryAfterSeconds },
        ServiceUnavailable { Code: ApiErrorCodes.FunctionsBusy } s => new("Functions are busy", RetryMessage("This server is running as many functions as it can.", s.RetryAfterSeconds), StatusCodes.Status503ServiceUnavailable, DashboardTones.Warn, s.Code),
        ServiceUnavailable { Code: ApiErrorCodes.FunctionsUnavailable } s => new("Functions are starting", RetryMessage("Functions are not running on this server right now.", s.RetryAfterSeconds), StatusCodes.Status503ServiceUnavailable, DashboardTones.Warn, s.Code),
        ServiceUnavailable s => new("Temporarily unavailable", s.OutcomeUnknown ? CheckOutcome : RetryMessage("Please try again shortly.", s.RetryAfterSeconds), StatusCodes.Status503ServiceUnavailable, DashboardTones.Danger, s.Code),
        ServerFailure { Code: ApiErrorCodes.FunctionOutcomeUnknown } s => new("Outcome unknown", "The function stopped after it may have changed data, so it was not run again. Check its invocations and your data before you run it again.", StatusCodes.Status502BadGateway, DashboardTones.Warn, s.Code),
        ServerFailure s => new("Something went wrong", s.OutcomeUnknown ? CheckOutcome : "Please try again shortly.", StatusCodes.Status502BadGateway, DashboardTones.Danger, s.Code),
        UnexpectedResponse u => new("Something went wrong", CheckOutcome, StatusCodes.Status502BadGateway, DashboardTones.Danger, u.Code),
        TransportFailure t => new("Connection interrupted", t.OutcomeUnknown ? CheckOutcome : "Check your connection and try again.", StatusCodes.Status503ServiceUnavailable, DashboardTones.Danger, "transport_failure"),
        RequestTimedOut t => new("Request timed out", t.OutcomeUnknown ? CheckOutcome : "Please try again shortly.", StatusCodes.Status504GatewayTimeout, DashboardTones.Danger, "timeout"),
    };

    private const string SignInMethodDisabled = "sign_in_method_disabled";

    public const string InvalidPassword = "invalid_password";

    public const string WrongCodeTitle = "Wrong code";

    public const string WrongCodeMessage = "That code did not match. Enter the code your authenticator app shows now.";

    public const string WrongPasswordMessage = "The password you entered is not right.";

    private const string CheckOutcome = "We couldn’t confirm the result. Refresh and check your changes before trying again.";

    private static string UnauthorizedTitle(string code) => code switch
    {
        ApiErrorCodes.InvalidCredentials => "Couldn’t sign in",
        ApiErrorCodes.InvalidMfaCode => WrongCodeTitle,
        _ => "Sign in required",
    };

    private static string Describe(string code, string fallback) => code switch
    {
        ApiErrorCodes.InvalidCredentials => "The email or password is incorrect.",
        ApiErrorCodes.InvalidMfaCode => WrongCodeMessage,
        ApiErrorCodes.InvalidMfaChallenge => "Your verification expired. Sign in again to continue.",
        ApiErrorCodes.InvalidToken or ApiErrorCodes.InvalidGrant => "This link or code is invalid or expired. Request a new one.",
        ApiErrorCodes.EmailUnverified => "Verify your email address to continue.",
        ApiErrorCodes.InviteEmailMismatch => "Sign in with the email address that received this invitation.",
        ApiErrorCodes.LastAuthMethod => "Add another sign-in method before removing this one.",
        ApiErrorCodes.InsufficientRole => "Ask a project administrator for access.",
        ApiErrorCodes.OwnerSessionRequired => "Sign in as the project owner to continue.",
        ApiErrorCodes.PreconditionFailed => "The item has changed. Refresh and review the latest version.",
        ApiErrorCodes.UniqueViolation => "Another document already uses a value that must be unique.",
        ApiErrorCodes.ForeignKeyViolation => "Check that the referenced documents exist and aren’t still in use.",
        ApiErrorCodes.CollectionExists => "A collection with that name already exists.",
        ApiErrorCodes.InvalidJson or ApiErrorCodes.InvalidDocument => "Check the document format and required fields.",
        ApiErrorCodes.InvalidCursor => "This page has expired. Open the first page again.",
        ApiErrorCodes.DeliveryInProgress => "A delivery is already in progress.",
        ApiErrorCodes.FeatureUnavailable or "feature_disabled" => "This feature is currently unavailable.",
        _ => fallback,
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

    private static string SafeValidationMessage(string? message) =>
        message is { Length: > 0 and <= 240 } text
        && !text.Contains("sqlite", StringComparison.OrdinalIgnoreCase)
        && !text.Contains('\n')
        && !text.Contains('\r')
            ? text.Trim()
            : "Check the values you entered and try again.";

    private static string RetryMessage(string message, int? retryAfterSeconds) =>
        retryAfterSeconds is { } seconds && seconds > 0 ? $"{message} Try again in {Wait(seconds)}." : message;

    public static string Wait(int seconds) => seconds switch
    {
        < 60 => Count(seconds, "second"),
        < 3600 => Count((seconds + 59) / 60, "minute"),
        _ => Count((seconds + 3599) / 3600, "hour"),
    };

    private static string Count(int value, string unit) =>
        value == 1 ? $"1 {unit}" : string.Create(CultureInfo.InvariantCulture, $"{value} {unit}s");
}
