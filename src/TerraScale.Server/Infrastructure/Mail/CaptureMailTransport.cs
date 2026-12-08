using System.Text.Json;

namespace TerraScale.Server.Infrastructure.Mail;

public sealed partial class CaptureMailTransport(
    MailConfig config,
    TimeProvider timeProvider,
    ILogger<CaptureMailTransport> logger) : IMailTransport
{
    public string Name => "capture";

    public bool IsConfigured => config.CaptureDirectory is { Length: > 0 };

    public async ValueTask<MailSendOutcome> SendAsync(OutgoingMail mail, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(mail);
        if (MailHeaders.ValidateAddress(mail.To) is { } addressProblem)
        {
            return new MailRejected($"Recipient {addressProblem}.", ProviderSide: false);
        }

        if (MailHeaders.ValidateText(mail.Subject) is { } subjectProblem)
        {
            return new MailRejected($"Subject {subjectProblem}.", ProviderSide: false);
        }

        if (config.CaptureDirectory is not { Length: > 0 } directory)
        {
            return new MailDisabled("Email capture directory is not configured.");
        }

        var now = timeProvider.GetUtcNow();
        var name = $"{now.UtcTicks:D20}-{Guid.CreateVersion7(now):N}";
        var temporary = Path.Combine(directory, $".{name}.tmp");
        var final = Path.Combine(directory, $"{name}.json");
        try
        {
            Directory.CreateDirectory(directory);
            await File.WriteAllBytesAsync(
                temporary,
                JsonSerializer.SerializeToUtf8Bytes(new CapturedMail(mail.To, mail.Subject, mail.Text, mail.Html, mail.IdempotencyKey, now), ServerJson.Options),
                cancellationToken);
            File.Move(temporary, final, overwrite: false);
            return new MailSent(mail.To, Name);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            CleanupTemporary(temporary);
            LogCaptureFailed(logger, exception.Message);
            return new MailTransientFailure($"Could not write captured email: {exception.Message}");
        }
        catch (OperationCanceledException)
        {
            CleanupTemporary(temporary);
            throw;
        }
    }

    private static void CleanupTemporary(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Email capture failed: {Reason}")]
    private static partial void LogCaptureFailed(ILogger logger, string reason);
}
