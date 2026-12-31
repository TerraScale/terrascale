using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace TerraScale.Hosting;

public delegate ValueTask CleanupPreviewData(AppRolloutRecord previous, AppRolloutRecord current, CancellationToken cancellationToken);

public sealed partial class AppRolloutService(
    AppRolloutStore store,
    IAppBlobs blobs,
    AppOrigins origins,
    ResolveAppLimits resolveLimits,
    AppPreflight preflight,
    TimeProvider time,
    ILogger<AppRolloutService> logger,
    AppModuleWarm? warm = null,
    AppRolloutCache? cache = null,
    CleanupPreviewData? cleanupPreviewData = null)
{
    private static readonly HostingError InvalidName = HostingError.Invalid(
        "Use 1–32 lowercase letters, digits or hyphens. Start with a letter and end with a letter or digit.");

    private void PublishIfCached(AppRolloutRecord record) => cache?.Publish(record);

    private HostedAppRolloutStatus PublishAndDescribeStatus(AppRolloutRecord record)
    {
        PublishIfCached(record);
        return DescribeStatus(record);
    }

    private HostedRolloutAppInfo PublishAndDescribeApp(AppRolloutRecord record)
    {
        PublishIfCached(record);
        return DescribeApp(record);
    }

    private HostedAutoRollbackStatus PublishAndDescribeAutoRollback(AppRolloutRecord record)
    {
        PublishIfCached(record);
        return new HostedAutoRollbackStatus(
            record.Key.ProjectId,
            record.Key.Name,
            record.Version,
            DescribeGuard(record.RollbackGuard));
    }

    private readonly union PreparedReleaseResult(PreparedRelease, HostingError);
    private sealed record PreparedRelease(AppReleaseRecord Release, AppManifest Manifest);

    private async ValueTask<PreparedReleaseResult> PrepareNewReleaseAsync(
        AppKey key,
        JsonElement manifestJson,
        string moduleSha256,
        IReadOnlyList<AppAssetEntry>? assets,
        AppPlanLimits limits,
        CancellationToken cancellationToken)
    {
        if (!AppOrigins.IsValidVersion(moduleSha256))
        {
            return HostingError.Invalid("Module digest must be a lowercase SHA-256 string.");
        }

        if (manifestJson.ValueKind != JsonValueKind.Object)
        {
            return HostingError.Invalid("Manifest must be a JSON object.");
        }

        var (sortedAssets, assetBytes, assetError) = AppReleaseDigest.ValidateAssets(assets);
        if (assetError is not null)
        {
            return assetError;
        }

        var manifestOutcome = AppManifestReader.Read(manifestJson, limits);
        if (manifestOutcome is HostingError manifestError)
        {
            return manifestError;
        }

        var manifest = manifestOutcome switch
        {
            AppManifest parsed => parsed,
            HostingError => throw new UnreachableException(),
        };

        if (!string.Equals(manifest.Name, key.Name, StringComparison.Ordinal))
        {
            return HostingError.Invalid($"Manifest name '{manifest.Name}' must match the app name '{key.Name}' in the URL.");
        }

        var requiredDigests = CollectRequiredDigests(moduleSha256, sortedAssets);
        var missingResult = await blobs.MissingAsync(key, requiredDigests, cancellationToken).ConfigureAwait(false);
        switch (missingResult)
        {
            case IReadOnlyList<string> missing when missing.Count > 0:
                return MissingBlobsError(missing);
            case IReadOnlyList<string>:
                break;
            case HostingError error:
                return error;
        }

        var moduleCheck = await VerifyModuleBlobAsync(key, moduleSha256, cancellationToken).ConfigureAwait(false);
        if (moduleCheck.Error is { } moduleError)
        {
            return moduleError;
        }

        string? assetIndexSha256 = null;
        if (sortedAssets.Length > 0)
        {
            var (indexBytes, indexDigest) = AppReleaseDigest.SerializeAssetIndex(sortedAssets);
            if (indexBytes.Length > AppReleaseLimits.MaxAssetIndexBytes)
            {
                return HostingError.Invalid($"The asset index exceeds {AppReleaseLimits.MaxAssetIndexBytes} bytes.");
            }

            await using var indexStream = new MemoryStream(indexBytes, writable: false);
            var indexPut = await blobs.PutAsync(key, indexDigest, indexStream, AppReleaseLimits.MaxAssetIndexBytes, cancellationToken).ConfigureAwait(false);
            if (indexPut is HostingError indexError)
            {
                return indexError;
            }

            assetIndexSha256 = indexDigest;
        }

        var version = AppReleaseDigest.ComputeVersion(moduleSha256, manifestJson, sortedAssets);
        var release = new AppReleaseRecord(
            Version: version,
            CreatedAt: time.GetUtcNow(),
            ModuleSha256: moduleSha256,
            ModuleBytes: moduleCheck.Bytes,
            Manifest: manifestJson.Clone(),
            AssetIndexSha256: assetIndexSha256,
            AssetCount: sortedAssets.Length,
            AssetBytes: assetBytes,
            NeedsRedeploy: false);

        return new PreparedRelease(release, manifest);
    }

    private async ValueTask<HostingResult> VerifyStoredReleaseAsync(
        AppKey key,
        AppReleaseRecord release,
        AppPlanLimits limits,
        CancellationToken cancellationToken)
    {
        if (release.NeedsRedeploy || release.ModuleSha256 is null || release.Manifest is not { } manifestJson)
        {
            return new HostingError(409, "needs_redeploy", "This release must be redeployed to the current format.");
        }

        var required = release.AssetIndexSha256 is { } idx
            ? new[] { release.ModuleSha256, idx }
            : [release.ModuleSha256];
        var missingResult = await blobs.MissingAsync(key, required, cancellationToken).ConfigureAwait(false);
        switch (missingResult)
        {
            case IReadOnlyList<string> missing when missing.Count > 0:
                return HostingError.Missing();
            case IReadOnlyList<string>:
                break;
            case HostingError error:
                return error;
        }

        var manifestOutcome = AppManifestReader.Read(manifestJson, limits);
        if (manifestOutcome is HostingError manifestError)
        {
            return manifestError;
        }

        var manifest = manifestOutcome switch
        {
            AppManifest parsed => parsed,
            HostingError => throw new UnreachableException(),
        };

        var source = new AppModuleSource(key, release.Version, release.ModuleSha256, manifest);
        return await RunWarmAndPreflightAsync(source, cancellationToken).ConfigureAwait(false);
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

    private static string[] CollectRequiredDigests(string moduleSha256, AppAssetEntry[] sortedAssets)
    {
        var unique = new HashSet<string>(sortedAssets.Length + 1, StringComparer.Ordinal) { moduleSha256 };
        for (var i = 0; i < sortedAssets.Length; i++)
        {
            unique.Add(sortedAssets[i].Sha256);
        }

        return [.. unique];
    }

    private static HostingError MissingBlobsError(IReadOnlyList<string> missing)
    {
        var sample = string.Join(", ", missing.Take(5));
        var suffix = missing.Count > 5 ? $" (and {missing.Count - 5} more)" : string.Empty;
        return new HostingError(400, "missing_blobs", $"Upload missing blobs before creating a release: {sample}{suffix}.");
    }

    private HostedPreviewInfo DescribePreview(AppKey key, AppPreviewRecord preview, IReadOnlyList<PreviewDataSet>? pending = null)
    {
        var summary = AppPreviewManifest.SummarizeBindings(
            preview.Release.Manifest,
            preview.DatabaseOverrides,
            preview.BucketOverrides);
        return new HostedPreviewInfo(
            ProjectId: key.ProjectId,
            Name: key.Name,
            Version: preview.Version,
            ShortVersion: preview.ShortVersion,
            Url: AppPreviewAddress.Url(origins, key, preview.Key is null ? preview.Version : AppPreviewAddress.Selector(preview.Key)),
            Host: AppPreviewAddress.FormatHost(origins, key, preview.Key is null ? preview.Version : AppPreviewAddress.Selector(preview.Key)),
            CreatedAt: preview.CreatedAt,
            ExpiresAt: preview.ExpiresAt,
            SharesLiveDatabases: summary.SharesLiveDatabases,
            SharesLiveBuckets: summary.SharesLiveBuckets,
            BindingWarning: summary.BindingWarning,
            EffectiveDatabases: summary.EffectiveDatabases,
            EffectiveBuckets: summary.EffectiveBuckets,
            DatabaseOverrides: preview.DatabaseOverrides,
            BucketOverrides: preview.BucketOverrides,
            CronsEnabled: false,
            QueuesEnabled: false,
            ModuleSha256: preview.Release.ModuleSha256,
            ModuleBytes: preview.Release.ModuleBytes,
            AssetIndexSha256: preview.Release.AssetIndexSha256,
            AssetCount: preview.Release.AssetCount,
            AssetBytes: preview.Release.AssetBytes,
            Timings: preview.Release.Timings, Key: preview.Key, Data: preview.Data,
            CopyState: pending?.FirstOrDefault(p => p.Key == preview.Key)?.Progress.State ?? "ready", Secrets: preview.Secrets);
    }

    private static HostedRolloutInfo? DescribeRollout(AppRolloutRecord record)
    {
        if (record.Rollout is not { } rollout || !string.Equals(rollout.BaselineVersion, record.Version, StringComparison.Ordinal))
        {
            return null;
        }

        return new HostedRolloutInfo(
            BaselineVersion: rollout.BaselineVersion,
            CandidateVersion: rollout.Candidate.Version,
            CandidateShortVersion: AppPreviewAddress.ShortVersion(rollout.Candidate.Version),
            Percentage: rollout.Percentage,
            StartedAt: rollout.StartedAt,
            UpdatedAt: rollout.UpdatedAt);
    }

    private static HostedRollbackGuardInfo? DescribeGuard(AppRollbackGuardState? guard)
    {
        if (guard is null)
        {
            return null;
        }

        return new HostedRollbackGuardInfo(
            Status: guard.Status switch
            {
                AppRollbackGuardStatus.Armed => "armed",
                AppRollbackGuardStatus.Tripped => "tripped",
                AppRollbackGuardStatus.Disarmed => "disarmed",
                _ => "disarmed",
            },
            Mode: guard.Mode switch
            {
                AppRollbackGuardMode.Release => "release",
                AppRollbackGuardMode.Rollout => "rollout",
                _ => "release",
            },
            TargetVersion: guard.TargetVersion,
            PreviousVersion: guard.PreviousVersion,
            ArmedAt: guard.ArmedAt,
            ExpiresAt: guard.ExpiresAt,
            WindowSeconds: guard.Policy.WindowSeconds,
            MinRequests: guard.Policy.MinRequests,
            MaxErrorRateDelta: guard.Policy.MaxErrorRateDelta,
            BaselineErrorRate: guard.BaselineErrorRate,
            BaselineRequests: guard.BaselineRequests,
            BaselineErrors: guard.BaselineErrors,
            TrippedAt: guard.TrippedAt,
            TripReason: guard.TripReason,
            ObservedRequests: guard.ObservedRequests,
            ObservedErrors: guard.ObservedErrors,
            ObservedErrorRate: guard.ObservedErrorRate,
            NodesReporting: guard.NodesReporting);
    }

    private HostedAppRolloutStatus DescribeStatus(AppRolloutRecord record) =>
        new(
            ProjectId: record.Key.ProjectId,
            Name: record.Key.Name,
            Url: origins.Url(record.Key),
            ActiveVersion: record.Version,
            UpdatedAt: record.UpdatedAt,
            Rollout: DescribeRollout(record),
            RollbackGuard: DescribeGuard(record.RollbackGuard));

    private HostedRolloutAppInfo DescribeApp(AppRolloutRecord record)
    {
        var now = time.GetUtcNow();
        var releases = new HostedReleaseInfo[record.Releases.Count];
        for (var i = 0; i < record.Releases.Count; i++)
        {
            var item = record.Releases[i];
            releases[i] = new HostedReleaseInfo(
                item.Version,
                item.CreatedAt,
                item.ModuleSha256,
                item.ModuleBytes,
                item.Manifest,
                item.AssetIndexSha256,
                item.AssetCount,
                item.AssetBytes,
                item.NeedsRedeploy,
                item.Timings);
        }

        var previews = new List<HostedPreviewInfo>(record.Previews.Count);
        for (var i = 0; i < record.Previews.Count; i++)
        {
            if (record.Previews[i].ExpiresAt > now)
            {
                previews.Add(DescribePreview(record.Key, record.Previews[i], record.Pending));
            }
        }

        return new HostedRolloutAppInfo(
            ProjectId: record.Key.ProjectId,
            Name: record.Key.Name,
            Url: origins.Url(record.Key),
            Version: record.Version,
            UpdatedAt: record.UpdatedAt,
            NeedsRedeploy: record.NeedsRedeploy,
            Releases: releases,
            Rollout: DescribeRollout(record),
            RollbackGuard: DescribeGuard(record.RollbackGuard),
            Previews: previews);
    }

    private static AppRollbackGuardState BuildGuard(
        AppRollbackGuardMode mode,
        string targetVersion,
        string previousVersion,
        AppAutoRollbackPolicy policy,
        AppWindowSample? baselineSample,
        DateTimeOffset now) =>
        new(
            Status: AppRollbackGuardStatus.Armed,
            Mode: mode,
            TargetVersion: targetVersion,
            PreviousVersion: previousVersion,
            ArmedAt: now,
            ExpiresAt: now + TimeSpan.FromMinutes(policy.MonitorMinutes),
            Policy: policy,
            BaselineErrorRate: baselineSample is { Total: > 0 } sample ? sample.ErrorRate : 0.0,
            BaselineRequests: baselineSample?.Total ?? 0,
            BaselineErrors: baselineSample?.Errors ?? 0);

    private static AppPreviewRecord? FindPreview(IReadOnlyList<AppPreviewRecord> previews, string versionOrShort, out bool ambiguous)
    {
        ambiguous = false;
        AppPreviewRecord? found = null;
        for (var i = 0; i < previews.Count; i++)
        {
            if (!AppPreviewAddress.MatchesVersion(previews[i].Version, versionOrShort))
            {
                continue;
            }

            if (found is not null)
            {
                ambiguous = true;
                return null;
            }

            found = previews[i];
        }

        return found;
    }

    private static List<AppPreviewRecord> UnexpiredPreviews(IReadOnlyList<AppPreviewRecord> previews, DateTimeOffset now, string? excludeVersion = null)
    {
        var kept = new List<AppPreviewRecord>(previews.Count);
        for (var i = 0; i < previews.Count; i++)
        {
            var preview = previews[i];
            if (preview.ExpiresAt <= now)
            {
                continue;
            }

            if (excludeVersion is not null && string.Equals(preview.Version, excludeVersion, StringComparison.Ordinal))
            {
                continue;
            }

            kept.Add(preview);
        }

        return kept;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Pruned {Count} expired preview(s) for project {ProjectId} app {AppName}.")]
    private static partial void LogPrunedPreviews(ILogger logger, int count, string projectId, string appName);
}
