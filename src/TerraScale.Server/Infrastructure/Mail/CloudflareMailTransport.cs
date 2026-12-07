using System.Globalization;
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

    private const int MaxResponseBodyBytes = 64 * 1024;
    private const int MaxErrorSnippetLength = 256;
    private static readonly TimeSpan MaxRetryAfter = TimeSpan.FromHours(1);

    private const int CodeNotFound = 10000;
    private const int CodeInvalidRequestSchema = 10001;
    private const int CodeAuthenticationUpstream = 10100;
    private const int CodeUnauthorized = 10101;
    private const int CodeForbidden = 10102;
    private const int CodeBadTokenType = 10103;
    private const int CodeNotEntitled = 10105;
    private const int CodeEmailTooBig = 10200;
    private const int CodeEmailNoContentLength = 10201;
    private const int CodeEmailInvalid = 10202;
    private const int CodeSendingDisabled = 10203;
    private const int CodeSenderNotConfigured = 10204;
    private const int CodeRecipientSuppressed = 10205;
    private const int CodeSendingNotReady = 10206;
    private const int CodeAccountSuspended = 10207;
    private const int CodeRecipientPlanRestricted = 10208;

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

        var cloudflare = config.Cloudflare;
        var endpoint = $"{cloudflare.BaseUrl.TrimEnd('/')}/client/v4/accounts/{Uri.EscapeDataString(cloudflare.AccountId)}/email/sending/send";
        object from = string.IsNullOrWhiteSpace(config.FromName)
            ? config.From
            : new CloudflareAddress(config.From, config.FromName);
        var payload = new CloudflareSendPayload(
            from,
            [mail.To],
            mail.Subject,
            mail.Html,
            mail.Text,
            string.IsNullOrWhiteSpace(config.ReplyTo) ? null : config.ReplyTo);

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cloudflare.ApiToken);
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
        var envelope = ParseEnvelope(await ReadBodyAsync(response, requestToken, callerToken));
        if (statusCode is >= 200 and < 300 && envelope is not { Success: false })
        {
            return ClassifyAccepted(statusCode, envelope, recipient);
        }

        return ClassifyError(statusCode, envelope, recipient, ParseRetryAfter(response));
    }

    private MailSendOutcome ClassifyAccepted(int statusCode, CloudflareEnvelope? envelope, string recipient)
    {
        var undeliverable = envelope is { } accepted
            && (accepted.PermanentBounces.Contains(recipient, StringComparer.OrdinalIgnoreCase)
                || accepted.SuppressedRecipients.Contains(recipient, StringComparer.OrdinalIgnoreCase));
        if (undeliverable)
        {
            LogMessageRejected(logger, statusCode);
            return new MailRejected("Cloudflare Email API permanently bounced or suppressed recipient.", ProviderSide: false);
        }

        return new MailSent(recipient, Name);
    }

    private const int HttpStatusTooEarly = 425;

    private MailSendOutcome ClassifyError(int statusCode, CloudflareEnvelope? envelope, string recipient, TimeSpan? retryAfter)
    {
        var codes = envelope is { } parsedCodes ? parsedCodes.Codes : [];
        var detail = envelope is { } parsedDetail ? BuildDetail(parsedDetail, recipient) : string.Empty;
        var suffix = detail.Length > 0 ? $": {detail}" : string.Empty;
        if (statusCode == (int)HttpStatusCode.TooManyRequests)
        {
            LogRateLimited(logger, statusCode);
            return new MailTransientFailure($"Cloudflare Email API rate limited ({statusCode}){suffix}.", retryAfter);
        }

        var transientStatus = statusCode is (int)HttpStatusCode.Conflict
            or HttpStatusTooEarly
            or (int)HttpStatusCode.RequestTimeout
            or >= 500;
        if (transientStatus || codes.Any(IsTransientCode))
        {
            LogTransientStatus(logger, statusCode);
            return new MailTransientFailure($"Cloudflare Email API transient failure ({statusCode}){suffix}.", retryAfter);
        }

        if (codes.Contains(CodeRecipientSuppressed))
        {
            LogMessageRejected(logger, statusCode);
            return new MailRejected($"Cloudflare Email API suppressed recipient ({statusCode}){suffix}.", ProviderSide: false);
        }

        var providerStatus = statusCode is (int)HttpStatusCode.Unauthorized
            or (int)HttpStatusCode.Forbidden
            or (int)HttpStatusCode.NotFound
            or (int)HttpStatusCode.MethodNotAllowed
            or (int)HttpStatusCode.Gone;
        if (providerStatus || codes.Any(IsProviderSideCode))
        {
            LogProviderRejected(logger, statusCode);
            return new MailRejected($"Cloudflare Email API authentication, permission or routing error ({statusCode}){suffix}.", ProviderSide: true);
        }

        var messageStatus = statusCode is (int)HttpStatusCode.BadRequest or (int)HttpStatusCode.UnprocessableEntity;
        if (messageStatus || codes.Any(IsMessageLevelCode))
        {
            LogMessageRejected(logger, statusCode);
            return new MailRejected($"Cloudflare Email API rejected message ({statusCode}){suffix}.", ProviderSide: false);
        }

        if (statusCode is >= 400 and < 500)
        {
            LogProviderRejected(logger, statusCode);
            return new MailRejected($"Cloudflare Email API rejected request ({statusCode}){suffix}.", ProviderSide: true);
        }

        LogTransientStatus(logger, statusCode);
        return new MailTransientFailure($"Cloudflare Email API returned {statusCode}{suffix}.", retryAfter);
    }

    private static bool IsTransientCode(int code) => code is CodeSendingNotReady or CodeAuthenticationUpstream;

    private static bool IsProviderSideCode(int code) =>
        code is CodeNotFound
            or CodeInvalidRequestSchema
            or CodeUnauthorized
            or CodeForbidden
            or CodeBadTokenType
            or CodeNotEntitled
            or CodeSendingDisabled
            or CodeSenderNotConfigured
            or CodeAccountSuspended
            or CodeRecipientPlanRestricted;

    private static bool IsMessageLevelCode(int code) => code is CodeEmailTooBig or CodeEmailNoContentLength or CodeEmailInvalid;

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

    private static async ValueTask<string> ReadBodyAsync(
        HttpResponseMessage response,
        CancellationToken requestToken,
        CancellationToken callerToken)
    {
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(requestToken);
            var buffer = new byte[MaxResponseBodyBytes];
            var total = 0;
            int read;
            while (total < buffer.Length && (read = await stream.ReadAsync(buffer.AsMemory(total), requestToken)) > 0)
            {
                total += read;
            }

            return Encoding.UTF8.GetString(buffer, 0, total);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException || (exception is OperationCanceledException && !callerToken.IsCancellationRequested))
        {
            return string.Empty;
        }
    }

    private static CloudflareEnvelope? ParseEnvelope(string body)
    {
        if (body.Length == 0)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var root = document.RootElement;
            var success = root.TryGetProperty("success", out var successElement) && successElement.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? successElement.GetBoolean()
                : (bool?)null;
            var errors = ReadErrors(root);
            var codes = new List<int>(errors.Count);
            foreach (var error in errors)
            {
                if (error.Code is { } code)
                {
                    codes.Add(code);
                }
            }

            var hasResult = root.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object;
            return new CloudflareEnvelope(
                success,
                errors,
                codes,
                hasResult ? ReadRecipients(result, "permanent_bounces") : [],
                hasResult ? ReadRecipients(result, "suppressed_recipients") : []);
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static List<CloudflareError> ReadErrors(JsonElement root)
    {
        if (!root.TryGetProperty("errors", out var errors) || errors.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        List<CloudflareError> list = [];
        foreach (var error in errors.EnumerateArray())
        {
            if (error.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            var code = error.TryGetProperty("code", out var codeElement) && codeElement.ValueKind == JsonValueKind.Number && codeElement.TryGetInt32(out var parsed)
                ? parsed
                : (int?)null;
            var message = error.TryGetProperty("message", out var messageElement) && messageElement.ValueKind == JsonValueKind.String
                ? messageElement.GetString() ?? string.Empty
                : string.Empty;
            list.Add(new CloudflareError(code, message));
        }

        return list;
    }

    private static List<string> ReadRecipients(JsonElement result, string property)
    {
        if (!result.TryGetProperty(property, out var element) || element.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        List<string> recipients = [];
        foreach (var item in element.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } address)
            {
                recipients.Add(address);
            }
        }

        return recipients;
    }

    private static string BuildDetail(CloudflareEnvelope envelope, string recipient)
    {
        var parts = envelope.Errors.Select(static error => error.Code is { } code
            ? $"{code.ToString(CultureInfo.InvariantCulture)} {error.Message}".Trim()
            : error.Message);
        var detail = MailHeaders.Sanitize(string.Join("; ", parts), recipient);
        return detail.Length > MaxErrorSnippetLength ? detail[..MaxErrorSnippetLength] : detail;
    }

    private sealed record CloudflareAddress(
        [property: JsonPropertyName("address")] string Address,
        [property: JsonPropertyName("name")] string Name);

    private sealed record CloudflareSendPayload(
        [property: JsonPropertyName("from")] object From,
        [property: JsonPropertyName("to")] string[] To,
        [property: JsonPropertyName("subject")] string Subject,
        [property: JsonPropertyName("html")] string Html,
        [property: JsonPropertyName("text")] string Text,
        [property: JsonPropertyName("reply_to")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        string? ReplyTo);

    private readonly record struct CloudflareError(int? Code, string Message);

    private readonly record struct CloudflareEnvelope(
        bool? Success,
        IReadOnlyList<CloudflareError> Errors,
        IReadOnlyList<int> Codes,
        IReadOnlyList<string> PermanentBounces,
        IReadOnlyList<string> SuppressedRecipients);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cloudflare Email API request timed out")]
    private static partial void LogTimedOut(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cloudflare Email API request failed: {Reason}")]
    private static partial void LogRequestFailed(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cloudflare Email API rate limited request ({StatusCode})")]
    private static partial void LogRateLimited(ILogger logger, int statusCode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cloudflare Email API provider-side rejection ({StatusCode})")]
    private static partial void LogProviderRejected(ILogger logger, int statusCode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cloudflare Email API transient status ({StatusCode})")]
    private static partial void LogTransientStatus(ILogger logger, int statusCode);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cloudflare Email API rejected message ({StatusCode})")]
    private static partial void LogMessageRejected(ILogger logger, int statusCode);
}
