namespace TerraScale.Server.Features.Hosting.Edge.Cache;

public sealed record PurgeCacheRequest(
    IReadOnlyList<string>? Tags = null,
    IReadOnlyList<string>? Paths = null);

public sealed record PurgeCacheResponse(
    int Purged,
    int Tags,
    int Paths,
    string Delivered);

public sealed record CachePurgeRelayMessage(
    string ProjectId,
    string App,
    IReadOnlyList<string>? Tags,
    IReadOnlyList<string>? Paths,
    int Hop,
    string? Tenant = null);

public sealed record CachePurgeRelayRequest(
    string OriginNode,
    IReadOnlyList<CachePurgeRelayMessage> Messages);

public sealed record CachePurgeRelayResponse(
    string Delivered,
    int Accepted,
    int IgnoredUnknownApp);

public readonly record struct AppCacheBodyBytes(byte[] Data);
public readonly record struct AppCacheBodyTooLarge;
public readonly union AppCacheBodyReadOutcome(AppCacheBodyBytes, AppCacheBodyTooLarge);

internal static class AppCachePurgeWireValidation
{
    public static async ValueTask<AppCacheBodyReadOutcome> ReadBoundedAsync(Stream stream, int maxBytes, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[Math.Min(16_384, maxBytes + 1)];
        var total = 0;
        while (true)
        {
            var remaining = maxBytes + 1 - total;
            var toRead = Math.Min(chunk.Length, remaining);
            var read = await stream.ReadAsync(chunk.AsMemory(0, toRead), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                return new AppCacheBodyBytes(buffer.ToArray());
            }

            total += read;
            if (total > maxBytes)
            {
                return new AppCacheBodyTooLarge();
            }

            buffer.Write(chunk, 0, read);
        }
    }

    public static string? ValidateRelayRequest(CachePurgeRelayRequest? request, AppCacheOptions options)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.OriginNode) || request.OriginNode.Length > 256)
        {
            return "A valid originNode is required.";
        }

        if (request.Messages is null || request.Messages.Count > options.MaxBatchMessages)
        {
            return "Too many purge messages in batch.";
        }

        return null;
    }

    public static bool TryNormalizeSelectors(
        IReadOnlyList<string>? rawTags,
        IReadOnlyList<string>? rawPaths,
        AppCacheOptions options,
        out List<string> tags,
        out List<string> paths,
        out string? error)
    {
        tags = [];
        paths = [];
        var tagCount = rawTags?.Count ?? 0;
        var pathCount = rawPaths?.Count ?? 0;
        if (tagCount == 0 && pathCount == 0)
        {
            error = "Provide at least one tag or path to purge.";
            return false;
        }

        if (tagCount + pathCount > options.MaxPurgeItems)
        {
            error = $"At most {options.MaxPurgeItems} tags and paths can be purged per request.";
            return false;
        }

        if (rawTags is not null)
        {
            var seenTags = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < rawTags.Count; i++)
            {
                var candidate = rawTags[i]?.Trim();
                if (!AppCacheValidation.IsValidTag(candidate, options.MaxTagLength))
                {
                    error = "Invalid cache tag.";
                    return false;
                }

                if (seenTags.Add(candidate!))
                {
                    tags.Add(candidate!);
                }
            }
        }

        if (rawPaths is not null)
        {
            var seenPaths = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < rawPaths.Count; i++)
            {
                if (!AppCacheValidation.TryNormalizePurgePath(rawPaths[i], options.MaxPathLength, out var normalized, out var isPrefix))
                {
                    error = "Invalid cache path.";
                    return false;
                }

                var stored = isPrefix ? normalized + "*" : normalized;
                if (seenPaths.Add(stored))
                {
                    paths.Add(stored);
                }
            }
        }

        error = null;
        return true;
    }
}
