using System.Diagnostics;

namespace TerraScale.Hosting;

public sealed partial class AppRolloutService
{
    public async ValueTask<HostedAppRolloutStatusResult> GetRolloutStatusAsync(AppKey key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!AppOrigins.IsValidName(key.Name))
        {
            return InvalidName;
        }

        return await store.GetAsync(key, cancellationToken).ConfigureAwait(false) switch
        {
            AppRolloutRecord record => DescribeStatus(record),
            HostingError error => error,
        };
    }

    public async ValueTask<HostedAppRolloutStatusResult> StartRolloutAsync(
        AppKey key,
        StartAppRolloutRequest request,
        AppWindowSample? baselineSample,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        var started = time.GetTimestamp();
        ArgumentNullException.ThrowIfNull(request);
        if (!AppOrigins.IsValidName(key.Name))
        {
            return InvalidName;
        }

        if (request.Percentage is < 1 or > 99)
        {
            return HostingError.Invalid("percentage must be between 1 and 99 when starting a rollout.");
        }

        if (request.ExpectedVersion is not null && !AppOrigins.IsValidVersion(request.ExpectedVersion))
        {
            return HostingError.Invalid("Expected version must be a lowercase SHA-256 digest.");
        }

        if (AppDeployment.Validate(request.Deploy) is { } deployError)
        {
            return deployError;
        }

        var hasVersion = !string.IsNullOrEmpty(request.Version);
        var hasInline = request.Manifest is not null || !string.IsNullOrEmpty(request.Module);
        if (hasVersion == hasInline)
        {
            return HostingError.Invalid("Supply either version (existing release or preview) or manifest + module to start a rollout.");
        }

        AppAutoRollbackPolicy? policy = null;
        if (request.AutoRollback is { Enabled: true } guardConfig)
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

        if (request.ExpectedVersion is not null && !string.Equals(request.ExpectedVersion, current.Version, StringComparison.Ordinal))
        {
            return HostingError.Conflict();
        }

        if (current.Rollout is { } active && string.Equals(active.BaselineVersion, current.Version, StringComparison.Ordinal))
        {
            return new HostingError(409, "rollout_active", "A gradual rollout is already active. Update, finish, or abort it before starting another.");
        }

        var now = time.GetUtcNow();
        var limits = await resolveLimits(key.ProjectId, cancellationToken).ConfigureAwait(false);
        AppReleaseRecord candidate;

        if (hasVersion)
        {
            if (!AppPreviewAddress.IsValidShortOrFullVersion(request.Version))
            {
                return HostingError.Invalid("version must be a lowercase hex SHA-256 version or 8-character short version.");
            }

            var found = ResolveKnownRelease(current, request.Version!, now, out var expired, out var ambiguous);
            if (ambiguous)
            {
                return HostingError.Invalid("Short version matches multiple releases. Supply the full 64-character SHA-256 version.");
            }

            if (expired)
            {
                return new HostingError(410, "preview_expired", "This preview has expired. Create a new preview to roll it out.");
            }

            if (found is null)
            {
                return HostingError.Missing();
            }

            candidate = found;

            if (await VerifyStoredReleaseAsync(key, candidate, limits, cancellationToken).ConfigureAwait(false) is HostingError verifyError)
            {
                return verifyError;
            }
        }
        else
        {
            if (request.Manifest is not { } manifestJson || string.IsNullOrEmpty(request.Module))
            {
                return HostingError.Invalid("Both manifest and module are required when starting a rollout inline.");
            }

            var preparedResult = await PrepareNewReleaseAsync(key, manifestJson, request.Module, request.Assets, limits, cancellationToken).ConfigureAwait(false);
            if (preparedResult is HostingError prepError)
            {
                return prepError;
            }

            var prepared = preparedResult switch
            {
                PreparedRelease ok => ok,
                HostingError => throw new UnreachableException(),
            };

            var source = new AppModuleSource(key, prepared.Release.Version, prepared.Release.ModuleSha256!, prepared.Manifest);
            if (await RunWarmAndPreflightAsync(source, cancellationToken).ConfigureAwait(false) is HostingError preflightError)
            {
                return preflightError;
            }

            candidate = prepared.Release with { Timings = AppDeployment.Measure(time, started, request.Deploy) };
        }

        if (string.Equals(candidate.Version, current.Version, StringComparison.Ordinal))
        {
            return HostingError.Invalid("The candidate version is already the active live release.");
        }

        var rolloutState = new AppRolloutState(
            BaselineVersion: current.Version,
            Candidate: candidate,
            Percentage: request.Percentage,
            StartedAt: now,
            UpdatedAt: now,
            Salt: AppRolloutBucketing.NewSalt());

        var nextGuard = policy is not null
            ? BuildGuard(AppRollbackGuardMode.Rollout, candidate.Version, current.Version, policy, baselineSample, now)
            : null;

        var saved = await store.SaveConditionalAsync(
            key,
            current.UpdatedAt,
            releases: null,
            previews: null,
            updatePreviews: false,
            rollout: rolloutState,
            updateRollout: true,
            rollbackGuard: nextGuard,
            updateRollbackGuard: true,
            cancellationToken).ConfigureAwait(false);
        return saved switch
        {
            AppRolloutRecord record => PublishAndDescribeStatus(record),
            HostingError error => error,
        };
    }

    public async ValueTask<HostedAppRolloutStatusResult> UpdateRolloutAsync(
        AppKey key,
        UpdateAppRolloutRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(request);
        if (!AppOrigins.IsValidName(key.Name))
        {
            return InvalidName;
        }

        if (request.Percentage == 100)
        {
            return HostingError.Invalid("Use the finish endpoint to promote the rollout to 100%.");
        }

        if (request.Percentage is < 0 or > 99)
        {
            return HostingError.Invalid("percentage must be between 0 and 99.");
        }

        if (request.ExpectedCandidateVersion is not null && !AppOrigins.IsValidVersion(request.ExpectedCandidateVersion))
        {
            return HostingError.Invalid("expectedCandidateVersion must be a lowercase SHA-256 digest.");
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

        if (current.Rollout is not { } active || !string.Equals(active.BaselineVersion, current.Version, StringComparison.Ordinal))
        {
            return new HostingError(404, "rollout_not_active", "No gradual rollout is currently active for this app.");
        }

        if (request.ExpectedCandidateVersion is not null
            && !string.Equals(request.ExpectedCandidateVersion, active.Candidate.Version, StringComparison.Ordinal))
        {
            return HostingError.Conflict();
        }

        var updated = active with
        {
            Percentage = request.Percentage,
            UpdatedAt = time.GetUtcNow(),
        };

        var saved = await store.SaveConditionalAsync(
            key,
            current.UpdatedAt,
            releases: null,
            previews: null,
            updatePreviews: false,
            rollout: updated,
            updateRollout: true,
            rollbackGuard: null,
            updateRollbackGuard: false,
            cancellationToken).ConfigureAwait(false);
        return saved switch
        {
            AppRolloutRecord record => PublishAndDescribeStatus(record),
            HostingError error => error,
        };
    }

    public async ValueTask<HostedRolloutAppResult> FinishRolloutAsync(
        AppKey key,
        FinishAppRolloutRequest? request,
        AppWindowSample? baselineSample,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!AppOrigins.IsValidName(key.Name))
        {
            return InvalidName;
        }

        if (request?.ExpectedCandidateVersion is not null && !AppOrigins.IsValidVersion(request.ExpectedCandidateVersion))
        {
            return HostingError.Invalid("expectedCandidateVersion must be a lowercase SHA-256 digest.");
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

        if (current.Rollout is not { } active || !string.Equals(active.BaselineVersion, current.Version, StringComparison.Ordinal))
        {
            return new HostingError(404, "rollout_not_active", "No gradual rollout is currently active for this app.");
        }

        if (request?.ExpectedCandidateVersion is not null
            && !string.Equals(request.ExpectedCandidateVersion, active.Candidate.Version, StringComparison.Ordinal))
        {
            return HostingError.Conflict();
        }

        var limits = await resolveLimits(key.ProjectId, cancellationToken).ConfigureAwait(false);
        if (await VerifyStoredReleaseAsync(key, active.Candidate, limits, cancellationToken).ConfigureAwait(false) is HostingError verifyError)
        {
            return verifyError;
        }

        var now = time.GetUtcNow();
        var nextReleases = BuildPromotedReleases(current.Releases, active.Candidate);
        var nextPreviews = UnexpiredPreviews(current.Previews, now, excludeVersion: active.Candidate.Version);
        var nextGuard = policy is not null
            ? BuildGuard(AppRollbackGuardMode.Release, active.Candidate.Version, current.Version, policy, baselineSample, now)
            : null;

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
        return saved switch
        {
            AppRolloutRecord record => PublishAndDescribeApp(record),
            HostingError error => error,
        };
    }

    public async ValueTask<HostedRolloutAppResult> AbortRolloutAsync(
        AppKey key,
        AbortAppRolloutRequest? request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!AppOrigins.IsValidName(key.Name))
        {
            return InvalidName;
        }

        if (request?.ExpectedCandidateVersion is not null && !AppOrigins.IsValidVersion(request.ExpectedCandidateVersion))
        {
            return HostingError.Invalid("expectedCandidateVersion must be a lowercase SHA-256 digest.");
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

        if (current.Rollout is not { } active || !string.Equals(active.BaselineVersion, current.Version, StringComparison.Ordinal))
        {
            return new HostingError(404, "rollout_not_active", "No gradual rollout is currently active for this app.");
        }

        if (request?.ExpectedCandidateVersion is not null
            && !string.Equals(request.ExpectedCandidateVersion, active.Candidate.Version, StringComparison.Ordinal))
        {
            return HostingError.Conflict();
        }

        var clearGuard = current.RollbackGuard is { Mode: AppRollbackGuardMode.Rollout, Status: AppRollbackGuardStatus.Armed };
        var nextGuard = clearGuard
            ? current.RollbackGuard! with { Status = AppRollbackGuardStatus.Disarmed }
            : current.RollbackGuard;

        var saved = await store.SaveConditionalAsync(
            key,
            current.UpdatedAt,
            releases: null,
            previews: null,
            updatePreviews: false,
            rollout: null,
            updateRollout: true,
            rollbackGuard: nextGuard,
            updateRollbackGuard: clearGuard,
            cancellationToken).ConfigureAwait(false);
        return saved switch
        {
            AppRolloutRecord record => PublishAndDescribeApp(record),
            HostingError error => error,
        };
    }
}
