using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Abuse;

public static class AppSuspensionScopes
{
    public const string App = "app";
    public const string Project = "project";
}

public static class AppSuspensionErrorCodes
{
    public const string AppSuspended = "app_suspended";
}

public static class AppAbuseAuditActions
{
    public const string AppSuspended = "app.suspended";
    public const string AppResumed = "app.resumed";
    public const string ProjectAppsSuspended = "project_apps.suspended";
    public const string ProjectAppsResumed = "project_apps.resumed";
}

public static class AppAbuseAuditTargets
{
    public const string App = "app";
    public const string Project = "project";
}

public sealed record AppSuspensionInfo(
    string Id,
    string ProjectId,
    string Scope,
    string? AppName,
    string Reason,
    string SuspendedBy,
    DateTimeOffset SuspendedAt);

public sealed record AppSuspensionListResponse(IReadOnlyList<AppSuspensionInfo> Items);

public sealed record ProjectAppSuspensionsResponse(
    string ProjectId,
    AppSuspensionInfo? ProjectSuspension,
    IReadOnlyList<AppSuspensionInfo> Apps);

public sealed record SuspendAppRequest(string Reason);

public sealed record ResumedAppResponse(string ProjectId, string Scope, string? AppName);

public readonly record struct AppNotSuspended;

public readonly record struct AppIsSuspended(AppSuspensionInfo Info);

public readonly union AppSuspensionState(AppNotSuspended, AppIsSuspended, AppSuspensionStorageError);

public readonly union ProjectAppSuspensionsOutcome(ProjectAppSuspensionsResponse, AppSuspensionStorageError);

public readonly record struct AppSuspensionNotFound(string Message);

public readonly record struct AppSuspensionInvalid(string Code, string Message);

public readonly record struct AppSuspensionStorageError(string Message);

public readonly union AppSuspensionWriteOutcome(
    AppSuspensionInfo,
    AppSuspensionNotFound,
    AppSuspensionInvalid,
    AppSuspensionStorageError);

public readonly record struct AppSuspensionCleared;

public readonly union AppSuspensionClearOutcome(
    AppSuspensionCleared,
    AppSuspensionNotFound,
    AppSuspensionInvalid,
    AppSuspensionStorageError);

public readonly union AppSuspensionListOutcome(AppSuspensionListResponse, AppSuspensionStorageError);

public readonly record struct AppSuspensionEvent(string ProjectId, string? AppName, bool Suspended);

public readonly record struct AppEmailVerified;

public readonly record struct AppEmailUnverified(string Message);

public readonly union AppEmailOutcome(
    AppEmailVerified,
    AppEmailUnverified,
    TerraScale.Server.Features.Auth.UserNotFound,
    TerraScale.Server.Infrastructure.SystemStorageError);
