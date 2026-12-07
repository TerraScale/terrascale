using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TerraScale.Server.Infrastructure.Mail;

public sealed partial class CloudflareMailTransport(
    MailConfig config,
    IHttpClientFactory httpClientFactory,
    TimeProvider timeProvider,
    ILogger<CloudflareMailTransport> logger) : IMailTransport
{
    public const string HttpClientName = "TerraScale.Mail.Cloudflare";

    private const int MaxErrorSnippetLength = 256;
    private const int MaxErrorReadChars = 2048;
    private static readonly TimeSpan MaxRetryAfter = TimeSpan.FromHours(1);

    public string Name => "cloudflare";

    public bool IsConfigured => config.Cloudflare.Enabled;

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

        if (!IsConfigured)
        {
            return new MailDisabled("Cloudflare Email Service is not configured.");
        }

        var endpoint = $"{config.Cloudflare.BaseUrl.TrimEnd('/')}/client/v4/accounts/{Uri.EscapeDataString(config.Cloudflare.AccountId)}/email/sending/send";
        var from = string.IsNullOrWhiteSpace(config.FromName)
            ? config.From
            : $"{config.FromName} <{config.From}>";
        var replyTo = string.IsNullOrWhiteSpace(config.ReplyTo) ? null : config.ReplyTo;
        var payload = new CloudflareSendPayload(
            from,
            [mail.To],
            mail.Subject,
            mail.Html,
            mail.Text,
            replyTo);

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.Cloudflare.ApiToken);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        var content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(payload, ServerJson.Options));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        request.Content = content;

        using var timeout = new CancellationTokenSource(config.StepTimeout, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var client = httpClientFactory.CreateClient(HttpClientName);
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
            return await ClassifyResponseAsync(response, mail.To, linked.Token, cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            LogTimedOut(logger);
            return new MailTransientFailure("Cloudflare Email API request timed out.");
        }
        catch (HttpRequestException exception)
        {
            LogRequestFailed(logger, exception.Message);
            return new MailTransientFailure($"Cloudflare Email API request failed: {exception.Message}");
        }
    }

    private async ValueTask<MailSendOutcome> ClassifyResponseAsync(
        HttpResponseMessage response,
        string recipient,
        CancellationToken requestToken,
        CancellationToken callerToken)
    {
        var statusCode = (int)response.StatusCode;
        if (statusCode is >= 200 and < 300)
        {
            return new MailSent(recipient, Name);
        }

        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            var retryAfter = ParseRetryAfter(response);
            LogRateLimited(logger);
            return new MailTransientFailure("Cloudflare Email API rate limited (429).", retryAfter);
        }

        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            LogProviderRejected(logger, statusCode);
            return new MailRejected($"Cloudflare Email API authentication/permission error ({statusCode}).", ProviderSide: true);
        }

        if (statusCode >= 500 || response.StatusCode == HttpStatusCode.RequestTimeout)
        {
            LogTransientStatus(logger, statusCode);
            return new MailTransientFailure($"Cloudflare Email API returned {statusCode}.");
        }

        if (statusCode is >= 400 and < 500)
        {
            var detail = await ReadErrorSnippetAsync(response, requestToken, callerToken);
            LogMessageRejected(logger, statusCode);
            var reason = detail.Length > 0
                ? $"Cloudflare Email API rejected message ({statusCode}): {detail}"
                : $"Cloudflare Email API rejected message ({statusCode}).";
            return new MailRejected(reason, ProviderSide: false);
        }

        LogTransientStatus(logger, statusCode);
        return new MailTransientFailure($"Cloudflare Email API returned {statusCode}.");
    }

    private TimeSpan? ParseRetryAfter(HttpResponseMessage response)
    {
        var retryAfter = response.Headers.RetryAfter;
        if (retryAfter is null)
        {
            return null;
        }

        TimeSpan? delay = retryAfter.Delta is { } delta
            ? delta
            : retryAfter.Date is { } date
                ? date - timeProvider.GetUtcNow()
                : null;

        if (delay is not { } value)
        {
            return null;
        }

        if (value < TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        return value > MaxRetryAfter ? MaxRetryAfter : value;
    }

    private static async ValueTask<string> ReadErrorSnippetAsync(
        HttpResponseMessage response,
        CancellationToken requestToken,
        CancellationToken callerToken)
    {
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(requestToken);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 512, leaveOpen: false);
            var buffer = new char[512];
            var builder = new StringBuilder(MaxErrorSnippetLength);
            var totalRead = 0;
            while (builder.Length < MaxErrorSnippetLength && totalRead < MaxErrorReadChars)
            {
                var toRead = Math.Min(buffer.Length, MaxErrorReadChars - totalRead);
                var read = await reader.ReadAsync(buffer.AsMemory(0, toRead), requestToken);
                if (read == 0)
                {
                    break;
                }

                totalRead += read;
                for (var i = 0; i < read && builder.Length < MaxErrorSnippetLength; i++)
                {
                    var ch = buffer[i];
                    if (!char.IsControl(ch))
                    {
                        builder.Append(ch);
                    }
                }
            }

            return builder.ToString().Trim();
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException || (exception is OperationCanceledException && !callerToken.IsCancellationRequested))
        {
            return string.Empty;
        }
    }

    private sealed record CloudflareSendPayload(
        [property: JsonPropertyName("from")] string From,
        [property: JsonPropertyName("to")] string[] To,
        [property: JsonPropertyName("subject")] string Subject,
        [property: JsonPropertyName("html")] string Html,
        [property: JsonPropertyName("text")] string Text,
        [property: JsonPropertyName("reply_to")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        string? ReplyTo);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cloudflare Email API request timed out")]
    private static partial void LogTimedOut(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cloudflare Email API request failed: {Reason}")]
    private static partial void LogRequestFailed(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cloudflare Email API rate limited request (429)")]
    private static partial void LogRateLimited(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cloudflare Email API authentication or permission error ({StatusCode})")]
    private static partial void LogProviderRejected(ILogger logger, int statusCode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cloudflare Email API returned transient status ({StatusCode})")]
    private static partial void LogTransientStatus(ILogger logger, int statusCode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cloudflare Email API rejected message ({StatusCode})")]
    private static partial void LogMessageRejected(ILogger logger, int statusCode);
}
