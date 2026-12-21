using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Replication;
using TerraScale.Server.Features.Tenancy;

namespace TerraScale.Server.Infrastructure;

public sealed partial class PlatformBootstrap(
    SystemStore systemStore,
    PersonalTenants personalTenants,
    ServerConfig config,
    TimeProvider timeProvider,
    ILogger<PlatformBootstrap> logger,
    ReplicationCoordinator? replication = null) : BackgroundService
{
    private string? _ownerUserId;

    private volatile bool _complete;

    public bool Complete => _complete || config.PlatformOwnerEmail.Length == 0;

    public bool IsPlatformOwner(string? userId) =>
        userId is { Length: > 0 } id
        && Volatile.Read(ref _ownerUserId) is { Length: > 0 } ownerId
        && string.Equals(id, ownerId, StringComparison.Ordinal);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (Complete)
        {
            return;
        }

        while (replication is { InitialSyncComplete: false })
        {
            await Task.Delay(TimeSpan.FromMilliseconds(100), timeProvider, stoppingToken);
        }

        while (!Complete)
        {
            var lookup = await systemStore.EnsurePlatformOwnerAsync(stoppingToken);
            if (lookup is UserInfo owner && !CanBootstrapOwner(owner))
            {
                LogBootstrapFailed(logger, "The configured TS_PLATFORM_OWNER_EMAIL account is not verified yet.");
                _complete = true;
                return;
            }

            var failure = lookup switch
            {
                UserInfo user => await EnsureWorkspaceAsync(user.Id, stoppingToken),
                UserNotFound => "The configured platform owner could not be created.",
                SystemStorageError error => error.Message,
            };
            if (failure is null)
            {
                LogPlatformReady(logger);
                _complete = true;
                return;
            }

            LogBootstrapFailed(logger, failure);
            await Task.Delay(TimeSpan.FromSeconds(5), timeProvider, stoppingToken);
        }
    }

    public bool CanBootstrapOwner(UserInfo user)
    {
        ArgumentNullException.ThrowIfNull(user);
        return config.PlatformOwnerEmail.Length > 0
            && string.Equals(user.Email, config.PlatformOwnerEmail, StringComparison.OrdinalIgnoreCase)
            && user.EmailVerified;
    }

    public async ValueTask EnsureForUserIfOwnerAsync(UserInfo user, CancellationToken cancellationToken)
    {
        if (!CanBootstrapOwner(user))
        {
            return;
        }

        if (await EnsureWorkspaceAsync(user.Id, cancellationToken) is { } failure)
        {
            LogBootstrapFailed(logger, failure);
        }
    }

    private async ValueTask<string?> EnsureWorkspaceAsync(string userId, CancellationToken cancellationToken)
    {
        var ensured = await systemStore.EnsurePlatformWorkspaceAsync(userId, cancellationToken);
        return ensured switch
        {
            PlatformWorkspaceReady => RecordOwner(userId),
            SystemConflict conflict => conflict.Message,
            SystemStorageError s => s.Message,
        };
    }

    private string? RecordOwner(string ownerUserId)
    {
        Volatile.Write(ref _ownerUserId, ownerUserId);
        systemStore.RecordVerifiedPlatformOwner(ownerUserId);
        personalTenants.ConsoleWorkspaceProvisioned(ownerUserId);
        return null;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Configured platform owner and terrascale/system workspace are ready")]
    private static partial void LogPlatformReady(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Internal platform workspace was not provisioned: {Reason}")]
    private static partial void LogBootstrapFailed(ILogger logger, string reason);
}
