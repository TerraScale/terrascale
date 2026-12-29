using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using TerraScale;
using TerraScale.Hosting;

namespace TerraScale.Cli.Apps;

internal static class AppExitCodes
{
    internal const int Ok = 0;
    internal const int Error = 1;
    internal const int Usage = 2;
    internal const int Auth = 3;
    internal const int NotFound = 4;
    internal const int Conflict = 5;
    internal const int Limit = 6;
    internal const int Unavailable = 7;
    internal const int Canceled = 130;
}

internal static class AppAnsi
{
    private static readonly bool Enabled = ComputeEnabled(Console.IsOutputRedirected);
    private static readonly bool ErrorEnabled = ComputeEnabled(Console.IsErrorRedirected);

    private static bool ComputeEnabled(bool redirected)
    {
        if (redirected)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR")))
        {
            return false;
        }

        var term = Environment.GetEnvironmentVariable("TERM");
        return !string.Equals(term, "dumb", StringComparison.OrdinalIgnoreCase);
    }

    internal static string Dim(string text, bool error = false) => Wrap(text, "2", error);
    internal static string Bold(string text, bool error = false) => Wrap(text, "1", error);
    internal static string Green(string text, bool error = false) => Wrap(text, "32", error);
    internal static string Yellow(string text, bool error = false) => Wrap(text, "33", error);
    internal static string Red(string text, bool error = false) => Wrap(text, "31", error);
    internal static string Cyan(string text, bool error = false) => Wrap(text, "36", error);

    private static string Wrap(string text, string code, bool error) =>
        (error ? ErrorEnabled : Enabled) ? $"\u001b[{code}m{text}\u001b[0m" : text;
}

internal static class AppCliOutput
{
    internal static int WriteJson<T>(T value)
    {
        Console.Out.WriteLine(JsonSerializer.Serialize(value, Program.CompactJson));
        return AppExitCodes.Ok;
    }

    internal static int WriteJsonElement(JsonElement element, bool compact)
    {
        var buffer = new ArrayBufferWriter<byte>(512);
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = !compact }))
        {
            element.WriteTo(writer);
        }

        Console.Out.WriteLine(Encoding.UTF8.GetString(buffer.WrittenSpan));
        return AppExitCodes.Ok;
    }

    internal static int WriteError(string message, bool json, string code = "error", string? requestId = null, int exitCode = AppExitCodes.Error)
    {
        if (json)
        {
            Console.Error.WriteLine(Program.SerializeErrorJson(message, code, requestId));
        }
        else
        {
            var suffix = !string.IsNullOrWhiteSpace(requestId) ? AppAnsi.Dim($" (request {requestId})", error: true) : "";
            Console.Error.WriteLine($"{AppAnsi.Red("error", error: true)}: {message}{suffix}");
        }

        return exitCode;
    }

    internal static string FormatDuration(TimeSpan elapsed)
    {
        var ms = elapsed.TotalMilliseconds;
        if (ms < 1000)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{ms:F0}ms");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{elapsed.TotalSeconds:F2}s");
    }

    internal static string FormatBytes(long bytes)
    {
        if (bytes < 1024)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes} B");
        }

        if (bytes < 1024 * 1024)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:F1} KiB");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024.0):F2} MiB");
    }

    internal static string ShortVersion(string? version) =>
        version is { Length: > 12 } ? version[..12] : version ?? "";

    internal static int ExitCodeFor(ApiFailure failure) => failure switch
    {
        ValidationFailed => AppExitCodes.Usage,
        Unauthorized => AppExitCodes.Auth,
        Forbidden => AppExitCodes.Auth,
        NotFound => AppExitCodes.NotFound,
        Conflict => AppExitCodes.Conflict,
        PlanLimitExceeded => AppExitCodes.Limit,
        PayloadTooLarge => AppExitCodes.Limit,
        RateLimited => AppExitCodes.Unavailable,
        ServiceUnavailable => AppExitCodes.Unavailable,
        ServerFailure => AppExitCodes.Unavailable,
        TransportFailure => AppExitCodes.Unavailable,
        RequestTimedOut => AppExitCodes.Unavailable,
        UnexpectedResponse => AppExitCodes.Error,
    };

    internal static int WriteApiFailure(ApiFailure failure, string command, bool json)
    {
        var message = !string.IsNullOrWhiteSpace(failure.Message)
            ? failure.Message
            : DefaultMessage(failure, command);

        if (failure.OutcomeUnknown && failure.Code != "hosting_disabled")
        {
            message = $"The change may have succeeded. Run ts app status before retrying. ({message})";
        }

        return WriteError(message, json, failure.Code, failure.RequestId, ExitCodeFor(failure));
    }

    private static string DefaultMessage(ApiFailure failure, string command) => failure switch
    {
        ValidationFailed => $"Invalid request for {command}.",
        Unauthorized => "Authentication failed. Check TS_API_KEY.",
        Forbidden => "Access denied. Check your project role and API key scope.",
        NotFound => "App or resource not found.",
        Conflict => "Conflict with current app state. Run ts app status and retry.",
        PlanLimitExceeded => "Plan limit reached.",
        PayloadTooLarge => "Payload exceeds server size limits.",
        RateLimited r when r.RetryAfterSeconds is { } s => $"Rate limit reached. Retry after {s}s.",
        RateLimited => "Rate limit reached. Wait before retrying.",
        ServiceUnavailable => "App hosting is currently unavailable.",
        ServerFailure => "Server error. Try again later.",
        UnexpectedResponse => "Unexpected response from server.",
        TransportFailure => "Network connection failed.",
        RequestTimedOut => "Request timed out.",
    };

    internal static int WriteHostingError(HostingError error, bool json) =>
        WriteError(error.Message, json, error.Code, exitCode: error.Status switch
        {
            400 => AppExitCodes.Usage,
            401 or 403 => AppExitCodes.Auth,
            404 => AppExitCodes.NotFound,
            409 => AppExitCodes.Conflict,
            413 => AppExitCodes.Limit,
            429 or 502 or 503 or 504 => AppExitCodes.Unavailable,
            _ => AppExitCodes.Error,
        });
}
