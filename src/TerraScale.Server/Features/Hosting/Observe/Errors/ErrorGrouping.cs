using System.Security.Cryptography;
using System.Text;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Observe.Errors;

internal readonly record struct ErrorGroupingResult(
    string Fingerprint,
    string NormalizedType,
    string Title,
    string Culprit,
    IReadOnlyList<ErrorStackFrame> Frames);

internal static class ErrorGrouping
{
    public const int MaxGroupingFrames = 3;

    public static bool IsValidFingerprint(string? value)
    {
        if (value is not { Length: 32 })
        {
            return false;
        }

        for (var i = 0; i < 32; i++)
        {
            var c = value[i];
            if (c is not ((>= '0' and <= '9') or (>= 'a' and <= 'f')))
            {
                return false;
            }
        }

        return true;
    }

    public static ErrorGroupingResult Compute(
        AppTrigger trigger,
        ErrorSource source,
        string? rawType,
        string? rawMessage,
        string? rawStack,
        string? rawMethod,
        string? rawRoutePath,
        int? status,
        string? errorCode,
        IReadOnlyList<string>? customFingerprint)
    {
        var type = NormalizeType(rawType, errorCode, status);
        var scrubbedMessage = ErrorScrubber.SanitizeLine(rawMessage, ErrorScrubber.MaxMessageBytes);
        var frames = ErrorStackParser.Parse(rawStack, source);
        var routePath = ErrorScrubber.NormalizeRoutePath(rawRoutePath);
        var method = ErrorScrubber.SanitizeMethod(rawMethod);
        var title = BuildTitle(type, scrubbedMessage, errorCode, status);
        var culprit = BuildCulprit(frames, method, routePath, trigger);

        if (customFingerprint is { Count: > 0 })
        {
            var sb = new StringBuilder("custom:");
            var limit = Math.Min(customFingerprint.Count, 16);
            for (var i = 0; i < limit; i++)
            {
                if (i > 0)
                {
                    sb.Append('\0');
                }

                sb.Append(ErrorScrubber.SanitizeLine(customFingerprint[i], 128));
            }

            return new ErrorGroupingResult(HashHex(sb.ToString()), type, title, culprit, frames);
        }

        var errorClass = ClassifyError(type, scrubbedMessage, errorCode);
        var selected = SelectGroupingFrames(frames);

        if (selected.Count > 0)
        {
            var sb = new StringBuilder("stack:");
            sb.Append(errorClass);
            var hasAnonymous = false;
            for (var i = 0; i < selected.Count; i++)
            {
                var f = selected[i];
                sb.Append('|');
                sb.Append(f.File);
                sb.Append(':');
                sb.Append(f.Function);
                if (f.Function is "<anonymous>" or "<panic>" or "")
                {
                    hasAnonymous = true;
                }
            }

            if (hasAnonymous)
            {
                sb.Append("|msg:");
                sb.Append(ErrorScrubber.NormalizeMessageTemplate(scrubbedMessage));
            }

            return new ErrorGroupingResult(HashHex(sb.ToString()), type, title, culprit, frames);
        }

        var msgTemplate = ErrorScrubber.NormalizeMessageTemplate(scrubbedMessage);
        var key = $"nostack:{ErrorLabels.Trigger(trigger)}|{errorClass}|{method}|{routePath}|{msgTemplate}";
        return new ErrorGroupingResult(HashHex(key), type, title, culprit, frames);
    }

    public static ErrorGroupingResult ComputeFromFrames(
        AppTrigger trigger,
        string? rawType,
        string? rawMessage,
        IReadOnlyList<ErrorStackFrame> frames,
        string? rawMethod,
        string? rawRoutePath,
        int? status,
        string? errorCode)
    {
        var type = NormalizeType(rawType, errorCode, status);
        var scrubbedMessage = ErrorScrubber.SanitizeLine(rawMessage, ErrorScrubber.MaxMessageBytes);
        var routePath = ErrorScrubber.NormalizeRoutePath(rawRoutePath);
        var method = ErrorScrubber.SanitizeMethod(rawMethod);
        var title = BuildTitle(type, scrubbedMessage, errorCode, status);
        var culprit = BuildCulprit(frames, method, routePath, trigger);
        var errorClass = ClassifyError(type, scrubbedMessage, errorCode);
        var selected = SelectGroupingFrames(frames);

        if (selected.Count > 0)
        {
            var sb = new StringBuilder("stack:");
            sb.Append(errorClass);
            var hasAnonymous = false;
            for (var i = 0; i < selected.Count; i++)
            {
                var f = selected[i];
                sb.Append('|');
                sb.Append(NormalizeGroupingFile(f.File));
                sb.Append(':');
                sb.Append(f.Function);
                if (f.Function is "<anonymous>" or "<panic>" or "")
                {
                    hasAnonymous = true;
                }
            }

            if (hasAnonymous)
            {
                sb.Append("|msg:");
                sb.Append(ErrorScrubber.NormalizeMessageTemplate(scrubbedMessage));
            }

            return new ErrorGroupingResult(HashHex(sb.ToString()), type, title, culprit, frames);
        }

        var msgTemplate = ErrorScrubber.NormalizeMessageTemplate(scrubbedMessage);
        var key = $"nostack:{ErrorLabels.Trigger(trigger)}|{errorClass}|{method}|{routePath}|{msgTemplate}";
        return new ErrorGroupingResult(HashHex(key), type, title, culprit, frames);
    }

    private static string NormalizeGroupingFile(string file)
    {
        if (string.IsNullOrEmpty(file))
        {
            return string.Empty;
        }

        var normalized = file.Replace('\\', '/').Trim();
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        if (normalized.Length > 1 && normalized[0] == '/')
        {
            normalized = normalized[1..];
        }

        return normalized;
    }

    private static List<ErrorStackFrame> SelectGroupingFrames(IReadOnlyList<ErrorStackFrame> frames)
    {
        if (frames.Count == 0)
        {
            return [];
        }

        var inAppWithFile = new List<ErrorStackFrame>(frames.Count);
        var inApp = new List<ErrorStackFrame>(frames.Count);
        for (var i = 0; i < frames.Count; i++)
        {
            if (frames[i].InApp)
            {
                inApp.Add(frames[i]);
                if (!string.IsNullOrEmpty(frames[i].File) && frames[i].File != "<unknown>")
                {
                    inAppWithFile.Add(frames[i]);
                }
            }
        }

        var sourceList = inAppWithFile.Count > 0 ? inAppWithFile : inApp.Count > 0 ? inApp : frames;
        var selected = new List<ErrorStackFrame>(MaxGroupingFrames);
        for (var i = 0; i < sourceList.Count && selected.Count < MaxGroupingFrames; i++)
        {
            var f = sourceList[i];
            if (f.Function == "<panic>" && sourceList.Count > 1)
            {
                continue;
            }

            if (IsGenericEntryWrapper(f.Function) && sourceList.Count > selected.Count + 1)
            {
                continue;
            }

            selected.Add(f);
        }

        if (selected.Count == 0 && sourceList.Count > 0)
        {
            selected.Add(sourceList[0]);
        }

        return selected;
    }

    private static bool IsGenericEntryWrapper(string func) =>
        func is "handle" or "main.handle" or "on_cron" or "on_queue_message" or "render" or "on_ws_message";

    private static string NormalizeType(string? rawType, string? errorCode, int? status)
    {
        if (!string.IsNullOrWhiteSpace(rawType))
        {
            return ErrorScrubber.SanitizeLine(rawType.Trim(), ErrorScrubber.MaxTypeBytes);
        }

        if (!string.IsNullOrWhiteSpace(errorCode))
        {
            return ErrorScrubber.SanitizeToken(errorCode.Trim(), "AppError");
        }

        if (status is >= 500)
        {
            return $"Http{status.Value}";
        }

        return "Error";
    }

    private static string ClassifyError(string type, string message, string? errorCode)
    {
        var lowerType = type.ToLowerInvariant();
        if (lowerType is not ("panic" or "error" or "guesttrap" or "trap" or "app_failed" or "wasmtrap" or "runtimeerror" or "unhandledrejection"))
        {
            return lowerType;
        }

        var lowerMsg = message.ToLowerInvariant();
        if (lowerMsg.Contains("nil pointer dereference", StringComparison.Ordinal)
            || lowerMsg.Contains("invalid memory address", StringComparison.Ordinal))
        {
            return "panic:nil_pointer";
        }

        if (lowerMsg.Contains("index out of range", StringComparison.Ordinal)
            || lowerMsg.Contains("index out of bounds", StringComparison.Ordinal))
        {
            return "panic:index_out_of_bounds";
        }

        if (lowerMsg.Contains("slice bounds out of range", StringComparison.Ordinal))
        {
            return "panic:slice_bounds";
        }

        if (lowerMsg.Contains("divide by zero", StringComparison.Ordinal)
            || lowerMsg.Contains("division by zero", StringComparison.Ordinal))
        {
            return "panic:divide_by_zero";
        }

        if (lowerMsg.Contains("concurrent map", StringComparison.Ordinal))
        {
            return "panic:concurrent_map";
        }

        if (lowerMsg.Contains("send on closed channel", StringComparison.Ordinal))
        {
            return "panic:closed_channel";
        }

        if (lowerMsg.Contains("option::unwrap()", StringComparison.Ordinal)
            || lowerMsg.Contains("on a `none` value", StringComparison.Ordinal))
        {
            return "panic:unwrap_none";
        }

        if (lowerMsg.Contains("result::unwrap()", StringComparison.Ordinal)
            || lowerMsg.Contains("on an `err` value", StringComparison.Ordinal))
        {
            return "panic:unwrap_err";
        }

        if (lowerMsg.Contains("attempt to add with overflow", StringComparison.Ordinal)
            || lowerMsg.Contains("attempt to subtract with overflow", StringComparison.Ordinal)
            || lowerMsg.Contains("attempt to multiply with overflow", StringComparison.Ordinal))
        {
            return "panic:arithmetic_overflow";
        }

        if (lowerMsg.Contains("out of fuel", StringComparison.Ordinal)
            || string.Equals(errorCode, "out_of_fuel", StringComparison.OrdinalIgnoreCase))
        {
            return "runtime:out_of_fuel";
        }

        if (lowerMsg.Contains("out of memory", StringComparison.Ordinal)
            || string.Equals(errorCode, "oom", StringComparison.OrdinalIgnoreCase))
        {
            return "runtime:oom";
        }

        if (lowerMsg.Contains("timeout", StringComparison.Ordinal)
            || string.Equals(errorCode, "timeout", StringComparison.OrdinalIgnoreCase))
        {
            return "runtime:timeout";
        }

        if (lowerMsg.Contains("cannot read propert", StringComparison.Ordinal)
            || lowerMsg.Contains("undefined is not an object", StringComparison.Ordinal)
            || lowerMsg.Contains("null is not an object", StringComparison.Ordinal))
        {
            return "js:null_deref";
        }

        if (lowerMsg.Contains("is not a function", StringComparison.Ordinal))
        {
            return "js:not_a_function";
        }

        if (lowerMsg.Contains("is not defined", StringComparison.Ordinal))
        {
            return "js:not_defined";
        }

        var colon = message.IndexOf(':');
        if (colon is > 0 and <= 40)
        {
            var prefix = message[..colon].Trim();
            if (prefix.EndsWith("Error", StringComparison.Ordinal) || prefix.EndsWith("Exception", StringComparison.Ordinal))
            {
                return prefix.ToLowerInvariant();
            }
        }

        return lowerType;
    }

    private static string BuildTitle(string type, string message, string? errorCode, int? status)
    {
        var firstLine = message;
        var nl = firstLine.IndexOf("\\n", StringComparison.Ordinal);
        if (nl > 0)
        {
            firstLine = firstLine[..nl];
        }

        if (string.IsNullOrEmpty(firstLine))
        {
            firstLine = !string.IsNullOrEmpty(errorCode)
                ? errorCode
                : status is { } code ? $"HTTP {code}" : "Unhandled error";
        }

        var combined = firstLine.StartsWith(type + ":", StringComparison.OrdinalIgnoreCase)
            ? firstLine
            : $"{type}: {firstLine}";
        return ErrorScrubber.SanitizeLine(combined, ErrorScrubber.MaxTitleBytes);
    }

    private static string BuildCulprit(IReadOnlyList<ErrorStackFrame> frames, string method, string routePath, AppTrigger trigger)
    {
        for (var i = 0; i < frames.Count; i++)
        {
            var f = frames[i];
            if (f.InApp && f.Function != "<panic>" && !string.IsNullOrEmpty(f.File) && f.File != "<unknown>")
            {
                return ErrorScrubber.SanitizeLine($"{f.File} in {f.Function}", ErrorScrubber.MaxCulpritBytes);
            }
        }

        for (var i = 0; i < frames.Count; i++)
        {
            var f = frames[i];
            if (f.InApp && f.Function != "<panic>")
            {
                var label = string.IsNullOrEmpty(f.File)
                    ? f.Function
                    : $"{f.File} in {f.Function}";
                return ErrorScrubber.SanitizeLine(label, ErrorScrubber.MaxCulpritBytes);
            }
        }

        if (frames.Count > 0)
        {
            var f = frames[0];
            var label = string.IsNullOrEmpty(f.File) ? f.Function : $"{f.File} in {f.Function}";
            return ErrorScrubber.SanitizeLine(label, ErrorScrubber.MaxCulpritBytes);
        }

        if (!string.IsNullOrEmpty(routePath))
        {
            var label = string.IsNullOrEmpty(method) ? routePath : $"{method} {routePath}";
            return ErrorScrubber.SanitizeLine(label, ErrorScrubber.MaxCulpritBytes);
        }

        return ErrorLabels.Trigger(trigger);
    }

    private static string HashHex(string input)
    {
        var bytes = Encoding.UTF8.GetBytes(input);
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(bytes, hash);
        return Convert.ToHexStringLower(hash[..16]);
    }
}
