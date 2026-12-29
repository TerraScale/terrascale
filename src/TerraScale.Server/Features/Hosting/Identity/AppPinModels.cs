using System.ComponentModel;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Identity;

public static class AppPinLimits
{
    public const int MaxPinsPerApp = 200;
    public const int MaxReasonLength = 256;
}

public static class AppPinAudit
{
    public const string ActionSet = "app_pin.set";
    public const string ActionDeleted = "app_pin.deleted";
    public const string TargetType = "app_pin";
}

public sealed record SetAppPinRequest(
    [property: Description("Full lowercase 64-character SHA-256 release version to pin this tenant to.")] string? Version,
    [property: Description("Optional reason for pinning this tenant to this release.")] string? Reason = null);

public sealed record AppPinInfo(
    string ProjectId,
    string App,
    string TenantId,
    string Version,
    DateTimeOffset PinnedAt,
    int PinnedCount,
    int MaxPins = AppPinLimits.MaxPinsPerApp,
    string? Reason = null,
    string? SetBy = null);

public sealed record AppPinListItem(
    string TenantId,
    string? ExternalId,
    string? Name,
    string Version,
    string? SetBy,
    DateTimeOffset PinnedAt,
    string? Reason = null);

public sealed record AppPinListResponse(
    string ProjectId,
    string App,
    IReadOnlyList<AppPinListItem> Items,
    string? NextCursor,
    int PinnedCount,
    int MaxPins = AppPinLimits.MaxPinsPerApp);

public sealed record DeletedAppPinResponse(
    string ProjectId,
    string App,
    string TenantId,
    bool Deleted,
    int PinnedCount);

public sealed record AppPinEntry(string Version, AppReleaseRecord? Release, DateTimeOffset PinnedAt, string? Reason = null, string? SetBy = null);

public readonly record struct AppPinError(int Status, string Code, string Message)
{
    public static AppPinError Invalid(string message) =>
        new(StatusCodes.Status400BadRequest, "invalid_request", message);

    public static AppPinError AppNotFound() =>
        new(StatusCodes.Status404NotFound, "app_not_found", "The application was not found in this project.");

    public static AppPinError PinNotFound() =>
        new(StatusCodes.Status404NotFound, "pin_not_found", "No release pin exists for this tenant.");

    public static AppPinError ReleaseNotFound() =>
        new(StatusCodes.Status404NotFound, "release_not_found", "The release version was not found for this application.");

    public static AppPinError TenantNotFound() =>
        new(StatusCodes.Status404NotFound, "tenant_not_found", "The tenant was not found in this project.");

    public static AppPinError Limit() =>
        new(StatusCodes.Status409Conflict, "pin_limit", $"An app can have at most {AppPinLimits.MaxPinsPerApp} tenant pins.");

    public static AppPinError Conflict() =>
        new(StatusCodes.Status409Conflict, "pin_conflict", "The app changed concurrently. Retry the request.");

    public static AppPinError Storage() =>
        new(StatusCodes.Status503ServiceUnavailable, "pin_storage_unavailable", "Release pin storage is unavailable.");
}

public readonly union AppPinOutcome(AppPinInfo, AppPinError);

public readonly union AppPinListOutcome(AppPinListResponse, AppPinError);

public readonly union AppPinDeleteOutcome(DeletedAppPinResponse, AppPinError);
