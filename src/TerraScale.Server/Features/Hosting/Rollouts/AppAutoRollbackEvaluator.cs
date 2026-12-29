using System.Globalization;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Hosting;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Hosting.Rollouts;

public delegate ValueTask AppRolloutAuditSink(
    AppKey key,
    string action,
    IReadOnlyDictionary<string, string> metadata,
    CancellationToken cancellationToken);

public sealed partial class AppAutoRollbackEvaluator(
    AppRolloutStore store,
    AppRolloutService service,
    IRolloutPeerStatsClient peerStats,
    AppLogStream appLogs,
    DocumentEngine engine,
    TimeProvider time,
    ILogger<AppAutoRollbackEvaluator> logger,
    AppRolloutAuditSink? auditSink = null)
{
    public const string AutoRollbackActorId = "auto_rollback";
    public const string AutoRollbackActorLabel = "auto-rollback";

    private const int MinLiveBaselineSamples = 10;

    public async ValueTask<int> EvaluateAllAsync(CancellationToken cancellationToken)
    {
        var active = await store.ListActiveAsync(cancellationToken).ConfigureAwait(false);
        if (active is not IReadOnlyList<AppRolloutRecord> records)
        {
            return 0;
        }

        var rolledBack = 0;
        for (var i = 0; i < records.Count; i++)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            var record = records[i];
            if (record.RollbackGuard is not { Status: AppRollbackGuardStatus.Armed })
            {
                continue;
            }

            var decision = await EvaluateRecordAsync(record, cancellationToken).ConfigureAwait(false);
            if (decision is AppAutoRollbackTripped)
            {
                rolledBack++;
            }
        }

        return rolledBack;
    }

    public async ValueTask<AppAutoRollbackDecision> EvaluateAppAsync(AppKey key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        var loaded = await store.GetAsync(key, cancellationToken).ConfigureAwait(false);
        return loaded switch
        {
            AppRolloutRecord record => await EvaluateRecordAsync(record, cancellationToken).ConfigureAwait(false),
            HostingError error => error,
        };
    }

    public async ValueTask<AppAutoRollbackDecision> EvaluateRecordAsync(
        AppRolloutRecord record,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (record.RollbackGuard is not { Status: AppRollbackGuardStatus.Armed } guard)
        {
            return new AppAutoRollbackSkipped("guard_not_armed");
        }

        var now = time.GetUtcNow();
        if (guard.ExpiresAt <= now)
        {
            return new AppAutoRollbackSkipped("guard_expired");
        }

        if (!IsGuardRelevant(record, guard))
        {
            return new AppAutoRollbackSkipped("guard_superseded");
        }

        var sample = await peerStats.GatherAsync(
            record.Key,
            guard.TargetVersion,
            guard.PreviousVersion,
            guard.Policy.WindowSeconds,
            cancellationToken).ConfigureAwait(false);

        if (sample.Target.Total < guard.Policy.MinRequests)
        {
            return new AppAutoRollbackSkipped("insufficient_samples");
        }

        if (sample.Target.Errors <= 0)
        {
            return new AppAutoRollbackSkipped("no_errors");
        }

        var (baselineRequests, baselineErrors, baselineRate) = ResolveBaseline(record, guard, sample.Baseline);
        var targetRate = sample.Target.ErrorRate;
        var threshold = baselineRate + guard.Policy.MaxErrorRateDelta;
        if (targetRate < threshold)
        {
            return new AppAutoRollbackSkipped("below_threshold");
        }

        var reason = BuildReason(guard, sample.Target, baselineRate, sample.NodesReporting);
        var evaluation = new AppAutoRollbackEvaluation(
            Reason: reason,
            TargetRequests: sample.Target.Total,
            TargetErrors: sample.Target.Errors,
            TargetErrorRate: targetRate,
            BaselineRequests: baselineRequests,
            BaselineErrors: baselineErrors,
            BaselineErrorRate: baselineRate,
            WindowSeconds: guard.Policy.WindowSeconds,
            NodesReporting: sample.NodesReporting);

        var decision = await service.TryExecuteAutoRollbackAsync(
            record.Key,
            guard.TargetVersion,
            evaluation,
            cancellationToken).ConfigureAwait(false);

        if (decision is AppAutoRollbackTripped tripped)
        {
            await RecordRollbackOutcomeAsync(tripped, cancellationToken).ConfigureAwait(false);
        }

        return decision;
    }

    private async ValueTask RecordRollbackOutcomeAsync(AppAutoRollbackTripped tripped, CancellationToken cancellationToken)
    {
        var fields = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["trigger"] = "auto_rollback",
            ["mode"] = tripped.Mode == AppRollbackGuardMode.Rollout ? "rollout" : "release",
            ["from_version"] = tripped.FromVersion,
            ["to_version"] = tripped.ToVersion,
            ["reason"] = tripped.Reason,
            ["requests"] = tripped.TargetRequests.ToString(CultureInfo.InvariantCulture),
            ["errors"] = tripped.TargetErrors.ToString(CultureInfo.InvariantCulture),
            ["error_rate"] = tripped.TargetErrorRate.ToString("F4", CultureInfo.InvariantCulture),
            ["baseline_error_rate"] = tripped.BaselineErrorRate.ToString("F4", CultureInfo.InvariantCulture),
            ["window_seconds"] = tripped.WindowSeconds.ToString(CultureInfo.InvariantCulture),
            ["nodes_reporting"] = tripped.NodesReporting.ToString(CultureInfo.InvariantCulture),
        };

        appLogs.RecordGuestLine(
            tripped.Key,
            AppLogLevel.Error,
            tripped.Reason,
            fields,
            invocationId: AutoRollbackActorLabel,
            version: tripped.FromVersion);

        if (auditSink is not null)
        {
            await auditSink(tripped.Key, AuditActions.AppRolledBack, fields, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await RecordSystemAuditAsync(tripped.Key, AuditActions.AppRolledBack, fields).ConfigureAwait(false);
        }

        LogAutoRolledBack(
            logger,
            tripped.Key.ProjectId,
            tripped.Key.Name,
            AppPreviewAddress.ShortVersion(tripped.FromVersion),
            AppPreviewAddress.ShortVersion(tripped.ToVersion),
            tripped.Reason);
    }

    private async ValueTask RecordSystemAuditAsync(
        AppKey key,
        string action,
        IReadOnlyDictionary<string, string> metadata)
    {
        var clean = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (k, v) in metadata)
        {
            if (clean.Count >= AuditStore.MaxMetadataEntries)
            {
                break;
            }

            if (k.Length is > 0 and <= AuditStore.MaxActionLength && v is not null)
            {
                clean[k] = v.Length <= AuditStore.MaxMetadataValueLength ? v : v[..AuditStore.MaxMetadataValueLength];
            }
        }

        var values = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["project_id"] = key.ProjectId,
            ["actor_type"] = AuditActors.System,
            ["actor_id"] = AutoRollbackActorId,
            ["actor_label"] = AutoRollbackActorLabel,
            ["action"] = action,
            ["target_type"] = AuditTargets.App,
            ["target_id"] = key.Name.Length <= AuditStore.MaxLabelLength ? key.Name : key.Name[..AuditStore.MaxLabelLength],
            ["created_at"] = SystemDocuments.Timestamp(time.GetUtcNow()),
        };
        if (clean.Count > 0)
        {
            values["metadata_json"] = JsonSerializer.Serialize(clean, ServerJson.Options);
        }

        var inserted = await engine.InsertDocumentAsync(
            SystemStore.SystemDb,
            AuditStore.Collection,
            SystemDocuments.BuildJson(values),
            cancellationToken: CancellationToken.None).ConfigureAwait(false);
        if (inserted is not StoredDocument)
        {
            LogAuditInsertFailed(logger, key.ProjectId, key.Name);
        }
    }

    private static (long Requests, long Errors, double Rate) ResolveBaseline(
        AppRolloutRecord record,
        AppRollbackGuardState guard,
        AppWindowSample liveBaseline)
    {
        var minLive = Math.Min(guard.Policy.MinRequests, MinLiveBaselineSamples);
        var previousHasPin = HasPinForVersion(record, guard.PreviousVersion);
        var allowLiveBaseline = guard.Mode == AppRollbackGuardMode.Rollout || !previousHasPin;
        if (allowLiveBaseline && liveBaseline.Total >= minLive)
        {
            return (liveBaseline.Total, liveBaseline.Errors, liveBaseline.ErrorRate);
        }

        return (guard.BaselineRequests, guard.BaselineErrors, guard.BaselineErrorRate);
    }

    private static bool HasPinForVersion(AppRolloutRecord record, string version)
    {
        if (record.TenantPins is null || record.TenantPins.Pins.Count == 0)
        {
            return false;
        }

        foreach (var pin in record.TenantPins.Pins.Values)
        {
            if (string.Equals(pin.Version, version, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsGuardRelevant(AppRolloutRecord record, AppRollbackGuardState guard) =>
        guard.Mode switch
        {
            AppRollbackGuardMode.Rollout => record.Rollout is { } active
                && string.Equals(active.Candidate.Version, guard.TargetVersion, StringComparison.Ordinal)
                && string.Equals(active.BaselineVersion, guard.PreviousVersion, StringComparison.Ordinal)
                && string.Equals(record.Version, guard.PreviousVersion, StringComparison.Ordinal),
            AppRollbackGuardMode.Release => string.Equals(record.Version, guard.TargetVersion, StringComparison.Ordinal),
            _ => false,
        };

    private static string BuildReason(
        AppRollbackGuardState guard,
        AppWindowSample target,
        double baselineRate,
        int nodesReporting)
    {
        var fromShort = AppPreviewAddress.ShortVersion(guard.TargetVersion);
        var toShort = AppPreviewAddress.ShortVersion(guard.PreviousVersion);
        var kind = guard.Mode == AppRollbackGuardMode.Rollout ? "gradual rollout" : "release";
        var targetPct = (target.ErrorRate * 100.0).ToString("F1", CultureInfo.InvariantCulture);
        var basePct = (baselineRate * 100.0).ToString("F1", CultureInfo.InvariantCulture);
        var deltaPct = (guard.Policy.MaxErrorRateDelta * 100.0).ToString("F1", CultureInfo.InvariantCulture);
        return $"Automatic rollback of {kind} {fromShort} to {toShort}: 5xx error rate {targetPct}% ({target.Errors}/{target.Total}) exceeded baseline {basePct}% + {deltaPct}% over {guard.Policy.WindowSeconds}s across {nodesReporting} server(s).";
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Automatic rollback triggered for project {ProjectId} app {AppName} ({FromVersion} -> {ToVersion}): {Reason}")]
    private static partial void LogAutoRolledBack(ILogger logger, string projectId, string appName, string fromVersion, string toVersion, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not store automatic rollback audit entry for project {ProjectId} app {AppName}.")]
    private static partial void LogAuditInsertFailed(ILogger logger, string projectId, string appName);
}
