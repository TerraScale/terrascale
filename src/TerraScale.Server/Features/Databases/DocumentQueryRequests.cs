using System.ComponentModel;

namespace TerraScale.Server.Features.Databases;

public static class DocumentQueryDocs
{
    public const string Where =
        "Filter as JSON. Shorthand: {\"status\":\"open\",\"views\":{\"gte\":100}}. Canonical AST: {\"op\":\"Eq\",\"field\":\"status\",\"value\":\"open\"}.";

    public const string Sort = "Comma-separated sort fields; prefix a field with '-' for descending, e.g. -createdAt,title.";

    public const string Include = "Comma-separated relations to embed in each document, e.g. author,comments.";

    public const string Select = "Comma-separated fields to return, e.g. title,views. Omit to return every field.";

    public const string Limit = "Maximum documents to return.";

    public const string Offset = "Number of matching documents to skip.";

    public const string Cursor = "Opaque nextCursor from the previous page.";

    public const string IncludeTotal = "Count every match into total (default true). Pass false for faster pages; total is then -1.";

    public const string SearchText = "Full-text search terms.";

    public const string Match = "all (default) finds documents with every word; any finds documents with at least one, those with more words first.";

    public const string Languages = "Comma-separated languages (pt, en) in which other forms of each word, such as plurals, also match.";

    public const string Scores = "Add score to every item.";

    public const string IdsOnly = "Return only id and score of each hit.";

    public const string SearchTextAlias = "Alias of q.";
}

public sealed record ListDocumentsRequest(
    [property: Description(DocumentQueryDocs.Where)] string? Where = null,
    [property: Description(DocumentQueryDocs.Sort)] string? Sort = null,
    [property: Description(DocumentQueryDocs.Include)] string? Include = null,
    [property: Description(DocumentQueryDocs.Select)] string? Select = null,
    [property: Description(DocumentQueryDocs.Limit + " 1-1000, default 50.")] int? Limit = null,
    [property: Description(DocumentQueryDocs.Offset)] int? Offset = null,
    [property: Description(DocumentQueryDocs.Cursor)] string? Cursor = null,
    [property: Description(DocumentQueryDocs.IncludeTotal)] bool? IncludeTotal = null);

public sealed record GetDocumentRequest(
    [property: Description(DocumentQueryDocs.Include)] string? Include = null,
    [property: Description(DocumentQueryDocs.Select)] string? Select = null);

public sealed record SearchDocumentsGetRequest(
    [property: Description(DocumentQueryDocs.SearchText)] string? Q = null,
    [property: Description(DocumentQueryDocs.SearchTextAlias)] string? Query = null,
    [property: Description(DocumentQueryDocs.Where)] string? Where = null,
    [property: Description(DocumentQueryDocs.Include)] string? Include = null,
    [property: Description(DocumentQueryDocs.Select)] string? Select = null,
    [property: Description(DocumentQueryDocs.Limit + " 1-200, default 20; up to 1000 with idsOnly.")] int? Limit = null,
    [property: Description(DocumentQueryDocs.Offset)] int? Offset = null,
    [property: Description(DocumentQueryDocs.IncludeTotal)] bool? IncludeTotal = null,
    [property: Description(DocumentQueryDocs.Match)] string? Match = null,
    [property: Description(DocumentQueryDocs.Languages)] string? Languages = null,
    [property: Description(DocumentQueryDocs.Scores)] bool? Scores = null,
    [property: Description(DocumentQueryDocs.IdsOnly)] bool? IdsOnly = null);

public sealed record CountDocumentsRequest(
    [property: Description(DocumentQueryDocs.Where)] string? Where = null);

public sealed record CountDocumentsResponse(long Count);
