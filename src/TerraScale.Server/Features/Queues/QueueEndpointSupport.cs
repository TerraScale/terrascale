using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Queues;

internal static class QueueEndpointSupport
{
    public const string Tag = "Queues";
    public const string ProjectBase = "/projects/{projectId}/databases/{database}/queues";
    public const string DatabaseBase = "/databases/{database}/queues";
    public const string ProjectTopics = "/projects/{projectId}/databases/{database}/topics";
    public const string DatabaseTopics = "/databases/{database}/topics";
    public const int MaxBatchMessages = 250;

    public static string Queue(HttpContext context) => DatabaseAccess.RouteValue(context, "queue");

    public static string Topic(HttpContext context) => DatabaseAccess.RouteValue(context, "topic");

    public static async ValueTask<QueueAccess> AuthorizeAsync(DatabaseAccess access, HttpContext context, CancellationToken cancellationToken)
    {
        ReadCacheHeaders.ApplyNoStore(context.Response);
        var outcome = await access.AuthorizeAsync(context, cancellationToken);
        return outcome switch
        {
            AccessDenied denied => new QueueAccess(null, Denied(denied)),
            AuthorizedDatabase db when context.Features.Get<LocalQueueOwner>() is { } owner
                && owner.ProjectId == db.Project.Id && owner.DatabaseId == db.Database.Id => new QueueAccess(db, null),
            AuthorizedDatabase => new QueueAccess(null, UnavailableWithRetry(context)),
        };
    }

    private static IResult UnavailableWithRetry(HttpContext context)
    {
        context.Response.Headers.RetryAfter = "2";
        return QueueAuthority.Unavailable();
    }

    public static void NoStore(HttpContext context) => ReadCacheHeaders.ApplyNoStore(context.Response);

    public static async ValueTask<IResult> SettleAsync(
        DatabaseAccess dbAccess,
        QueueService queues,
        HttpContext context,
        QueueSettleRequest request,
        string action,
        CancellationToken cancellationToken)
    {
        var access = await AuthorizeAsync(dbAccess, context, cancellationToken);
        if (access.Database is not { } db)
        {
            return access.Error!;
        }

        if (request.Id is not { Length: > 0 } id || request.Lease is not { Length: > 0 } lease)
        {
            return Invalid("id and lease are required.");
        }

        var command = new SettleQueueCommand(
            Queue(context),
            id,
            lease,
            action,
            action == "retry" ? request.DelayMs : null,
            action == "extend" ? request.VisibilitySeconds : null,
            action == "retry" ? request.Error : null);
        var outcome = await queues.ExecuteAsync(db.EngineKey, command, 0, cancellationToken);
        return Result(outcome, result => result is QueueMutation mutation ? Settled(context, mutation) : null);
    }

    private static IResult Settled(HttpContext context, QueueMutation mutation)
    {
        Work(context, written: 1);
        return DirectJson.Write(mutation, static (writer, result) =>
        {
            writer.WriteStartObject();
            writer.WriteString("id"u8, result.Id);
            if (result.ExpiresAt is { } expires) { writer.WriteString("expiresAt"u8, expires); }
            writer.WriteEndObject();
        });
    }

    public static async ValueTask<IResult?> ActivateAsync(TenantDatabaseActivation activation, HttpContext context, AuthorizedDatabase db, CancellationToken cancellationToken) =>
        await activation.PrepareAsync(context, db, cancellationToken) is { } denied ? Denied(denied) : null;

    public static async ValueTask<IResult?> TemplateAsync(TenantReadView reads, AuthorizedDatabase db, Func<IResult> empty, CancellationToken cancellationToken) =>
        await reads.ResolveAsync(db.Database, db.EngineKey, cancellationToken) switch
        {
            LiveDatabaseRead => null,
            TemplateDatabaseRead => empty(),
            ApiServiceUnavailable unavailable => unavailable,
        };

    public static IResult Denied(AccessDenied denied) =>
        RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message);

    public static IResult Invalid(string message) =>
        RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", message);

    public static void WriteReceipt(System.Text.Json.Utf8JsonWriter writer, QueueReceipt receipt)
    {
        writer.WriteStartObject();
        writer.WriteString("id"u8, receipt.Id);
        writer.WriteBoolean("duplicate"u8, receipt.Duplicate);
        if (receipt.Replaced is { } replaced) { writer.WriteString("replaced"u8, replaced); }
        writer.WriteEndObject();
    }

    public static IResult Ok<T>(T value) => Results.Json(value, ServerJson.Options);

    public static IResult Failure(QueueFailure failure, HttpContext? context = null)
    {
        if (context is not null && failure.Status == StatusCodes.Status503ServiceUnavailable && string.Equals(failure.Code, "queue_owner_unavailable", StringComparison.Ordinal))
        {
            context.Response.Headers.RetryAfter = "2";
        }
        else if (context is not null && string.Equals(failure.Code, QueueAuthority.MovingCode, StringComparison.Ordinal))
        {
            context.Response.Headers.RetryAfter = "1";
        }
        return RequestAuth.ErrorResult(failure.Status, failure.Code, failure.Message);
    }

    public static IResult Result(QueueOutcome outcome, Func<QueueOutcome, IResult?> success, HttpContext? context = null) =>
        outcome switch
        {
            QueueFailure failure => Failure(failure, context),
            StorageFailure storage => RequestAuth.MapEngineError(storage),
            QueueList or QueueStats or QueueSent or QueueReceived or QueueMessageInfo or QueueMessagesPage or QueueMutation or QueueReplayed or QueuePurged or QueueDeleted or TopicPublished or QueueTopics or QueueReleased => success(outcome) ?? Unexpected(),
        };

    public static QueueApiError MapAccessDenied(AccessDenied denied) =>
        denied.StatusCode switch
        {
            StatusCodes.Status401Unauthorized => new ApiUnauthorized(denied.Error.Message, denied.Error.Code),
            StatusCodes.Status403Forbidden => new ApiForbidden(denied.Error.Message, denied.Error.Code),
            StatusCodes.Status404NotFound => new ApiNotFound(denied.Error.Message, denied.Error.Code),
            StatusCodes.Status409Conflict => new ApiConflict(denied.Error.Message, denied.Error.Code),
            StatusCodes.Status400BadRequest => new ApiBadRequest(denied.Error.Message, denied.Error.Code),
            StatusCodes.Status503ServiceUnavailable => new ApiServiceUnavailable(denied.Error.Message, denied.Error.Code),
            _ => new ApiInternalError(denied.Error.Message, denied.Error.Code),
        };

    public static QueueApiError MapQueueFailure(QueueFailure failure) =>
        failure.Status switch
        {
            StatusCodes.Status400BadRequest => new ApiBadRequest(failure.Message, failure.Code),
            StatusCodes.Status401Unauthorized => new ApiUnauthorized(failure.Message, failure.Code),
            StatusCodes.Status403Forbidden => new ApiForbidden(failure.Message, failure.Code),
            StatusCodes.Status404NotFound => new ApiNotFound(failure.Message, failure.Code),
            StatusCodes.Status409Conflict => new ApiConflict(failure.Message, failure.Code),
            StatusCodes.Status503ServiceUnavailable => new ApiServiceUnavailable(failure.Message, failure.Code),
            _ => new ApiInternalError(failure.Message, failure.Code),
        };

    public static QueueApiError MapStorageFailure(StorageFailure storage) =>
        storage.Kind switch
        {
            StorageContended => new ApiServiceUnavailable("The database is busy with other writes; nothing was written. Retry after the Retry-After delay.", StorageFailureResult.StorageBusyCode),
            StorageNodeRetiring => new ApiServiceUnavailable(DocumentEngine.LocalWritesSealedDetail, StorageFailureResult.NodeRetiringCode),
            StorageStrongUnavailable => new ApiServiceUnavailable(DocumentEngine.StrongUnavailableDetail, Consistency.StrongAuthority.UnavailableCode),
            StorageStrongUndecided => new ApiServiceUnavailable(DocumentEngine.StrongUndecidedDetail, Consistency.StrongAuthority.UndecidedCode),
            StorageTimedOut timedOut => new ApiGatewayTimeout(
                $"The request exceeded its {(long)timedOut.Budget.TotalMilliseconds} ms time budget and was stopped; nothing was written. The same request will time out again: narrow the filter, lower the limit or the includes, or index the filtered and sorted fields.",
                StorageFailureResult.QueryTimeoutCode),
            StorageWriteTimedOut timedOut => new ApiGatewayTimeout(
                $"The write did not finish within its {(long)timedOut.Budget.TotalMilliseconds} ms write budget and was rolled back; nothing was applied. The batch is too large to apply in one transaction: split it into smaller batches with fewer or smaller documents.",
                StorageFailureResult.WriteTimeoutCode),
            StorageTransactionTimedOut timedOut => new ApiUnprocessableEntity(
                $"The transaction needed more than its {(long)timedOut.Budget.TotalMilliseconds} ms of writer time and was rolled back; nothing was applied. The same request will run out of time again: split it into smaller transactions or remove the slow operations.",
                StorageFailureResult.TransactionTimeoutCode),
            StorageFault => new ApiInternalError("A storage error occurred. Retry the request.", "storage_error"),
        };

    public static ApiServiceUnavailable OwnerUnavailable() =>
        new("The database queue owner is unavailable. Retry when it is reachable.", "queue_owner_unavailable");

    public static async ValueTask<QueueUnionAccess> AuthorizeUnionAsync(DatabaseAccess access, HttpContext context, CancellationToken cancellationToken)
    {
        ReadCacheHeaders.ApplyNoStore(context.Response);
        var outcome = await access.AuthorizeAsync(context, cancellationToken);
        return outcome switch
        {
            AccessDenied denied => new QueueUnionAccess(null, MapAccessDenied(denied)),
            AuthorizedDatabase db when context.Features.Get<LocalQueueOwner>() is { } owner
                && owner.ProjectId == db.Project.Id && owner.DatabaseId == db.Database.Id => new QueueUnionAccess(db, null),
            AuthorizedDatabase => new QueueUnionAccess(null, (QueueApiError)OwnerUnavailable(context)),
        };
    }

    private static ApiServiceUnavailable OwnerUnavailable(HttpContext context)
    {
        context.Response.Headers.RetryAfter = "2";
        return OwnerUnavailable();
    }

    public static async ValueTask<QueueApiError?> ActivateUnionAsync(TenantDatabaseActivation activation, HttpContext context, AuthorizedDatabase db, CancellationToken cancellationToken) =>
        await activation.PrepareAsync(context, db, cancellationToken) is { } denied ? MapAccessDenied(denied) : (QueueApiError?)null;

    public static ApiBadRequest BadRequest(string message, string code = "validation_error") =>
        new(message, code);

    public static bool IsValidMessageState(string? state) =>
        state is "ready" or "delayed" or "in_flight" or "dead";

    public static bool IsValidPurgeState(string? state) =>
        state is "ready" or "delayed" or "dead";

    public static bool TryParseLimit(string? raw, int defaultLimit, out int limit, out ApiBadRequest? error)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            limit = defaultLimit;
            error = null;
            return true;
        }
        if (!int.TryParse(raw.Trim(), System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            || parsed is < 1 or > 100)
        {
            limit = 0;
            error = BadRequest("limit must be an integer between 1 and 100.");
            return false;
        }
        limit = parsed;
        error = null;
        return true;
    }

    public static IResult Unexpected() =>
        RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "internal_error", "The queue returned an unexpected result.");

    public static async ValueTask<IResult?> CheckLabelsAsync(HttpContext context, AuthorizedDatabase db, Replication.FleetKeyAccess fleet)
    {
        if (fleet.Level < Replication.KeyAccessLevels.QueueLabels) { return QueueAuthority.Unavailable(); }
        return await fleet.CheckAppUpgradeAsync(context, db.Project.OwnerId).ConfigureAwait(false);
    }

    public static IResult? CheckLabel(AuthorizedDatabase db, string? tenant, Replication.FleetKeyAccess fleet)
    {
        if (tenant is null) { return null; }
        if (!Identifiers.IsValidDocumentId(tenant) || !Hosting.Queues.AppQueueFormat.IsValidTenant(tenant))
        {
            return Invalid("Supply an internal tenant ID of 1 to 128 characters.");
        }
        if (db.Database.Tenant is { } binding && !string.Equals(binding.TenantId, tenant, StringComparison.Ordinal))
        {
            return RequestAuth.ErrorResult(403, "forbidden", "The tenant label must match the database tenant.");
        }
        return fleet.Level >= Replication.KeyAccessLevels.QueueLabels ? null : QueueAuthority.Unavailable();
    }

    public static bool TryToSend(QueueSendRequest? request, out QueueSend send, out string error)
    {
        if (request is null || (request.RawBodyUtf8.IsEmpty && request.Body.ValueKind == System.Text.Json.JsonValueKind.Undefined))
        {
            send = null!;
            error = "Each message needs a body; send any JSON value, including null.";
            return false;
        }

        send = new QueueSend(request.Body, request.DelayMs, request.DeliverAt, request.DeduplicationId, request.Group, request.RawBodyUtf8)
        {
            Tenant = request.Tenant,
            Priority = request.Priority,
            ExpiresInMs = request.ExpiresInMs,
            OnDuplicate = request.OnDuplicate,
        };
        error = string.Empty;
        return true;
    }

    public static void Work(HttpContext context, long read = 0, long written = 0) =>
        context.Features.Set(new Analytics.DocumentWork(RowsRead: read, RowsWritten: written));
}

internal readonly record struct QueueAccess(AuthorizedDatabase? Database, IResult? Error);

public readonly union QueueApiError(
    ApiBadRequest,
    ApiUnauthorized,
    ApiForbidden,
    ApiNotFound,
    ApiConflict,
    ApiUnprocessableEntity,
    ApiServiceUnavailable,
    ApiInternalError,
    ApiGatewayTimeout);

internal readonly record struct QueueUnionAccess(AuthorizedDatabase? Database, QueueApiError? Error);
