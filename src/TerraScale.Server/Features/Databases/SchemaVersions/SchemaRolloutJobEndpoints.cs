using System.Globalization;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Features.Tenancy;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases.SchemaVersions;

public readonly union CreateSchemaRolloutJobResult(
    SchemaRolloutJob,
    ApiBadRequest,
    ApiUnauthorized,
    ApiForbidden,
    ApiNotFound,
    ApiServiceUnavailable,
    ApiInternalError);

public readonly union ListSchemaRolloutJobsResult(
    SchemaRolloutJobPage,
    ApiBadRequest,
    ApiUnauthorized,
    ApiForbidden,
    ApiNotFound,
    ApiInternalError);

public readonly union ControlSchemaRolloutJobResult(
    SchemaRolloutJob,
    ApiBadRequest,
    ApiConflict,
    ApiUnauthorized,
    ApiForbidden,
    ApiNotFound,
    ApiServiceUnavailable,
    ApiInternalError);

public static class SchemaRolloutJobEndpointSupport
{
    public const string JobNotFoundCode = "schema_rollout_job_not_found";
    public const string JobStateCode = "schema_rollout_job_state";

    public static ApiServiceUnavailable Unhosted(SchemaRolloutJobUnhosted unhosted) =>
        new(unhosted.Message, unhosted.Code, unhosted.Retryable ? TenantAuthority.RetryAfter : null);

    public static async ValueTask RecordAsync(
        AuditStore audit,
        HttpContext context,
        string projectId,
        StoredSchemaRolloutJob job,
        string action)
    {
        var details = AuditStore.Details(
            ("job", job.Id),
            ("action", action),
            ("version", job.Selector.Version.ToString(CultureInfo.InvariantCulture)),
            ("preview", job.Selector.Preview ? "true" : "false"));
        await audit.RecordAsync(context, projectId, AuditActions.SchemaRollout, AuditTargets.SchemaTemplate, job.Selector.Template, details);
    }
}

public sealed class CreateSchemaRolloutJobEndpoint(RequestAuth auth, FeatureGateStore features, SchemaRolloutJobs jobs, AuditStore audit)
    : Endpoint<SchemaRolloutJobRequest, CreateSchemaRolloutJobResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/schema-rollout-jobs");
        Alias("/schema-rollout-jobs");
        AuthenticateInHandler();
        Tags(SchemaVersionEndpointSupport.Tag);
        Summary("Start a schema rollout job");
        Description("Starts a background rollout of a published schema template version to every tenant database already bound to that template, optionally narrowed by environment, service, a database name prefix and the exact version databases are on now (fromVersion). Databases on a newer version are never downgraded and count as blocked. With preview true (the default) nothing changes. Jobs run once on the tenancy authority, page through databases in batches and resume after restarts without repeating completed work; sending the same selector while a matching job is open returns that job. Requires an admin session or the admin scope for API keys.");
    }

    public override async ValueTask<CreateSchemaRolloutJobResult> HandleAsync(SchemaRolloutJobRequest request, CancellationToken cancellationToken)
    {
        var access = await auth.AuthorizeProjectAsync(HttpContext, SchemaVersionEndpointSupport.ProjectId(HttpContext), cancellationToken);
        return access switch
        {
            AccessDenied denied => SchemaVersionEndpointSupport.From(denied) switch
            {
                ApiUnauthorized unauthorized => unauthorized,
                ApiForbidden forbidden => forbidden,
                ApiNotFound notFound => notFound,
                ApiInternalError error => error,
            },
            AuthorizedProjectAccess project when request is null or { Preview: true } => await CreateAsync(project.Project.Id, request, cancellationToken),
            AuthorizedProjectAccess project => await PlatformFeatures.CheckAsync(features, PlatformFeatures.Databases, project.Project.OwnerId, cancellationToken) switch
            {
                PlatformFeatureEnabled => await CreateAsync(project.Project.Id, request, cancellationToken),
                PlatformFeatureDisabled => SchemaVersionEndpointSupport.Disabled(),
                SystemStorageError => SchemaVersionEndpointSupport.FeatureUnknown(),
            },
        };
    }

    private async ValueTask<CreateSchemaRolloutJobResult> CreateAsync(string projectId, SchemaRolloutJobRequest? request, CancellationToken cancellationToken) =>
        await jobs.CreateAsync(projectId, request, cancellationToken) switch
        {
            StoredSchemaRolloutJob job => await RecordAsync(projectId, job),
            SchemaTemplateInvalid invalid => SchemaVersionEndpointSupport.Invalid(invalid),
            SchemaTemplateMissing missing => SchemaVersionEndpointSupport.Missing(missing),
            SchemaRolloutJobUnhosted unhosted => SchemaRolloutJobEndpointSupport.Unhosted(unhosted),
            SchemaVersionStorageFailure failure => SchemaVersionEndpointSupport.StorageError(failure),
        };

    private async ValueTask<SchemaRolloutJob> RecordAsync(string projectId, StoredSchemaRolloutJob job)
    {
        if (!job.Selector.Preview)
        {
            await SchemaRolloutJobEndpointSupport.RecordAsync(audit, HttpContext, projectId, job, "start");
        }

        return job.ToJob();
    }
}

public sealed class ListSchemaRolloutJobsEndpoint(RequestAuth auth, SchemaRolloutJobStore store)
    : Endpoint<PageQuery, ListSchemaRolloutJobsResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/schema-rollout-jobs");
        Alias("/schema-rollout-jobs");
        AuthenticateInHandler();
        Tags(SchemaVersionEndpointSupport.Tag);
        Summary("List schema rollout jobs");
        Description("Lists the project's schema rollout jobs, newest first, with their selector, state and per-outcome counts. Page with limit (1-100, default 50) and cursor. Requires an admin session or the admin scope for API keys.");
    }

    public override async ValueTask<ListSchemaRolloutJobsResult> HandleAsync(PageQuery request, CancellationToken cancellationToken)
    {
        var access = await auth.AuthorizeProjectAsync(HttpContext, SchemaVersionEndpointSupport.ProjectId(HttpContext), cancellationToken);
        return access switch
        {
            AccessDenied denied => SchemaVersionEndpointSupport.From(denied) switch
            {
                ApiUnauthorized unauthorized => unauthorized,
                ApiForbidden forbidden => forbidden,
                ApiNotFound notFound => notFound,
                ApiInternalError error => error,
            },
            AuthorizedProjectAccess project => await store.ListJobsAsync(project.Project.Id, request?.Limit, request?.Cursor, cancellationToken) switch
            {
                SchemaRolloutJobPage page => page,
                SchemaTemplateInvalid invalid => SchemaVersionEndpointSupport.Invalid(invalid),
                SchemaVersionStorageFailure failure => SchemaVersionEndpointSupport.StorageError(failure),
            },
        };
    }
}

public sealed class ControlSchemaRolloutJobEndpoint(RequestAuth auth, SchemaRolloutJobs jobs, AuditStore audit)
    : EndpointWithoutRequest<ControlSchemaRolloutJobResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/schema-rollout-jobs/{id}/{action}");
        Alias("/schema-rollout-jobs/{id}/{action}");
        AuthenticateInHandler();
        Tags(SchemaVersionEndpointSupport.Tag);
        Summary("Pause, resume or retry a schema rollout job");
        Description("Controls a schema rollout job with action pause, resume or retry and an empty JSON body. Pause stops after the current batch; resume continues from the last completed batch; retry revisits only databases that failed once the job has finished. Requires an admin session or the admin scope for API keys.");
    }

    public override async ValueTask<ControlSchemaRolloutJobResult> HandleAsync(CancellationToken cancellationToken)
    {
        var access = await auth.AuthorizeProjectAsync(HttpContext, SchemaVersionEndpointSupport.ProjectId(HttpContext), cancellationToken);
        var route = HttpContext.Request.RouteValues;
        var id = route["id"]?.ToString() ?? string.Empty;
        var action = route["action"]?.ToString() ?? string.Empty;
        return access switch
        {
            AccessDenied denied => SchemaVersionEndpointSupport.From(denied) switch
            {
                ApiUnauthorized unauthorized => unauthorized,
                ApiForbidden forbidden => forbidden,
                ApiNotFound notFound => notFound,
                ApiInternalError error => error,
            },
            AuthorizedProjectAccess project => await jobs.ControlAsync(project.Project.Id, id, action, cancellationToken) switch
            {
                StoredSchemaRolloutJob job => await RecordAsync(project.Project.Id, job, action),
                SchemaTemplateInvalid invalid => SchemaVersionEndpointSupport.Invalid(invalid),
                SchemaRolloutJobMissing missing => new ApiNotFound(missing.Message, SchemaRolloutJobEndpointSupport.JobNotFoundCode),
                SchemaRolloutJobRejected rejected => new ApiConflict(rejected.Message, SchemaRolloutJobEndpointSupport.JobStateCode),
                SchemaRolloutJobUnhosted unhosted => SchemaRolloutJobEndpointSupport.Unhosted(unhosted),
                SchemaVersionStorageFailure failure => SchemaVersionEndpointSupport.StorageError(failure),
            },
        };
    }

    private async ValueTask<SchemaRolloutJob> RecordAsync(string projectId, StoredSchemaRolloutJob job, string action)
    {
        await SchemaRolloutJobEndpointSupport.RecordAsync(audit, HttpContext, projectId, job, action);
        return job.ToJob();
    }
}
