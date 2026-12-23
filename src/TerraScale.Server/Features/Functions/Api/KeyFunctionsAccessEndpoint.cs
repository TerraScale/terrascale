using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Functions.Api;

public sealed class KeyFunctionsAccessEndpoint(FunctionsAccess access, SystemStore system, AuditStore audit) : FunctionsEndpoint(access)
{
    public const string AuditAction = "api_key.functions_access_added";

    public override void Configure()
    {
        Post("/projects/{projectId}/keys/{keyId}/functions-access");
        Document("Add Functions access to an API key", "Adds the Functions scopes that match a key's existing composites to a key created before Functions: a key with read gains functions:read, and a key with admin gains functions:invoke, deploy, logs, secrets and manage. Keys are never widened beyond that. Answers the key as GET /keys shows it. Requires the session of an Admin; API keys are refused.");
        Produces<ApiKeyInfo>();
    }

    protected override async ValueTask<IResult> RunAsync(FunctionCaller caller, CancellationToken cancellationToken)
    {
        var keyId = RouteValue("keyId");
        return await system.AddFunctionsAccessAsync(caller.ProjectId, keyId, cancellationToken) switch
        {
            ApiKeyInfo key => await audit.RecordedAsync(
                HttpContext, Json(key), caller.ProjectId, AuditAction, AuditTargets.ApiKey, key.Id,
                AuditStore.Details(("name", key.Name), ("prefix", key.Prefix))),
            SystemNotFound missing => RequestAuth.ErrorResult(StatusCodes.Status404NotFound, "not_found", missing.Message),
            SystemStorageError failure => RequestAuth.StorageErrorResult(failure.Message),
        };
    }
}
