using TerraScale.Engine;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public static class Preconditions
{
    public static string? ReadExpectedVersion(HttpContext context)
    {
        var query = context.Request.Query["expectedUpdatedAt"].ToString();
        if (query.Length > 0)
        {
            return query;
        }

        var header = context.Request.Headers.IfMatch.ToString();
        return header.Length > 0 ? header : null;
    }

    public static IResult Failed(PreconditionFailed failed) =>
        RequestAuth.ErrorResult(
            StatusCodes.Status412PreconditionFailed,
            "precondition_failed",
            $"Document '{failed.Id}' in '{failed.Collection}' was modified; current updatedAt is {failed.CurrentUpdatedAt:O}.");
}
