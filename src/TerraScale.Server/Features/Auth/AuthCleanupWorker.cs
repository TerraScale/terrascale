using TerraScale.Server.Features.Auth.Mfa;
using TerraScale.Server.Features.Auth.OAuth;
using TerraScale.Server.Features.Auth.Passkeys;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Features.Projects.Audit;
using TerraScale.Server.Features.Projects.Members;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed partial class AuthCleanupWorker(
    AuthStore authStore,
    OAuthGrantStore oauthGrants,
    MfaStore mfaStore,
    PasskeyStore passkeyStore,
    AuthFailures authFailures,
    BillingStore billingStore,
    ProjectTeamStore teamStore,
    AuditStore auditStore,
    SystemStore systemStore,
    TimeProvider timeProvider,
    ILogger<AuthCleanupWorker> logger) : BackgroundService
{
    private static readonly TimeSpan InitialDelay = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan BillingEventRetention = TimeSpan.FromDays(90);
    private static readonly TimeSpan BillingEventPruneRetention = TimeSpan.FromDays(180);
    private static readonly TimeSpan UsageRequestRetention = TimeSpan.FromDays(180);
    private static readonly TimeSpan InviteRetention = TimeSpan.FromDays(7);
    private static readonly TimeSpan AuditLogRetention = TimeSpan.FromDays(90);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(InitialDelay, timeProvider, stoppingToken);
            using var timer = new PeriodicTimer(Interval, timeProvider);
            do
            {
                await RunOnceAsync(stoppingToken);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async ValueTask PruneOAuthGrantsAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var tokens = await oauthGrants.PruneTokensAsync(now, cancellationToken);
        var authorizations = await oauthGrants.PruneAuthorizationsAsync(now, cancellationToken);
        switch ((tokens, authorizations))
        {
            case (long tokenCount, long authorizationCount):
                LogOAuthPruned(logger, tokenCount, authorizationCount);
                break;
            case (SystemStorageError failure, _):
                LogPruneFailed(logger, failure.Message);
                break;
            case (_, SystemStorageError failure):
                LogPruneFailed(logger, failure.Message);
                break;
        }
    }

    public async ValueTask RunOnceAsync(CancellationToken cancellationToken)
    {
        try
        {
            var pruned = await authStore.PruneExpiredAsync(cancellationToken);
            switch (pruned)
            {
                case AuthCleanupReport report:
                    LogPruned(logger, report.Sessions, report.SocialStates, report.ConsumedConsents, report.MailTokens, report.LedgerRows);
                    break;
                case SystemStorageError failure:
                    LogPruneFailed(logger, failure.Message);
                    break;
            }

            await PruneOAuthGrantsAsync(cancellationToken);

            var challenges = await mfaStore.PruneExpiredChallengesAsync(cancellationToken);
            switch (challenges)
            {
                case int count:
                    LogChallengesPruned(logger, count);
                    break;
                case SystemStorageError failure:
                    LogPruneFailed(logger, failure.Message);
                    break;
            }

            _ = await passkeyStore.PruneExpiredChallengesAsync(cancellationToken);

            var failures = await authFailures.PruneExpiredAsync(cancellationToken);
            switch (failures)
            {
                case int count:
                    LogFailureRowsPruned(logger, count);
                    break;
                case SystemStorageError failure:
                    LogPruneFailed(logger, failure.Message);
                    break;
            }

            var now = timeProvider.GetUtcNow();
            var compacted = await billingStore.CompactBillingEventsAsync(now - BillingEventRetention, cancellationToken);
            LogCompacted(logger, compacted);
            var prunedEvents = await billingStore.PruneCompactedBillingEventsAsync(now - BillingEventPruneRetention, cancellationToken);
            var prunedUsage = await billingStore.PruneOldUsageRequestsAsync(now - UsageRequestRetention, cancellationToken);
            if (prunedEvents > 0 || prunedUsage > 0)
            {
                LogBillingRetentionPruned(logger, prunedEvents, prunedUsage);
            }

            var prunedInvites = await teamStore.PruneExpiredInvitesAsync(now - InviteRetention, cancellationToken);
            var prunedAudit = await auditStore.PruneOldEntriesAsync(now - AuditLogRetention, cancellationToken);
            prunedAudit += await systemStore.PruneTenantReachAsync(now - TimeSpan.FromDays(SystemStore.TenantReachRetentionDays), cancellationToken);
            prunedAudit += await systemStore.PruneTenantCutoffsAsync(now - SystemStore.TenantCutoffRetention, cancellationToken);
            if (prunedInvites > 0 || prunedAudit > 0)
            {
                LogProjectRetentionPruned(logger, prunedInvites, prunedAudit);
            }
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogCleanupCrashed(logger, exception);
        }
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Auth cleanup pruned {Sessions} sessions, {SocialStates} social states, {ConsumedConsents} consents, {MailTokens} email tokens, {LedgerRows} auth ledger rows")]
    private static partial void LogPruned(ILogger logger, int sessions, int socialStates, int consumedConsents, int mailTokens, int ledgerRows);

    [LoggerMessage(Level = LogLevel.Information, Message = "Auth cleanup pruned {Tokens} OAuth tokens and {Authorizations} OAuth authorizations")]
    private static partial void LogOAuthPruned(ILogger logger, long tokens, long authorizations);

    [LoggerMessage(Level = LogLevel.Information, Message = "Auth cleanup pruned {Challenges} expired MFA challenges")]
    private static partial void LogChallengesPruned(ILogger logger, int challenges);

    [LoggerMessage(Level = LogLevel.Information, Message = "Auth cleanup pruned {Rows} expired sign-in failure rows")]
    private static partial void LogFailureRowsPruned(ILogger logger, int rows);

    [LoggerMessage(Level = LogLevel.Information, Message = "Auth cleanup pruned {Invites} expired invites and {AuditEntries} aged audit log entries")]
    private static partial void LogProjectRetentionPruned(ILogger logger, int invites, int auditEntries);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Auth cleanup failed: {Reason}")]
    private static partial void LogPruneFailed(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Billing event compaction rewrote {Compacted} payloads")]
    private static partial void LogCompacted(ILogger logger, int compacted);

    [LoggerMessage(Level = LogLevel.Information, Message = "Billing retention pruned {Events} compacted billing events and {UsageRows} aged usage rows")]
    private static partial void LogBillingRetentionPruned(ILogger logger, int events, int usageRows);

    [LoggerMessage(Level = LogLevel.Error, Message = "Auth cleanup crashed")]
    private static partial void LogCleanupCrashed(ILogger logger, Exception exception);
}
