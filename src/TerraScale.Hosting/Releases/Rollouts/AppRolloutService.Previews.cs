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
        bool canCopy,
        string secretPolicy,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        var started = time.GetTimestamp();
        ArgumentNullException.ThrowIfNull(request);
        if (AppDeployment.Validate(request.Deploy) is { } deployError)
        {
            return deployError;
        }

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

        var now = time.GetUtcNow();
        var existing = current.Previews.FirstOrDefault(p => request.Key is not null && p.Key == request.Key && p.ExpiresAt > now);
        var pending = current.Pending?.FirstOrDefault(p => p.Key == request.Key && p.ExpiresAt > now);
        var data = request.Data ?? pending?.Data ?? existing?.Data ?? "live";
        if (data is not ("empty" or "copy" or "live") || (request.Key is not null && !AppPreviewAddress.ValidKey(request.Key)))
        {
            return HostingError.Invalid("Choose empty, copy or live and a key of 1 to 40 lowercase letters, digits or hyphens.");
        }
        if (data == "copy" && !canCopy)
        {
            return new HostingError(403, "copy_denied", "Use a project admin credential to copy production data.");
        }
        if (data != "live")
        {
            if (request.Key is null || request.DatabaseOverrides is { Count: > 0 } || prepared.Manifest.Databases.Values.Any(d => d.Tenant))
            {
                return HostingError.Invalid("Use a preview key and regular database bindings without overrides.");
            }
            IReadOnlyDictionary<string, string>? bindings;
            if (pending is not null)
            {
                if (pending.Data != data || pending.Progress.State != "ready" ||
                    pending.Progress.Databases.Any(db => !prepared.Manifest.Databases.TryGetValue(db.Bind, out var binding) || binding.Name != db.Source))
                {
                    return CopyNotReady;
                }
                bindings = pending.Progress.Databases.ToDictionary(db => db.Bind, db => db.Name, StringComparer.Ordinal);
            }
            else
            {
                bindings = existing?.Data == data ? existing.DatabaseOverrides : null;
                if (existing?.Release.Manifest is not { } manifest || existing.Data != data ||
                    !SameSources(manifest, prepared.Manifest))
                {
                    return CopyNotReady;
                }
            }
            if (prepared.Manifest.Databases.Count != (bindings?.Count ?? 0)
                || prepared.Manifest.Databases.Keys.Any(bind => bindings?.ContainsKey(bind) != true))
            {
                return CopyNotReady;
            }
            request = request with { DatabaseOverrides = bindings };
        }
        else if (request.Key is not null && request.DatabaseOverrides is { Count: > 0 })
        {
            return HostingError.Invalid("Use --db only for a preview without a key.");
        }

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

        var scope = new AppPreviewScope($"{request.Key ?? prepared.Release.Version}/{now.UtcTicks}", secretPolicy);
        var source = new AppModuleSource(key with { Preview = scope }, prepared.Release.Version, prepared.Release.ModuleSha256!, effectiveManifest);
        if (await RunWarmAndPreflightAsync(source, cancellationToken).ConfigureAwait(false) is HostingError preflightError)
        {
            return preflightError;
        }

        var shortVersion = AppPreviewAddress.ShortVersion(prepared.Release.Version);
        var nextPreviews = UnexpiredPreviews(current.Previews, now);
        nextPreviews.RemoveAll(p => request.Key is null
            ? p.Key is null && p.Version == prepared.Release.Version
            : p.Key == request.Key);

        for (var i = 0; i < nextPreviews.Count; i++)
        {
            if (request.Key is null
                ? nextPreviews[i].Key is null && nextPreviews[i].ShortVersion == shortVersion
                : nextPreviews[i].Key is { } other && AppPreviewAddress.Selector(other) == AppPreviewAddress.Selector(request.Key))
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
            Release: prepared.Release with { Timings = AppDeployment.Measure(time, started, request.Deploy) },
            DatabaseOverrides: dbOverrides,
            BucketOverrides: bucketOverrides, Key: request.Key, Data: data, Secrets: secretPolicy);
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
            cancellationToken, pending: current.Pending?.Where(p => p.Key != request.Key).ToArray()).ConfigureAwait(false);
        if (saved is AppRolloutRecord savedRecord)
        {
            PublishIfCached(savedRecord);
            if (cleanupPreviewData is not null)
            {
                await cleanupPreviewData(current, savedRecord, cancellationToken).ConfigureAwait(false);
            }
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
        var started = time.GetTimestamp();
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

        var candidates = request?.Key is { } selectedKey
            ? current.Previews.Where(p => p.Key == selectedKey).ToArray()
            : current.Previews;
        var preview = FindPreview(candidates, versionOrShort, out var ambiguous);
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

        var promoted = preview.Release with { Timings = AppDeployment.Promote(time, started, preview.Release.Timings) };
        var nextReleases = BuildPromotedReleases(current.Releases, promoted);
        var nextPreviews = UnexpiredPreviews(current.Previews, now);
        nextPreviews.Remove(preview);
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
            cancellationToken, pending: current.Pending?.Where(p => p.Key != preview.Key).ToArray()).ConfigureAwait(false);
        if (saved is AppRolloutRecord savedRecord)
        {
            PublishIfCached(savedRecord);
            if (cleanupPreviewData is not null)
            {
                await cleanupPreviewData(current, savedRecord, cancellationToken).ConfigureAwait(false);
            }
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
        var nextPreviews = UnexpiredPreviews(current.Previews, now);
        nextPreviews.Remove(preview);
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
            cancellationToken, pending: current.Pending?.Where(p => p.Key != preview.Key).ToArray()).ConfigureAwait(false);
        if (saved is AppRolloutRecord savedRecord)
        {
            PublishIfCached(savedRecord);
            if (cleanupPreviewData is not null)
            {
                await cleanupPreviewData(current, savedRecord, cancellationToken).ConfigureAwait(false);
            }
            return new DeletedAppPreviewResponse(preview.Version, preview.ShortVersion, true);
        }

        return saved switch
        {
            AppRolloutRecord => throw new UnreachableException(),
            HostingError error => error,
        };
    }

    private static readonly HostingError CopyNotReady = new(409, "database_copying", "Prepare the preview databases and wait for them to finish.");

    private static bool SameSources(System.Text.Json.JsonElement raw, AppManifest manifest)
    {
        var sources = AppPreviewManifest.SummarizeBindings(raw, null, null).EffectiveDatabases;
        return sources.Count == manifest.Databases.Count &&
            manifest.Databases.All(pair => sources.TryGetValue(pair.Key, out var name) && name == pair.Value.Name);
    }

    public async ValueTask<DeletedAppPreviewResult> DeletePreviewByKeyAsync(AppKey key, string previewKey, CancellationToken ct)
    {
        if (!AppPreviewAddress.ValidKey(previewKey) || !AppOrigins.IsValidName(key.Name))
        {
            return HostingError.Invalid("Choose a valid app name and preview key.");
        }
        var loaded = await store.GetAsync(key, ct);
        if (loaded is HostingError error)
        {
            return error.Status == 404 ? new DeletedAppPreviewResponse("", "", false) : error;
        }
        var current = loaded switch
        {
            AppRolloutRecord record => record,
            HostingError => throw new UnreachableException(),
        };
        var preview = current.Previews.FirstOrDefault(p => p.Key == previewKey);
        if (preview is null && current.Pending?.Any(p => p.Key == previewKey) != true)
        {
            return new DeletedAppPreviewResponse("", "", false);
        }
        var saved = await store.SaveConditionalAsync(key, current.UpdatedAt, null,
            current.Previews.Where(p => p.Key != previewKey).ToArray(), true, null, false, null, false, ct,
            pending: current.Pending?.Where(p => p.Key != previewKey).ToArray());
        if (saved is AppRolloutRecord updated)
        {
            PublishIfCached(updated);
            if (cleanupPreviewData is not null)
            {
                await cleanupPreviewData(current, updated, ct).ConfigureAwait(false);
            }
        }
        return saved switch
        {
            AppRolloutRecord => new DeletedAppPreviewResponse(preview?.Version ?? "", preview?.ShortVersion ?? "", true),
            HostingError failed => failed,
        };
    }

    public async ValueTask<int> PruneExpiredPreviewsAsync(AppKey key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        var loaded = await store.GetAsync(key, cancellationToken).ConfigureAwait(false);
        if (loaded is not AppRolloutRecord current)
        {
            return 0;
        }

        var now = time.GetUtcNow();
        var kept = UnexpiredPreviews(current.Previews, now);
        var removed = current.Previews.Count - kept.Count;
        if (removed == 0 && current.Pending?.Any(p => p.ExpiresAt <= now) != true)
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
            cancellationToken, pending: current.Pending?.Where(p => p.ExpiresAt > now).ToArray()).ConfigureAwait(false);
        if (saved is AppRolloutRecord savedRecord)
        {
            PublishIfCached(savedRecord);
            if (cleanupPreviewData is not null)
            {
                await cleanupPreviewData(current, savedRecord, cancellationToken).ConfigureAwait(false);
            }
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
            var hasExpired = record.Pending?.Any(p => p.ExpiresAt <= now) == true;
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
                items.Add(DescribePreview(record.Key, record.Previews[i], record.Pending));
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
