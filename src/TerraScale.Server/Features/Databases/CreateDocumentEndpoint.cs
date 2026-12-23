using System.Text.Json;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed class CreateDocumentEndpoint(DatabaseAccess dbAccess, DocumentEngine engine, CloudflarePurgeQueue purgeQueue) : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/databases/{database}/collections/{collection}/documents");
        Alias("/databases/{database}/collections/{collection}/documents");
        AuthenticateInHandler();
        Tags("Documents");
        Summary("Create document");
        Description("Inserts one document; the body is the document and may include an id. Requires the write scope for API keys.");
        Accepts<JsonElement>("application/json");
        Produces<StoredDocument>(StatusCodes.Status201Created);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        var collection = DatabaseAccess.RouteValue(HttpContext, "collection");
        var access = await dbAccess.AuthorizeAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedDatabase db => PlatformGuards.CheckLedgerWrite(db, collection) is { } blocked
                ? blocked
                : await ReadAndInsertAsync(db, collection, cancellationToken),
        };
    }

    private async ValueTask<IResult> ReadAndInsertAsync(AuthorizedDatabase db, string collection, CancellationToken cancellationToken)
    {
        var bodyOutcome = await DirectJson.ReadJsonBodyUtf8Async(HttpContext, cancellationToken);
        return bodyOutcome switch
        {
            IResult error => error,
            PooledUtf8Body body => await InsertUtf8Async(db, collection, body, cancellationToken),
        };
    }

    private async ValueTask<IResult> InsertUtf8Async(AuthorizedDatabase db, string collection, PooledUtf8Body body, CancellationToken cancellationToken)
    {
        using (body)
        {
            var res = await engine.InsertDocumentUtf8WithBookmarkAsync(db.EngineKey, collection, body.Memory, cancellationToken: cancellationToken);
            if (res.Outcome is StoredDocument doc)
            {
                if (ReplicationCoordinator.IsReplicableDatabaseKey(db.EngineKey))
                {
                    var bookmark = res.FormattedBookmark
                        ?? (res.HasBookmark
                            ? res.Bookmark.Format()
                            : (await engine.FindWriteBookmarkAsync(db.EngineKey, collection, doc.Id, cancellationToken))?.Format()
                                ?? engine.TryGetFormattedLocalBookmark(db.EngineKey));
                    if (bookmark is not null)
                    {
                        HttpContext.Response.Headers[ReplicationBookmarkMiddleware.BookmarkHeader] = bookmark;
                    }
                }

                return Created(db, collection, doc);
            }

            return res.Outcome switch
            {
                StoredDocument => throw new InvalidOperationException(),
                CollectionNotFound nf => RequestAuth.MapEngineError(nf),
                DocumentNotFound dnf => RequestAuth.MapEngineError(dnf),
                EngineValidationFailure v => RequestAuth.MapEngineError(v),
                UniqueConstraintFailure u => RequestAuth.MapEngineError(u),
                ForeignKeyFailure fk => RequestAuth.MapEngineError(fk),
                StorageFailure s => RequestAuth.MapEngineError(s),
            };
        }
    }

    private IResult Created(AuthorizedDatabase db, string collection, StoredDocument doc)
    {
        ParsedDatabaseRouteFeature.RecordDocumentWork(HttpContext, rowsWritten: 1);
        purgeQueue.EnqueueCreatedDocument(db.Project.Id, db.Database.Name, collection);
        return DirectJson.Document(doc, StatusCodes.Status201Created);
    }
}
