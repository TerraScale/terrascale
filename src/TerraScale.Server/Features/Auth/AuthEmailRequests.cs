using System.Threading.Channels;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public enum AuthEmailKind
{
    SignInLink,
    SignInCode,
    PasswordReset,
}

public sealed partial class AuthEmailRequests(AuthStore authStore, AuthEmailService emails, ILogger<AuthEmailRequests> logger) : BackgroundService
{
    private const int Capacity = 4096;
    private const int Senders = 4;

    private static readonly TimeSpan DrainBudget = TimeSpan.FromSeconds(5);

    private readonly record struct Requested(AuthEmailKind Kind, string Email, Guid? Flow);

    private readonly Channel<Requested> _requests = Channel.CreateBounded<Requested>(new BoundedChannelOptions(Capacity));

    public void Add(AuthEmailKind kind, string email, Guid? flow)
    {
        if (!_requests.Writer.TryWrite(new Requested(kind, email, flow)))
        {
            LogDropped(logger, kind);
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        _requests.Writer.TryComplete();
        if (ExecuteTask is { } sending)
        {
            await Task.WhenAny(sending, Task.Delay(DrainBudget, cancellationToken));
        }

        await base.StopAsync(cancellationToken);
    }

    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(Enumerable.Range(0, Senders).Select(_ => SendAllAsync(stoppingToken)));

    private async Task SendAllAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var requested in _requests.Reader.ReadAllAsync(stoppingToken))
            {
                await SendAsync(requested, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async ValueTask SendAsync(Requested requested, CancellationToken cancellationToken)
    {
        try
        {
            switch (await authStore.FindUserByEmailAsync(requested.Email, cancellationToken))
            {
                case UserInfo user:
                    Report(requested.Kind, requested.Kind switch
                    {
                        AuthEmailKind.SignInLink => await emails.SendMagicLinkAsync(user, requested.Flow, cancellationToken),
                        AuthEmailKind.SignInCode => await emails.SendLoginCodeAsync(user, cancellationToken),
                        AuthEmailKind.PasswordReset => await emails.SendPasswordResetAsync(user, requested.Flow, cancellationToken),
                        AuthEmailKind unexpected => throw new ArgumentOutOfRangeException(nameof(requested), unexpected, "Unsupported account email."),
                    });
                    break;
                case UserNotFound:
                    break;
                case SystemStorageError failure:
                    LogNotQueued(logger, requested.Kind, failure.Message);
                    break;
            }
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            LogFailed(logger, requested.Kind, ex);
        }
    }

    private void Report(AuthEmailKind kind, AuthEmailOutcome outcome)
    {
        switch (outcome)
        {
            case AuthEmailQueued:
                break;
            case AuthEmailUnavailable unavailable:
                LogNotQueued(logger, kind, unavailable.Reason);
                break;
            case SystemStorageError failure:
                LogNotQueued(logger, kind, failure.Message);
                break;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Account email {Kind} was not queued: {Reason}")]
    private static partial void LogNotQueued(ILogger logger, AuthEmailKind kind, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "Account email {Kind} failed")]
    private static partial void LogFailed(ILogger logger, AuthEmailKind kind, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Account email {Kind} was dropped: too many requests are waiting or the server is stopping")]
    private static partial void LogDropped(ILogger logger, AuthEmailKind kind);
}
