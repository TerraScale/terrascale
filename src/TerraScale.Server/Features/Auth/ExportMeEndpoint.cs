using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class ExportMeEndpoint(RequestAuth auth, AccountExportBuilder exporter) : EndpointWithoutRequest<IResult>
{
    public const string FileName = "terrascale-account-export.json";

    public override void Configure()
    {
        Get("/auth/me/export");
        AuthenticateInHandler();
        Tags("Auth");
        Summary("Export account data");
        Description("Downloads a JSON copy of the signed-in user's personal data (GDPR / LGPD): profile, sessions, OAuth clients, projects with API key, database, bucket and webhook metadata, subscription and usage. Never includes password, token, key or secret hashes. Requires a user session. Rate limited.");
        Produces<AccountExport>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status429TooManyRequests);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken) =>
        AccountAccess.WithUserAsync(auth, HttpContext, user => ExportAsync(user, cancellationToken), cancellationToken);

    private async ValueTask<IResult> ExportAsync(AuthenticatedUser user, CancellationToken cancellationToken)
    {
        var exported = await exporter.BuildAsync(user.UserId, RequestAuth.ExtractToken(HttpContext), cancellationToken);
        return exported switch
        {
            AccountExport document => Attachment(document),
            UserNotFound => AccountAccess.UserGone(),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }

    private IResult Attachment(AccountExport document)
    {
        HttpContext.Response.Headers.ContentDisposition = $"attachment; filename=\"{FileName}\"";
        return Results.Json(document, ServerJson.Options);
    }
}
