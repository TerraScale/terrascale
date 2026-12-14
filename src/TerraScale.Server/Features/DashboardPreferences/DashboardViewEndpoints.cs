using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.DashboardPreferences;

public sealed class ListDirectoryViewsEndpoint(DashboardPreferencesAccess access, DashboardPreferencesStore store) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get(DashboardPreferencesHttp.Prefix + "/views");
        AuthenticateInHandler();
        Tags(DashboardPreferencesHttp.Tag);
        Summary("List saved directory views");
        Description("Lists saved directory views and the default view available to you. Tenant views require a project admin or owner. Requires a signed-in project member; API keys are not accepted.");
        Produces<DirectoryViewList>();
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var outcome = await access.AuthorizeMemberAsync(HttpContext, cancellationToken);
        return outcome switch
        {
            DashboardCaller caller => DashboardPreferencesHttp.Views(caller, await store.ListViewsAsync(caller.ProjectId, cancellationToken)),
            AccessDenied denied => DashboardPreferencesHttp.Denied(denied),
        };
    }
}

public sealed class CreateDirectoryViewEndpoint(DashboardPreferencesAccess access, DashboardPreferencesStore store) : Endpoint<SaveDirectoryViewRequest, IResult>
{
    public override void Configure()
    {
        Post(DashboardPreferencesHttp.Prefix + "/views");
        AuthenticateInHandler();
        Tags(DashboardPreferencesHttp.Tag);
        Summary("Save a directory view");
        Description("Saves a database directory filter. Only project admins and owners can open tenant views. Requires a signed-in project owner or admin; API keys are not accepted.");
        Produces<DirectoryView>(StatusCodes.Status201Created);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    public override async ValueTask<IResult> HandleAsync(SaveDirectoryViewRequest request, CancellationToken cancellationToken)
    {
        var outcome = await access.AuthorizeSharedEditorAsync(HttpContext, cancellationToken);
        return outcome switch
        {
            DashboardCaller caller => DashboardPreferencesHttp.View(
                await store.CreateViewAsync(caller.ProjectId, caller.UserId, request, cancellationToken),
                StatusCodes.Status201Created),
            AccessDenied denied => DashboardPreferencesHttp.Denied(denied),
        };
    }
}

public sealed class UpdateDirectoryViewEndpoint(DashboardPreferencesAccess access, DashboardPreferencesStore store) : Endpoint<SaveDirectoryViewRequest, IResult>
{
    public override void Configure()
    {
        Put(DashboardPreferencesHttp.Prefix + "/views/{viewId}");
        AuthenticateInHandler();
        Tags(DashboardPreferencesHttp.Tag);
        Summary("Update a directory view");
        Description("Renames a saved directory view or replaces its filter. Requires a signed-in project owner or admin; API keys are not accepted.");
        Produces<DirectoryView>();
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    public override async ValueTask<IResult> HandleAsync(SaveDirectoryViewRequest request, CancellationToken cancellationToken)
    {
        var outcome = await access.AuthorizeSharedEditorAsync(HttpContext, cancellationToken);
        return outcome switch
        {
            DashboardCaller caller => DashboardPreferencesHttp.View(
                await store.UpdateViewAsync(caller.ProjectId, DashboardPreferencesHttp.Route(HttpContext, "viewId"), caller.UserId, request, cancellationToken),
                StatusCodes.Status200OK),
            AccessDenied denied => DashboardPreferencesHttp.Denied(denied),
        };
    }
}

public sealed class DeleteDirectoryViewEndpoint(DashboardPreferencesAccess access, DashboardPreferencesStore store) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete(DashboardPreferencesHttp.Prefix + "/views/{viewId}");
        AuthenticateInHandler();
        Tags(DashboardPreferencesHttp.Tag);
        Summary("Delete a directory view");
        Description("Deletes a saved directory view and clears it as the project default. Requires a signed-in project owner or admin; API keys are not accepted.");
        Produces<DeletedResponse>();
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var outcome = await access.AuthorizeSharedEditorAsync(HttpContext, cancellationToken);
        return outcome switch
        {
            DashboardCaller caller => DashboardPreferencesHttp.Removed(
                await store.DeleteViewAsync(caller.ProjectId, DashboardPreferencesHttp.Route(HttpContext, "viewId"), cancellationToken)),
            AccessDenied denied => DashboardPreferencesHttp.Denied(denied),
        };
    }
}

public sealed class SetDefaultDirectoryViewEndpoint(DashboardPreferencesAccess access, DashboardPreferencesStore store) : Endpoint<SetDefaultDirectoryViewRequest, IResult>
{
    public override void Configure()
    {
        Put(DashboardPreferencesHttp.Prefix + "/default-view");
        AuthenticateInHandler();
        Tags(DashboardPreferencesHttp.Tag);
        Summary("Set the default directory view");
        Description("Makes a saved directory view the project's default. Requires a signed-in project owner or admin; API keys are not accepted.");
        Produces<DirectoryViewDefault>();
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
    }

    public override async ValueTask<IResult> HandleAsync(SetDefaultDirectoryViewRequest request, CancellationToken cancellationToken)
    {
        var outcome = await access.AuthorizeSharedEditorAsync(HttpContext, cancellationToken);
        return outcome switch
        {
            DashboardCaller caller when request.ViewId is { Length: > 0 } viewId => DashboardPreferencesHttp.Default(
                await store.SetDefaultViewAsync(caller.ProjectId, viewId, caller.UserId, cancellationToken)),
            DashboardCaller => DashboardPreferencesHttp.Invalid("viewId is required."),
            AccessDenied denied => DashboardPreferencesHttp.Denied(denied),
        };
    }
}

public sealed class ClearDefaultDirectoryViewEndpoint(DashboardPreferencesAccess access, DashboardPreferencesStore store) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete(DashboardPreferencesHttp.Prefix + "/default-view");
        AuthenticateInHandler();
        Tags(DashboardPreferencesHttp.Tag);
        Summary("Clear the default directory view");
        Description("Removes the project's default directory view. Requires a signed-in project owner or admin; API keys are not accepted.");
        Produces<DirectoryViewDefault>();
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var outcome = await access.AuthorizeSharedEditorAsync(HttpContext, cancellationToken);
        return outcome switch
        {
            DashboardCaller caller => DashboardPreferencesHttp.Default(await store.ClearDefaultViewAsync(caller.ProjectId, cancellationToken)),
            AccessDenied denied => DashboardPreferencesHttp.Denied(denied),
        };
    }
}
