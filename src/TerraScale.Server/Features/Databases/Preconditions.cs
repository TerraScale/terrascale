using TerraScale.Engine;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public readonly record struct DocumentPrecondition(string? ExpectedUpdatedAt);

public readonly union DocumentPreconditionOutcome(DocumentPrecondition, DocumentQueryInvalid);

public static class Preconditions
{
    public static DocumentPreconditionOutcome ReadExpectedVersion(HttpContext context)
    {
        var hasQuery = context.Request.Query.TryGetValue("expectedUpdatedAt", out var query);
        var hasHeader = context.Request.Headers.TryGetValue("If-Match", out var header);
        if (!hasQuery && !hasHeader)
        {
            return new DocumentPrecondition(null);
        }

        var values = hasQuery ? query : header;
        if ((hasQuery && hasHeader) || values.Count != 1 || string.IsNullOrWhiteSpace(values[0]))
        {
            return new DocumentQueryInvalid("Supply one non-empty document version using either expectedUpdatedAt or If-Match.");
        }

        return new DocumentPrecondition(values[0]);
    }

    public static IResult Failed(PreconditionFailed failed) =>
        RequestAuth.ErrorResult(
            StatusCodes.Status412PreconditionFailed,
            "precondition_failed",
            $"Document '{failed.Id}' in '{failed.Collection}' was modified; current updatedAt is {failed.CurrentUpdatedAt:O}.");
}
