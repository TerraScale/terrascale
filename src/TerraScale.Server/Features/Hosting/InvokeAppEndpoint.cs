using System.Collections.Frozen;
using System.Text;
using System.Text.RegularExpressions;
using TerraScale.Endpoints;
using TerraScale.Hosting;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting;

public sealed partial class InvokeAppEndpoint(RequestAuth auth, AuditStore audit, AppService? apps = null)
    : Endpoint<InvokeAppRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/apps/{app}/invoke");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Invoke app");
        Description("Posts to an app API as a project admin. Returns the app status and body in the response. API keys require the admin scope.");
        Produces<InvokeAppResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status502BadGateway);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(InvokeAppRequest request, CancellationToken cancellationToken)
    {
        if (apps is null)
        {
            return AppEndpointSupport.Disabled();
        }

        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken);
        return access switch
        {
            AccessDenied denied => AppEndpointSupport.Denied(denied),
            AuthorizedProjectAccess granted => await InvokeAsync(apps, granted.Project.Id, request, cancellationToken),
        };
    }

    private async ValueTask<IResult> InvokeAsync(AppService service, string projectId, InvokeAppRequest request, CancellationToken cancellationToken)
    {
        if (request.Path is not { Length: <= 256 } || !ApiPath().IsMatch(request.Path))
        {
            return AppEndpointSupport.Error(HostingError.Invalid("Use a path under /api/ of up to 256 characters with ASCII letters, digits, hyphens or underscores in each segment."));
        }
        if (request.Body is null || Encoding.UTF8.GetByteCount(request.Body) > HostingLimits.MaxRequestBytes)
        {
            return AppEndpointSupport.Error(HostingError.Invalid($"Supply a body of up to {HostingLimits.MaxRequestBytes} UTF-8 bytes."));
        }
        if (request.ExpectedVersion is not null && !AppOrigins.IsValidVersion(request.ExpectedVersion))
        {
            return AppEndpointSupport.Error(HostingError.Invalid("Expected version must be a lowercase SHA-256 digest."));
        }

        var key = new AppKey(projectId, DatabaseAccess.RouteValue(HttpContext, "app"));
        var empty = FrozenDictionary<string, string>.Empty;
        var input = new AppRequest("POST", request.Path, "", empty, empty, request.Body, IsAdmin: true);
        var result = await service.ExecuteAsync(key, input, request.ExpectedVersion, cancellationToken);
        return result switch
        {
            AppExecution { Reply: var reply, Version: var version } => await audit.RecordedAsync(
                HttpContext,
                Results.Json(new InvokeAppResponse(reply.Status, reply.Body!, reply.Format ?? "text", version), HostingJson.Options),
                key.ProjectId,
                AuditActions.AppInvoked,
                AuditTargets.App,
                key.Name),
            HostingError error => AppEndpointSupport.Error(error),
        };
    }

    [GeneratedRegex(@"\A/api/[a-zA-Z0-9_-]+(?:/[a-zA-Z0-9_-]+)*\z")]
    private static partial Regex ApiPath();
}
