using System.Diagnostics;

namespace TerraScale.Hosting;

public sealed partial class AppRolloutService
{
    public async ValueTask<HostedTenantPinListResult> ListTenantPinsAsync(AppKey key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!AppOrigins.IsValidName(key.Name))
        {
            return InvalidName;
        }

        return await store.GetAsync(key, cancellationToken).ConfigureAwait(false) switch
        {
            AppRolloutRecord record => DescribeTenantPins(record),
            HostingError error => error,
        };
    }

    public async ValueTask<HostedTenantPinResult> GetTenantPinAsync(AppKey key, string tenantId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!AppOrigins.IsValidName(key.Name))
        {
            return InvalidName;
        }

        if (string.IsNullOrWhiteSpace(tenantId))
        {
            return HostingError.Invalid("Tenant ID is required.");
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

        if (record.TenantPins is null || !record.TenantPins.Pins.TryGetValue(tenantId, out var pin))
        {
            return HostingError.Missing();
        }

        return DescribeTenantPin(pin);
    }

    public async ValueTask<HostedTenantPinResult> SetTenantPinAsync(
        AppKey key,
        string tenantId,
        SetTenantPinRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(request);
        if (!AppOrigins.IsValidName(key.Name))
        {
            return InvalidName;
        }

        if (string.IsNullOrWhiteSpace(tenantId) || tenantId.Length > 128)
        {
            return HostingError.Invalid("Tenant ID is invalid.");
        }

        if (!AppPreviewAddress.IsValidShortOrFullVersion(request.Version))
        {
            return HostingError.Invalid("version must be a lowercase hex SHA-256 version or 8-character short version.");
        }

        if (request.ExpectedVersion is not null && !AppOrigins.IsValidVersion(request.ExpectedVersion))
        {
            return HostingError.Invalid("expectedVersion must be a lowercase SHA-256 digest.");
        }

        var reason = string.IsNullOrWhiteSpace(request.Reason) ? null : request.Reason.Trim();
        if (reason is { Length: > AppRolloutLimits.MaxPinReasonLength })
        {
            return HostingError.Invalid($"reason must be at most {AppRolloutLimits.MaxPinReasonLength} characters.");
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

        var now = time.GetUtcNow();
        var target = ResolveKnownRelease(current, request.Version, now, out var expired, out var ambiguous);
        if (ambiguous)
        {
            return HostingError.Invalid("Short version matches multiple releases. Supply the full 64-character SHA-256 version.");
        }

        if (expired)
        {
            return new HostingError(410, "preview_expired", "This preview has expired and cannot be pinned.");
        }

        if (target is null)
        {
            return HostingError.Missing();
        }

        var limits = await resolveLimits(key.ProjectId, cancellationToken).ConfigureAwait(false);
        if (await VerifyStoredReleaseAsync(key, target, limits, cancellationToken).ConfigureAwait(false) is HostingError verifyError)
        {
            return verifyError;
        }

        var pins = current.TenantPins is not null
            ? new Dictionary<string, AppTenantPinRecord>(current.TenantPins.Pins, StringComparer.Ordinal)
            : new Dictionary<string, AppTenantPinRecord>(StringComparer.Ordinal);
        if (!pins.ContainsKey(tenantId) && pins.Count >= AppRolloutLimits.MaxTenantPins)
        {
            return new HostingError(409, "tenant_pin_limit", $"An app can keep at most {AppRolloutLimits.MaxTenantPins} tenant pins.");
        }

        var pin = new AppTenantPinRecord(tenantId, target.Version, now, reason);
        pins[tenantId] = pin;

        var releases = BuildPinnedReleasesMap(pins, current.TenantPins?.Releases, target);
        var nextState = new AppTenantPinsState(pins, releases);

        var saved = await store.SaveConditionalAsync(
            key,
            current.UpdatedAt,
            releases: null,
            previews: null,
            updatePreviews: false,
            rollout: null,
            updateRollout: false,
            rollbackGuard: null,
            updateRollbackGuard: false,
            cancellationToken,
            tenantPins: nextState,
            updateTenantPins: true).ConfigureAwait(false);
        if (saved is AppRolloutRecord savedRecord)
        {
            PublishIfCached(savedRecord);
            return DescribeTenantPin(pin);
        }

        return saved switch
        {
            AppRolloutRecord => throw new UnreachableException(),
            HostingError error => error,
        };
    }

    public async ValueTask<DeletedTenantPinResult> RemoveTenantPinAsync(
        AppKey key,
        string tenantId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!AppOrigins.IsValidName(key.Name))
        {
            return InvalidName;
        }

        if (string.IsNullOrWhiteSpace(tenantId))
        {
            return HostingError.Invalid("Tenant ID is required.");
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

        if (current.TenantPins is null || !current.TenantPins.Pins.TryGetValue(tenantId, out var existingPin))
        {
            return HostingError.Missing();
        }

        var pins = new Dictionary<string, AppTenantPinRecord>(current.TenantPins.Pins, StringComparer.Ordinal);
        pins.Remove(tenantId);

        AppTenantPinsState? nextState = pins.Count == 0
            ? null
            : new AppTenantPinsState(pins, BuildPinnedReleasesMap(pins, current.TenantPins.Releases, extra: null));

        var saved = await store.SaveConditionalAsync(
            key,
            current.UpdatedAt,
            releases: null,
            previews: null,
            updatePreviews: false,
            rollout: null,
            updateRollout: false,
            rollbackGuard: null,
            updateRollbackGuard: false,
            cancellationToken,
            tenantPins: nextState,
            updateTenantPins: true).ConfigureAwait(false);
        if (saved is AppRolloutRecord savedRecord)
        {
            PublishIfCached(savedRecord);
            return new DeletedTenantPinResponse(tenantId, existingPin.Version, true);
        }

        return saved switch
        {
            AppRolloutRecord => throw new UnreachableException(),
            HostingError error => error,
        };
    }

    public async ValueTask<ActivatedPinnedReleaseResult> ActivatePinnedReleaseAsync(
        AppKey key,
        string versionOrShort,
        ActivatePinnedReleaseRequest? request,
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
            return HostingError.Invalid("version must be a lowercase hex SHA-256 version or 8-character short version.");
        }

        if (request?.ExpectedVersion is not null && !AppOrigins.IsValidVersion(request.ExpectedVersion))
        {
            return HostingError.Invalid("expectedVersion must be a lowercase SHA-256 digest.");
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

        if (current.TenantPins is null || current.TenantPins.Releases.Count == 0)
        {
            return HostingError.Missing();
        }

        AppReleaseRecord? target = null;
        foreach (var (ver, rel) in current.TenantPins.Releases)
        {
            if (!AppPreviewAddress.MatchesVersion(ver, versionOrShort))
            {
                continue;
            }

            if (target is not null)
            {
                return HostingError.Invalid("Short version matches multiple pinned releases. Supply the full 64-character SHA-256 version.");
            }

            target = rel;
        }

        if (target is null)
        {
            return HostingError.Missing();
        }

        var limits = await resolveLimits(key.ProjectId, cancellationToken).ConfigureAwait(false);
        if (await VerifyStoredReleaseAsync(key, target, limits, cancellationToken).ConfigureAwait(false) is HostingError verifyError)
        {
            return verifyError;
        }

        var now = time.GetUtcNow();
        var remainingPins = new Dictionary<string, AppTenantPinRecord>(StringComparer.Ordinal);
        var clearedTenantIds = new List<string>();
        foreach (var (tenantId, pin) in current.TenantPins.Pins)
        {
            if (string.Equals(pin.Version, target.Version, StringComparison.Ordinal))
            {
                clearedTenantIds.Add(tenantId);
            }
            else
            {
                remainingPins[tenantId] = pin;
            }
        }

        clearedTenantIds.Sort(StringComparer.Ordinal);
        AppTenantPinsState? nextPins = remainingPins.Count == 0
            ? null
            : new AppTenantPinsState(remainingPins, BuildPinnedReleasesMap(remainingPins, current.TenantPins.Releases, extra: null));

        var nextReleases = BuildPromotedReleases(current.Releases, target);
        var nextPreviews = UnexpiredPreviews(current.Previews, now, excludeVersion: target.Version);
        AppRollbackGuardState? nextGuard = null;
        if (policy is not null && !string.Equals(target.Version, current.Version, StringComparison.Ordinal))
        {
            nextGuard = BuildGuard(AppRollbackGuardMode.Release, target.Version, current.Version, policy, baselineSample, now);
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
            cancellationToken,
            tenantPins: nextPins,
            updateTenantPins: true).ConfigureAwait(false);
        if (saved is AppRolloutRecord savedRecord)
        {
            PublishIfCached(savedRecord);
            return new ActivatedPinnedReleaseInfo(
                App: DescribeApp(savedRecord),
                ActivatedVersion: target.Version,
                ClearedPinCount: clearedTenantIds.Count,
                ClearedTenantIds: clearedTenantIds);
        }

        return saved switch
        {
            AppRolloutRecord => throw new UnreachableException(),
            HostingError error => error,
        };
    }

    private static AppReleaseRecord? ResolveKnownRelease(
        AppRolloutRecord record,
        string versionOrShort,
        DateTimeOffset now,
        out bool expired,
        out bool ambiguous)
    {
        expired = false;
        ambiguous = false;
        var candidates = new Dictionary<string, AppReleaseRecord>(StringComparer.Ordinal);

        for (var i = 0; i < record.Releases.Count; i++)
        {
            var rel = record.Releases[i];
            if (AppPreviewAddress.MatchesVersion(rel.Version, versionOrShort))
            {
                candidates.TryAdd(rel.Version, rel);
            }
        }

        if (record.Rollout is { } rollout && AppPreviewAddress.MatchesVersion(rollout.Candidate.Version, versionOrShort))
        {
            candidates.TryAdd(rollout.Candidate.Version, rollout.Candidate);
        }

        if (record.TenantPins is not null)
        {
            foreach (var (ver, rel) in record.TenantPins.Releases)
            {
                if (AppPreviewAddress.MatchesVersion(ver, versionOrShort))
                {
                    candidates.TryAdd(ver, rel);
                }
            }
        }

        for (var i = 0; i < record.Previews.Count; i++)
        {
            var preview = record.Previews[i];
            if (!AppPreviewAddress.MatchesVersion(preview.Version, versionOrShort))
            {
                continue;
            }

            if (preview.ExpiresAt <= now)
            {
                if (!candidates.ContainsKey(preview.Version))
                {
                    expired = true;
                }
            }
            else
            {
                candidates.TryAdd(preview.Version, preview.Release);
            }
        }

        if (candidates.Count > 1)
        {
            ambiguous = true;
            return null;
        }

        if (candidates.Count == 1)
        {
            expired = false;
            foreach (var rel in candidates.Values)
            {
                return rel;
            }
        }

        return null;
    }

    private static Dictionary<string, AppReleaseRecord> BuildPinnedReleasesMap(
        IReadOnlyDictionary<string, AppTenantPinRecord> pins,
        IReadOnlyDictionary<string, AppReleaseRecord>? existing,
        AppReleaseRecord? extra)
    {
        var map = new Dictionary<string, AppReleaseRecord>(StringComparer.Ordinal);
        foreach (var pin in pins.Values)
        {
            if (map.ContainsKey(pin.Version))
            {
                continue;
            }

            if (extra is not null && string.Equals(extra.Version, pin.Version, StringComparison.Ordinal))
            {
                map[pin.Version] = extra;
            }
            else if (existing is not null && existing.TryGetValue(pin.Version, out var found))
            {
                map[pin.Version] = found;
            }
        }

        return map;
    }

    private static HostedTenantPinInfo DescribeTenantPin(AppTenantPinRecord pin) =>
        new(pin.TenantId, pin.Version, AppPreviewAddress.ShortVersion(pin.Version), pin.PinnedAt, pin.Reason);

    private static HostedTenantPinList DescribeTenantPins(AppRolloutRecord record)
    {
        if (record.TenantPins is null || record.TenantPins.Pins.Count == 0)
        {
            return new HostedTenantPinList(record.Key.ProjectId, record.Key.Name, record.Version, []);
        }

        var items = record.TenantPins.Pins.Values
            .OrderBy(static p => p.TenantId, StringComparer.Ordinal)
            .Select(DescribeTenantPin)
            .ToArray();
        return new HostedTenantPinList(record.Key.ProjectId, record.Key.Name, record.Version, items);
    }
}
