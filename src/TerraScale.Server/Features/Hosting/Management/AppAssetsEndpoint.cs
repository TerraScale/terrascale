using System.Buffers.Text;
using System.Globalization;
using System.Text;
using Microsoft.OpenApi;
using TerraScale.Endpoints;
using TerraScale.Hosting;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Management;

public sealed class ListAppAssetsEndpoint(
    RequestAuth auth,
    AppReleaseStore? store = null,
    AppReleaseService? releases = null)
    : EndpointWithoutRequest<IResult>
{
    private const int DefaultLimit = 100;
    private const int MaxLimit = 1000;

    public override void Configure()
    {
        Get("/projects/{projectId}/apps/{app}/assets");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("List app assets");
        Description("Lists static assets from the active release (or a specific release version) sorted by path with cursor pagination. Requires Viewer, or apps:read for API keys.");
        QueryParameter("version", "Optional lowercase SHA-256 release version. Defaults to the active release.", JsonSchemaType.String);
        QueryParameter("prefix", "Optional asset path prefix filter.", JsonSchemaType.String);
        QueryParameter("limit", "Optional page size (1-1000, default 100).", JsonSchemaType.Integer);
        QueryParameter("cursor", CursorPagination.CursorDescription, JsonSchemaType.String);
        Produces<AppAssetListResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (store is null || releases is null)
        {
            return ValueTask.FromResult(AppEndpointSupport.Disabled());
        }

        return AppManagementSupport.WithAppAsync(HttpContext, auth, store, async (key, record) =>
        {
            var limit = DefaultLimit;
            var rawLimit = HttpContext.Request.Query["limit"];
            if (rawLimit.Count > 1 || (rawLimit.Count == 1
                && (!int.TryParse(rawLimit[0], NumberStyles.None, CultureInfo.InvariantCulture, out limit)
                    || limit is < 1 or > MaxLimit)))
            {
                return AppManagementSupport.BadRequest($"limit must be an integer between 1 and {MaxLimit}.");
            }

            var requestedVersion = HttpContext.Request.Query["version"].ToString();
            AppReleaseRecord release;
            if (string.IsNullOrEmpty(requestedVersion))
            {
                release = record.Releases[0];
            }
            else
            {
                if (!AppOrigins.IsValidVersion(requestedVersion))
                {
                    return AppManagementSupport.BadRequest("version must be a lowercase SHA-256 digest.");
                }

                var matched = record.Releases.FirstOrDefault(r => string.Equals(r.Version, requestedVersion, StringComparison.Ordinal));
                if (matched is null)
                {
                    return AppEndpointSupport.Error(HostingError.Missing());
                }

                release = matched;
            }

            var prefix = HttpContext.Request.Query["prefix"].ToString();
            var rawCursor = HttpContext.Request.Query["cursor"].ToString();
            string? afterPath = null;
            if (!string.IsNullOrEmpty(rawCursor))
            {
                if (!TryDecodeCursor(rawCursor, out afterPath))
                {
                    return AppManagementSupport.BadRequest("cursor is invalid.");
                }
            }

            if (release.NeedsRedeploy)
            {
                return AppManagementSupport.Conflict("needs_redeploy", "This release must be redeployed to inspect its assets.");
            }

            if (release.AssetIndexSha256 is null || release.AssetCount == 0)
            {
                return Results.Json(new AppAssetListResponse(release.Version, 0, [], null), HostingJson.Options);
            }

            var indexResult = await releases.ReadAssetIndexAsync(key, release.AssetIndexSha256, cancellationToken).ConfigureAwait(false);
            if (indexResult is not IReadOnlyList<AppAssetEntry> allAssets)
            {
                return AppEndpointSupport.Error(indexResult switch
                {
                    HostingError error => error,
                    IReadOnlyList<AppAssetEntry> => HostingError.Storage(),
                });
            }

            var items = new List<AppAssetEntry>(Math.Min(limit, allAssets.Count));
            var total = 0;
            var hasMore = false;
            for (var i = 0; i < allAssets.Count; i++)
            {
                var entry = allAssets[i];
                if (!string.IsNullOrEmpty(prefix) && !entry.Path.StartsWith(prefix, StringComparison.Ordinal))
                {
                    continue;
                }

                total++;
                if (afterPath is not null && string.CompareOrdinal(entry.Path, afterPath) <= 0)
                {
                    continue;
                }

                if (items.Count >= limit)
                {
                    hasMore = true;
                    continue;
                }

                items.Add(entry);
            }

            var nextCursor = hasMore && items.Count > 0 ? EncodeCursor(items[^1].Path) : null;
            return Results.Json(new AppAssetListResponse(release.Version, total, items, nextCursor), HostingJson.Options);
        }, cancellationToken);
    }

    private static string EncodeCursor(string path) =>
        Base64Url.EncodeToString(Encoding.UTF8.GetBytes(path));

    private static bool TryDecodeCursor(string cursor, out string path)
    {
        if (cursor.Length > 2048 || !Base64Url.IsValid(cursor))
        {
            path = string.Empty;
            return false;
        }

        var buffer = new byte[Base64Url.GetMaxDecodedLength(cursor.Length)];
        if (Base64Url.TryDecodeFromChars(cursor, buffer, out var written) && written > 0)
        {
            path = Encoding.UTF8.GetString(buffer, 0, written);
            return true;
        }

        path = string.Empty;
        return false;
    }
}
