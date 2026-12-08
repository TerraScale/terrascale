using TerraScale.Server.Features.Auth;
using TerraScale.Server.Features.Webhooks;

namespace TerraScale.Server.Infrastructure;

public sealed partial class RevokedCredentialSweeper(
    RevokedCredentials revoked,
    WebhookStore webhooks,
    AuthStore auth,
    ILogger<RevokedCredentialSweeper> logger) : BackgroundService
{
    private long _erased;

    public long Erased => Interlocked.Read(ref _erased);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await revoked.WhenLoadedAsync(stoppingToken);
            await foreach (var sweep in revoked.Sweeps.ReadAllAsync(stoppingToken))
            {
                try
                {
                    await EraseAsync(sweep, stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
                {
                    LogSweepFaulted(logger, ex);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    private async Task EraseAsync(RevokedSweep sweep, CancellationToken cancellationToken)
    {
        var (kind, id) = sweep switch
        {
            WebhookSweep hook => ("webhook", hook.WebhookId),
            ClientSweep client => ("oauth_client", client.ClientId),
            ClientDocumentSweep document => ("oauth_client_document", document.DocumentId),
        };
        var erased = sweep switch
        {
            WebhookSweep hook => await webhooks.EraseRevokedWebhookAsync(hook.WebhookId, cancellationToken),
            ClientSweep client => await auth.EraseRevokedClientAsync(client.ClientId, cancellationToken),
            ClientDocumentSweep document => await auth.EraseRevokedClientDocumentByIdAsync(document.DocumentId, cancellationToken),
        };
        var failure = erased switch
        {
            bool => null,
            SystemStorageError storage => storage.Message,
        };
        if (failure is not null)
        {
            LogFailed(logger, kind, id, failure);
        }
        else if (erased is true)
        {
            Interlocked.Increment(ref _erased);
            LogErased(logger, kind, id);
        }
    }

    [LoggerMessage(EventId = 7311, Level = LogLevel.Information, Message = "Deleted a revoked {Kind} {Id} that a later write had brought back")]
    private static partial void LogErased(ILogger logger, string kind, string id);

    [LoggerMessage(EventId = 7312, Level = LogLevel.Warning, Message = "Could not delete revoked {Kind} {Id}; the next read or write of it retries: {Reason}")]
    private static partial void LogFailed(ILogger logger, string kind, string id, string reason);

    [LoggerMessage(EventId = 7313, Level = LogLevel.Error, Message = "Deleting a revoked credential failed unexpectedly; the next read or write of it retries")]
    private static partial void LogSweepFaulted(ILogger logger, Exception exception);
}
