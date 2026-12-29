using System.Text.Json;

namespace TerraScale.Hosting;

public sealed class LogModule(AppLogStream stream) : IAppHostModule
{
    public const string ModuleName = "ts_log";

    private static readonly JsonElement AcceptedResult =
        JsonSerializer.SerializeToElement(new WriteResult(true, false), HostingJson.Options);
    private static readonly JsonElement TruncatedResult =
        JsonSerializer.SerializeToElement(new WriteResult(true, true), HostingJson.Options);
    private static readonly JsonElement DroppedResult =
        JsonSerializer.SerializeToElement(new WriteResult(false, false), HostingJson.Options);

    private sealed record WriteResult(bool Accepted, bool Truncated);

    public string Name => ModuleName;

    public ValueTask<HostCallResult> CallAsync(
        AppInvocation invocation,
        HostRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        ArgumentNullException.ThrowIfNull(request);

        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromResult<HostCallResult>(HostFailure.Timeout());
        }

        if (request.Op != "write")
        {
            return ValueTask.FromResult<HostCallResult>(HostFailure.Invalid("Unsupported log operation."));
        }

        if (!TryParseLevel(request.Meta, out var level))
        {
            return ValueTask.FromResult<HostCallResult>(HostFailure.Invalid("Log level must be debug, info, warn or error."));
        }

        if (!request.Meta.TryGetProperty("message", out var messageElement) || messageElement.ValueKind != JsonValueKind.String)
        {
            return ValueTask.FromResult<HostCallResult>(HostFailure.Invalid("Log message must be a string."));
        }

        var rawMessage = messageElement.GetString() ?? string.Empty;
        var hasFields = request.Meta.TryGetProperty("fields", out var fieldsElement)
            && fieldsElement.ValueKind != JsonValueKind.Null;
        if (hasFields && fieldsElement.ValueKind != JsonValueKind.Object)
        {
            return ValueTask.FromResult<HostCallResult>(HostFailure.Invalid("Log fields must be an object."));
        }

        if (invocation.LogLines >= AppPlatformLimits.MaxLogLines)
        {
            if (invocation.LogLines == AppPlatformLimits.MaxLogLines)
            {
                invocation.LogLines = AppPlatformLimits.MaxLogLines + 1;
                stream.RecordSanitizedGuestLine(
                    invocation.Key,
                    AppLogLevel.Warn,
                    $"Log limit reached ({AppPlatformLimits.MaxLogLines} lines per invocation); remaining lines omitted.",
                    null,
                    invocation.Id,
                    invocation.Version, invocation.Tenant?.Id);
            }

            stream.NoteDroppedGuestLine();
            return ValueTask.FromResult<HostCallResult>(new HostAnswer(DroppedResult));
        }

        invocation.LogLines++;
        var fieldsTruncated = false;
        IReadOnlyDictionary<string, string>? fields = hasFields
            ? ExtractFields(invocation, fieldsElement, out fieldsTruncated)
            : null;
        var cleanMessage = AppLogScrubber.SanitizeMessage(AppSecretRedaction.Clean(invocation, rawMessage), AppLogScrubber.MaxMessageBytes, out var messageTruncated);

        var accepted = stream.RecordSanitizedGuestLine(
            invocation.Key,
            level,
            cleanMessage,
            fields,
            invocation.Id,
            invocation.Version, invocation.Tenant?.Id);

        var result = !accepted
            ? DroppedResult
            : messageTruncated || fieldsTruncated ? TruncatedResult : AcceptedResult;
        return ValueTask.FromResult<HostCallResult>(new HostAnswer(result));
    }

    private static bool TryParseLevel(JsonElement meta, out AppLogLevel level)
    {
        level = AppLogLevel.Info;
        if (!meta.TryGetProperty("level", out var element) || element.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        var value = element.GetString();
        if (string.Equals(value, "debug", StringComparison.OrdinalIgnoreCase))
        {
            level = AppLogLevel.Debug;
            return true;
        }

        if (string.Equals(value, "info", StringComparison.OrdinalIgnoreCase))
        {
            level = AppLogLevel.Info;
            return true;
        }

        if (string.Equals(value, "warn", StringComparison.OrdinalIgnoreCase))
        {
            level = AppLogLevel.Warn;
            return true;
        }

        if (string.Equals(value, "error", StringComparison.OrdinalIgnoreCase))
        {
            level = AppLogLevel.Error;
            return true;
        }

        return false;
    }

    private static Dictionary<string, string>? ExtractFields(AppInvocation invocation, JsonElement fieldsObject, out bool truncated)
    {
        truncated = false;
        Dictionary<string, string>? result = null;
        var count = 0;

        foreach (var property in fieldsObject.EnumerateObject())
        {
            if (count >= AppLogScrubber.MaxFieldCount)
            {
                truncated = true;
                break;
            }

            var key = AppLogScrubber.SanitizeFieldName(AppSecretRedaction.Clean(invocation, property.Name));
            if (key.Length == 0)
            {
                continue;
            }

            var isSecret = AppLogScrubber.IsSecretFieldName(property.Name);
            string value;
            if (isSecret)
            {
                value = AppLogScrubber.Redacted;
            }
            else
            {
                var rawValue = property.Value.ValueKind switch
                {
                    JsonValueKind.String => property.Value.GetString() ?? string.Empty,
                    JsonValueKind.Null or JsonValueKind.Undefined => "null",
                    _ => property.Value.GetRawText(),
                };
                value = AppLogScrubber.EscapeAndTruncateUtf8(
                    AppLogScrubber.ScrubText(AppSecretRedaction.Clean(invocation, rawValue)),
                    AppLogScrubber.MaxFieldValueBytes,
                    out var valueTruncated);
                if (valueTruncated)
                {
                    truncated = true;
                }
            }

            result ??= new Dictionary<string, string>(StringComparer.Ordinal);
            result[key] = value;
            count++;
        }

        return result;
    }
}
