using TerraScale.Server.Features.Databases.SchemaVersions;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed partial class TenantDatabaseActivation(
    SchemaRolloutService rollouts,
    SchemaTemplateStore templates,
    ILogger<TenantDatabaseActivation> logger)
{
    public const string FailedCode = "schema_activation_failed";

    public ValueTask<AccessDenied?> PrepareAsync(HttpContext context, AuthorizedDatabase database, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var info = database.Database;
        if (info.IsPlatform || PlatformIdentity.IsProtectedDatabase(info.ProjectId, info.Name))
        {
            return ValueTask.FromResult<AccessDenied?>(null);
        }

        var ensured = rollouts.EnsureBeforeWriteAsync(info, cancellationToken);
        return ensured.IsCompletedSuccessfully
            ? ValueTask.FromResult(Decide(context, ensured.Result))
            : DecideSlowAsync(context, ensured);
    }

    public async ValueTask ForgetAsync(DatabaseInfo database, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(database);
        rollouts.ForgetDatabase(database);
        var removed = await templates.DeleteRecordsAsync(database.ProjectId, database.Id, cancellationToken);
        if (removed is SchemaVersionStorageFailure failure)
        {
            LogForgetFailed(logger, database.Name, failure.Message);
        }
    }

    private async ValueTask<AccessDenied?> DecideSlowAsync(HttpContext context, ValueTask<EnsureSchemaTemplateOutcome> pending) =>
        Decide(context, await pending);

    private AccessDenied? Decide(HttpContext context, EnsureSchemaTemplateOutcome outcome) =>
        outcome switch
        {
            SchemaTemplateNotBound => null,
            SchemaTemplateCurrent => null,
            SchemaTemplateApplied => null,
            SchemaTemplateBlocked blocked => new AccessDenied(
                StatusCodes.Status409Conflict,
                new ApiError("schema_activation_blocked",
                    $"Review schema template '{blocked.Template}' version {blocked.Version} before writing to '{blocked.Database}'.")),
            SchemaTemplateFailed failed => Deny(context, failed),
        };

    private AccessDenied Deny(HttpContext context, SchemaTemplateFailed failed)
    {
        LogActivationFailed(logger, failed.Database, failed.Template, failed.Version, failed.Message);
        context.Response.Headers.RetryAfter = "1";
        var target = failed.Template.Length > 0
            ? $"schema template '{failed.Template}' version {failed.Version}"
            : "its schema template";
        return new AccessDenied(
            StatusCodes.Status503ServiceUnavailable,
            new ApiError(FailedCode, $"Database '{failed.Database}' could not apply {target} before this write: {failed.Message} Nothing was written. Retry the request."));
    }

    [LoggerMessage(EventId = 8410, Level = LogLevel.Warning, Message = "Database {Database} could not activate schema template {Template} v{Version} before a write: {Reason}")]
    private static partial void LogActivationFailed(ILogger logger, string database, string template, int version, string reason);

    [LoggerMessage(EventId = 8411, Level = LogLevel.Warning, Message = "Schema rollout records for deleted database {Database} could not be removed: {Reason}")]
    private static partial void LogForgetFailed(ILogger logger, string database, string reason);
}
