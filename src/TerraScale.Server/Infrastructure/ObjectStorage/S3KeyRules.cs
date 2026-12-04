namespace TerraScale.Server.Infrastructure.ObjectStorage;

public static class S3KeyRules
{
    public const int MaxKeyBytes = 1024;

    public const string SidecarSuffix = ".meta.json";

    private const int MaxMetadataBytes = 2048;

    public static string? ValidateKey(string key)
    {
        if (string.IsNullOrEmpty(key))
        {
            return "Object key is empty.";
        }

        if (System.Text.Encoding.UTF8.GetByteCount(key) > MaxKeyBytes)
        {
            return $"Object key exceeds {MaxKeyBytes} bytes.";
        }

        if (key[0] == '/')
        {
            return "Object key must not start with '/'.";
        }

        foreach (var ch in key)
        {
            if (ch == '\\' || ch == '\0' || char.IsControl(ch))
            {
                return "Object key contains a forbidden character.";
            }
        }

        foreach (var segment in key.Split('/'))
        {
            if (segment is "" or "." or "..")
            {
                return "Object key contains an empty, '.' or '..' segment.";
            }
        }

        return key.EndsWith(SidecarSuffix, StringComparison.Ordinal)
            ? $"Object key must not end with the reserved suffix '{SidecarSuffix}'."
            : null;
    }

    public static string? ValidatePrefix(string prefix)
    {
        if (prefix.Length == 0)
        {
            return null;
        }

        if (prefix[0] == '/' || prefix.Contains('\\', StringComparison.Ordinal) || prefix.Contains('\0', StringComparison.Ordinal))
        {
            return "Prefix contains a forbidden character.";
        }

        return prefix.Split('/').Any(static segment => segment is "." or "..")
            ? "Prefix must not contain '.' or '..' segments."
            : null;
    }

    public static string? ValidateMetadata(IReadOnlyDictionary<string, string>? metadata)
    {
        if (metadata is null || metadata.Count == 0)
        {
            return null;
        }

        var total = 0;
        foreach (var (name, value) in metadata)
        {
            if (name.Length == 0 || !name.All(static c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-'))
            {
                return $"Metadata name '{name}' must be lowercase ASCII letters, digits or '-'.";
            }

            if (!value.All(static c => c is >= ' ' and <= '~'))
            {
                return $"Metadata value for '{name}' must be printable ASCII.";
            }

            total += name.Length + value.Length;
        }

        return total > MaxMetadataBytes ? $"Metadata exceeds {MaxMetadataBytes} bytes." : null;
    }

    public static bool IsValidBucketName(string bucket) =>
        bucket.Length is >= 3 and <= 63
        && bucket.All(static c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '-' or '.')
        && char.IsAsciiLetterOrDigit(bucket[0])
        && char.IsAsciiLetterOrDigit(bucket[^1])
        && !bucket.Contains("..", StringComparison.Ordinal);
}
