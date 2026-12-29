using System.Globalization;
using TerraScale.Endpoints;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Features.Tenancy;
using TerraScale.Server.Features.Auth;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases.SchemaVersions;

public readonly union SchemaVersionAccessFailure(ApiUnauthorized, ApiForbidden, ApiNotFound, ApiInternalError);

public readonly union ListSchemaTemplatesResult(
    SchemaTemplateList,
    ApiBadRequest,
    ApiUnauthorized,
    ApiForbidden,
    ApiNotFound,
    ApiInternalError);

public readonly union CreateSchemaTemplateResult(
    SchemaTemplateInfo,
    ApiBadRequest,
    ApiConflict,
    ApiUnauthorized,
    ApiForbidden,
    ApiNotFound,
    ApiServiceUnavailable,
    ApiInternalError);

public readonly union SchemaRolloutResponse(
    SchemaRolloutResult,
    ApiBadRequest,
    ApiUnauthorized,
    ApiForbidden,
    ApiNotFound,
    ApiServiceUnavailable,
    ApiInternalError);

public static class SchemaVersionEndpointSupport
{
    public const string Tag = "Schema templates";

    public static string ProjectId(HttpContext context) =>
        context.Request.RouteValues.TryGetValue("projectId", out var value) && value?.ToString() is { } text ? text : string.Empty;

    public static SchemaVersionAccessFailure From(AccessDenied denied)
    {
        if (denied.StatusCode == StatusCodes.Status401Unauthorized)
        {
            return new ApiUnauthorized(denied.Error.Message, denied.Error.Code);
        }

        if (denied.StatusCode == StatusCodes.Status403Forbidden)
        {
            return new ApiForbidden(denied.Error.Message, denied.Error.Code);
        }

        return denied.StatusCode == StatusCodes.Status404NotFound
            ? new ApiNotFound(denied.Error.Message, denied.Error.Code)
            : new ApiInternalError(denied.Error.Message, denied.Error.Code);
    }

    public static ApiBadRequest Invalid(SchemaTemplateInvalid invalid) => new(invalid.Message, "validation_error");

    public static ApiNotFound Missing(SchemaTemplateMissing missing) => new(missing.Message, "schema_template_not_found");

    public static ApiInternalError StorageError(SchemaVersionStorageFailure failure) => new(failure.Message, "storage_error");

    public static ApiForbidden Disabled() => new("This feature is currently disabled.", "feature_disabled");

    public static ApiServiceUnavailable FeatureUnknown() => new("Feature availability could not be checked.", "feature_unavailable");
}

public sealed class ListSchemaTemplatesEndpoint(RequestAuth auth, SchemaTemplateStore templates)
    : Endpoint<PageQuery, ListSchemaTemplatesResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/schema-templates");
        Alias("/schema-templates");
        AuthenticateInHandler();
        Tags(SchemaVersionEndpointSupport.Tag);
        Summary("List schema templates");
        Description("Lists the project's published schema template versions, by name and newest version first. Page with limit and cursor. Requires an admin session or the admin scope for API keys. API keys may omit /projects/{projectId}; the project is inferred from the key.");
    }

    public override async ValueTask<ListSchemaTemplatesResult> HandleAsync(PageQuery request, CancellationToken cancellationToken)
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
            AuthorizedProjectAccess project => CursorPagination.Parse(request) switch
            {
                PageRequest page => await templates.ListAsync(project.Project.Id, page, cancellationToken) switch
                {
                    SchemaTemplateList list => list,
                    SchemaVersionStorageFailure failure => SchemaVersionEndpointSupport.StorageError(failure),
                },
                PageRequestInvalid invalid => new ApiBadRequest(invalid.Message, "validation_error"),
            },
        };
    }
}

public readonly union GetSchemaTemplateResult(SchemaTemplateInfo, ApiBadRequest, ApiUnauthorized, ApiForbidden, ApiNotFound, ApiInternalError);

public sealed class GetSchemaTemplateEndpoint(RequestAuth auth, SchemaTemplateStore templates)
    : EndpointWithoutRequest<GetSchemaTemplateResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/schema-templates/{template}/{version}");
        Alias("/schema-templates/{template}/{version}");
        AuthenticateInHandler();
        Tags(SchemaVersionEndpointSupport.Tag);
        Summary("Get a schema template version");
        Description("Returns one published schema template by name and version. Requires a project admin session or an admin API key.");
    }

    public override async ValueTask<GetSchemaTemplateResult> HandleAsync(CancellationToken cancellationToken)
    {
        var access = await auth.AuthorizeProjectAsync(HttpContext, SchemaVersionEndpointSupport.ProjectId(HttpContext), cancellationToken);
        var route = HttpContext.Request.RouteValues;
        return access switch
        {
            AccessDenied denied => SchemaVersionEndpointSupport.From(denied) switch
            {
                ApiUnauthorized unauthorized => unauthorized,
                ApiForbidden forbidden => forbidden,
                ApiNotFound notFound => notFound,
                ApiInternalError error => error,
            },
            AuthorizedProjectAccess project when int.TryParse(route["version"]?.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var version) && version > 0 =>
                await templates.GetAsync(project.Project.Id, route["template"]?.ToString() ?? string.Empty, version, cancellationToken) switch
                {
                    StoredSchemaTemplate template => template.ToInfo(),
                    SchemaTemplateMissing missing => SchemaVersionEndpointSupport.Missing(missing),
                    SchemaVersionStorageFailure failure => SchemaVersionEndpointSupport.StorageError(failure),
                },
            AuthorizedProjectAccess => new ApiBadRequest("Version must be a positive integer.", "validation_error"),
        };
    }
}

public sealed class CreateSchemaTemplateEndpoint(RequestAuth auth, TenantSchemaPublisher publisher)
    : Endpoint<SchemaTemplateRequest, CreateSchemaTemplateResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/schema-templates");
        Alias("/schema-templates");
        AuthenticateInHandler();
        Tags(SchemaVersionEndpointSupport.Tag);
        Summary("Publish schema template version");
        Description($"Publishes an immutable schema template version: 1-{SchemaTemplateValidator.MaxCollections} collections with typed fields, indexes and relationships between the template's own collections, in any order, at most {SchemaTemplateValidator.MaxDefinitionBytes / 1024} KiB. The collections a database does not have yet are created in one transaction: all of them or none. When Ref fields form a circle between different collections, the version is published with a warning: databases that already have those collections can take it, a new database cannot start from it. Publishing the same name, version and collections again returns the stored version; different collections under a published version are rejected, so publish a new version instead. Requires an admin session or the admin scope for API keys.");
    }

    public override async ValueTask<CreateSchemaTemplateResult> HandleAsync(SchemaTemplateRequest request, CancellationToken cancellationToken)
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
            AuthorizedProjectAccess project => await publisher.PublishAsync(HttpContext, project.Project, request, cancellationToken),
        };
    }
}

public sealed class SchemaRolloutEndpoint(RequestAuth auth, FeatureGateStore features, SchemaRolloutService rollouts, AuditStore audit)
    : Endpoint<SchemaRolloutRequest, SchemaRolloutResponse>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/schema-rollouts");
        Alias("/schema-rollouts");
        AuthenticateInHandler();
        Tags(SchemaVersionEndpointSupport.Tag);
        Summary("Preview or apply a schema template rollout");
        Description("Compares a published schema template version with up to 25 databases. With preview true (the default) nothing changes and databases that are not loaded are not read. With preview false, additive changes are applied: new collections, fields, indexes and relationships. Field, index, relationship and mode changes, and required fields that existing documents lack, are blocked for review. Databases that have never been written receive the template on their first write. Each database reports current, planned, applied, pending, blocked or failed; retrying skips databases already applied and finishes partial work. complete is true when the server that answered has all of the version in that database; other servers can still be receiving it, so ask each server that must have it, with preview true. Requires an admin session or the admin scope for API keys.");
    }

    public override async ValueTask<SchemaRolloutResponse> HandleAsync(SchemaRolloutRequest request, CancellationToken cancellationToken)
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
            AuthorizedProjectAccess project when request is { Preview: true } => await RunAsync(project.Project.Id, request, cancellationToken),
            AuthorizedProjectAccess project => await PlatformFeatures.CheckAsync(features, PlatformFeatures.Databases, project.Project.OwnerId, cancellationToken) switch
            {
                PlatformFeatureEnabled => await RunAsync(project.Project.Id, request, cancellationToken),
                PlatformFeatureDisabled => SchemaVersionEndpointSupport.Disabled(),
                SystemStorageError => SchemaVersionEndpointSupport.FeatureUnknown(),
            },
        };
    }

    private async ValueTask<SchemaRolloutResponse> RunAsync(string projectId, SchemaRolloutRequest request, CancellationToken cancellationToken) =>
        await rollouts.RunAsync(projectId, request, cancellationToken) switch
        {
            SchemaRolloutResult result when !request.Preview => await RecordAsync(projectId, request, result),
            SchemaRolloutResult result => result,
            SchemaTemplateInvalid invalid => SchemaVersionEndpointSupport.Invalid(invalid),
            SchemaTemplateMissing missing => SchemaVersionEndpointSupport.Missing(missing),
            SchemaVersionStorageFailure failure => SchemaVersionEndpointSupport.StorageError(failure),
        };

    private async ValueTask<SchemaRolloutResult> RecordAsync(string projectId, SchemaRolloutRequest request, SchemaRolloutResult result)
    {
        var details = AuditStore.Details(("version", request.Version.ToString(CultureInfo.InvariantCulture)));
        foreach (var group in result.Items.GroupBy(static item => item.State, StringComparer.Ordinal))
        {
            details[group.Key] = group.Count().ToString(CultureInfo.InvariantCulture);
        }

        await audit.RecordAsync(HttpContext, projectId, AuditActions.SchemaRollout, AuditTargets.SchemaTemplate, request.Template, details);
        return result;
    }
}
