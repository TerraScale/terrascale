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
    public const int MaxBatchMessages = 250;

    public static string Queue(HttpContext context) => DatabaseAccess.RouteValue(context, "queue");

    public static async ValueTask<QueueAccess> AuthorizeAsync(DatabaseAccess access, HttpContext context, CancellationToken cancellationToken)
    {
        ReadCacheHeaders.ApplyNoStore(context.Response);
        var outcome = await access.AuthorizeAsync(context, cancellationToken);
        return outcome switch
        {
            AccessDenied denied => new QueueAccess(null, Denied(denied)),
            AuthorizedDatabase db when context.Features.Get<LocalQueueOwner>() is { } owner
                && owner.ProjectId == db.Project.Id && owner.DatabaseId == db.Database.Id => new QueueAccess(db, null),
            AuthorizedDatabase => new QueueAccess(null, QueueAuthority.Unavailable()),
        };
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
            action == "extend" ? request.VisibilitySeconds : null);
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
        writer.WriteEndObject();
    }

    public static IResult Ok<T>(T value) => Results.Json(value, ServerJson.Options);

    public static IResult Failure(QueueFailure failure) =>
        RequestAuth.ErrorResult(failure.Status, failure.Code, failure.Message);

    public static IResult Result(QueueOutcome outcome, Func<QueueOutcome, IResult?> success) =>
        outcome switch
        {
            QueueFailure failure => Failure(failure),
            StorageFailure storage => RequestAuth.MapEngineError(storage),
            QueueList or QueueStats or QueueSent or QueueReceived or QueueDead or QueueMutation => success(outcome) ?? Unexpected(),
        };

    public static IResult Unexpected() =>
        RequestAuth.ErrorResult(StatusCodes.Status500InternalServerError, "internal_error", "The queue returned an unexpected result.");

    public static bool TryToSend(QueueSendRequest? request, out QueueSend send, out string error)
    {
        if (request is null || (request.RawBodyUtf8.IsEmpty && request.Body.ValueKind == System.Text.Json.JsonValueKind.Undefined))
        {
            send = null!;
            error = "Each message needs a body; send any JSON value, including null.";
            return false;
        }

        send = new QueueSend(request.Body, request.DelayMs, request.DeliverAt, request.DeduplicationId, request.Group, request.RawBodyUtf8);
        error = string.Empty;
        return true;
    }

    public static void Work(HttpContext context, long read = 0, long written = 0) =>
        context.Features.Set(new Analytics.DocumentWork(RowsRead: read, RowsWritten: written));
}

internal readonly record struct QueueAccess(AuthorizedDatabase? Database, IResult? Error);
