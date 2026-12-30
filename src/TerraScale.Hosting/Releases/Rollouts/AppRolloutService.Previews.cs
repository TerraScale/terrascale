using System.Diagnostics;

namespace TerraScale.Hosting;

public sealed partial class AppRolloutService
{
    public async ValueTask<HostedPreviewListResult> ListPreviewsAsync(AppKey key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!AppOrigins.IsValidName(key.Name))
        {
            return InvalidName;
        }

        var loaded = await store.GetAsync(key, cancellationToken).ConfigureAwait(false);
        return loaded switch
        {
            AppRolloutRecord record => DescribeUnexpiredPreviews(record),
            HostingError error => error,
        };
    }

    public async ValueTask<HostedPreviewResult> GetPreviewAsync(AppKey key, string versionOrShort, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!AppOrigins.IsValidName(key.Name))
        {
            return InvalidName;
        }

        if (!AppPreviewAddress.IsValidShortOrFullVersion(versionOrShort))
        {
            return HostingError.Invalid("Preview version must be a lowercase hex version or 8-character short version.");
        }

        var loaded = await store.GetAsync(key, cancellationToken).ConfigureAwait(false);
        if (loaded is HostingError loadError)
        {
            return loadError;
        }

        var record = loaded switch
        {
            AppRolloutRecord r => r,
            HostingError => throw new UnreachableException(),
        };

        var preview = FindPreview(record.Previews, versionOrShort, out var ambiguous);
        if (ambiguous)
        {
            return HostingError.Invalid("Short version matches multiple previews. Supply the full 64-character SHA-256 version.");
        }

        if (preview is null || preview.ExpiresAt <= time.GetUtcNow())
        {
            return HostingError.Missing();
        }

        return DescribePreview(key, preview);
    }

    public async ValueTask<HostedPreviewResult> CreatePreviewAsync(
        AppKey key,
        CreateAppPreviewRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(request);
        if (!AppOrigins.IsValidName(key.Name))
        {
            return InvalidName;
        }

        if (request.ExpectedVersion is not null && !AppOrigins.IsValidVersion(request.ExpectedVersion))
        {
            return HostingError.Invalid("Expected version must be a lowercase SHA-256 digest.");
        }

        var loaded = await store.GetAsync(key, cancellationToken).ConfigureAwait(false);
        if (loaded is HostingError loadError)
        {
            return loadError;
        }

        var current = loaded switch
        {
            AppRolloutRecord r => r,
            HostingError => throw new UnreachableException(),
        };

        if (request.ExpectedVersion is not null && !string.Equals(request.ExpectedVersion, current.Version, StringComparison.Ordinal))
        {
            return HostingError.Conflict();
        }

        var limits = await resolveLimits(key.ProjectId, cancellationToken).ConfigureAwait(false);
        var preparedResult = await PrepareNewReleaseAsync(key, request.Manifest, request.Module, request.Assets, limits, cancellationToken).ConfigureAwait(false);
        if (preparedResult is HostingError prepError)
        {
            return prepError;
        }

        var prepared = preparedResult switch
        {
            PreparedRelease ok => ok,
            HostingError => throw new UnreachableException(),
        };

        if (AppPreviewManifest.ValidateOverrides(prepared.Manifest, request.DatabaseOverrides, request.BucketOverrides) is { } overrideError)
        {
            return overrideError;
        }

        var effectiveManifestResult = AppPreviewManifest.BuildEffectiveManifest(
            request.Manifest,
            request.DatabaseOverrides,
            request.BucketOverrides,
            limits);
        if (effectiveManifestResult is HostingError effectiveError)
        {
            return effectiveError;
        }

        var effectiveManifestJson = effectiveManifestResult switch
        {
            System.Text.Json.JsonElement el => el,
            HostingError => throw new UnreachableException(),
        };

        var effectiveParsed = AppManifestReader.Read(effectiveManifestJson, limits);
        if (effectiveParsed is HostingError parsedError)
        {
            return parsedError;
        }

        var effectiveManifest = effectiveParsed switch
        {
            AppManifest m => m,
            HostingError => throw new UnreachableException(),
        };

        var source = new AppModuleSource(key, prepared.Release.Version, prepared.Release.ModuleSha256!, effectiveManifest);
        if (await RunWarmAndPreflightAsync(source, cancellationToken).ConfigureAwait(false) is HostingError preflightError)
        {
            return preflightError;
        }

        var now = time.GetUtcNow();
        var shortVersion = AppPreviewAddress.ShortVersion(prepared.Release.Version);
        var nextPreviews = UnexpiredPreviews(current.Previews, now, excludeVersion: prepared.Release.Version);

        for (var i = 0; i < nextPreviews.Count; i++)
        {
            if (string.Equals(nextPreviews[i].ShortVersion, shortVersion, StringComparison.Ordinal))
            {
                return new HostingError(409, "preview_short_version_conflict", "Another active preview shares the same 8-character short version.");
            }
        }

        if (nextPreviews.Count >= AppRolloutLimits.MaxPreviews)
        {
            return new HostingError(409, "preview_limit", $"An app can keep at most {AppRolloutLimits.MaxPreviews} active previews.");
        }

        var dbOverrides = NormalizeOverrides(request.DatabaseOverrides);
        var bucketOverrides = NormalizeOverrides(request.BucketOverrides);
        var preview = new AppPreviewRecord(
            Version: prepared.Release.Version,
            ShortVersion: shortVersion,
            CreatedAt: now,
            ExpiresAt: now + AppRolloutLimits.PreviewLifetime,
            Release: prepared.Release,
            DatabaseOverrides: dbOverrides,
            BucketOverrides: bucketOverrides);
        nextPreviews.Insert(0, preview);

        var saved = await store.SaveConditionalAsync(
            key,
            current.UpdatedAt,
            releases: null,
            previews: nextPreviews,
            updatePreviews: true,
            rollout: null,
            updateRollout: false,
            rollbackGuard: null,
            updateRollbackGuard: false,
            cancellationToken).ConfigureAwait(false);
        if (saved is AppRolloutRecord savedRecord)
        {
            PublishIfCached(savedRecord);
            return DescribePreview(key, preview);
        }

        return saved switch
        {
            AppRolloutRecord => throw new UnreachableException(),
            HostingError error => error,
        };
    }

    public async ValueTask<HostedRolloutAppResult> PromotePreviewAsync(
        AppKey key,
        string versionOrShort,
        PromoteAppPreviewRequest? request,
        AppWindowSample? baselineSample,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!AppOrigins.IsValidName(key.Name))
        {
            return InvalidName;
        }

        if (!AppPreviewAddress.IsValidShortOrFullVersion(versionOrShort))
        {
            return HostingError.Invalid("Preview version must be a lowercase hex version or 8-character short version.");
        }

        if (request?.ExpectedVersion is not null && !AppOrigins.IsValidVersion(request.ExpectedVersion))
        {
            return HostingError.Invalid("Expected version must be a lowercase SHA-256 digest.");
        }

        AppAutoRollbackPolicy? policy = null;
        if (request?.AutoRollback is { Enabled: true } guardConfig)
        {
            var policyResult = AppAutoRollbackPolicy.Validate(guardConfig);
            if (policyResult is HostingError policyError)
            {
                return policyError;
            }

            policy = policyResult switch
            {
                AppAutoRollbackPolicy p => p,
                HostingError => throw new UnreachableException(),
            };
        }

        var loaded = await store.GetAsync(key, cancellationToken).ConfigureAwait(false);
        if (loaded is HostingError loadError)
        {
            return loadError;
        }

        var current = loaded switch
        {
            AppRolloutRecord r => r,
            HostingError => throw new UnreachableException(),
        };

        if (request?.ExpectedVersion is not null && !string.Equals(request.ExpectedVersion, current.Version, StringComparison.Ordinal))
        {
            return HostingError.Conflict();
        }

        var preview = FindPreview(current.Previews, versionOrShort, out var ambiguous);
        if (ambiguous)
        {
            return HostingError.Invalid("Short version matches multiple previews. Supply the full 64-character SHA-256 version.");
        }

        if (preview is null)
        {
            return HostingError.Missing();
        }

        var now = time.GetUtcNow();
        if (preview.ExpiresAt <= now)
        {
            return new HostingError(410, "preview_expired", "This preview has expired. Create a new preview before promoting.");
        }

        var limits = await resolveLimits(key.ProjectId, cancellationToken).ConfigureAwait(false);
        if (await VerifyStoredReleaseAsync(key, preview.Release, limits, cancellationToken).ConfigureAwait(false) is HostingError verifyError)
        {
            return verifyError;
        }

        var nextReleases = BuildPromotedReleases(current.Releases, preview.Release);
        var nextPreviews = UnexpiredPreviews(current.Previews, now, excludeVersion: preview.Version);
        AppRollbackGuardState? nextGuard = null;
        if (policy is not null && !string.Equals(preview.Version, current.Version, StringComparison.Ordinal))
        {
            nextGuard = BuildGuard(AppRollbackGuardMode.Release, preview.Version, current.Version, policy, baselineSample, now);
        }

        var saved = await store.SaveConditionalAsync(
            key,
            current.UpdatedAt,
            releases: nextReleases,
            previews: nextPreviews,
            updatePreviews: true,
            rollout: null,
            updateRollout: true,
            rollbackGuard: nextGuard,
            updateRollbackGuard: true,
            cancellationToken).ConfigureAwait(false);
        if (saved is AppRolloutRecord savedRecord)
        {
            PublishIfCached(savedRecord);
            return DescribeApp(savedRecord);
        }

        return saved switch
        {
            AppRolloutRecord => throw new UnreachableException(),
            HostingError error => error,
        };
    }

    public async ValueTask<DeletedAppPreviewResult> DeletePreviewAsync(
        AppKey key,
        string versionOrShort,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!AppOrigins.IsValidName(key.Name))
        {
            return InvalidName;
        }

        if (!AppPreviewAddress.IsValidShortOrFullVersion(versionOrShort))
        {
            return HostingError.Invalid("Preview version must be a lowercase hex version or 8-character short version.");
        }

        var loaded = await store.GetAsync(key, cancellationToken).ConfigureAwait(false);
        if (loaded is HostingError loadError)
        {
            return loadError;
        }

        var current = loaded switch
        {
            AppRolloutRecord r => r,
            HostingError => throw new UnreachableException(),
        };

        var preview = FindPreview(current.Previews, versionOrShort, out var ambiguous);
        if (ambiguous)
        {
            return HostingError.Invalid("Short version matches multiple previews. Supply the full 64-character SHA-256 version.");
        }

        if (preview is null)
        {
            return HostingError.Missing();
        }

        var now = time.GetUtcNow();
        var nextPreviews = UnexpiredPreviews(current.Previews, now, excludeVersion: preview.Version);
        var saved = await store.SaveConditionalAsync(
            key,
            current.UpdatedAt,
            releases: null,
            previews: nextPreviews,
            updatePreviews: true,
            rollout: null,
            updateRollout: false,
            rollbackGuard: null,
            updateRollbackGuard: false,
            cancellationToken).ConfigureAwait(false);
        if (saved is AppRolloutRecord savedRecord)
        {
            PublishIfCached(savedRecord);
            return new DeletedAppPreviewResponse(preview.Version, preview.ShortVersion, true);
        }

        return saved switch
        {
            AppRolloutRecord => throw new UnreachableException(),
            HostingError error => error,
        };
    }

    public async ValueTask<int> PruneExpiredPreviewsAsync(AppKey key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        var loaded = await store.GetAsync(key, cancellationToken).ConfigureAwait(false);
        if (loaded is not AppRolloutRecord current || current.Previews.Count == 0)
        {
            return 0;
        }

        var now = time.GetUtcNow();
        var kept = UnexpiredPreviews(current.Previews, now);
        var removed = current.Previews.Count - kept.Count;
        if (removed == 0)
        {
            return 0;
        }

        var saved = await store.SaveConditionalAsync(
            key,
            current.UpdatedAt,
            releases: null,
            previews: kept,
            updatePreviews: true,
            rollout: null,
            updateRollout: false,
            rollbackGuard: null,
            updateRollbackGuard: false,
            cancellationToken).ConfigureAwait(false);
        if (saved is AppRolloutRecord savedRecord)
        {
            PublishIfCached(savedRecord);
            LogPrunedPreviews(logger, removed, key.ProjectId, key.Name);
            return removed;
        }

        return 0;
    }

    public async ValueTask<int> PruneAllExpiredPreviewsAsync(CancellationToken cancellationToken)
    {
        var active = await store.ListActiveAsync(cancellationToken).ConfigureAwait(false);
        if (active is not IReadOnlyList<AppRolloutRecord> records)
        {
            return 0;
        }

        var now = time.GetUtcNow();
        var totalRemoved = 0;
        for (var i = 0; i < records.Count; i++)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            var record = records[i];
            var hasExpired = false;
            for (var j = 0; j < record.Previews.Count; j++)
            {
                if (record.Previews[j].ExpiresAt <= now)
                {
                    hasExpired = true;
                    break;
                }
            }

            if (hasExpired)
            {
                totalRemoved += await PruneExpiredPreviewsAsync(record.Key, cancellationToken).ConfigureAwait(false);
            }
        }

        return totalRemoved;
    }

    private HostedPreviewList DescribeUnexpiredPreviews(AppRolloutRecord record)
    {
        var now = time.GetUtcNow();
        var items = new List<HostedPreviewInfo>(record.Previews.Count);
        for (var i = 0; i < record.Previews.Count; i++)
        {
            if (record.Previews[i].ExpiresAt > now)
            {
                items.Add(DescribePreview(record.Key, record.Previews[i]));
            }
        }

        return new HostedPreviewList(items);
    }

    private static AppReleaseRecord[] BuildPromotedReleases(
        IReadOnlyList<AppReleaseRecord> currentReleases,
        AppReleaseRecord promoted) =>
        [promoted, .. currentReleases.Where(item => !string.Equals(item.Version, promoted.Version, StringComparison.Ordinal)).Take(AppReleaseLimits.MaxReleases - 1)];

    private static Dictionary<string, string>? NormalizeOverrides(IReadOnlyDictionary<string, string>? overrides)
    {
        if (overrides is null || overrides.Count == 0)
        {
            return null;
        }

        return new Dictionary<string, string>(overrides, StringComparer.Ordinal);
    }
}
