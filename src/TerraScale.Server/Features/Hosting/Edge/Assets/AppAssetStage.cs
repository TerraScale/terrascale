using System.Buffers;
using Microsoft.Net.Http.Headers;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Edge.Assets;

internal sealed partial class AppAssetStage : IAppEdgeStage, IDisposable
{
    private const string ImmutableCacheControl = "public, max-age=31536000, immutable";
    private const string RevalidateCacheControl = "public, max-age=0, must-revalidate";
    private const string NoStoreCacheControl = "no-store";
    private const int StreamBufferBytes = 64 * 1024;

    private readonly IAppBlobs _blobs;
    private readonly AppAssetIndexCache _indexes;
    private readonly AppAssetCompressionCache _compression;
    private readonly AppAssetVerifier _verifier;
    private readonly ILogger<AppAssetStage> _logger;
    private readonly bool _ownsCaches;

    public int Order => 10;

    public AppAssetStage(
        IAppBlobs blobs,
        AppAssetIndexCache indexes,
        AppAssetCompressionCache compression,
        AppAssetVerifier verifier,
        ILogger<AppAssetStage> logger)
    {
        ArgumentNullException.ThrowIfNull(blobs);
        ArgumentNullException.ThrowIfNull(indexes);
        ArgumentNullException.ThrowIfNull(compression);
        ArgumentNullException.ThrowIfNull(verifier);
        ArgumentNullException.ThrowIfNull(logger);
        _blobs = blobs;
        _indexes = indexes;
        _compression = compression;
        _verifier = verifier;
        _logger = logger;
        _ownsCaches = false;
    }

    public AppAssetStage(
        IAppBlobs blobs,
        AppAssetOptions options,
        ILogger<AppAssetStage> logger,
        AppReleaseStore? releaseStore = null,
        AppReleaseCache? releaseCache = null)
    {
        ArgumentNullException.ThrowIfNull(blobs);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        _blobs = blobs;
        _indexes = new AppAssetIndexCache(blobs, options, releaseStore, releaseCache);
        _compression = new AppAssetCompressionCache(options);
        _verifier = new AppAssetVerifier(blobs, options, _compression.DirectoryPath);
        _logger = logger;
        _ownsCaches = true;
    }

    public async ValueTask<bool> TryHandleAsync(AppEdgeRequest request, CancellationToken cancellationToken)
    {
        if (request.Manifest.Assets is not { } binding)
        {
            return false;
        }

        var path = request.Path;
        if (path.Length <= binding.Path.Length + 1
            || !path.StartsWith(binding.Path, StringComparison.Ordinal)
            || path[binding.Path.Length] != '/')
        {
            return false;
        }

        var relative = path[(binding.Path.Length + 1)..];
        var http = request.Http;
        if (AppAssetRange.HasTraversalOrForbiddenEscape(http, relative))
        {
            WriteError(http, StatusCodes.Status400BadRequest);
            return true;
        }

        var resolved = await ResolveAssetAsync(request, relative, cancellationToken).ConfigureAwait(false);
        return resolved switch
        {
            ResolvedNotFound => false,
            ResolvedStorageError error => WriteErrorAndReturnTrue(http, error.Error.Status is >= 400 and < 600 ? error.Error.Status : StatusCodes.Status503ServiceUnavailable),
            ResolvedAsset match => await ServeAndReturnTrueAsync(http, request.Key, match, cancellationToken).ConfigureAwait(false),
        };
    }

    private static bool WriteErrorAndReturnTrue(HttpContext http, int statusCode)
    {
        WriteError(http, statusCode);
        return true;
    }

    private async ValueTask<bool> ServeAndReturnTrueAsync(HttpContext http, AppKey key, ResolvedAsset match, CancellationToken cancellationToken)
    {
        await ServeAsync(http, key, match, cancellationToken).ConfigureAwait(false);
        return true;
    }

    public void Dispose()
    {
        if (_ownsCaches)
        {
            _indexes.Dispose();
            _compression.Dispose();
        }
    }

    private async ValueTask<AssetResolveResult> ResolveAssetAsync(
        AppEdgeRequest request,
        string relative,
        CancellationToken cancellationToken)
    {
        var currentRelease = request.Release.Release;
        var hasQueryVersion = AppAssetContentTypes.IsVersionQuery(request.Http.Request.Query, out var queryVersion);
        if (hasQueryVersion)
        {
            if (string.Equals(queryVersion, currentRelease.Version, StringComparison.Ordinal))
            {
                return await FindInReleaseAsync(request.Key, currentRelease, relative, versionedUrl: true, cancellationToken).ConfigureAwait(false);
            }

            return await FindInHistoryVersionAsync(request.Key, queryVersion, relative, versionedUrl: true, cancellationToken).ConfigureAwait(false);
        }

        var currentHit = await FindInReleaseAsync(request.Key, currentRelease, relative, versionedUrl: false, cancellationToken).ConfigureAwait(false);
        if (currentHit is not ResolvedNotFound)
        {
            return currentHit;
        }

        var slash = relative.IndexOf('/');
        if (slash == 64 && slash < relative.Length - 1)
        {
            var pathVersion = relative[..slash];
            if (AppOrigins.IsValidVersion(pathVersion))
            {
                var subPath = relative[(slash + 1)..];
                if (string.Equals(pathVersion, currentRelease.Version, StringComparison.Ordinal))
                {
                    return await FindInReleaseAsync(request.Key, currentRelease, subPath, versionedUrl: true, cancellationToken).ConfigureAwait(false);
                }

                var versionedHit = await FindInHistoryVersionAsync(request.Key, pathVersion, subPath, versionedUrl: true, cancellationToken).ConfigureAwait(false);
                if (versionedHit is not ResolvedNotFound)
                {
                    return versionedHit;
                }
            }
        }

        var history = await _indexes.GetReleasesAsync(request.Key, cancellationToken).ConfigureAwait(false);
        return history switch
        {
            HostingError error => new ResolvedStorageError(error),
            IReadOnlyList<AppReleaseRecord> releases => await SearchHistoryAsync(request.Key, currentRelease.Version, releases, relative, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<AssetResolveResult> SearchHistoryAsync(
        AppKey key,
        string currentVersion,
        IReadOnlyList<AppReleaseRecord> releases,
        string relative,
        CancellationToken cancellationToken)
    {
        for (var i = 0; i < releases.Count; i++)
        {
            var candidate = releases[i];
            if (string.Equals(candidate.Version, currentVersion, StringComparison.Ordinal) || candidate.AssetIndexSha256 is null)
            {
                continue;
            }

            var hit = await FindInReleaseAsync(key, candidate, relative, versionedUrl: false, cancellationToken).ConfigureAwait(false);
            if (hit is not ResolvedNotFound)
            {
                return hit;
            }
        }

        return new ResolvedNotFound();
    }

    private async ValueTask<AssetResolveResult> FindInHistoryVersionAsync(
        AppKey key,
        string version,
        string relative,
        bool versionedUrl,
        CancellationToken cancellationToken)
    {
        var history = await _indexes.GetReleasesAsync(key, cancellationToken).ConfigureAwait(false);
        return history switch
        {
            HostingError error => new ResolvedStorageError(error),
            IReadOnlyList<AppReleaseRecord> releases => await FindVersionAsync(key, releases, version, relative, versionedUrl, cancellationToken).ConfigureAwait(false),
        };
    }

    private async ValueTask<AssetResolveResult> FindVersionAsync(
        AppKey key,
        IReadOnlyList<AppReleaseRecord> releases,
        string version,
        string relative,
        bool versionedUrl,
        CancellationToken cancellationToken)
    {
        for (var i = 0; i < releases.Count; i++)
        {
            var candidate = releases[i];
            if (string.Equals(candidate.Version, version, StringComparison.Ordinal))
            {
                return await FindInReleaseAsync(key, candidate, relative, versionedUrl, cancellationToken).ConfigureAwait(false);
            }
        }

        return new ResolvedNotFound();
    }

    private async ValueTask<AssetResolveResult> FindInReleaseAsync(
        AppKey key,
        AppReleaseRecord release,
        string relative,
        bool versionedUrl,
        CancellationToken cancellationToken)
    {
        if (release.AssetIndexSha256 is null || release.AssetCount == 0)
        {
            return new ResolvedNotFound();
        }

        var indexLookup = await _indexes.GetIndexAsync(key, release.AssetIndexSha256, cancellationToken).ConfigureAwait(false);
        return indexLookup switch
        {
            HostingError error => new ResolvedStorageError(error),
            AppAssetIndex index when index.TryGet(relative, out var entry) && entry is not null =>
                new ResolvedAsset(entry, release.Version, versionedUrl),
            AppAssetIndex => new ResolvedNotFound(),
        };
    }

    internal ValueTask ServeEntryAsync(
        HttpContext http,
        AppKey key,
        AppAssetEntry entry,
        string version,
        bool immutable,
        CancellationToken cancellationToken) =>
        ServeEntryAsync(http, key, entry, version, immutable, _blobs, _compression, _verifier, _logger, cancellationToken);

    internal static async ValueTask ServeEntryAsync(
        HttpContext http,
        AppKey key,
        AppAssetEntry entry,
        string version,
        bool immutable,
        IAppBlobs blobs,
        AppAssetCompressionCache compression,
        AppAssetVerifier verifier,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var method = http.Request.Method;
        var isHead = HttpMethods.IsHead(method);
        if (!HttpMethods.IsGet(method) && !isHead)
        {
            http.Response.Headers.Allow = "GET, HEAD";
            WriteError(http, StatusCodes.Status405MethodNotAllowed);
            return;
        }

        var contentType = AppAssetContentTypes.Resolve(entry.Path, entry.ContentType);
        var compressible = compression.CanCompress(contentType, entry.Bytes);
        var cacheControl = immutable ? ImmutableCacheControl : RevalidateCacheControl;
        var etag = $"\"{entry.Sha256}\"";

        var headers = http.Response.Headers;
        headers.XContentTypeOptions = "nosniff";
        headers.ETag = etag;
        headers.CacheControl = cacheControl;
        headers.AcceptRanges = "bytes";
        var isNotModified = AppAssetRange.MatchesIfNoneMatch(http.Request.Headers.IfNoneMatch, entry.Sha256);
        var hasRange = !isNotModified
            && http.Request.Headers.Range.Count > 0
            && AppAssetRange.MatchesIfRange(http.Request.Headers.IfRange, entry.Sha256);

        var rangeStatus = AssetRangeResult.None;
        AssetByteRange byteRange = default;
        if (hasRange)
        {
            rangeStatus = AppAssetRange.ParseSingleRange(http.Request.Headers.Range, entry.Bytes, out byteRange);
        }

        var needBodyPayload = !isHead && !isNotModified && rangeStatus != AssetRangeResult.Unsatisfiable;
        var verified = await verifier.EnsureVerifiedAsync(key, entry, needBodyPayload, cancellationToken).ConfigureAwait(false);
        using (verified)
        {
            switch (verified.Status)
            {
                case AppAssetVerifyStatus.DigestMismatch:
                    LogDigestMismatch(logger, key.Id, version, entry.Path, entry.Sha256[..12]);
                    WriteError(http, StatusCodes.Status502BadGateway);
                    return;
                case AppAssetVerifyStatus.StorageError:
                    WriteError(http, verified.Error?.Status is >= 400 and < 600 ? verified.Error.Status : StatusCodes.Status503ServiceUnavailable);
                    return;
                case AppAssetVerifyStatus.AlreadyVerified:
                case AppAssetVerifyStatus.VerifiedBuffered:
                case AppAssetVerifyStatus.VerifiedSpool:
                case AppAssetVerifyStatus.VerifiedStreamOnly:
                    break;
            }

            if (isNotModified)
            {
                if (compressible)
                {
                    AppendVaryAcceptEncoding(headers);
                }

                ApplyContentPolicy(headers, contentType);
                http.Response.StatusCode = StatusCodes.Status304NotModified;
                return;
            }

            if (rangeStatus == AssetRangeResult.Unsatisfiable)
            {
                http.Response.StatusCode = StatusCodes.Status416RangeNotSatisfiable;
                headers.ContentRange = $"bytes */{entry.Bytes}";
                return;
            }

            if (compressible)
            {
                AppendVaryAcceptEncoding(headers);
            }

            ApplyContentPolicy(headers, contentType);
            http.Response.ContentType = contentType;
            if (rangeStatus == AssetRangeResult.Satisfiable)
            {
                await ServeRangeAsync(http, blobs, key, entry, verified, byteRange, isHead, cancellationToken).ConfigureAwait(false);
                return;
            }

            var chosenEncoding = compressible
                ? AppAssetContentTypes.NegotiateEncoding(http.Request.Headers.AcceptEncoding)
                : AppAssetEncoding.Identity;
            if (chosenEncoding != AppAssetEncoding.Identity)
            {
                using var compressed = await compression.GetOrCreateAsync(
                    key,
                    entry.Sha256,
                    entry.Bytes,
                    chosenEncoding,
                    ct => OpenForCompressionAsync(blobs, key, entry, verified, ct),
                    cancellationToken).ConfigureAwait(false);
                if (compressed is not null)
                {
                    http.Response.StatusCode = StatusCodes.Status200OK;
                    headers.ContentEncoding = AppAssetContentTypes.HeaderValue(chosenEncoding);
                    http.Response.ContentLength = compressed.Bytes;
                    if (!isHead)
                    {
                        await http.Response.SendFileAsync(compressed.FilePath, cancellationToken).ConfigureAwait(false);
                    }

                    return;
                }
            }

            http.Response.StatusCode = StatusCodes.Status200OK;
            http.Response.ContentLength = entry.Bytes;
            if (isHead || entry.Bytes == 0)
            {
                return;
            }

            await SendIdentityAsync(http, blobs, key, entry, verified, 0, entry.Bytes, cancellationToken).ConfigureAwait(false);
        }
    }

    private ValueTask ServeAsync(
        HttpContext http,
        AppKey key,
        ResolvedAsset match,
        CancellationToken cancellationToken) =>
        ServeEntryAsync(
            http,
            key,
            match.Entry,
            match.Version,
            immutable: match.VersionedUrl || AppAssetContentTypes.IsContentHashed(match.Entry.Path),
            cancellationToken);

    private static async ValueTask ServeRangeAsync(
        HttpContext http,
        IAppBlobs blobs,
        AppKey key,
        AppAssetEntry entry,
        AppAssetVerifyOutcome verified,
        AssetByteRange range,
        bool isHead,
        CancellationToken cancellationToken)
    {
        http.Response.StatusCode = StatusCodes.Status206PartialContent;
        http.Response.Headers.ContentRange = $"bytes {range.Start}-{range.End}/{entry.Bytes}";
        http.Response.ContentLength = range.Length;
        if (isHead || range.Length == 0)
        {
            return;
        }

        await SendIdentityAsync(http, blobs, key, entry, verified, range.Start, range.Length, cancellationToken).ConfigureAwait(false);
    }

    private static async ValueTask SendIdentityAsync(
        HttpContext http,
        IAppBlobs blobs,
        AppKey key,
        AppAssetEntry entry,
        AppAssetVerifyOutcome verified,
        long offset,
        long length,
        CancellationToken cancellationToken)
    {
        switch (verified.Status)
        {
            case AppAssetVerifyStatus.VerifiedBuffered:
                await http.Response.Body.WriteAsync(verified.Bytes.AsMemory((int)offset, (int)length), cancellationToken).ConfigureAwait(false);
                return;
            case AppAssetVerifyStatus.VerifiedSpool:
                await http.Response.SendFileAsync(verified.SpoolPath!, offset, length, cancellationToken).ConfigureAwait(false);
                return;
            case AppAssetVerifyStatus.AlreadyVerified:
            case AppAssetVerifyStatus.VerifiedStreamOnly:
            case AppAssetVerifyStatus.DigestMismatch:
            case AppAssetVerifyStatus.StorageError:
                break;
        }

        var opened = await blobs.OpenAsync(key, entry.Sha256, offset, length, cancellationToken).ConfigureAwait(false);
        switch (opened)
        {
            case HostingError:
                http.Abort();
                return;
            case AppBlobContent content:
                await using (content.ConfigureAwait(false))
                {
                    await CopyStreamAsync(content.Content, http.Response.Body, length, cancellationToken).ConfigureAwait(false);
                }

                return;
        }
    }

    private static async ValueTask<Stream?> OpenForCompressionAsync(
        IAppBlobs blobs,
        AppKey key,
        AppAssetEntry entry,
        AppAssetVerifyOutcome verified,
        CancellationToken cancellationToken)
    {
        if (verified.OpenStream() is { } local)
        {
            return local;
        }

        return await blobs.OpenAsync(key, entry.Sha256, 0, null, cancellationToken).ConfigureAwait(false) switch
        {
            AppBlobContent content => content.Content,
            HostingError => null,
        };
    }

    private static async ValueTask CopyStreamAsync(Stream source, Stream destination, long length, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(StreamBufferBytes);
        try
        {
            var remaining = length;
            while (remaining > 0)
            {
                var toRead = (int)Math.Min(buffer.Length, remaining);
                var read = await source.ReadAsync(buffer.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                remaining -= read;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static void ApplyContentPolicy(IHeaderDictionary headers, string contentType)
    {
        if (AppAssetContentTypes.IsSvg(contentType))
        {
            if (!headers.ContainsKey(HeaderNames.ContentSecurityPolicy))
            {
                headers.ContentSecurityPolicy = AppAssetContentTypes.SvgCsp;
            }
        }
        else if (AppAssetContentTypes.IsHtml(contentType))
        {
            if (!headers.ContainsKey(HeaderNames.ContentSecurityPolicy))
            {
                headers.ContentSecurityPolicy = AppAssetContentTypes.HtmlCsp;
            }

            if (!headers.ContainsKey(HeaderNames.XFrameOptions))
            {
                headers.XFrameOptions = "DENY";
            }
        }
    }

    private static void AppendVaryAcceptEncoding(IHeaderDictionary headers)
    {
        var existing = headers.Vary;
        for (var i = 0; i < existing.Count; i++)
        {
            var value = existing[i];
            if (value is null)
            {
                continue;
            }

            foreach (var part in value.AsSpan().Split(','))
            {
                if (value.AsSpan(part).Trim().Equals(HeaderNames.AcceptEncoding, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }
        }

        headers.Append(HeaderNames.Vary, HeaderNames.AcceptEncoding);
    }

    internal static void WriteError(HttpContext http, int statusCode)
    {
        var headers = http.Response.Headers;
        headers.Remove(HeaderNames.ETag);
        headers.Remove(HeaderNames.ContentEncoding);
        headers.Remove(HeaderNames.ContentRange);
        headers.Remove(HeaderNames.AcceptRanges);
        headers.XContentTypeOptions = "nosniff";
        headers.CacheControl = NoStoreCacheControl;
        http.Response.ContentType = null;
        http.Response.ContentLength = 0;
        http.Response.StatusCode = statusCode;
    }

    [LoggerMessage(EventId = 8301, Level = LogLevel.Warning, Message = "Asset digest mismatch for app {AppId} release {Version} path {Path} expected prefix {DigestPrefix}")]
    private static partial void LogDigestMismatch(ILogger logger, string appId, string version, string path, string digestPrefix);

    private sealed record ResolvedNotFound;
    private sealed record ResolvedStorageError(HostingError Error);
    private sealed record ResolvedAsset(AppAssetEntry Entry, string Version, bool VersionedUrl);
    private readonly union AssetResolveResult(ResolvedNotFound, ResolvedStorageError, ResolvedAsset);
}
