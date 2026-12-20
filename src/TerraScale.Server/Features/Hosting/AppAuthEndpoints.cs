using TerraScale.Endpoints;
using TerraScale.Hosting;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting;

public sealed record DeletedAppAuthClientResponse(string Id);

internal static class AppAuthEndpointSupport
{
    internal const string Clients = "/projects/{projectId}/apps/{app}/auth/clients";
    internal const string Client = Clients + "/{clientId}";

    internal static async ValueTask<IResult> RunAsync<TService>(
        HttpContext context, RequestAuth auth, AppService? apps, TService? service, Func<AppKey, TService, ValueTask<IResult>> action, CancellationToken ct)
        where TService : class
    {
        if (apps is null || service is null)
        {
            return AppEndpointSupport.Disabled();
        }

        var projectId = DatabaseAccess.RouteValue(context, "projectId");
        var access = await auth.AuthorizeProjectAsync(context, projectId, ct);
        if (access is not AuthorizedProjectAccess granted)
        {
            return access switch
            {
                AccessDenied denied => AppEndpointSupport.Denied(denied),
                AuthorizedProjectAccess => AppEndpointSupport.Error(HostingError.Storage()),
            };
        }

        var key = new AppKey(granted.Project.Id, DatabaseAccess.RouteValue(context, "app"));
        return await apps.GetAsync(key, ct) switch
        {
            HostedAppInfo => await action(key, service),
            HostingError error => AppEndpointSupport.Error(error),
        };
    }

    internal static async ValueTask<IResult> AuditAsync<T>(
        HttpContext context, AuditStore audit, AppKey key, string action, string target, string id, T value, int status = 200) =>
        await audit.RecordedAsync(
            context,
            Results.Json(value, HostingJson.Options, statusCode: status),
            key.ProjectId,
            action,
            target,
            $"{key.Name}/{id}");
}

public sealed class ListAppAuthClientsEndpoint(RequestAuth auth, AppService? apps = null, AppAuthClients? clients = null)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get(AppAuthEndpointSupport.Clients);
        AuthenticateInHandler();
        Tags("Apps");
        Summary("List app sign-in clients");
        Description("Lists the OpenID Connect clients registered against the app's user directory." + " Requires auth:clients:manage, fn:deploy or admin for API keys.");
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
        Produces<AppAuthClientList>(StatusCodes.Status200OK);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        AppAuthEndpointSupport.RunAsync(HttpContext, auth, apps, clients, async (key, service) => await service.ListAsync(key, cancellationToken) switch
        {
            AppAuthClientList list => Results.Json(list, HostingJson.Options),
            HostingError error => AppEndpointSupport.Error(error),
        }, cancellationToken);
}

public sealed class CreateAppAuthClientEndpoint(RequestAuth auth, AuditStore audit, AppService? apps = null, AppAuthClients? clients = null)
    : Endpoint<CreateAppAuthClientRequest, IResult>
{
    public override void Configure()
    {
        Post(AppAuthEndpointSupport.Clients);
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Create app sign-in client");
        Description("Registers a confidential OpenID Connect client with exact redirect URIs and returns its secret once." + " Requires auth:clients:manage, fn:deploy or admin for API keys.");
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
        Produces<AppAuthClientSecret>(StatusCodes.Status201Created);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    public override ValueTask<IResult> HandleAsync(CreateAppAuthClientRequest request, CancellationToken cancellationToken) =>
        AppAuthEndpointSupport.RunAsync(HttpContext, auth, apps, clients, async (key, service) => await service.CreateAsync(key, request, cancellationToken) switch
        {
            AppAuthClientSecret created => await AppAuthEndpointSupport.AuditAsync(HttpContext, audit, key,
                AuditActions.AppAuthClientCreated, AuditTargets.AppAuthClient, created.Client.Id, created, StatusCodes.Status201Created),
            HostingError error => AppEndpointSupport.Error(error),
        }, cancellationToken);
}

public sealed class GetAppAuthClientEndpoint(RequestAuth auth, AppService? apps = null, AppAuthClients? clients = null)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get(AppAuthEndpointSupport.Client);
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Get app sign-in client");
        Description("Returns a client's redirect URIs, scopes and issuer, never its secret." + " Requires auth:clients:manage, fn:deploy or admin for API keys.");
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
        Produces<AppAuthClient>(StatusCodes.Status200OK);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        AppAuthEndpointSupport.RunAsync(HttpContext, auth, apps, clients, async (key, service) =>
            await service.GetAsync(key, DatabaseAccess.RouteValue(HttpContext, "clientId"), cancellationToken) switch
            {
                AppAuthClient client => Results.Json(client, HostingJson.Options),
                HostingError error => AppEndpointSupport.Error(error),
            }, cancellationToken);
}

public sealed class UpdateAppAuthClientEndpoint(RequestAuth auth, AuditStore audit, AppService? apps = null, AppAuthClients? clients = null)
    : Endpoint<UpdateAppAuthClientRequest, IResult>
{
    public override void Configure()
    {
        Patch(AppAuthEndpointSupport.Client);
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Update app sign-in client");
        Description("Replaces a client's name, redirect URIs or allowed scopes." + " Requires auth:clients:manage, fn:deploy or admin for API keys.");
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
        Produces<AppAuthClient>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    public override ValueTask<IResult> HandleAsync(UpdateAppAuthClientRequest request, CancellationToken cancellationToken) =>
        AppAuthEndpointSupport.RunAsync(HttpContext, auth, apps, clients, async (key, service) =>
            await service.UpdateAsync(key, DatabaseAccess.RouteValue(HttpContext, "clientId"), request, cancellationToken) switch
            {
                AppAuthClient client => await AppAuthEndpointSupport.AuditAsync(HttpContext, audit, key,
                    AuditActions.AppAuthClientUpdated, AuditTargets.AppAuthClient, client.Id, client),
                HostingError error => AppEndpointSupport.Error(error),
            }, cancellationToken);
}

public sealed class RotateAppAuthClientSecretEndpoint(RequestAuth auth, AuditStore audit, AppService? apps = null, AppAuthClients? clients = null)
    : Endpoint<RotateAppAuthClientRequest, IResult>
{
    public override void Configure()
    {
        Post(AppAuthEndpointSupport.Client + "/rotate-secret");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Rotate app sign-in client secret");
        Description("Issues a new client secret. The previous secret stops working at once, or after graceSeconds (up to 7 days)." + " Requires auth:clients:manage, fn:deploy or admin for API keys.");
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
        Produces<AppAuthClientSecret>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    public override ValueTask<IResult> HandleAsync(RotateAppAuthClientRequest request, CancellationToken cancellationToken) =>
        AppAuthEndpointSupport.RunAsync(HttpContext, auth, apps, clients, async (key, service) =>
            await service.RotateAsync(key, DatabaseAccess.RouteValue(HttpContext, "clientId"), request, cancellationToken) switch
            {
                AppAuthClientSecret rotated => await AppAuthEndpointSupport.AuditAsync(HttpContext, audit, key,
                    AuditActions.AppAuthClientRotated, AuditTargets.AppAuthClient, rotated.Client.Id, rotated),
                HostingError error => AppEndpointSupport.Error(error),
            }, cancellationToken);
}

public sealed class DeleteAppAuthClientEndpoint(RequestAuth auth, AuditStore audit, AppService? apps = null, AppAuthClients? clients = null)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete(AppAuthEndpointSupport.Client);
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Delete app sign-in client");
        Description("Deletes the client and revokes every code and token issued to it." + " Requires auth:clients:manage, fn:deploy or admin for API keys.");
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
        Produces<DeletedAppAuthClientResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        AppAuthEndpointSupport.RunAsync(HttpContext, auth, apps, clients, async (key, service) =>
        {
            var id = DatabaseAccess.RouteValue(HttpContext, "clientId");
            return await service.DeleteAsync(key, id, cancellationToken) switch
            {
                HostingSuccess => await AppAuthEndpointSupport.AuditAsync(HttpContext, audit, key,
                    AuditActions.AppAuthClientDeleted, AuditTargets.AppAuthClient, id, new DeletedAppAuthClientResponse(id)),
                HostingError error => AppEndpointSupport.Error(error),
            };
        }, cancellationToken);
}
