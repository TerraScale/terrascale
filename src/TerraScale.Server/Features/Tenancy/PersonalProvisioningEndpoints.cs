using System.Globalization;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Tenancy;

public sealed record PersonalDatabaseNameQuery(string? Name = null, string? Environment = null, string? Service = null);

public sealed record ProvisioningIssueQuery(int? Limit = null, string? Cursor = null);

public sealed class GetPersonalDatabaseEndpoint(RequestAuth auth, PersonalProvisioning provisioning) : Endpoint<PersonalDatabaseNameQuery, IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/apps/{app}/users/{userId}/database");
        AuthenticateInHandler();
        Tags("Tenancy");
        Summary("Find a hosted user's personal database");
        Description("Returns the personal database reserved for a hosted app user. name (default main), environment (default production) and service (default app) select one of the person tenant type's default databases. Returns 409 personal_databases_disabled when the project has not turned on personal databases, personal_database_blocked when provisioning needs a project or plan change, and personal_database_pending with Retry-After while provisioning is still running. Returns 404 when no personal database is known for this user. Requires a project admin session or an admin API key.");
        Produces<DatabaseInfo>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    public override async ValueTask<IResult> HandleAsync(PersonalDatabaseNameQuery request, CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers.CacheControl = "no-store";
        var access = await auth.AuthorizeProjectAsync(HttpContext, TenancyHttp.ProjectId(HttpContext), cancellationToken);
        return access switch
        {
            AccessDenied denied => TenancyHttp.Denied(denied),
            AuthorizedProjectAccess granted => await FindAsync(granted.Project, request, cancellationToken),
        };
    }

    private async ValueTask<IResult> FindAsync(ProjectInfo project, PersonalDatabaseNameQuery request, CancellationToken cancellationToken)
    {
        var query = new PersonalDatabaseQuery(
            DatabaseAccess.RouteValue(HttpContext, "app"),
            DatabaseAccess.RouteValue(HttpContext, "userId"),
            request.Name,
            request.Environment,
            request.Service);
        return await provisioning.GetDatabaseAsync(project, query, cancellationToken) switch
        {
            DatabaseInfo database => TenancyHttp.Ok(database),
            PersonalDatabasesDisabled disabled => PersonalProvisioningHttp.Conflict("personal_databases_disabled", disabled.Message),
            PersonalDatabaseBlocked blocked => PersonalProvisioningHttp.Conflict("personal_database_blocked", blocked.Message),
            PersonalDatabasePending pending => PersonalProvisioningHttp.Pending(HttpContext, pending),
            SystemNotFound notFound => PersonalProvisioningHttp.NotFound("personal_database_not_found", notFound.Message),
            SystemValidation invalid => TenancyHttp.Invalid(invalid),
            SystemStorageError error => TenancyHttp.Storage(error),
        };
    }
}

public sealed class ListProvisioningIssuesEndpoint(RequestAuth auth, PersonalProvisioning provisioning) : Endpoint<ProvisioningIssueQuery, IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/tenancy/issues");
        AuthenticateInHandler();
        Tags("Tenancy");
        Summary("List personal database provisioning issues");
        Description("Lists personal tenants whose databases are still pending, retrying or blocked, with a safe reason, the attempt count and the next scheduled attempt. limit (1-200, default 50) with the opaque nextCursor pages through the list. Requires a project admin session or an admin API key.");
        Produces<ProvisioningIssuePage>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
    }

    public override async ValueTask<IResult> HandleAsync(ProvisioningIssueQuery request, CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers.CacheControl = "no-store";
        var access = await auth.AuthorizeProjectAsync(HttpContext, TenancyHttp.ProjectId(HttpContext), cancellationToken);
        return access switch
        {
            AccessDenied denied => TenancyHttp.Denied(denied),
            AuthorizedProjectAccess granted => await provisioning.ListIssuesAsync(granted.Project.Id, request.Limit, request.Cursor, cancellationToken) switch
            {
                ProvisioningIssuePage page => TenancyHttp.Ok(page),
                SystemValidation invalid => TenancyHttp.Invalid(invalid),
                SystemStorageError error => TenancyHttp.Storage(error),
            },
        };
    }
}

public sealed class RetryProvisioningIssueEndpoint(RequestAuth auth, PersonalProvisioning provisioning) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/tenancy/issues/{issueId}/retry");
        AuthenticateInHandler();
        Tags("Tenancy");
        Summary("Retry personal database provisioning");
        Description("Schedules an existing provisioning issue to run again now and returns it. Repeating the request while the retry is queued changes nothing. Unknown issues return 404. Requires a project admin session or an admin API key.");
        Produces<ProvisioningIssue>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        HttpContext.Response.Headers.CacheControl = "no-store";
        var access = await auth.AuthorizeProjectAsync(HttpContext, TenancyHttp.ProjectId(HttpContext), cancellationToken);
        return access switch
        {
            AccessDenied denied => TenancyHttp.Denied(denied),
            AuthorizedProjectAccess granted => await provisioning.RetryAsync(
                    granted.Project.Id,
                    DatabaseAccess.RouteValue(HttpContext, "issueId"),
                    cancellationToken) switch
            {
                ProvisioningIssue issue => TenancyHttp.Ok(issue),
                SystemNotFound notFound => PersonalProvisioningHttp.NotFound("provisioning_issue_not_found", notFound.Message),
                SystemStorageError error => TenancyHttp.Storage(error),
            },
        };
    }
}

internal static class PersonalProvisioningHttp
{
    internal static IResult Conflict(string code, string message) =>
        RequestAuth.ErrorResult(StatusCodes.Status409Conflict, code, message);

    internal static IResult NotFound(string code, string message) =>
        RequestAuth.ErrorResult(StatusCodes.Status404NotFound, code, message);

    internal static IResult Pending(HttpContext context, PersonalDatabasePending pending)
    {
        var seconds = Math.Max(1, (int)Math.Ceiling(pending.RetryAfter.TotalSeconds));
        context.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
        return Conflict("personal_database_pending", pending.Message);
    }
}
