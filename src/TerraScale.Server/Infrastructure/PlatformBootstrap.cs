using TerraScale.Server.Features.Auth;
using TerraScale.Server.Infrastructure.Mail;

namespace TerraScale.Server.Infrastructure;

public sealed partial class PlatformBootstrap(
    SystemStore systemStore,
    ServerConfig config,
    MailOutbox mailOutbox,
    ILogger<PlatformBootstrap> logger) : IServerInitializer
{
    int IServerInitializer.Order => 15;

    async ValueTask<StartupOutcome> IServerInitializer.InitializeServerAsync(CancellationToken cancellationToken)
    {
        if (config.PlatformOwnerEmail.Length == 0)
        {
            return new StartupReady();
        }

        var lookup = await systemStore.FindUserByEmailAsync(config.PlatformOwnerEmail, cancellationToken);
        return lookup switch
        {
            UserInfo user when CanBootstrapOwner(user) => await EnsureAtStartupAsync(user, cancellationToken),
            UserInfo => new StartupReady(),
            UserNotFound => new StartupReady(),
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
            PlatformWorkspaceReady => null,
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
            PlatformWorkspaceReady => new StartupReady(),
            SystemConflict conflict => SkippedAtStartup(conflict.Message),
            SystemStorageError s => new StartupFailed(nameof(PlatformBootstrap), s.Message),
        };
    }

    private StartupReady SkippedAtStartup(string reason)
    {
        LogBootstrapFailed(logger, reason);
        return new StartupReady();
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Internal platform workspace was not provisioned: {Reason}")]
    private static partial void LogBootstrapFailed(ILogger logger, string reason);
}
