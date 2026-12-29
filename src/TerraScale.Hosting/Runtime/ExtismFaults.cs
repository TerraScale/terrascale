using System.Globalization;
using System.Text;

namespace TerraScale.Hosting;

internal static class ExtismFaults
{
    private const string ExitCodeMarker = ". Exit Code: ";

    public static GuestFailure Classify(string? message, bool interrupted)
    {
        var text = message ?? string.Empty;
        var truncated = Truncate(text);
        if (interrupted)
        {
            return new GuestFailure(GuestFault.Cancelled, string.IsNullOrEmpty(truncated) ? "The application call was interrupted." : truncated);
        }

        var (body, exitCode) = SplitExitCode(text);

        if (body.Contains("plugin ran out of fuel", StringComparison.OrdinalIgnoreCase)
            || body.Contains("out of fuel", StringComparison.OrdinalIgnoreCase))
        {
            return new GuestFailure(GuestFault.Fuel, truncated);
        }

        if (body.Equals("oom", StringComparison.OrdinalIgnoreCase)
            || body.StartsWith("oom:", StringComparison.OrdinalIgnoreCase)
            || body.Contains("out of memory", StringComparison.OrdinalIgnoreCase))
        {
            return new GuestFailure(GuestFault.Memory, truncated);
        }

        if (body.Equals("timeout", StringComparison.OrdinalIgnoreCase))
        {
            return new GuestFailure(GuestFault.Cancelled, truncated);
        }

        if (body.StartsWith("Function not found:", StringComparison.OrdinalIgnoreCase))
        {
            return new GuestFailure(GuestFault.MissingExport, truncated);
        }

        if (body.Contains("error while executing at wasm backtrace:", StringComparison.OrdinalIgnoreCase)
            || body.Contains("wasm trap:", StringComparison.OrdinalIgnoreCase)
            || exitCode == 134)
        {
            return new GuestFailure(GuestFault.Trap, truncated);
        }

        return new GuestFailure(GuestFault.Reported, truncated);
    }

    public static string Truncate(string? message)
    {
        if (string.IsNullOrEmpty(message))
        {
            return string.Empty;
        }

        if (message.Length <= AppPlatformLimits.MaxErrorText
            && Encoding.UTF8.GetByteCount(message) <= AppPlatformLimits.MaxErrorText)
        {
            return message;
        }

        int maxChars = Math.Min(message.Length, AppPlatformLimits.MaxErrorText);
        int bytes = 0;
        int end = 0;
        while (end < maxChars)
        {
            int next = char.IsHighSurrogate(message[end]) && end + 1 < maxChars && char.IsLowSurrogate(message[end + 1])
                ? end + 2
                : end + 1;
            int charBytes = Encoding.UTF8.GetByteCount(message.AsSpan(end, next - end));
            if (bytes + charBytes > AppPlatformLimits.MaxErrorText)
            {
                break;
            }

            bytes += charBytes;
            end = next;
        }

        return message[..end];
    }

    private static (string Body, int? ExitCode) SplitExitCode(string message)
    {
        int idx = message.LastIndexOf(ExitCodeMarker, StringComparison.Ordinal);
        if (idx < 0)
        {
            return (message.Trim(), null);
        }

        var codeSpan = message.AsSpan(idx + ExitCodeMarker.Length).Trim();
        int? exitCode = int.TryParse(codeSpan, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
            ? parsed
            : null;
        return (message[..idx].Trim(), exitCode);
    }
}
