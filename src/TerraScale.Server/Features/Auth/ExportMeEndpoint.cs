using TerraScale.Endpoints;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed class ExportMeEndpoint(RequestAuth auth, AccountStepUp stepUp, TimeProvider timeProvider, AccountExportBuilder exporter)
    : Endpoint<AccountStepUpRequest, IResult>
{
    public const string FileName = "terrascale-account-export.json";

    public const string ExportRoute = "/auth/me/export";

    public const string Purpose =
        "Downloads a JSON copy of the signed-in user's personal data (GDPR / LGPD): profile, sessions, linked social accounts, passkeys metadata, OAuth clients, projects with API key, database, bucket and webhook metadata, subscription and usage. Never includes password, token, key or secret hashes. Rate limited. ";

    public override void Configure()
    {
        Post(ExportRoute);
        AuthenticateInHandler();
        Tags("Auth");
        Summary("Export account data");
        Description(Purpose + "The optional JSON body is {\"password\": string?, \"code\": string?}. " + AccountStepUpHttp.Summary);
        Produces<AccountExport>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status429TooManyRequests);
        Produces<ApiError>(StatusCodes.Status500InternalServerError);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override ValueTask<IResult> HandleAsync(AccountStepUpRequest request, CancellationToken cancellationToken) =>
        AccountStepUpHttp.WithStepUpAsync(auth, stepUp, timeProvider, HttpContext, request, user => ExportAsync(HttpContext, exporter, user, cancellationToken), cancellationToken);

    internal static async ValueTask<IResult> ExportAsync(HttpContext context, AccountExportBuilder exporter, AuthenticatedUser user, CancellationToken cancellationToken)
    {
        var exported = await exporter.BuildAsync(user.UserId, RequestAuth.ExtractToken(context), cancellationToken);
        return exported switch
        {
            AccountExport document => Attachment(context, document),
            UserNotFound => AccountAccess.UserGone(),
            SystemStorageError s => AccountAccess.StorageFailure(s),
        };
    }

    private static IResult Attachment(HttpContext context, AccountExport document)
    {
        context.Response.Headers.ContentDisposition = $"attachment; filename=\"{FileName}\"";
        return Results.Json(document, ServerJson.Options);
    }
}
