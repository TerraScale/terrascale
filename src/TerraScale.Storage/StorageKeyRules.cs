using System.Text;

namespace TerraScale.Storage;

public static class StorageKeyRules
{
    public const int MaxKeyBytes = 1024;

    private const int MaxMetadataBytes = 2048;

    public static string? ValidateKey(string key)
    {
        if (string.IsNullOrEmpty(key))
        {
            return "Object key is empty.";
        }

        if (Encoding.UTF8.GetByteCount(key) > MaxKeyBytes)
        {
            return $"Object key exceeds {MaxKeyBytes} bytes.";
        }

        if (key[0] == '/')
        {
            return "Object key must not start with '/'.";
        }

        if (HasForbiddenCharacter(key))
        {
            return "Object key contains a forbidden character.";
        }

        foreach (var segment in key.Split('/'))
        {
            if (segment is "" or "." or "..")
            {
                return "Object key contains an empty, '.' or '..' segment.";
            }
        }

        return null;
    }

    public static string? ValidatePrefix(string prefix)
    {
        if (prefix.Length == 0)
        {
            return null;
        }

        if (Encoding.UTF8.GetByteCount(prefix) > MaxKeyBytes)
        {
            return $"Prefix exceeds {MaxKeyBytes} bytes.";
        }

        if (prefix[0] == '/')
        {
            return "Prefix must not start with '/'.";
        }

        if (HasForbiddenCharacter(prefix))
        {
            return "Prefix contains a forbidden character.";
        }

        foreach (var segment in prefix.Split('/'))
        {
            if (segment is "." or "..")
            {
                return "Prefix must not contain '.' or '..' segments.";
            }
        }

        return null;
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

    private static bool HasForbiddenCharacter(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            var ch = value[i];
            if (ch == '\\' || ch == '\0' || char.IsControl(ch) || ch is '\uFFFE' or '\uFFFF')
            {
                return true;
            }

            if (char.IsHighSurrogate(ch))
            {
                if (i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1]))
                {
                    return true;
                }

                i++;
            }
            else if (char.IsLowSurrogate(ch))
            {
                return true;
            }
        }

        return false;
    }
}
