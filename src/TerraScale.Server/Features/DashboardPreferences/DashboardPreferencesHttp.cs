using TerraScale.Server.Features.Databases;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.DashboardPreferences;

public static class DashboardPreferencesHttp
{
    public const string Tag = "Console preferences";
    public const string Prefix = "/projects/{projectId}/dashboard";

    public static string Route(HttpContext context, string key)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Request.RouteValues.TryGetValue(key, out var value) && value?.ToString() is { } text ? text : string.Empty;
    }

    public static void NoStore(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.Pragma = "no-cache";
    }

    public static IResult Denied(AccessDenied denied) =>
        RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message);

    public static IResult Invalid(string message) =>
        RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", message);

    public static IResult Views(DashboardCaller caller, DirectoryViewListOutcome outcome) => outcome switch
    {
        DirectoryViewList list => Json(caller.CanAccessTenants ? list : VisibleViews(list)),
        SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
    };

    public static IResult View(DirectoryViewSaveOutcome outcome, int successStatus) => outcome switch
    {
        DirectoryView view => Json(view, successStatus),
        SystemNotFound nf => ViewMissing(nf),
        SystemConflict conflict => RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "conflict", conflict.Message),
        SystemValidation invalid => Invalid(invalid.Message),
        SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
    };

    public static IResult Removed(DirectoryViewRemoveOutcome outcome) => outcome switch
    {
        DirectoryViewRemoved removed => Json(new DeletedResponse(removed.Id)),
        SystemNotFound nf => ViewMissing(nf),
        SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
    };

    public static IResult Default(DirectoryDefaultOutcome outcome) => outcome switch
    {
        DirectoryViewDefault value => Json(value),
        SystemNotFound nf => ViewMissing(nf),
        SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
    };

    public static IResult Preferences(DashboardCaller caller, PreferenceReadOutcome outcome) => outcome switch
    {
        DashboardPreferenceState state => Json(caller.CanAccessTenants ? state : VisibleState(state)),
        SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
    };

    public static IResult Preferences(DashboardCaller caller, PreferenceWriteOutcome outcome) => outcome switch
    {
        DashboardPreferenceState state => Json(caller.CanAccessTenants ? state : VisibleState(state)),
        PreferencesUnreserved unreserved => RequestAuth.ErrorResult(StatusCodes.Status409Conflict, "preferences_not_provisioned", unreserved.Message),
        SystemNotFound nf => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "database_not_found", nf.Message),
        SystemValidation invalid => Invalid(invalid.Message),
        SystemStorageError s => RequestAuth.StorageErrorResult(s.Message),
    };

    internal static bool IsTenantFilter(DirectoryViewFilter? filter) =>
        filter?.TenantId is { Length: > 0 } || TenantAccess.IsTenantHandle(filter?.Search?.Trim().ToLowerInvariant());

    private static DirectoryViewList VisibleViews(DirectoryViewList list)
    {
        var items = list.Items.Where(static item => !IsTenantFilter(item.Filter)).ToArray();
        return new DirectoryViewList(items, items.Any(item => item.Id == list.DefaultViewId) ? list.DefaultViewId : null);
    }

    private static DashboardPreferenceState VisibleState(DashboardPreferenceState state) => state with
    {
        Pins = [.. state.Pins.Where(static pin => !TenantAccess.IsTenantHandle(pin.Database))],
        Recents = [.. state.Recents.Where(static recent => !TenantAccess.IsTenantHandle(recent.Database))],
        Filter = IsTenantFilter(state.Filter) ? null : state.Filter,
    };

    private static IResult ViewMissing(SystemNotFound nf) =>
        RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "view_not_found", nf.Message);

    private static IResult Json<T>(T value, int statusCode = StatusCodes.Status200OK) =>
        Results.Json(value, ServerJson.Options, statusCode: statusCode);
}
