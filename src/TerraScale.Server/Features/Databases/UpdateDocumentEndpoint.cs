using System.Text.Json;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class UpdateDocumentEndpoint(DatabaseAccess dbAccess, DocumentEngine engine, CloudflarePurgeQueue purgeQueue, ReplicationCoordinator coordinator) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Patch("/projects/{projectId}/databases/{database}/collections/{collection}/documents/{id}");
        Alias("/databases/{database}/collections/{collection}/documents/{id}");
        AuthenticateInHandler();
        Tags("Documents");
        Summary("Update document");
        Description("Partially updates a document by id with the fields in the body. Optionally supply one version via If-Match or expectedUpdatedAt. Requires the write scope for API keys.");
        Accepts<JsonElement>("application/json");
        Produces<StoredDocument>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status412PreconditionFailed);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var collection = DatabaseAccess.RouteValue(HttpContext, "collection");
        var id = DatabaseAccess.RouteValue(HttpContext, "id");
        var access = await dbAccess.AuthorizeAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedDatabase db => Preconditions.ReadExpectedVersion(HttpContext) switch
            {
                DocumentQueryInvalid invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", invalid.Message),
                DocumentPrecondition condition => await ReadAndUpdateAsync(db, collection, id, condition, cancellationToken),
            },
        };
    }

    private async ValueTask<IResult> ReadAndUpdateAsync(AuthorizedDatabase db, string collection, string id, DocumentPrecondition condition, CancellationToken cancellationToken)
    {
        var bodyOutcome = await DirectJson.ReadJsonBodyUtf8Async(HttpContext, cancellationToken);
        return bodyOutcome switch
        {
            IResult error => error,
            PooledUtf8Body body => await UpdateBodyAsync(db, collection, id, body, condition, cancellationToken),
        };
    }

    private async ValueTask<IResult> UpdateBodyAsync(AuthorizedDatabase db, string collection, string id, PooledUtf8Body body, DocumentPrecondition condition, CancellationToken cancellationToken)
    {
        using (body)
        {
            if (condition.ExpectedUpdatedAt is null && !PlatformIdentity.IsSystemDatabase(db.Project.Id, db.Database.Name))
            {
                var commit = coordinator.BeginCommitScope();
                var fast = await engine.UpdateDocumentUtf8WithBookmarkAsync(db.EngineKey, collection, id, body.Memory, partial: true, cancellationToken);
                var bookmark = fast.FormattedBookmark ?? (fast.HasBookmark ? fast.Bookmark.Format() : null);
                if (bookmark is null && fast.Outcome is StoredDocument && ReplicationCoordinator.IsReplicableDatabaseKey(db.EngineKey))
                {
                    var own = await engine.FindWriteBookmarkAsync(db.EngineKey, collection, id, cancellationToken) ?? commit.Resolve(db.EngineKey);
                    bookmark = own?.Format();
                }

                return MapWriteOutcome(db, collection, fast.Outcome, bookmark);
            }

            JsonDocument parsed;
            try
            {
                parsed = JsonDocument.Parse(body.Memory);
            }
            catch (JsonException)
            {
                return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", "The JSON request body is invalid.");
            }

            using (parsed)
            {
                return await UpdateParsedAsync(db, collection, id, parsed.RootElement, condition, cancellationToken);
            }
        }
    }

    private async ValueTask<IResult> UpdateParsedAsync(AuthorizedDatabase db, string collection, string id, JsonElement payload, DocumentPrecondition condition, CancellationToken cancellationToken)
    {
        if (PlatformGuards.CheckDocumentUpdate(db, collection, id, payload, partial: true) is { } blocked)
        {
            return blocked;
        }

        var dbKey = db.EngineKey;
        var commit = coordinator.BeginCommitScope();
        if (condition.ExpectedUpdatedAt is { } expected)
        {
            var conditional = await engine.UpdateDocumentConditionalAsync(dbKey, collection, id, payload, partial: true, expected, cancellationToken);
            return conditional switch
            {
                StoredDocument doc => Updated(db, collection, doc, commit.Resolve(dbKey)?.Format()),
                CollectionNotFound nf => RequestAuth.MapEngineError(nf),
                DocumentNotFound dnf => RequestAuth.MapEngineError(dnf),
                PreconditionFailed pf => Preconditions.Failed(pf),
                EngineValidationFailure v => RequestAuth.MapEngineError(v),
                UniqueConstraintFailure u => RequestAuth.MapEngineError(u),
                ForeignKeyFailure fk => RequestAuth.MapEngineError(fk),
                StorageFailure s => RequestAuth.MapEngineError(s),
            };
        }

        var res = await engine.UpdateDocumentAsync(dbKey, collection, id, payload, partial: true, cancellationToken);
        return MapWriteOutcome(db, collection, res, commit.Resolve(dbKey)?.Format());
    }

    private IResult MapWriteOutcome(AuthorizedDatabase db, string collection, WriteDocumentOutcome res, string? formattedBookmark) => res switch
    {
        StoredDocument doc => Updated(db, collection, doc, formattedBookmark),
        CollectionNotFound nf => RequestAuth.MapEngineError(nf),
        DocumentNotFound dnf => RequestAuth.MapEngineError(dnf),
        EngineValidationFailure v => RequestAuth.MapEngineError(v),
        UniqueConstraintFailure u => RequestAuth.MapEngineError(u),
        ForeignKeyFailure fk => RequestAuth.MapEngineError(fk),
        StorageFailure s => RequestAuth.MapEngineError(s),
    };

    private IResult Updated(AuthorizedDatabase db, string collection, StoredDocument doc, string? formattedBookmark)
    {
        if (formattedBookmark is not null && ReplicationCoordinator.IsReplicableDatabaseKey(db.EngineKey))
        {
            HttpContext.Response.Headers[ReplicationBookmarkMiddleware.BookmarkHeader] = formattedBookmark;
        }

        ParsedDatabaseRouteFeature.RecordDocumentWork(HttpContext, rowsWritten: 1);
        purgeQueue.EnqueueDocument(db.Project.Id, db.Database.Name, collection, doc.Id);
        return DirectJson.Document(doc);
    }
}
