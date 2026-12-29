using System.Text;
using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Observe.Errors;

internal static partial class ErrorScrubber
{
    private static readonly string[] ThirdPartyKeyPrefixes =
    [
        "sk_live_", "sk_test_", "rk_live_", "rk_test_", "pk_live_", "whsec_",
        "ghp_", "gho_", "ghu_", "ghs_", "github_pat_",
        "AKIA", "ASIA", "AIza", "xoxb-", "xoxp-", "xoxa-", "SG.",
    ];

    private static readonly string[] InlineSecretKeys =
    [
        "password", "passwd", "pwd", "secret", "client_secret", "api_key", "apikey",
        "x-api-key", "access_token", "refresh_token", "id_token", "auth_token",
        "session_token", "token", "authorization", "cookie", "set-cookie",
        "session_id", "sessionid", "private_key",
    ];

    private static string ScrubExtended(string input)
    {
        var span = input.AsSpan();
        StringBuilder? sb = null;
        var copyStart = 0;
        var i = 0;

        while (i < span.Length)
        {
            var c = span[i];

            if ((c == 'h' || c == 'H') && TryScanUrlQuery(span, i, out var queryStart, out var queryEnd))
            {
                sb ??= new StringBuilder(span.Length);
                sb.Append(span[copyStart..queryStart]);
                i = queryEnd;
                copyStart = i;
                continue;
            }

            if ((c == 'B' || c == 'b') && TryScanBasicAuth(span, i, out var basicPrefixEnd, out var basicEnd))
            {
                sb ??= new StringBuilder(span.Length);
                sb.Append(span[copyStart..basicPrefixEnd]);
                sb.Append(AppLogScrubber.Redacted);
                i = basicEnd;
                copyStart = i;
                continue;
            }

            if (TryScanThirdPartyKey(span, i, out var keyEnd))
            {
                sb ??= new StringBuilder(span.Length);
                sb.Append(span[copyStart..i]);
                sb.Append("[secret]");
                i = keyEnd;
                copyStart = i;
                continue;
            }

            if (char.IsAsciiLetter(c) && TryScanInlineSecret(span, i, out var valStart, out var valEnd))
            {
                sb ??= new StringBuilder(span.Length);
                sb.Append(span[copyStart..valStart]);
                sb.Append(AppLogScrubber.Redacted);
                i = valEnd;
                copyStart = i;
                continue;
            }

            if (char.IsAsciiDigit(c) && TryScanSsn(span, i, out var ssnEnd))
            {
                sb ??= new StringBuilder(span.Length);
                sb.Append(span[copyStart..i]);
                sb.Append("[ssn]");
                i = ssnEnd;
                copyStart = i;
                continue;
            }

            if (char.IsAsciiDigit(c) && TryMatchIpv4(span, i, out var ip4End))
            {
                sb ??= new StringBuilder(span.Length);
                sb.Append(span[copyStart..i]);
                sb.Append("[ip]");
                i = ip4End;
                copyStart = i;
                continue;
            }

            if ((IsHexDigit(c) || c == ':') && TryMatchIpv6(span, i, out var ip6End))
            {
                sb ??= new StringBuilder(span.Length);
                sb.Append(span[copyStart..i]);
                sb.Append("[ip]");
                i = ip6End;
                copyStart = i;
                continue;
            }

            i++;
        }

        if (sb is null)
        {
            return input;
        }

        sb.Append(span[copyStart..]);
        return sb.ToString();
    }

    private static bool TryScanUrlQuery(ReadOnlySpan<char> span, int start, out int queryStart, out int queryEnd)
    {
        queryStart = start;
        queryEnd = start;
        var rest = span[start..];
        int offset;
        if (rest.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            offset = 8;
        }
        else if (rest.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            offset = 7;
        }
        else
        {
            return false;
        }

        var j = start + offset;
        var qPos = -1;
        while (j < span.Length && !IsUrlTerminator(span[j]))
        {
            if (span[j] == '?' && qPos < 0)
            {
                qPos = j;
            }

            j++;
        }

        if (qPos < 0)
        {
            return false;
        }

        queryStart = qPos;
        queryEnd = j;
        return true;
    }

    private static bool IsUrlTerminator(char c) =>
        char.IsWhiteSpace(c) || c is '"' or '\'' or ')' or ']' or '>' or ',' or ';' or '`';

    private static bool TryScanBasicAuth(ReadOnlySpan<char> span, int start, out int prefixEnd, out int end)
    {
        prefixEnd = start;
        end = start;
        if (start > 0 && (char.IsAsciiLetterOrDigit(span[start - 1]) || span[start - 1] == '_'))
        {
            return false;
        }

        if (!span[start..].StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var j = start + 6;
        while (j < span.Length && span[j] == ' ')
        {
            j++;
        }

        prefixEnd = j;
        var tokStart = j;
        while (j < span.Length && (char.IsAsciiLetterOrDigit(span[j]) || span[j] is '+' or '/' or '=' or '-' or '_'))
        {
            j++;
        }

        if (j - tokStart < 8)
        {
            return false;
        }

        end = j;
        return true;
    }

    private static bool TryScanThirdPartyKey(ReadOnlySpan<char> span, int start, out int end)
    {
        end = start;
        if (start > 0 && (char.IsAsciiLetterOrDigit(span[start - 1]) || span[start - 1] == '_'))
        {
            return false;
        }

        var rest = span[start..];
        for (var p = 0; p < ThirdPartyKeyPrefixes.Length; p++)
        {
            var prefix = ThirdPartyKeyPrefixes[p];
            if (!rest.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            var j = start + prefix.Length;
            while (j < span.Length && (char.IsAsciiLetterOrDigit(span[j]) || span[j] is '_' or '-' or '.'))
            {
                j++;
            }

            if (j - (start + prefix.Length) >= 10)
            {
                end = j;
                return true;
            }
        }

        return false;
    }

    private static bool TryScanInlineSecret(ReadOnlySpan<char> span, int start, out int valStart, out int valEnd)
    {
        valStart = start;
        valEnd = start;
        if (start > 0 && (char.IsAsciiLetterOrDigit(span[start - 1]) || span[start - 1] == '_'))
        {
            return false;
        }

        var rest = span[start..];
        for (var k = 0; k < InlineSecretKeys.Length; k++)
        {
            var key = InlineSecretKeys[k];
            if (rest.Length <= key.Length + 1 || !rest.StartsWith(key, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var j = start + key.Length;
            if (j < span.Length && span[j] is '"' or '\'')
            {
                j++;
            }

            while (j < span.Length && span[j] == ' ')
            {
                j++;
            }

            if (j >= span.Length || span[j] is not ('=' or ':'))
            {
                continue;
            }

            j++;
            while (j < span.Length && span[j] == ' ')
            {
                j++;
            }

            var quoted = false;
            var quoteChar = '\0';
            if (j < span.Length && span[j] is '"' or '\'')
            {
                quoted = true;
                quoteChar = span[j];
                j++;
            }

            valStart = j;
            if (quoted)
            {
                while (j < span.Length && span[j] != quoteChar && span[j] is not ('\r' or '\n'))
                {
                    j++;
                }
            }
            else
            {
                var isHeader = key is "cookie" or "set-cookie" or "authorization";
                while (j < span.Length && span[j] is not ('\r' or '\n')
                    && (isHeader || (!char.IsWhiteSpace(span[j]) && span[j] is not (',' or ';' or '&' or ')' or ']' or '}' or '"' or '\''))))
                {
                    j++;
                }
            }

            if (j > valStart)
            {
                valEnd = j;
                return true;
            }
        }

        return false;
    }

    private static bool TryScanSsn(ReadOnlySpan<char> span, int start, out int end)
    {
        end = start;
        if (start + 11 > span.Length)
        {
            return false;
        }

        if ((start > 0 && (char.IsAsciiLetterOrDigit(span[start - 1]) || span[start - 1] == '-'))
            || (start + 11 < span.Length && (char.IsAsciiLetterOrDigit(span[start + 11]) || span[start + 11] == '-')))
        {
            return false;
        }

        if (span[start + 3] != '-' || span[start + 6] != '-')
        {
            return false;
        }

        for (var i = 0; i < 11; i++)
        {
            if (i is not (3 or 6) && !char.IsAsciiDigit(span[start + i]))
            {
                return false;
            }
        }

        end = start + 11;
        return true;
    }

    private static bool TryMatchIpv4(ReadOnlySpan<char> span, int start, out int end)
    {
        end = start;
        if (start > 0 && (char.IsAsciiLetterOrDigit(span[start - 1]) || span[start - 1] is '.' or '_'))
        {
            return false;
        }

        var pos = start;
        for (var octet = 0; octet < 4; octet++)
        {
            if (octet > 0)
            {
                if (pos >= span.Length || span[pos] != '.')
                {
                    return false;
                }

                pos++;
            }

            var numStart = pos;
            var value = 0;
            while (pos < span.Length && char.IsAsciiDigit(span[pos]))
            {
                value = (value * 10) + (span[pos] - '0');
                pos++;
                if (pos - numStart > 3)
                {
                    return false;
                }
            }

            if (pos == numStart || value > 255)
            {
                return false;
            }
        }

        if (pos < span.Length && (char.IsAsciiLetterOrDigit(span[pos]) || span[pos] is '.' or '_'))
        {
            return false;
        }

        end = pos;
        return true;
    }

    private static bool TryMatchIpv6(ReadOnlySpan<char> span, int start, out int end)
    {
        end = start;
        if (start > 0 && (char.IsAsciiLetterOrDigit(span[start - 1]) || span[start - 1] is ':' or '_' or '.'))
        {
            return false;
        }

        var pos = start;
        var colons = 0;
        var doubleColons = 0;
        var groupLen = 0;
        var groups = 0;
        var hasHex = false;
        var lastWasColon = false;

        while (pos < span.Length)
        {
            var ch = span[pos];
            if (IsHexDigit(ch))
            {
                if (groupLen == 0)
                {
                    groups++;
                }

                groupLen++;
                if (groupLen > 4)
                {
                    return false;
                }

                hasHex = true;
                lastWasColon = false;
                pos++;
                continue;
            }

            if (ch == ':')
            {
                colons++;
                if (lastWasColon)
                {
                    doubleColons++;
                    if (doubleColons > 1)
                    {
                        return false;
                    }
                }

                groupLen = 0;
                lastWasColon = true;
                pos++;
                continue;
            }

            if (ch == '.' && colons >= 2 && TryMatchIpv4(span, pos - groupLen, out var v4End))
            {
                pos = v4End;
                groups += 2;
                break;
            }

            break;
        }

        if ((pos < span.Length && (char.IsAsciiLetterOrDigit(span[pos]) || span[pos] == '_'))
            || !hasHex
            || colons < 2
            || (doubleColons == 0 && groups < 4)
            || pos - start < 3)
        {
            return false;
        }

        end = pos;
        return true;
    }

    private static bool TryMatchUuid(ReadOnlySpan<char> span, int start, out int end)
    {
        end = start;
        if (start + 36 > span.Length
            || span[start + 8] != '-' || span[start + 13] != '-'
            || span[start + 18] != '-' || span[start + 23] != '-')
        {
            return false;
        }

        for (var i = 0; i < 36; i++)
        {
            if (i is not (8 or 13 or 18 or 23) && !IsHexDigit(span[start + i]))
            {
                return false;
            }
        }

        end = start + 36;
        return true;
    }

    private static bool IsHexDigit(char c) =>
        c is (>= '0' and <= '9') or (>= 'a' and <= 'f') or (>= 'A' and <= 'F');
}
