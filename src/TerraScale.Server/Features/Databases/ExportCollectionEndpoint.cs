using System.ComponentModel;
using TerraScale.Endpoints;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed record ExportCollectionRequest(
    [property: Description("ndjson (default, one StoredDocument JSON object per line) or json (a single JSON array of StoredDocument).")] string? Format = null,
    [property: Description(DocumentQueryDocs.Where)] string? Where = null,
    [property: Description(DocumentQueryDocs.Sort + " Defaults to createdAt,id order.")] string? Sort = null,
    [property: Description(DocumentQueryDocs.Select)] string? Select = null,
    [property: Description("Maximum documents to export, 1-50000, default 10000.")] int? Limit = null);

public readonly record struct ExportPlan(CollectionExportFormat Format, QueryRequest Query, int Limit);

public readonly union ExportPlanOutcome(ExportPlan, DocumentQueryInvalid);

public sealed class ExportCollectionEndpoint(DatabaseAccess dbAccess, DocumentEngine engine) : Endpoint<ExportCollectionRequest, IResult>
{
    public const int DefaultLimit = 10_000;

    public const int MaxLimit = 50_000;

    public const int PageSize = 500;

    public override void Configure()
    {
        Get("/projects/{projectId}/databases/{database}/collections/{collection}/export");
        Alias("/databases/{database}/collections/{collection}/export");
        AuthenticateInHandler();
        Tags("Documents");
        Summary("Export documents");
        Description($"Streams matching documents as a download in pages of {PageSize}, so memory stays flat for large exports. format=ndjson (default) writes application/x-ndjson with one StoredDocument per line; format=json writes one JSON array. Accepts the same where/sort/select shorthand as list documents and a limit of 1-{MaxLimit} (default {DefaultLimit}). The response carries Content-Disposition: attachment; filename=\"{{collection}}.ndjson|json\" and Cache-Control: no-store. Requires the read scope or the viewer role.");
        Produces<string>(StatusCodes.Status200OK, CollectionExportFormat.NdjsonContentType);
        Produces<IReadOnlyList<StoredDocument>>(StatusCodes.Status200OK, CollectionExportFormat.JsonContentType);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status404NotFound);
    }

    public override async ValueTask<IResult> HandleAsync(ExportCollectionRequest request, CancellationToken cancellationToken)
    {
        var collection = DatabaseAccess.RouteValue(HttpContext, "collection");
        var access = await dbAccess.AuthorizeAsync(HttpContext, cancellationToken);
        return access switch
        {
            AccessDenied denied => RequestAuth.ErrorResult(denied.StatusCode, denied.Error.Code, denied.Error.Message),
            AuthorizedDatabase db => Plan(request) switch
            {
                DocumentQueryInvalid invalid => RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "validation_error", invalid.Message),
                ExportPlan plan => await StartAsync(db.EngineKey, collection, plan, cancellationToken),
            },
        };
    }

    public static ExportPlanOutcome Plan(ExportCollectionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (CollectionExportFormat.Parse(request.Format) is not { } format)
        {
            return new DocumentQueryInvalid("format must be ndjson or json.");
        }

        var limit = request.Limit ?? DefaultLimit;
        if (limit is < 1 or > MaxLimit)
        {
            return new DocumentQueryInvalid($"limit must be between 1 and {MaxLimit}.");
        }

        var parsed = DocumentQueryStringParser.ParseQuery(new ListDocumentsRequest(Where: request.Where, Sort: request.Sort, Select: request.Select));
        return parsed switch
        {
            DocumentQueryInvalid invalid => invalid,
            QueryRequest query => new ExportPlan(format, query with { Limit = Math.Min(PageSize, limit), IncludeTotal = false }, limit),
        };
    }

    private async ValueTask<IResult> StartAsync(string dbKey, string collection, ExportPlan plan, CancellationToken cancellationToken)
    {
        var first = await engine.QueryAsync(dbKey, collection, plan.Query, cancellationToken);
        return first switch
        {
            QueryResponse page => new CollectionExportResult(engine, dbKey, collection, plan, page),
            CollectionNotFound nf => RequestAuth.MapEngineError(nf),
            EngineValidationFailure v => RequestAuth.MapEngineError(v),
            StorageFailure s => RequestAuth.MapEngineError(s),
        };
    }
}
