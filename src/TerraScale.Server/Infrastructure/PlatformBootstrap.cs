using TerraScale.Server.Features.Auth;
using TerraScale.Server.Infrastructure.Mail;

namespace TerraScale.Server.Infrastructure;

public sealed partial class PlatformBootstrap(
    SystemStore systemStore,
    ServerConfig config,
    MailOutbox mailOutbox,
    ILogger<PlatformBootstrap> logger) : IServerInitializer
{
    private string? _ownerUserId;

    int IServerInitializer.Order => 15;

    public bool IsPlatformOwner(string? userId) =>
        userId is { Length: > 0 } id
        && Volatile.Read(ref _ownerUserId) is { Length: > 0 } ownerId
        && string.Equals(id, ownerId, StringComparison.Ordinal);

    async ValueTask<StartupOutcome> IServerInitializer.InitializeServerAsync(CancellationToken cancellationToken)
    {
        await RefreshCachedOwnerAsync(cancellationToken);
        if (config.PlatformOwnerEmail.Length == 0)
        {
            return new StartupReady();
        }

        var lookup = await systemStore.FindUserByEmailAsync(config.PlatformOwnerEmail, cancellationToken);
        return lookup switch
        {
            UserInfo user when CanBootstrapOwner(user) => await EnsureAtStartupAsync(user, cancellationToken),
            UserInfo => SkippedAtStartup("The configured TS_PLATFORM_OWNER_EMAIL account is not verified yet."),
            UserNotFound => SkippedAtStartup("No account exists yet for TS_PLATFORM_OWNER_EMAIL."),
            SystemStorageError s => new StartupFailed(nameof(PlatformBootstrap), s.Message),
        };
    }

    public bool CanBootstrapOwner(UserInfo user)
    {
        ArgumentNullException.ThrowIfNull(user);
        return config.PlatformOwnerEmail.Length > 0
            && string.Equals(user.Email, config.PlatformOwnerEmail, StringComparison.OrdinalIgnoreCase)
            && (user.EmailVerified || (config.IsLocalDev && !mailOutbox.IsConfigured && !config.IsProduction));
    }

    public async ValueTask EnsureForUserIfOwnerAsync(UserInfo user, CancellationToken cancellationToken)
    {
        if (!CanBootstrapOwner(user))
        {
            return;
        }

        var ensured = await systemStore.EnsurePlatformWorkspaceAsync(user.Id, cancellationToken);
        var failure = ensured switch
        {
            PlatformWorkspaceReady => RecordOwner(user.Id),
            SystemConflict conflict => conflict.Message,
            SystemStorageError s => s.Message,
        };
        if (failure is not null)
        {
            LogBootstrapFailed(logger, failure);
        }
    }

    private async ValueTask<StartupOutcome> EnsureAtStartupAsync(UserInfo user, CancellationToken cancellationToken)
    {
        var ensured = await systemStore.EnsurePlatformWorkspaceAsync(user.Id, cancellationToken);
        return ensured switch
        {
            PlatformWorkspaceReady => ReadyWithOwner(user.Id),
            SystemConflict conflict => SkippedAtStartup(conflict.Message),
            SystemStorageError s => new StartupFailed(nameof(PlatformBootstrap), s.Message),
        };
    }

    private async ValueTask RefreshCachedOwnerAsync(CancellationToken cancellationToken)
    {
        var existing = await systemStore.GetProjectAsync(PlatformIdentity.ProjectId, cancellationToken);
        if (existing is ProjectInfo project)
        {
            Volatile.Write(ref _ownerUserId, project.OwnerId);
        }
    }

    private string? RecordOwner(string ownerUserId)
    {
        Volatile.Write(ref _ownerUserId, ownerUserId);
        return null;
    }

    private StartupReady ReadyWithOwner(string ownerUserId)
    {
        Volatile.Write(ref _ownerUserId, ownerUserId);
        return new StartupReady();
    }

    private StartupReady SkippedAtStartup(string reason)
    {
        LogBootstrapFailed(logger, reason);
        return new StartupReady();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Internal platform workspace was not provisioned: {Reason}")]
    private static partial void LogBootstrapFailed(ILogger logger, string reason);
}
