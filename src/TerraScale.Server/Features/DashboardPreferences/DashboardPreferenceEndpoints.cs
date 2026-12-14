using TerraScale.Endpoints;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.DashboardPreferences;

public sealed class GetDashboardPreferencesEndpoint(DashboardPreferencesAccess access, DashboardPreferencesStore store) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get(DashboardPreferencesHttp.Prefix + "/preferences");
        AuthenticateInHandler();
        Tags(DashboardPreferencesHttp.Tag);
        Summary("Get your console preferences");
        Description("Returns your own pinned databases, recent selections and saved directory filter for this project. Nothing here is shared with other members. Requires a signed-in project member; API keys are not accepted.");
        Produces<DashboardPreferenceState>();
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var outcome = await access.AuthorizeMemberAsync(HttpContext, cancellationToken);
        return outcome switch
        {
            DashboardCaller caller => DashboardPreferencesHttp.Preferences(caller,
                await store.GetPreferencesAsync(caller.ProjectId, caller.UserId, cancellationToken)),
            AccessDenied denied => DashboardPreferencesHttp.Denied(denied),
        };
    }
}

public sealed class PinDatabaseEndpoint(DashboardPreferencesAccess access, DashboardPreferencesStore store) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Put(DashboardPreferencesHttp.Prefix + "/preferences/pins/{database}");
        AuthenticateInHandler();
        Tags(DashboardPreferencesHttp.Tag);
        Summary("Pin a database");
        Description("Pins a database of this project for you only. Requires a signed-in project member; API keys are not accepted.");
        Produces<DashboardPreferenceState>();
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var outcome = await access.AuthorizeMemberAsync(HttpContext, cancellationToken);
        return outcome switch
        {
            DashboardCaller { CanAccessTenants: false } when TenantAccess.IsTenantHandle(DashboardPreferencesHttp.Route(HttpContext, "database")) =>
                DashboardPreferencesHttp.Denied(RequestAuth.TenantDatabaseHidden(DashboardPreferencesHttp.Route(HttpContext, "database"))),
            DashboardCaller caller => DashboardPreferencesHttp.Preferences(caller,
                await store.PinDatabaseAsync(caller.ProjectId, caller.UserId, DashboardPreferencesHttp.Route(HttpContext, "database"), cancellationToken)),
            AccessDenied denied => DashboardPreferencesHttp.Denied(denied),
        };
    }
}

public sealed class UnpinDatabaseEndpoint(DashboardPreferencesAccess access, DashboardPreferencesStore store) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete(DashboardPreferencesHttp.Prefix + "/preferences/pins/{database}");
        AuthenticateInHandler();
        Tags(DashboardPreferencesHttp.Tag);
        Summary("Unpin a database");
        Description("Removes one of your pinned databases. Requires a signed-in project member; API keys are not accepted.");
        Produces<DashboardPreferenceState>();
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var outcome = await access.AuthorizeMemberAsync(HttpContext, cancellationToken);
        return outcome switch
        {
            DashboardCaller caller => DashboardPreferencesHttp.Preferences(caller,
                await store.UnpinDatabaseAsync(caller.ProjectId, caller.UserId, DashboardPreferencesHttp.Route(HttpContext, "database"), cancellationToken)),
            AccessDenied denied => DashboardPreferencesHttp.Denied(denied),
        };
    }
}

public sealed class RecordRecentDatabaseEndpoint(DashboardPreferencesAccess access, DashboardPreferencesStore store) : Endpoint<RecordRecentDatabaseRequest, IResult>
{
    public override void Configure()
    {
        Post(DashboardPreferencesHttp.Prefix + "/preferences/recents");
        AuthenticateInHandler();
        Tags(DashboardPreferencesHttp.Tag);
        Summary("Record a recent database");
        Description("Adds a database to your recent selections for this project and keeps only the latest ten. Requires a signed-in project member; API keys are not accepted.");
        Produces<DashboardPreferenceState>();
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    public override async ValueTask<IResult> HandleAsync(RecordRecentDatabaseRequest request, CancellationToken cancellationToken)
    {
        var outcome = await access.AuthorizeMemberAsync(HttpContext, cancellationToken);
        return outcome switch
        {
            DashboardCaller { CanAccessTenants: false } when TenantAccess.IsTenantHandle(request.Database?.Trim() ?? string.Empty) =>
                DashboardPreferencesHttp.Denied(RequestAuth.TenantDatabaseHidden(request.Database?.Trim() ?? string.Empty)),
            DashboardCaller caller => DashboardPreferencesHttp.Preferences(caller,
                await store.RecordRecentAsync(caller.ProjectId, caller.UserId, request.Database?.Trim() ?? string.Empty, cancellationToken)),
            AccessDenied denied => DashboardPreferencesHttp.Denied(denied),
        };
    }
}

public sealed class ClearRecentDatabasesEndpoint(DashboardPreferencesAccess access, DashboardPreferencesStore store) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete(DashboardPreferencesHttp.Prefix + "/preferences/recents");
        AuthenticateInHandler();
        Tags(DashboardPreferencesHttp.Tag);
        Summary("Clear recent databases");
        Description("Clears your recent database selections for this project. Requires a signed-in project member; API keys are not accepted.");
        Produces<DashboardPreferenceState>();
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var outcome = await access.AuthorizeMemberAsync(HttpContext, cancellationToken);
        return outcome switch
        {
            DashboardCaller caller => DashboardPreferencesHttp.Preferences(caller,
                await store.ClearRecentsAsync(caller.ProjectId, caller.UserId, cancellationToken)),
            AccessDenied denied => DashboardPreferencesHttp.Denied(denied),
        };
    }
}

public sealed class SetDirectoryFilterEndpoint(DashboardPreferencesAccess access, DashboardPreferencesStore store) : Endpoint<DirectoryViewFilter, IResult>
{
    public override void Configure()
    {
        Put(DashboardPreferencesHttp.Prefix + "/preferences/filter");
        AuthenticateInHandler();
        Tags(DashboardPreferencesHttp.Tag);
        Summary("Save your directory filter");
        Description("Remembers your own database directory filter for this project. An empty filter clears it. Requires a signed-in project member; API keys are not accepted.");
        Produces<DashboardPreferenceState>();
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    public override async ValueTask<IResult> HandleAsync(DirectoryViewFilter request, CancellationToken cancellationToken)
    {
        var outcome = await access.AuthorizeMemberAsync(HttpContext, cancellationToken);
        return outcome switch
        {
            DashboardCaller { CanAccessTenants: false } when DashboardPreferencesHttp.IsTenantFilter(request) =>
                RequestAuth.ErrorResult(StatusCodes.Status403Forbidden, "insufficient_role", "Tenant filters require a project admin or owner."),
            DashboardCaller caller => DashboardPreferencesHttp.Preferences(caller,
                await store.SetFilterAsync(caller.ProjectId, caller.UserId, request, cancellationToken)),
            AccessDenied denied => DashboardPreferencesHttp.Denied(denied),
        };
    }
}

public sealed class ClearDirectoryFilterEndpoint(DashboardPreferencesAccess access, DashboardPreferencesStore store) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete(DashboardPreferencesHttp.Prefix + "/preferences/filter");
        AuthenticateInHandler();
        Tags(DashboardPreferencesHttp.Tag);
        Summary("Clear your directory filter");
        Description("Forgets your saved database directory filter for this project. Requires a signed-in project member; API keys are not accepted.");
        Produces<DashboardPreferenceState>();
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var outcome = await access.AuthorizeMemberAsync(HttpContext, cancellationToken);
        return outcome switch
        {
            DashboardCaller caller => DashboardPreferencesHttp.Preferences(caller,
                await store.ClearFilterAsync(caller.ProjectId, caller.UserId, cancellationToken)),
            AccessDenied denied => DashboardPreferencesHttp.Denied(denied),
        };
    }
}
