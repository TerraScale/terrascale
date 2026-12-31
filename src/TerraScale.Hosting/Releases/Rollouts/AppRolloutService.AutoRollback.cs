using System.Diagnostics;

namespace TerraScale.Hosting;

public sealed partial class AppRolloutService
{
    public async ValueTask<HostedRolloutAppResult> DeployGuardedAsync(
        AppKey key,
        DeployGuardedAppRequest request,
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

        if (AppDeployment.Validate(request.Deploy) is { } deployError)
        {
            return deployError;
        }

        if (request.CreateOnly && request.ExpectedVersion is not null)
        {
            return HostingError.Invalid("Choose either create-only deployment or an expected version.");
        }

        if (request.ExpectedVersion is not null && !AppOrigins.IsValidVersion(request.ExpectedVersion))
        {
            return HostingError.Invalid("Expected version must be a lowercase SHA-256 digest.");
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

        var limits = await resolveLimits(key.ProjectId, cancellationToken).ConfigureAwait(false);
        var existingResult = await store.GetAsync(key, cancellationToken).ConfigureAwait(false);
        AppRolloutRecord? current = null;
        switch (existingResult)
        {
            case AppRolloutRecord found when request.CreateOnly:
                return new HostingError(409, "app_already_exists", "Choose a new app name or deploy from the existing app.");
            case AppRolloutRecord found when request.ExpectedVersion is not null
                && !string.Equals(request.ExpectedVersion, found.Version, StringComparison.Ordinal):
                return HostingError.Conflict();
            case AppRolloutRecord found:
                current = found;
                break;
            case HostingError { Status: 404 } when request.ExpectedVersion is not null:
                return HostingError.Conflict();
            case HostingError { Status: 404 }:
                var listResult = await store.ListAsync(key.ProjectId, cancellationToken).ConfigureAwait(false);
                if (listResult is HostingError listError)
                {
                    return listError;
                }

                if (listResult is IReadOnlyList<AppRolloutRecord> list && list.Count >= limits.MaxApps)
                {
                    return new HostingError(409, "app_limit", $"A project can host up to {limits.MaxApps} apps.");
                }

                current = null;
                break;
            case HostingError error:
                return error;
        }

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

        if (current is not null && current.Version == prepared.Release.Version && !current.NeedsRedeploy)
        {
            return DescribeApp(current);
        }

        var source = new AppModuleSource(key, prepared.Release.Version, prepared.Release.ModuleSha256!, prepared.Manifest);
        if (await RunWarmAndPreflightAsync(source, cancellationToken).ConfigureAwait(false) is HostingError preflightError)
        {
            return preflightError;
        }

        var release = prepared.Release with { Timings = AppDeployment.Measure(time, started, request.Deploy) };
        var now = time.GetUtcNow();
        if (current is null)
        {
            var inserted = await store.InsertNewAsync(key, [release], rollbackGuard: null, cancellationToken).ConfigureAwait(false);
            return inserted switch
            {
                AppRolloutRecord record => PublishAndDescribeApp(record),
                HostingError error => error,
            };
        }

        var nextReleases = BuildPromotedReleases(current.Releases, release);
        var nextPreviews = UnexpiredPreviews(current.Previews, now, excludeVersion: prepared.Release.Version);
        AppRollbackGuardState? nextGuard = null;
        if (policy is not null && !string.Equals(prepared.Release.Version, current.Version, StringComparison.Ordinal))
        {
            nextGuard = BuildGuard(AppRollbackGuardMode.Release, prepared.Release.Version, current.Version, policy, baselineSample, now);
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
        return saved switch
        {
            AppRolloutRecord record => PublishAndDescribeApp(record),
            HostingError error => error,
        };
    }

    public async ValueTask<HostedAutoRollbackStatusResult> GetAutoRollbackStatusAsync(
        AppKey key,
        AppLiveWindowInfo? liveWindow,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!AppOrigins.IsValidName(key.Name))
        {
            return InvalidName;
        }

        return await store.GetAsync(key, cancellationToken).ConfigureAwait(false) switch
        {
            AppRolloutRecord record => new HostedAutoRollbackStatus(
                record.Key.ProjectId,
                record.Key.Name,
                record.Version,
                DescribeGuard(record.RollbackGuard),
                liveWindow),
            HostingError error => error,
        };
    }

    public async ValueTask<HostedAutoRollbackStatusResult> ArmAutoRollbackAsync(
        AppKey key,
        ArmAutoRollbackRequest request,
        AppWindowSample? baselineSample,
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
            return HostingError.Invalid("expectedVersion must be a lowercase SHA-256 digest.");
        }

        if (request.PreviousVersion is not null && !AppOrigins.IsValidVersion(request.PreviousVersion))
        {
            return HostingError.Invalid("previousVersion must be a lowercase SHA-256 digest.");
        }

        var policyResult = AppAutoRollbackPolicy.Validate(request.Policy);
        if (policyResult is HostingError policyError)
        {
            return policyError;
        }

        var policy = policyResult switch
        {
            AppAutoRollbackPolicy p => p,
            HostingError => throw new UnreachableException(),
        };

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

        AppRollbackGuardMode mode;
        string targetVersion;
        string previousVersion;

        if (current.Rollout is { } active && string.Equals(active.BaselineVersion, current.Version, StringComparison.Ordinal))
        {
            mode = AppRollbackGuardMode.Rollout;
            targetVersion = active.Candidate.Version;
            previousVersion = active.BaselineVersion;
        }
        else
        {
            var previous = request.PreviousVersion is null
                ? current.Releases.ElementAtOrDefault(1)
                : current.Releases.FirstOrDefault(r => string.Equals(r.Version, request.PreviousVersion, StringComparison.Ordinal));
            if (previous is null)
            {
                return new HostingError(409, "no_previous_release", "This app has no previous release to roll back to.");
            }

            if (previous.NeedsRedeploy || string.Equals(previous.Version, current.Version, StringComparison.Ordinal))
            {
                return new HostingError(409, "needs_redeploy", "The previous release cannot be used as an automatic rollback target.");
            }

            mode = AppRollbackGuardMode.Release;
            targetVersion = current.Version;
            previousVersion = previous.Version;
        }

        var now = time.GetUtcNow();
        var guard = BuildGuard(mode, targetVersion, previousVersion, policy, baselineSample, now);
        var saved = await store.SaveConditionalAsync(
            key,
            current.UpdatedAt,
            releases: null,
            previews: null,
            updatePreviews: false,
            rollout: null,
            updateRollout: false,
            rollbackGuard: guard,
            updateRollbackGuard: true,
            cancellationToken).ConfigureAwait(false);
        return saved switch
        {
            AppRolloutRecord record => PublishAndDescribeAutoRollback(record),
            HostingError error => error,
        };
    }

    public async ValueTask<HostedAutoRollbackStatusResult> DisarmAutoRollbackAsync(AppKey key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!AppOrigins.IsValidName(key.Name))
        {
            return InvalidName;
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

        if (current.RollbackGuard is not { Status: AppRollbackGuardStatus.Armed } guard)
        {
            return new HostedAutoRollbackStatus(
                current.Key.ProjectId,
                current.Key.Name,
                current.Version,
                DescribeGuard(current.RollbackGuard));
        }

        var disarmed = guard with { Status = AppRollbackGuardStatus.Disarmed };
        var saved = await store.SaveConditionalAsync(
            key,
            current.UpdatedAt,
            releases: null,
            previews: null,
            updatePreviews: false,
            rollout: null,
            updateRollout: false,
            rollbackGuard: disarmed,
            updateRollbackGuard: true,
            cancellationToken).ConfigureAwait(false);
        return saved switch
        {
            AppRolloutRecord record => PublishAndDescribeAutoRollback(record),
            HostingError error => error,
        };
    }

    public async ValueTask<AppAutoRollbackDecision> TryExecuteAutoRollbackAsync(
        AppKey key,
        string targetVersion,
        AppAutoRollbackEvaluation evaluation,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(evaluation);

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

        var now = time.GetUtcNow();
        if (current.RollbackGuard is not { Status: AppRollbackGuardStatus.Armed } guard)
        {
            return new AppAutoRollbackSkipped("guard_not_armed");
        }

        if (!string.Equals(guard.TargetVersion, targetVersion, StringComparison.Ordinal))
        {
            return new AppAutoRollbackSkipped("target_version_changed");
        }

        if (guard.ExpiresAt <= now)
        {
            return new AppAutoRollbackSkipped("guard_expired");
        }

        AppReleaseRecord[]? nextReleases = null;
        if (guard.Mode == AppRollbackGuardMode.Rollout)
        {
            if (current.Rollout is not { } active
                || !string.Equals(active.Candidate.Version, targetVersion, StringComparison.Ordinal)
                || !string.Equals(active.BaselineVersion, guard.PreviousVersion, StringComparison.Ordinal)
                || !string.Equals(current.Version, guard.PreviousVersion, StringComparison.Ordinal))
            {
                return new AppAutoRollbackSkipped("rollout_changed");
            }
        }
        else
        {
            if (!string.Equals(current.Version, targetVersion, StringComparison.Ordinal))
            {
                return new AppAutoRollbackSkipped("active_version_changed");
            }

            var previous = current.Releases.FirstOrDefault(r => string.Equals(r.Version, guard.PreviousVersion, StringComparison.Ordinal));
            if (previous is null || previous.NeedsRedeploy)
            {
                return new AppAutoRollbackSkipped("previous_release_unavailable");
            }

            nextReleases = BuildPromotedReleases(current.Releases, previous);
        }

        var trippedGuard = guard with
        {
            Status = AppRollbackGuardStatus.Tripped,
            TrippedAt = now,
            TripReason = evaluation.Reason,
            ObservedRequests = evaluation.TargetRequests,
            ObservedErrors = evaluation.TargetErrors,
            ObservedErrorRate = evaluation.TargetErrorRate,
            BaselineErrorRate = evaluation.BaselineErrorRate,
            BaselineRequests = evaluation.BaselineRequests,
            BaselineErrors = evaluation.BaselineErrors,
            NodesReporting = evaluation.NodesReporting,
        };

        var saved = await store.SaveConditionalAsync(
            key,
            current.UpdatedAt,
            releases: nextReleases,
            previews: null,
            updatePreviews: false,
            rollout: null,
            updateRollout: true,
            rollbackGuard: trippedGuard,
            updateRollbackGuard: true,
            cancellationToken).ConfigureAwait(false);

        if (saved is AppRolloutRecord savedRecord)
        {
            PublishIfCached(savedRecord);
            return new AppAutoRollbackTripped(
                Key: key,
                Mode: guard.Mode,
                FromVersion: guard.TargetVersion,
                ToVersion: guard.PreviousVersion,
                Reason: evaluation.Reason,
                TargetRequests: evaluation.TargetRequests,
                TargetErrors: evaluation.TargetErrors,
                TargetErrorRate: evaluation.TargetErrorRate,
                BaselineRequests: evaluation.BaselineRequests,
                BaselineErrors: evaluation.BaselineErrors,
                BaselineErrorRate: evaluation.BaselineErrorRate,
                WindowSeconds: evaluation.WindowSeconds,
                NodesReporting: evaluation.NodesReporting,
                TrippedAt: now);
        }

        return saved switch
        {
            AppRolloutRecord => throw new UnreachableException(),
            HostingError { Status: 409 } => new AppAutoRollbackSkipped("concurrent_change"),
            HostingError error => error,
        };
    }
}
