using System.Diagnostics;
using Microsoft.Extensions.Logging;

namespace TerraScale.Hosting;

public sealed partial class AppReleaseService
{
    public async ValueTask<int> CleanupBlobsAsync(AppKey key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!_trackers.TryGetValue(key.Id, out var tracker))
        {
            return 0;
        }

        IReadOnlyList<AppReleaseRecord> kept = await store.GetAsync(key, cancellationToken).ConfigureAwait(false) switch
        {
            AppReleaseAppRecord record => record.Releases,
            HostingError { Status: 404 } => [],
            HostingError => null!,
        };
        if (kept is null)
        {
            return 0;
        }

        return await CleanupWithKeptAsync(key, kept, tracker, cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask<AppAssetIndexResult> ReadAssetIndexAsync(
        AppKey key,
        string assetIndexSha256,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!AppOrigins.IsValidVersion(assetIndexSha256))
        {
            return HostingError.Invalid("Asset index digest must be a lowercase SHA-256 string.");
        }

        var opened = await blobs.OpenAsync(key, assetIndexSha256, 0, null, cancellationToken).ConfigureAwait(false);
        if (opened is HostingError error)
        {
            return error;
        }

        await using var content = opened switch
        {
            AppBlobContent c => c,
            HostingError => throw new UnreachableException(),
        };

        if (content.Bytes > AppReleaseLimits.MaxAssetIndexBytes)
        {
            return HostingError.Storage();
        }

        using var buffer = new MemoryStream((int)Math.Min(content.Bytes, AppReleaseLimits.MaxAssetIndexBytes));
        await using var bounded = new BoundedReadStream(content.Content, AppReleaseLimits.MaxAssetIndexBytes, leaveOpen: true);
        await bounded.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
        if (bounded.Exceeded)
        {
            return HostingError.Storage();
        }

        return AppReleaseDigest.DeserializeAssetIndex(buffer.GetBuffer().AsSpan(0, (int)buffer.Length), assetIndexSha256);
    }

    private async ValueTask<HostingResult> RunWarmAndPreflightAsync(AppModuleSource source, CancellationToken cancellationToken)
    {
        if (warm is not null && await warm(source, cancellationToken).ConfigureAwait(false) is HostingError warmError)
        {
            return warmError;
        }

        return await preflight(source, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<(long Bytes, HostingError? Error)> VerifyModuleBlobAsync(
        AppKey key,
        string moduleSha256,
        CancellationToken cancellationToken)
    {
        var opened = await blobs.OpenAsync(key, moduleSha256, 0, null, cancellationToken).ConfigureAwait(false);
        if (opened is HostingError error)
        {
            return (0, error);
        }

        await using var content = opened switch
        {
            AppBlobContent c => c,
            HostingError => throw new UnreachableException(),
        };

        if (content.Bytes is < 8 or > AppPlatformLimits.MaxModuleBytes)
        {
            return (0, HostingError.Invalid($"The WebAssembly module must be between 8 and {AppPlatformLimits.MaxModuleBytes} bytes."));
        }

        var header = new byte[8];
        var read = await content.Content.ReadAtLeastAsync(header, 8, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
        if (read < 8 || !AppReleaseDigest.HasCoreWasmMagic(header))
        {
            return (0, HostingError.Invalid("Supply a core WebAssembly module (magic 00 61 73 6d 01 00 00 00). Components are not supported."));
        }

        return (content.Bytes, null);
    }

    private async ValueTask TrackEvictedAndCleanupAsync(
        AppKey key,
        IReadOnlyList<AppReleaseRecord> previous,
        IReadOnlyList<AppReleaseRecord> kept,
        BlobTracker tracker,
        CancellationToken cancellationToken)
    {
        var keptVersions = new HashSet<string>(kept.Count, StringComparer.Ordinal);
        for (var i = 0; i < kept.Count; i++)
        {
            keptVersions.Add(kept[i].Version);
        }

        var evicted = new List<AppReleaseRecord>();
        for (var i = 0; i < previous.Count; i++)
        {
            if (!keptVersions.Contains(previous[i].Version))
            {
                evicted.Add(previous[i]);
            }
        }

        if (evicted.Count > 0)
        {
            var evictedBlobs = await CollectReleaseBlobsAsync(key, evicted, cancellationToken).ConfigureAwait(false);
            if (evictedBlobs is not null)
            {
                tracker.MarkCandidates(evictedBlobs, time.GetUtcNow());
            }
        }

        await CleanupWithKeptAsync(key, kept, tracker, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<int> CleanupWithKeptAsync(
        AppKey key,
        IReadOnlyList<AppReleaseRecord> kept,
        BlobTracker tracker,
        CancellationToken cancellationToken)
    {
        var cutoff = time.GetUtcNow() - AppReleaseLimits.BlobGracePeriod;
        var candidates = tracker.ExpiredBefore(cutoff);
        if (candidates.Count == 0)
        {
            return 0;
        }

        var inUse = await CollectReleaseBlobsAsync(key, kept, cancellationToken).ConfigureAwait(false);
        if (inUse is null)
        {
            return 0;
        }

        var deleted = 0;
        for (var i = 0; i < candidates.Count; i++)
        {
            var digest = candidates[i];
            if (inUse.Contains(digest))
            {
                continue;
            }

            if (await blobs.DeleteAsync(key, digest, CancellationToken.None).ConfigureAwait(false) is HostingSuccess)
            {
                tracker.Remove(digest);
                deleted++;
            }
            else
            {
                CleanupFailed(logger);
            }
        }

        return deleted;
    }

    private async ValueTask<HashSet<string>?> CollectReleaseBlobsAsync(
        AppKey key,
        IReadOnlyList<AppReleaseRecord> releases,
        CancellationToken cancellationToken)
    {
        var digests = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < releases.Count; i++)
        {
            var release = releases[i];
            if (release.NeedsRedeploy)
            {
                continue;
            }

            if (release.ModuleSha256 is { } moduleSha)
            {
                digests.Add(moduleSha);
            }

            if (release.AssetIndexSha256 is { } indexSha)
            {
                digests.Add(indexSha);
                var index = await ReadAssetIndexAsync(key, indexSha, cancellationToken).ConfigureAwait(false);
                switch (index)
                {
                    case IReadOnlyList<AppAssetEntry> entries:
                        for (var j = 0; j < entries.Count; j++)
                        {
                            digests.Add(entries[j].Sha256);
                        }
                        break;
                    case HostingError:
                        return null;
                }
            }
        }

        return digests;
    }

    private BlobTracker GetTracker(AppKey key) =>
        _trackers.GetOrAdd(key.Id, static _ => new BlobTracker());

    private static string[] CollectRequiredDigests(string moduleSha256, AppAssetEntry[] sortedAssets)
    {
        var unique = new HashSet<string>(sortedAssets.Length + 1, StringComparer.Ordinal) { moduleSha256 };
        for (var i = 0; i < sortedAssets.Length; i++)
        {
            unique.Add(sortedAssets[i].Sha256);
        }
        return unique.ToArray();
    }

    private static HostingError MissingBlobsError(IReadOnlyList<string> missing)
    {
        var sample = string.Join(", ", missing.Take(5));
        var suffix = missing.Count > 5 ? $" (and {missing.Count - 5} more)" : string.Empty;
        return new HostingError(400, "missing_blobs", $"Upload missing blobs before creating a release: {sample}{suffix}.");
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not remove an inactive application blob.")]
    private static partial void CleanupFailed(ILogger logger);

    private sealed class BlobTracker
    {
        private readonly Lock _gate = new();
        private readonly Dictionary<string, DateTimeOffset> _lastTouched = new(StringComparer.Ordinal);
        private readonly HashSet<string> _candidates = new(StringComparer.Ordinal);

        public void Touch(string digest, DateTimeOffset now)
        {
            lock (_gate)
            {
                _lastTouched[digest] = now;
            }
        }

        public void TouchAll(string[] digests, DateTimeOffset now)
        {
            lock (_gate)
            {
                for (var i = 0; i < digests.Length; i++)
                {
                    _lastTouched[digests[i]] = now;
                }
            }
        }

        public void MarkCandidates(IEnumerable<string> digests, DateTimeOffset now)
        {
            lock (_gate)
            {
                foreach (var digest in digests)
                {
                    _candidates.Add(digest);
                    _lastTouched.TryAdd(digest, now);
                }
            }
        }

        public void RemoveAll(IReadOnlyList<string> digests)
        {
            lock (_gate)
            {
                for (var i = 0; i < digests.Count; i++)
                {
                    _lastTouched.Remove(digests[i]);
                    _candidates.Remove(digests[i]);
                }
            }
        }

        public List<string> ExpiredBefore(DateTimeOffset cutoff)
        {
            lock (_gate)
            {
                var expired = new List<string>();
                foreach (var (digest, touched) in _lastTouched)
                {
                    if (touched <= cutoff)
                    {
                        expired.Add(digest);
                    }
                }
                foreach (var digest in _candidates)
                {
                    if (!_lastTouched.ContainsKey(digest))
                    {
                        expired.Add(digest);
                    }
                }
                return expired;
            }
        }

        public void Remove(string digest)
        {
            lock (_gate)
            {
                _lastTouched.Remove(digest);
                _candidates.Remove(digest);
            }
        }
    }
}
