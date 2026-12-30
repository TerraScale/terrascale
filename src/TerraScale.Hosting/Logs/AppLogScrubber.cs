using System.Text;

namespace TerraScale.Hosting;

public static partial class AppLogScrubber
{
    public const string Redacted = "[redacted]";
    public const int MaxMessageBytes = 4096;
    public const int MaxFieldCount = 20;
    public const int MaxFieldNameBytes = 64;
    public const int MaxFieldValueBytes = 1024;
    public const int MaxPathBytes = 512;

    private static readonly HashSet<string> SecretTokens = new(StringComparer.Ordinal)
    {
        "password",
        "passwd",
        "pwd",
        "passphrase",
        "passcode",
        "pin",
        "secret",
        "secrets",
        "token",
        "tokens",
        "jwt",
        "bearer",
        "oauth",
        "csrf",
        "xsrf",
        "authorization",
        "auth",
        "cookie",
        "cookies",
        "session",
        "sessionid",
        "sid",
        "credential",
        "credentials",
        "key",
        "keys",
        "hmac",
        "signature",
        "pem",
        "pkcs12",
        "pfx",
        "cert",
        "certificate",
        "cpf",
        "cnpj",
        "ssn",
        "iban",
        "cvv",
        "cvc",
        "csc",
        "pan",
        "card",
        "cardnumber",
        "ccnum",
        "ccnumber",
        "accountnumber",
    };

    private static readonly HashSet<string> SecretCompounds = new(StringComparer.Ordinal)
    {
        "setcookie",
        "apikey",
        "accesskey",
        "secretkey",
        "privatekey",
        "signingkey",
        "encryptionkey",
        "masterkey",
        "clientsecret",
        "webhooksecret",
        "hmackey",
        "accesstoken",
        "refreshtoken",
        "idtoken",
        "authtoken",
        "sessiontoken",
        "csrftoken",
        "xsrftoken",
        "creditcard",
        "debitcard",
        "cardnumber",
        "cardno",
        "securitycode",
        "bankaccount",
        "routingnumber",
    };

    private static readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> SecretTokenLookup =
        SecretTokens.GetAlternateLookup<ReadOnlySpan<char>>();

    private static readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> SecretCompoundLookup =
        SecretCompounds.GetAlternateLookup<ReadOnlySpan<char>>();

    public static bool IsSecretFieldName(ReadOnlySpan<char> name)
    {
        if (name.IsEmpty)
        {
            return false;
        }

        Span<char> tokenBuf = stackalloc char[64];
        Span<char> joinedBuf = stackalloc char[128];
        var tokenLen = 0;
        var joinedLen = 0;
        var overflowToken = false;

        for (var i = 0; i < name.Length; i++)
        {
            var c = name[i];
            var isAlnum = char.IsAsciiLetterOrDigit(c);
            if (!isAlnum)
            {
                if (tokenLen > 0 && !overflowToken && IsSecretToken(tokenBuf[..tokenLen]))
                {
                    return true;
                }

                tokenLen = 0;
                overflowToken = false;
                continue;
            }

            if (tokenLen > 0
                && char.IsAsciiLetterUpper(c)
                && (char.IsAsciiLetterLower(name[i - 1])
                    || char.IsAsciiDigit(name[i - 1])
                    || (i + 1 < name.Length && char.IsAsciiLetterLower(name[i + 1]) && char.IsAsciiLetterUpper(name[i - 1]))))
            {
                if (!overflowToken && IsSecretToken(tokenBuf[..tokenLen]))
                {
                    return true;
                }

                tokenLen = 0;
                overflowToken = false;
            }

            var lower = char.ToLowerInvariant(c);
            if (tokenLen < tokenBuf.Length)
            {
                tokenBuf[tokenLen++] = lower;
            }
            else
            {
                overflowToken = true;
            }

            if (joinedLen < joinedBuf.Length)
            {
                joinedBuf[joinedLen++] = lower;
            }
        }

        if (tokenLen > 0 && !overflowToken && IsSecretToken(tokenBuf[..tokenLen]))
        {
            return true;
        }

        return joinedLen > 0 && SecretCompoundLookup.Contains(joinedBuf[..joinedLen]);
    }

    public static string SanitizeMessage(string input, int maxBytes = MaxMessageBytes) =>
        SanitizeMessage(input, maxBytes, out _);

    public static string SanitizeMessage(string input, int maxBytes, out bool truncated) =>
        EscapeAndTruncateUtf8(ScrubText(input), maxBytes, out truncated);

    public static string SanitizeFieldName(string name) =>
        EscapeAndTruncateUtf8(name, MaxFieldNameBytes, out _);

    public static string SanitizeFieldValue(string name, string value) =>
        IsSecretFieldName(name)
            ? Redacted
            : EscapeAndTruncateUtf8(ScrubText(value), MaxFieldValueBytes, out _);

    public static IReadOnlyDictionary<string, string>? SanitizeFields(
        IReadOnlyDictionary<string, string>? fields,
        out bool truncated)
    {
        truncated = false;
        if (fields is null || fields.Count == 0)
        {
            return null;
        }

        var count = Math.Min(fields.Count, MaxFieldCount);
        if (fields.Count > MaxFieldCount)
        {
            truncated = true;
        }

        var result = new Dictionary<string, string>(count, StringComparer.Ordinal);
        var added = 0;
        foreach (var (rawKey, rawValue) in fields)
        {
            if (added >= MaxFieldCount)
            {
                break;
            }

            var key = SanitizeFieldName(rawKey ?? string.Empty);
            if (key.Length == 0)
            {
                continue;
            }

            if (IsSecretFieldName(rawKey ?? string.Empty))
            {
                result[key] = Redacted;
            }
            else
            {
                result[key] = EscapeAndTruncateUtf8(ScrubText(rawValue ?? string.Empty), MaxFieldValueBytes, out var valueTruncated);
                if (valueTruncated)
                {
                    truncated = true;
                }
            }

            added++;
        }

        return result.Count == 0 ? null : result;
    }

    public static string EscapeAndTruncateUtf8(string input, int maxBytes) =>
        EscapeAndTruncateUtf8(input, maxBytes, out _);

    public static string EscapeAndTruncateUtf8(string input, int maxBytes, out bool truncated)
    {
        truncated = false;
        if (string.IsNullOrEmpty(input) || maxBytes <= 0)
        {
            truncated = !string.IsNullOrEmpty(input);
            return string.Empty;
        }

        var bytes = 0;
        var sb = new StringBuilder(Math.Min(input.Length, maxBytes));
        var changed = false;

        for (var i = 0; i < input.Length; i++)
        {
            var c = input[i];
            if (TryEscapeControlChar(c, out var escaped))
            {
                var escBytes = escaped.Length;
                if (bytes + escBytes > maxBytes)
                {
                    truncated = true;
                    return sb.ToString();
                }

                sb.Append(escaped);
                bytes += escBytes;
                changed = true;
                continue;
            }

            if (char.IsHighSurrogate(c))
            {
                if (i + 1 < input.Length && char.IsLowSurrogate(input[i + 1]))
                {
                    if (bytes + 4 > maxBytes)
                    {
                        truncated = true;
                        return sb.ToString();
                    }

                    sb.Append(c);
                    sb.Append(input[++i]);
                    bytes += 4;
                    continue;
                }

                const string replacement = "\\uFFFD";
                if (bytes + replacement.Length > maxBytes)
                {
                    truncated = true;
                    return sb.ToString();
                }

                sb.Append(replacement);
                bytes += replacement.Length;
                changed = true;
                continue;
            }

            if (char.IsLowSurrogate(c))
            {
                const string replacement = "\\uFFFD";
                if (bytes + replacement.Length > maxBytes)
                {
                    truncated = true;
                    return sb.ToString();
                }

                sb.Append(replacement);
                bytes += replacement.Length;
                changed = true;
                continue;
            }

            var charBytes = c <= 0x7F ? 1 : c <= 0x7FF ? 2 : 3;
            if (bytes + charBytes > maxBytes)
            {
                truncated = true;
                return sb.ToString();
            }

            sb.Append(c);
            bytes += charBytes;
        }

        return changed ? sb.ToString() : input;
    }

    private static bool TryEscapeControlChar(char c, out string escaped)
    {
        if (c == '\r')
        {
            escaped = "\\r";
            return true;
        }

        if (c == '\n')
        {
            escaped = "\\n";
            return true;
        }

        if (c == '\t')
        {
            escaped = "\\t";
            return true;
        }

        if (c < 0x20 || c is >= '\x7F' and <= '\x9F' || c is '\u2028' or '\u2029' or (>= '\u202A' and <= '\u202E') or (>= '\u2066' and <= '\u2069'))
        {
            escaped = string.Create(6, c, static (dest, ch) =>
            {
                dest[0] = '\\';
                dest[1] = 'u';
                const string hex = "0123456789ABCDEF";
                dest[2] = hex[(ch >> 12) & 0xF];
                dest[3] = hex[(ch >> 8) & 0xF];
                dest[4] = hex[(ch >> 4) & 0xF];
                dest[5] = hex[ch & 0xF];
            });
            return true;
        }

        escaped = string.Empty;
        return false;
    }

    private static bool IsSecretToken(ReadOnlySpan<char> token) =>
        SecretTokenLookup.Contains(token);

}
