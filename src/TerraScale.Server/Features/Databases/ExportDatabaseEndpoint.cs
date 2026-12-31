using System.Buffers;
using System.Buffers.Text;
using System.ComponentModel;
using System.Text;
using System.Text.Json;
using Microsoft.Net.Http.Headers;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Server.Features.Queues;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed record ExportDatabaseRequest(
    [property: Description("Maximum documents in this response, 1-50000, default 50000.")] int? Limit = null,
    [property: Description("The nextCursor of the last line of the export before this one.")] string? Cursor = null,
    [property: Description("Set true to include queue settings, messages (waiting, delayed, dead; in-flight exported as waiting without leases) and valid deduplication keys on the final page, read from the same snapshot.")] bool? IncludeQueues = null);

public readonly union ExportCursorOutcome(DatabaseExportPosition, DocumentQueryInvalid);

public sealed class ExportDatabaseEndpoint(DatabaseAccess dbAccess, DocumentEngine engine, TenantReadView reads, QueueAuthority authority) : Endpoint<ExportDatabaseRequest, IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/databases/{database}/export");
        Alias("/databases/{database}/export");
        AuthenticateInHandler();
        Tags("Documents");
        Summary("Export database");
        Description($"Streams the documents of every collection as application/x-ndjson, read at one moment. Each line is a StoredDocument with its collection in front: {{\"collection\", \"id\", \"createdAt\", \"updatedAt\", \"data\"}}. Lines are ordered by collection name, then by id. When includeQueues=true, the final page also streams queue, queueMessage (with in-flight messages exported as waiting without leases) and queueDedup lines from the same snapshot. The last line is {{\"end\": true, \"documents\": n}}; a response without it is incomplete. When it also has nextCursor, send that as cursor for the next documents, which are read at a later moment. A response holds 1-{DocumentEngine.MaxExportLimit} documents. Requires the read scope or the viewer role.");
        Produces<string>(StatusCodes.Status200OK, CollectionExportFormat.NdjsonContentType);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status404NotFound);
    }

    public override async ValueTask<IResult> HandleAsync(ExportDatabaseRequest request, CancellationToken cancellationToken)
    {
        var access = await dbAccess.AuthorizeAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedDatabase db => await ExportAsync(db, request, cancellationToken),
        };
    }

    private async ValueTask<IResult> ExportAsync(AuthorizedDatabase db, ExportDatabaseRequest request, CancellationToken cancellationToken)
    {
        var limit = request.Limit ?? DocumentEngine.MaxExportLimit;
        if (limit is < 1 or > DocumentEngine.MaxExportLimit)
        {
            return Invalid($"limit must be between 1 and {DocumentEngine.MaxExportLimit}.");
        }

        DatabaseExportPosition? after = null;
        if (request.Cursor is { } cursor)
        {
            switch (ReadCursor(cursor))
            {
                case DocumentQueryInvalid invalid:
                    return Invalid(invalid.Message);
                case DatabaseExportPosition position:
                    after = position;
                    break;
            }
        }

        var includeQueues = request.IncludeQueues == true;
        return await OpenExportAsync(HttpContext, db, engine, reads, authority, after, limit, includeQueues, false, cancellationToken);
    }

    internal static async ValueTask<IResult> OpenExportAsync(
        HttpContext context,
        AuthorizedDatabase db,
        DocumentEngine engine,
        TenantReadView reads,
        QueueAuthority authority,
        DatabaseExportPosition? after,
        int limit,
        bool includeQueues,
        bool queuesOnly,
        CancellationToken cancellationToken)
    {
        if (includeQueues && !db.Database.IsPlatform && !PlatformIdentity.IsProtectedDatabase(db.Project.Id, db.Database.Name)
            && await authority.ForwardAsync(context, db.Database, null, cancellationToken) is { } forwarded)
        {
            return forwarded;
        }

        return await reads.ResolveAsync(db.Database, db.EngineKey, cancellationToken) switch
        {
            ApiServiceUnavailable unavailable => unavailable,
            LiveDatabaseRead => new DatabaseExportResult(engine, db.EngineKey, db.Database.Name, after, limit, includeQueues, includeQueues ? authority : null, db.Project.Id, db.Database.Id, queuesOnly),
            TemplateDatabaseRead => new DatabaseExportResult(null, db.EngineKey, db.Database.Name, after, limit, includeQueues, queuesOnly: queuesOnly),
        };
    }

    private static IResult Invalid(string message) =>
        RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", message);

    private static ExportCursorOutcome ReadCursor(string cursor)
    {
        if (cursor.Length is > 0 and <= 400 && Base64Url.IsValid(cursor)
            && Encoding.UTF8.GetString(Base64Url.DecodeFromChars(cursor)).Split('/') is [var collection, var id]
            && Identifiers.IsValidName(collection)
            && Identifiers.IsValidDocumentId(id))
        {
            return new DatabaseExportPosition(collection, id);
        }

        return new DocumentQueryInvalid("cursor must be the nextCursor of an export of this database.");
    }

    internal static string WriteCursor(DatabaseExportPosition position) =>
        Base64Url.EncodeToString(Encoding.UTF8.GetBytes($"{position.Collection}/{position.Id}"));
}

public sealed class ExportQueuesEndpoint(DatabaseAccess dbAccess, DocumentEngine engine, TenantReadView reads, QueueAuthority authority) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/databases/{database}/export/queues");
        Alias("/databases/{database}/export/queues");
        AuthenticateInHandler();
        Tags(QueueEndpointSupport.Tag);
        Summary("Export queues");
        Description("Streams queue settings, messages and valid deduplication keys as NDJSON without collection documents. In-flight messages become waiting messages without leases. Check for the final end record before importing. Requires the read scope or viewer role.");
        Produces<string>(StatusCodes.Status200OK, CollectionExportFormat.NdjsonContentType);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        await dbAccess.AuthorizeAsync(HttpContext, cancellationToken) switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedDatabase db => await ExportDatabaseEndpoint.OpenExportAsync(HttpContext, db, engine, reads, authority, null, DocumentEngine.MaxExportLimit, true, true, cancellationToken),
        };
}

public sealed partial class DatabaseExportResult(
    DocumentEngine? engine,
    string databaseKey,
    string database,
    DatabaseExportPosition? after,
    int limit,
    bool includeQueues = false,
    QueueAuthority? authority = null,
    string projectId = "",
    string databaseId = "",
    bool queuesOnly = false) : IResult
{
    public async Task ExecuteAsync(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        var response = httpContext.Response;
        using var scope = authority is not null ? authority.EnterScope(projectId, databaseId) : default;
        using var queueOp = authority is not null ? authority.EnterOperation() : new QueueOpHandle(null, string.Empty, 0, 0, Allowed: true);
        if (authority is not null && !queueOp.Allowed)
        {
            await authority.UnavailableWithRetry(httpContext).ExecuteAsync(httpContext);
            return;
        }

        response.StatusCode = StatusCodes.Status200OK;
        response.ContentType = CollectionExportFormat.Ndjson.ContentType;
        response.Headers.CacheControl = "no-store";
        response.Headers[HeaderNames.XContentTypeOptions] = "nosniff";
        var disposition = new ContentDispositionHeaderValue("attachment");
        disposition.SetHttpFileName(queuesOnly ? $"{database}.queues.ndjson" : $"{database}.ndjson");
        response.Headers.ContentDisposition = disposition.ToString();

        DatabaseExportOutcome outcome = engine is null
            ? new DatabaseExported(0, null)
            : queuesOnly
                ? await engine.ExportQueuesAsync(databaseKey, response.BodyWriter, httpContext.RequestAborted)
                : await engine.ExportDatabaseAsync(databaseKey, after, limit, response.BodyWriter, includeQueues, httpContext.RequestAborted);
        switch (outcome)
        {
            case DatabaseExported done:
                WriteEnd(response.BodyWriter, done, includeQueues);
                await response.BodyWriter.FlushAsync(httpContext.RequestAborted);
                return;
            case StorageFailure failure when !response.HasStarted:
                response.Headers.Remove(HeaderNames.ContentDisposition);
                await RequestAuth.MapEngineError(failure).ExecuteAsync(httpContext);
                return;
            case StorageFailure failure:
                if (httpContext.RequestServices.GetService<ILoggerFactory>()?.CreateLogger("TerraScale.Server.Export") is { } logger)
                {
                    LogExportAborted(logger, httpContext.TraceIdentifier, failure.Detail);
                }

                httpContext.Abort();
                return;
        }
    }

    private static void WriteEnd(IBufferWriter<byte> destination, DatabaseExported done, bool includeQueues)
    {
        using (var writer = new Utf8JsonWriter(destination))
        {
            writer.WriteStartObject();
            writer.WriteBoolean("end"u8, true);
            writer.WriteNumber("documents"u8, done.Count);
            if (done.Next is { } next)
            {
                writer.WriteString("nextCursor"u8, ExportDatabaseEndpoint.WriteCursor(next));
            }
            else if (includeQueues)
            {
                writer.WriteNumber("queues"u8, done.Queues);
                writer.WriteNumber("queueMessages"u8, done.QueueMessages);
                writer.WriteNumber("queueDedupKeys"u8, done.QueueDedupKeys);
            }

            writer.WriteEndObject();
        }

        destination.Write("\n"u8);
    }

    [LoggerMessage(EventId = 5111, Level = LogLevel.Error, Message = "Export of a database aborted mid-stream (requestId {RequestId}): {Detail}")]
    private static partial void LogExportAborted(ILogger logger, string requestId, string detail);
}
