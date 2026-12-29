using System.Buffers.Text;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.Primitives;
using Microsoft.OpenApi;
using TerraScale.Endpoints;
using TerraScale.Hosting;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.SharedAssets;

public sealed class ListSharedAssetBundlesEndpoint(RequestAuth auth, IServiceProvider services)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/asset-bundles");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("List shared asset bundles");
        Description("Lists project-level shared asset bundles with their kept versions and mounting apps. Requires Viewer, or apps:read for API keys.");
        Produces<SharedAssetBundleList>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (services.GetService<SharedAssetService>() is not { } service)
        {
            return AppEndpointSupport.Disabled();
        }

        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken).ConfigureAwait(false);
        return access switch
        {
            AccessDenied denied => AppEndpointSupport.Denied(denied),
            AuthorizedProjectAccess granted => await service.ListAsync(granted.Project.Id, cancellationToken).ConfigureAwait(false) switch
            {
                SharedAssetBundleList list => Results.Json(list, HostingJson.Options),
                HostingError error => AppEndpointSupport.Error(error),
            },
        };
    }
}

public sealed class GetSharedAssetBundleEndpoint(RequestAuth auth, IServiceProvider services)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Get("/projects/{projectId}/asset-bundles/{bundle}");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Get shared asset bundle");
        Description("Returns metadata, kept versions and active mounting apps for a shared asset bundle. Requires Viewer, or apps:read for API keys.");
        Produces<SharedAssetBundleInfo>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (services.GetService<SharedAssetService>() is not { } service)
        {
            return AppEndpointSupport.Disabled();
        }

        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken).ConfigureAwait(false);
        return access switch
        {
            AccessDenied denied => AppEndpointSupport.Denied(denied),
            AuthorizedProjectAccess granted => await service.GetAsync(
                new SharedAssetBundleKey(granted.Project.Id, DatabaseAccess.RouteValue(HttpContext, "bundle")),
                cancellationToken).ConfigureAwait(false) switch
            {
                SharedAssetBundleInfo info => Results.Json(info, HostingJson.Options),
                HostingError error => AppEndpointSupport.Error(error),
            },
        };
    }
}

public sealed class ListSharedAssetBundleAssetsEndpoint(RequestAuth auth, IServiceProvider services)
    : EndpointWithoutRequest<IResult>
{
    private const int DefaultLimit = 100;
    private const int MaxLimit = 1000;

    public override void Configure()
    {
        Get("/projects/{projectId}/asset-bundles/{bundle}/assets");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("List shared asset bundle files");
        Description("Lists files from the active version (or a specific kept version) of a shared asset bundle sorted by path. Requires Viewer, or apps:read for API keys.");
        QueryParameter("version", "Optional 16- or 64-character lowercase hex version.", JsonSchemaType.String);
        QueryParameter("prefix", "Optional asset path prefix filter.", JsonSchemaType.String);
        QueryParameter("limit", "Optional page size (1-1000, default 100).", JsonSchemaType.Integer);
        QueryParameter("cursor", CursorPagination.CursorDescription, JsonSchemaType.String);
        Produces<SharedAssetListResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (services.GetService<SharedAssetStore>() is not { } store
            || services.GetService<SharedAssetService>() is not { } service)
        {
            return AppEndpointSupport.Disabled();
        }

        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken).ConfigureAwait(false);
        return access switch
        {
            AccessDenied denied => AppEndpointSupport.Denied(denied),
            AuthorizedProjectAccess granted => await ListAsync(granted.Project.Id, store, service, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<IResult> ListAsync(
        string projectId,
        SharedAssetStore bundleStore,
        SharedAssetService bundleService,
        CancellationToken cancellationToken)
    {
        var bundleName = DatabaseAccess.RouteValue(HttpContext, "bundle");
        if (!AppOrigins.IsValidName(bundleName))
        {
            return AppEndpointSupport.Error(SharedAssetErrors.Invalid("Invalid asset bundle name."));
        }

        var limit = DefaultLimit;
        var rawLimit = HttpContext.Request.Query["limit"];
        if (rawLimit.Count > 1 || (rawLimit.Count == 1
            && (!int.TryParse(rawLimit[0], NumberStyles.None, CultureInfo.InvariantCulture, out limit)
                || limit is < 1 or > MaxLimit)))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_request", $"limit must be an integer between 1 and {MaxLimit}.");
        }

        var key = new SharedAssetBundleKey(projectId, bundleName);
        var loaded = await bundleStore.GetAsync(key, cancellationToken).ConfigureAwait(false);
        if (loaded is not SharedAssetBundleRecord record)
        {
            return loaded switch
            {
                HostingError error => AppEndpointSupport.Error(error),
                SharedAssetBundleRecord => AppEndpointSupport.Error(SharedAssetErrors.Storage()),
            };
        }

        var requestedVersion = HttpContext.Request.Query["version"].ToString();
        SharedAssetVersionRecord version;
        if (string.IsNullOrEmpty(requestedVersion))
        {
            version = record.Versions[0];
        }
        else
        {
            if (!SharedAssetDigest.IsShortOrFullVersion(requestedVersion))
            {
                return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_request", "version must be a 16- or 64-character lowercase hex digest.");
            }

            SharedAssetVersionRecord? matched = null;
            for (var i = 0; i < record.Versions.Count; i++)
            {
                if (SharedAssetDigest.MatchesVersion(record.Versions[i].Version, requestedVersion))
                {
                    matched = record.Versions[i];
                    break;
                }
            }

            if (matched is null)
            {
                return AppEndpointSupport.Error(SharedAssetErrors.VersionNotFound());
            }

            version = matched;
        }

        var prefix = HttpContext.Request.Query["prefix"].ToString();
        var rawCursor = HttpContext.Request.Query["cursor"].ToString();
        string? afterPath = null;
        if (!string.IsNullOrEmpty(rawCursor) && !TryDecodeCursor(rawCursor, out afterPath))
        {
            return RequestAuth.ErrorResult(StatusCodes.Status400BadRequest, "invalid_request", "cursor is invalid.");
        }

        var allAssets = await bundleService.ReadAssetIndexAsync(key, version.AssetIndexSha256, cancellationToken).ConfigureAwait(false);
        if (allAssets is null)
        {
            return AppEndpointSupport.Error(SharedAssetErrors.Storage());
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

            if (items.Count < limit)
            {
                items.Add(entry);
            }
            else
            {
                hasMore = true;
            }
        }

        var nextCursor = hasMore && items.Count > 0 ? EncodeCursor(items[^1].Path) : null;
        return Results.Json(new SharedAssetListResponse(key.Name, version.Version, version.ShortVersion, total, items, nextCursor), HostingJson.Options);
    }

    private static string EncodeCursor(string path) =>
        Base64Url.EncodeToString(Encoding.UTF8.GetBytes(path));

    private static bool TryDecodeCursor(string cursor, out string path)
    {
        path = string.Empty;
        try
        {
            var bytes = Base64Url.DecodeFromChars(cursor);
            if (bytes.Length is 0 or > AppReleaseLimits.MaxAssetPathLength)
            {
                return false;
            }

            path = Encoding.UTF8.GetString(bytes);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}

public sealed class MissingSharedAssetBlobsEndpoint(RequestAuth auth, FleetKeyAccess fleet, IServiceProvider services)
    : Endpoint<MissingBlobsRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/asset-bundles/{bundle}/blobs/missing");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Check missing shared asset blobs");
        Description("Returns the subset of lowercase SHA-256 digests not yet stored for the asset bundle. Requires the apps:deploy scope for API keys.");
        Produces<MissingBlobsResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(MissingBlobsRequest request, CancellationToken cancellationToken)
    {
        if (services.GetService<SharedAssetService>() is not { } service)
        {
            return AppEndpointSupport.Disabled();
        }

        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken).ConfigureAwait(false);
        return access switch
        {
            AccessDenied denied => AppEndpointSupport.Denied(denied),
            AuthorizedProjectAccess when await fleet.CheckAppUpgradeAsync(HttpContext) is { } blocked => blocked,
            AuthorizedProjectAccess granted => await service.MissingBlobsAsync(
                new SharedAssetBundleKey(granted.Project.Id, DatabaseAccess.RouteValue(HttpContext, "bundle")),
                request.Digests,
                cancellationToken).ConfigureAwait(false) switch
            {
                IReadOnlyList<string> missing => Results.Json(new MissingBlobsResponse(missing), HostingJson.Options),
                HostingError error => AppEndpointSupport.Error(error),
            },
        };
    }
}

public sealed class PutSharedAssetBlobEndpoint(RequestAuth auth, FleetKeyAccess fleet, IServiceProvider services)
    : EndpointWithoutRequest<IResult>
{
    public const long MaxBlobBytes = SharedAssetLimits.MaxBundleBytes;

    public override void Configure()
    {
        Put("/projects/{projectId}/asset-bundles/{bundle}/blobs/{sha256}");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Upload shared asset blob");
        Description("Streams a content-addressed file blob for a shared asset bundle. Supports identity and gzip Content-Encoding. Requires the apps:deploy scope for API keys.");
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
        if (services.GetService<SharedAssetService>() is not { } service)
        {
            return AppEndpointSupport.Disabled();
        }

        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken).ConfigureAwait(false);
        return access switch
        {
            AccessDenied denied => AppEndpointSupport.Denied(denied),
            AuthorizedProjectAccess when await fleet.CheckAppUpgradeAsync(HttpContext) is { } blocked => blocked,
            AuthorizedProjectAccess granted => await UploadAsync(service, granted.Project.Id, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<IResult> UploadAsync(
        SharedAssetService bundleService,
        string projectId,
        CancellationToken cancellationToken)
    {
        var sha256 = DatabaseAccess.RouteValue(HttpContext, "sha256");
        if (!AppOrigins.IsValidVersion(sha256))
        {
            return AppEndpointSupport.Error(SharedAssetErrors.Invalid("Blob digest must be a lowercase SHA-256 string."));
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

        var key = new SharedAssetBundleKey(projectId, DatabaseAccess.RouteValue(HttpContext, "bundle"));
        return await bundleService.PutBlobAsync(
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

    private static bool TryParseEncoding(StringValues values, out bool gzip)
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

public sealed class CreateSharedAssetVersionEndpoint(
    RequestAuth auth,
    FleetKeyAccess fleet,
    AuditStore audit,
    IServiceProvider services)
    : Endpoint<CreateSharedAssetVersionRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/asset-bundles/{bundle}/versions");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Create shared asset bundle version");
        Description("Verifies all uploaded blobs, computes the content-addressed version digest, and atomically activates the new bundle version. Requires the apps:deploy scope for API keys.");
        Produces<SharedAssetBundleInfo>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CreateSharedAssetVersionRequest request, CancellationToken cancellationToken)
    {
        if (services.GetService<SharedAssetService>() is not { } service)
        {
            return AppEndpointSupport.Disabled();
        }

        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken).ConfigureAwait(false);
        return access switch
        {
            AccessDenied denied => AppEndpointSupport.Denied(denied),
            AuthorizedProjectAccess when await fleet.CheckAppUpgradeAsync(HttpContext) is { } blocked => blocked,
            AuthorizedProjectAccess granted => await CreateAsync(granted.Project.Id, request, service, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<IResult> CreateAsync(
        string projectId,
        CreateSharedAssetVersionRequest request,
        SharedAssetService bundleService,
        CancellationToken cancellationToken)
    {
        var key = new SharedAssetBundleKey(projectId, DatabaseAccess.RouteValue(HttpContext, "bundle"));
        return await bundleService.CreateVersionAsync(key, request, cancellationToken).ConfigureAwait(false) switch
        {
            SharedAssetBundleInfo info => await audit.RecordedAsync(
                HttpContext,
                Results.Json(info, HostingJson.Options),
                key.ProjectId,
                SharedAssetAuditActions.Deployed,
                SharedAssetAuditActions.Target,
                key.Name,
                AuditStore.Details(("version", info.Version))).ConfigureAwait(false),
            HostingError error => AppEndpointSupport.Error(error),
        };
    }
}

public sealed class RollbackSharedAssetBundleEndpoint(
    RequestAuth auth,
    FleetKeyAccess fleet,
    AuditStore audit,
    IServiceProvider services)
    : Endpoint<RollbackSharedAssetBundleRequest, IResult>
{
    public override void Configure()
    {
        Post("/projects/{projectId}/asset-bundles/{bundle}/rollback");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Roll back shared asset bundle");
        Description("Atomically activates a previous kept version of the shared asset bundle. Requires the apps:deploy scope for API keys.");
        Produces<SharedAssetBundleInfo>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(RollbackSharedAssetBundleRequest request, CancellationToken cancellationToken)
    {
        if (services.GetService<SharedAssetService>() is not { } service)
        {
            return AppEndpointSupport.Disabled();
        }

        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken).ConfigureAwait(false);
        return access switch
        {
            AccessDenied denied => AppEndpointSupport.Denied(denied),
            AuthorizedProjectAccess when await fleet.CheckAppUpgradeAsync(HttpContext) is { } blocked => blocked,
            AuthorizedProjectAccess granted => await RollbackAsync(granted.Project.Id, request, service, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<IResult> RollbackAsync(
        string projectId,
        RollbackSharedAssetBundleRequest request,
        SharedAssetService bundleService,
        CancellationToken cancellationToken)
    {
        var key = new SharedAssetBundleKey(projectId, DatabaseAccess.RouteValue(HttpContext, "bundle"));
        return await bundleService.RollbackAsync(key, request, cancellationToken).ConfigureAwait(false) switch
        {
            SharedAssetBundleInfo info => await audit.RecordedAsync(
                HttpContext,
                Results.Json(info, HostingJson.Options),
                key.ProjectId,
                SharedAssetAuditActions.RolledBack,
                SharedAssetAuditActions.Target,
                key.Name,
                AuditStore.Details(("version", info.Version))).ConfigureAwait(false),
            HostingError error => AppEndpointSupport.Error(error),
        };
    }
}

public sealed class DeleteSharedAssetBundleEndpoint(
    RequestAuth auth,
    FleetKeyAccess fleet,
    AuditStore audit,
    IServiceProvider services)
    : EndpointWithoutRequest<IResult>
{
    public override void Configure()
    {
        Delete("/projects/{projectId}/asset-bundles/{bundle}");
        AuthenticateInHandler();
        Tags("Apps");
        Summary("Delete shared asset bundle");
        Description("Deletes a shared asset bundle and its blobs when no active app in the project mounts it. Requires the apps:deploy scope for API keys.");
        Produces<DeletedSharedAssetBundleResponse>(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status400BadRequest);
        Produces<ApiError>(StatusCodes.Status401Unauthorized);
        Produces<ApiError>(StatusCodes.Status403Forbidden);
        Produces<ApiError>(StatusCodes.Status404NotFound);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status503ServiceUnavailable);
    }

    public override async ValueTask<IResult> HandleAsync(CancellationToken cancellationToken)
    {
        if (services.GetService<SharedAssetService>() is not { } service)
        {
            return AppEndpointSupport.Disabled();
        }

        var projectId = DatabaseAccess.RouteValue(HttpContext, "projectId");
        var access = await auth.AuthorizeProjectAsync(HttpContext, projectId, cancellationToken).ConfigureAwait(false);
        return access switch
        {
            AccessDenied denied => AppEndpointSupport.Denied(denied),
            AuthorizedProjectAccess when await fleet.CheckAppUpgradeAsync(HttpContext) is { } blocked => blocked,
            AuthorizedProjectAccess granted => await DeleteAsync(granted.Project.Id, service, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<IResult> DeleteAsync(
        string projectId,
        SharedAssetService bundleService,
        CancellationToken cancellationToken)
    {
        var key = new SharedAssetBundleKey(projectId, DatabaseAccess.RouteValue(HttpContext, "bundle"));
        return await bundleService.DeleteAsync(key, cancellationToken).ConfigureAwait(false) switch
        {
            DeletedSharedAssetBundleResponse deleted => await audit.RecordedAsync(
                HttpContext,
                Results.Json(deleted, HostingJson.Options),
                key.ProjectId,
                SharedAssetAuditActions.Deleted,
                SharedAssetAuditActions.Target,
                key.Name).ConfigureAwait(false),
            HostingError error => AppEndpointSupport.Error(error),
        };
    }
}
