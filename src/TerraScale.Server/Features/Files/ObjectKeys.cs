using System.Text;
using Microsoft.AspNetCore.Http.Features;
using TerraScale.Server.Features.Databases;

namespace TerraScale.Server.Features.Files;

public readonly record struct ValidObjectKey(string Value);

public readonly record struct InvalidObjectKey(string Message);

public readonly union ObjectKeyOutcome(ValidObjectKey, InvalidObjectKey);

public static class ObjectKeys
{
    public const int MaxLength = 512;
    public const int MaxPrefixLength = 512;

    public static ObjectKeyOutcome ValidateRequest(HttpContext context) =>
        HasDotSegments(context.Features.Get<IHttpRequestFeature>()?.RawTarget)
            ? new InvalidObjectKey("Object key must not contain empty, '.' or '..' path segments.")
            : Validate(DatabaseAccess.RouteValue(context, "key"));

    public static ObjectKeyOutcome Validate(string? candidate)
    {
        if (candidate is not { Length: > 0 } key)
        {
            return new InvalidObjectKey("Object key is required.");
        }

        if (!IsWellFormedUtf16(key))
        {
            return new InvalidObjectKey("Object key must be valid Unicode text.");
        }

        if (key.Length > MaxLength || Encoding.UTF8.GetByteCount(key) > MaxLength)
        {
            return new InvalidObjectKey($"Object key must be at most {MaxLength} UTF-8 bytes.");
        }

        if (key.Contains('\\', StringComparison.Ordinal))
        {
            return new InvalidObjectKey("Object key must not contain backslashes.");
        }

        if (key[0] == '/')
        {
            return new InvalidObjectKey("Object key must not start with '/'.");
        }

        foreach (var ch in key)
        {
            if (char.IsControl(ch))
            {
                return new InvalidObjectKey("Object key must not contain control characters.");
            }
        }

        foreach (var segment in key.Split('/'))
        {
            if (segment is "" or "." or "..")
            {
                return new InvalidObjectKey("Object key must not contain empty, '.' or '..' path segments.");
            }

            if (segment.Trim().Length == 0)
            {
                return new InvalidObjectKey("Object key path segments must not be blank.");
            }
        }

        return new ValidObjectKey(key);
    }

    public static bool HasDotSegments(string? rawTarget)
    {
        if (rawTarget is not { Length: > 0 })
        {
            return false;
        }

        var query = rawTarget.IndexOf('?', StringComparison.Ordinal);
        var path = query >= 0 ? rawTarget[..query] : rawTarget;
        foreach (var segment in path.Split('/'))
        {
            if (segment.Length is > 0 and <= 6 && Uri.UnescapeDataString(segment) is "." or "..")
            {
                return true;
            }
        }

        return false;
    }

    public static ObjectKeyOutcome ValidatePrefix(string? candidate)
    {
        var prefix = candidate ?? string.Empty;
        if (!IsWellFormedUtf16(prefix))
        {
            return new InvalidObjectKey("prefix must be valid Unicode text.");
        }

        if (prefix.Length > MaxPrefixLength || Encoding.UTF8.GetByteCount(prefix) > MaxPrefixLength)
        {
            return new InvalidObjectKey($"prefix must be at most {MaxPrefixLength} UTF-8 bytes.");
        }

        foreach (var ch in prefix)
        {
            if (char.IsControl(ch))
            {
                return new InvalidObjectKey("prefix must not contain control characters.");
            }
        }

        return new ValidObjectKey(prefix);
    }

    private static bool IsWellFormedUtf16(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (char.IsHighSurrogate(value[i]))
            {
                if (i + 1 >= value.Length || !char.IsLowSurrogate(value[i + 1]))
                {
                    return false;
                }

                i++;
            }
            else if (char.IsLowSurrogate(value[i]))
            {
                return false;
            }
        }

        return true;
    }
}
