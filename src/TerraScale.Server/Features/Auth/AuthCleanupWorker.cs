using TerraScale.Server.Features.Auth.Mfa;
using TerraScale.Server.Features.Billing;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public sealed partial class AuthCleanupWorker(
    AuthStore authStore,
    MfaStore mfaStore,
    BillingStore billingStore,
    TimeProvider timeProvider,
    ILogger<AuthCleanupWorker> logger) : BackgroundService
{
    private static readonly TimeSpan InitialDelay = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan BillingEventRetention = TimeSpan.FromDays(90);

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

    public async ValueTask RunOnceAsync(CancellationToken cancellationToken)
    {
        try
        {
            var pruned = await authStore.PruneExpiredAsync(cancellationToken);
            switch (pruned)
            {
                case AuthCleanupReport report:
                    LogPruned(logger, report.Sessions, report.AuthCodes, report.SocialStates, report.ConsumedConsents, report.RefreshTokens, report.MailTokens);
                    break;
                case SystemStorageError failure:
                    LogPruneFailed(logger, failure.Message);
                    break;
            }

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

            var compacted = await billingStore.CompactBillingEventsAsync(timeProvider.GetUtcNow() - BillingEventRetention, cancellationToken);
            LogCompacted(logger, compacted);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            LogCleanupCrashed(logger, exception);
        }
    }

    [LoggerMessage(
        Level = LogLevel.Information,
        Message = "Auth cleanup pruned {Sessions} sessions, {AuthCodes} auth codes, {SocialStates} social states, {ConsumedConsents} consents, {RefreshTokens} refresh tokens, {MailTokens} email tokens")]
    private static partial void LogPruned(ILogger logger, int sessions, int authCodes, int socialStates, int consumedConsents, int refreshTokens, int mailTokens);

    [LoggerMessage(Level = LogLevel.Information, Message = "Auth cleanup pruned {Challenges} expired MFA challenges")]
    private static partial void LogChallengesPruned(ILogger logger, int challenges);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Auth cleanup failed: {Reason}")]
    private static partial void LogPruneFailed(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Billing event compaction rewrote {Compacted} payloads")]
    private static partial void LogCompacted(ILogger logger, int compacted);

    [LoggerMessage(Level = LogLevel.Error, Message = "Auth cleanup crashed")]
    private static partial void LogCleanupCrashed(ILogger logger, Exception exception);
}
