using TerraScale.Endpoints;
using TerraScale.Hosting;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting;

public sealed class PutAppBlobEndpoint(RequestAuth auth, FleetKeyAccess fleet, AppReleaseService? releases = null)
    : EndpointWithoutRequest<IResult>
{
    public const long MaxBlobBytes = AppPlatformLimits.MaxAssetBundleBytes;

    public override void Configure()
    {
        Put("/projects/{projectId}/apps/{app}/blobs/{sha256}");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Upload app blob");
        Description("Streams a raw module or asset blob addressed by the lowercase SHA-256 digest of its decoded bytes. Content-Encoding: gzip is supported with bounded streaming decompression. Requires the apps:deploy scope for API keys.");
        Produces<AppBlob>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status413PayloadTooLarge);
        Produces<ApiError>(StatusCodes.Status415UnsupportedMediaType);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (releases is null)
        {
            return AppEndpointSupport.Disabled();
        }

        var access = await Abuse.AppDeploymentAccess.AuthorizeAsync(auth, HttpContext, DatabaseAccess.RouteValue(HttpContext, "app"), cancellationToken).ConfigureAwait(false);
        return access switch
        {
            AccessDenied denied => AppEndpointSupport.Denied(denied),
            AuthorizedProjectAccess when await fleet.CheckAppUpgradeAsync(HttpContext) is { } blocked => blocked,
            AuthorizedProjectAccess granted => await UploadAsync(releases, granted.Project.Id, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<IResult> UploadAsync(
        AppReleaseService service,
        string projectId,
        CancellationToken cancellationToken)
    {
        var sha256 = DatabaseAccess.RouteValue(HttpContext, "sha256");
        if (!AppOrigins.IsValidVersion(sha256))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_app", "Blob digest must be a lowercase SHA-256 string.");
        }

        if (!TryParseEncoding(HttpContext.Request.Headers.ContentEncoding, out var gzip))
        {
            return RequestAuth.ErrorResult(
                StatusCodes.Status415UnsupportedMediaType,
                "unsupported_content_encoding",
                "Only identity and gzip content encodings are supported.");
        }

        if (HttpContext.Request.ContentLength is { } contentLength && contentLength > MaxBlobBytes)
        {
            return RequestAuth.ErrorResult(
                StatusCodes.Status413PayloadTooLarge,
                "blob_too_large",
                $"The blob exceeds the maximum allowed size of {MaxBlobBytes} bytes.");
        }

        var key = new AppKey(projectId, DatabaseAccess.RouteValue(HttpContext, "app"));
        return await service.PutBlobAsync(
            key,
            sha256,
            HttpContext.Request.Body,
            MaxBlobBytes,
            gzip,
            MaxBlobBytes,
            cancellationToken).ConfigureAwait(false) switch
        {
            AppBlob blob => Results.Json(blob, HostingJson.Options),
            HostingError error => AppEndpointSupport.Error(error),
        };
    }

    private static bool TryParseEncoding(Microsoft.Extensions.Primitives.StringValues values, out bool gzip)
    {
        gzip = false;
        if (values.Count == 0)
        {
            return true;
        }

        if (values.Count > 1)
        {
            return false;
        }

        var raw = values[0];
        if (string.IsNullOrWhiteSpace(raw) || string.Equals(raw.Trim(), "identity", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(raw.Trim(), "gzip", StringComparison.OrdinalIgnoreCase))
        {
            gzip = true;
            return true;
        }

        return false;
    }
}
