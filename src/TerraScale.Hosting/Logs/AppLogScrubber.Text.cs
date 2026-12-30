using System.Text;

namespace TerraScale.Hosting;

public static partial class AppLogScrubber
{
    private static readonly string[] TerraScaleKeyPrefixes =
    [
        "ts_key_",
        "ts_sess_",
        "ts_tt_",
        "ts_rt_",
        "ts_at_",
        "ts_inv_",
        "ts_sec_",
        "ts_sk_",
        "ts_wh_",
        "ts_pat_",
        "ts_tok_",
    ];

    private static readonly string[] PemLabels =
    [
        "PRIVATE KEY",
        "RSA PRIVATE KEY",
        "EC PRIVATE KEY",
        "DSA PRIVATE KEY",
        "ENCRYPTED PRIVATE KEY",
        "OPENSSH PRIVATE KEY",
        "PGP PRIVATE KEY BLOCK",
        "PUBLIC KEY",
        "RSA PUBLIC KEY",
        "CERTIFICATE",
        "TRUSTED CERTIFICATE",
        "X509 CERTIFICATE",
        "CERTIFICATE REQUEST",
        "NEW CERTIFICATE REQUEST",
        "PKCS7",
        "PKCS12",
        "CMS",
        "SSH2 PUBLIC KEY",
        "SSH2 ENCRYPTED PRIVATE KEY",
    ];

    public static string ScrubText(string input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return string.Empty;
        }

        var span = input.AsSpan();
        StringBuilder? sb = null;
        var copyStart = 0;
        var i = 0;
        var pemSearchEndFailed = false;
        var jwtSkipUntil = 0;
        var emailSkipUntil = 0;
        var digitSkipUntil = 0;
        var nextAt = span.IndexOf('@');
        var nextDot = span.IndexOf('.');
        var hasPemHint = span.IndexOf("-----BEGIN ", StringComparison.Ordinal) >= 0;

        while (i < span.Length)
        {
            var c = span[i];

            if (hasPemHint && c == '-' && TryScanPem(span, i, ref pemSearchEndFailed, out var pemEnd))
            {
                sb ??= new StringBuilder(span.Length);
                sb.Append(span[copyStart..i]);
                sb.Append("[pem]");
                i = pemEnd;
                copyStart = i;
                continue;
            }

            if ((c == 'B' || c == 'b') && TryScanBearer(span, i, out var bearerPrefixEnd, out var bearerEnd))
            {
                sb ??= new StringBuilder(span.Length);
                sb.Append(span[copyStart..bearerPrefixEnd]);
                sb.Append(Redacted);
                i = bearerEnd;
                copyStart = i;
                continue;
            }

            if (c == 't' && TryScanTerraScaleKey(span, i, out var tsKeyEnd))
            {
                sb ??= new StringBuilder(span.Length);
                sb.Append(span[copyStart..i]);
                sb.Append("[ts_key]");
                i = tsKeyEnd;
                copyStart = i;
                continue;
            }

            if (c == 'e' && nextDot >= 0 && i >= jwtSkipUntil)
            {
                if (i > nextDot)
                {
                    var relDot = span[i..].IndexOf('.');
                    nextDot = relDot < 0 ? -1 : i + relDot;
                }

                if (nextDot >= 0)
                {
                    if (TryScanJwt(span, i, out var jwtEnd, out var jwtScanned))
                    {
                        sb ??= new StringBuilder(span.Length);
                        sb.Append(span[copyStart..i]);
                        sb.Append("[jwt]");
                        i = jwtEnd;
                        copyStart = i;
                        continue;
                    }

                    jwtSkipUntil = jwtScanned;
                }
                else
                {
                    jwtSkipUntil = span.Length;
                }
            }

            if (nextAt >= 0 && nextDot >= 0 && i >= emailSkipUntil)
            {
                if (i > nextAt)
                {
                    var relAt = span[i..].IndexOf('@');
                    nextAt = relAt < 0 ? -1 : i + relAt;
                }

                if (i > nextDot)
                {
                    var relDot = span[i..].IndexOf('.');
                    nextDot = relDot < 0 ? -1 : i + relDot;
                }

                if (nextAt >= 0 && nextDot >= 0 && nextAt - i <= 64 && IsEmailLocalStart(span, i))
                {
                    if (TryScanEmail(span, i, out var emailEnd, out var emailNextSkip))
                    {
                        sb ??= new StringBuilder(span.Length);
                        sb.Append(span[copyStart..i]);
                        sb.Append("[email]");
                        i = emailEnd;
                        copyStart = i;
                        continue;
                    }

                    emailSkipUntil = emailNextSkip;
                }
                else if (nextAt >= 0 && nextAt - i > 64)
                {
                    emailSkipUntil = nextAt - 64;
                }
            }

            if (c is >= '0' and <= '9' && i >= digitSkipUntil && IsWordStart(span, i))
            {
                if (TryScanNumericSecret(span, i, out var numEnd, out var numTag, out var numNextSkip))
                {
                    sb ??= new StringBuilder(span.Length);
                    sb.Append(span[copyStart..i]);
                    sb.Append(numTag);
                    i = numEnd;
                    copyStart = i;
                    continue;
                }

                digitSkipUntil = numNextSkip;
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

    private static bool IsWordStart(ReadOnlySpan<char> span, int index) =>
        index == 0 || !char.IsAsciiLetterOrDigit(span[index - 1]);

    private static bool IsIdentifierStart(ReadOnlySpan<char> span, int index) =>
        index == 0 || (!char.IsAsciiLetterOrDigit(span[index - 1]) && span[index - 1] != '_');

    private static bool IsIdentifierBoundary(ReadOnlySpan<char> span, int index) =>
        index >= span.Length || !char.IsAsciiLetterOrDigit(span[index]);

    private static bool TryScanPem(ReadOnlySpan<char> span, int start, ref bool searchEndFailed, out int end)
    {
        end = start;
        const string beginPrefix = "-----BEGIN ";
        if (!span[start..].StartsWith(beginPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var labelStart = start + beginPrefix.Length;
        var limit = Math.Min(span.Length, labelStart + 48);
        var labelEnd = -1;
        for (var j = labelStart; j < limit; j++)
        {
            var ch = span[j];
            if (ch == '-')
            {
                if (j + 5 <= span.Length && span[j..].StartsWith("-----", StringComparison.Ordinal))
                {
                    labelEnd = j;
                }

                break;
            }

            if (!(char.IsAsciiLetterUpper(ch) || char.IsAsciiDigit(ch) || ch == ' '))
            {
                return false;
            }
        }

        if (labelEnd <= labelStart)
        {
            return false;
        }

        var label = span[labelStart..labelEnd];
        if (!IsKnownPemLabel(label))
        {
            return false;
        }

        var bodyStart = labelEnd + 5;
        if (!searchEndFailed)
        {
            var marker = "-----END ";
            var rel = span[bodyStart..].IndexOf(marker, StringComparison.Ordinal);
            if (rel >= 0)
            {
                var closeLabelStart = bodyStart + rel + marker.Length;
                var closeLimit = Math.Min(span.Length, closeLabelStart + 48);
                for (var j = closeLabelStart; j < closeLimit; j++)
                {
                    var ch = span[j];
                    if (ch == '-' && j + 5 <= span.Length && span[j..].StartsWith("-----", StringComparison.Ordinal))
                    {
                        end = j + 5;
                        return true;
                    }

                    if (!(char.IsAsciiLetterUpper(ch) || char.IsAsciiDigit(ch) || ch == ' '))
                    {
                        break;
                    }
                }
            }
            else
            {
                searchEndFailed = true;
            }
        }

        end = span.Length;
        return true;
    }

    private static bool IsKnownPemLabel(ReadOnlySpan<char> label)
    {
        foreach (var known in PemLabels)
        {
            if (label.SequenceEqual(known))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryScanBearer(ReadOnlySpan<char> span, int start, out int prefixEnd, out int end)
    {
        prefixEnd = start;
        end = start;
        if (start + 14 > span.Length || !IsWordStart(span, start))
        {
            return false;
        }

        if ((span[start + 1] | 0x20) != 'e'
            || (span[start + 2] | 0x20) != 'a'
            || (span[start + 3] | 0x20) != 'r'
            || (span[start + 4] | 0x20) != 'e'
            || (span[start + 5] | 0x20) != 'r')
        {
            return false;
        }

        var j = start + 6;
        if (span[j] != ' ' && span[j] != '\t')
        {
            return false;
        }

        while (j < span.Length && (span[j] == ' ' || span[j] == '\t'))
        {
            j++;
        }

        prefixEnd = j;
        var tokenStart = j;
        while (j < span.Length && IsBearerTokenChar(span[j]))
        {
            j++;
        }

        if (j - tokenStart < 8)
        {
            return false;
        }

        end = j;
        return true;
    }

    private static bool IsBearerTokenChar(char c) =>
        char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or '~' or '+' or '/' or '=';

    private static bool TryScanTerraScaleKey(ReadOnlySpan<char> span, int start, out int end)
    {
        end = start;
        if (!IsIdentifierStart(span, start) || start + 6 >= span.Length || span[start + 1] != 's' || span[start + 2] != '_')
        {
            return false;
        }

        var rest = span[start..];
        string? matched = null;
        foreach (var prefix in TerraScaleKeyPrefixes)
        {
            if (rest.StartsWith(prefix, StringComparison.Ordinal))
            {
                matched = prefix;
                break;
            }
        }

        if (matched is null)
        {
            return false;
        }

        var suffixStart = start + matched.Length;
        var j = suffixStart;
        var hasDigit = false;
        while (j < span.Length && IsKeySuffixChar(span[j]))
        {
            if (char.IsAsciiDigit(span[j]))
            {
                hasDigit = true;
            }

            j++;
        }

        while (j > suffixStart && span[j - 1] == '.')
        {
            j--;
        }

        var len = j - suffixStart;
        if (len < 8 || (len < 16 && !hasDigit))
        {
            return false;
        }

        end = j;
        return true;
    }

    private static bool IsKeySuffixChar(char c) =>
        char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.';

    private static bool TryScanJwt(ReadOnlySpan<char> span, int start, out int end, out int nextSkip)
    {
        end = start;
        nextSkip = start + 1;
        if (!IsIdentifierStart(span, start) || start + 3 >= span.Length || !span[start..].StartsWith("eyJ", StringComparison.Ordinal))
        {
            return false;
        }

        var j = start;
        var seg1Start = j;
        while (j < span.Length && IsBase64UrlChar(span[j]))
        {
            j++;
        }

        var seg1Len = j - seg1Start;
        if (seg1Len < 8 || j >= span.Length || span[j] != '.')
        {
            nextSkip = Math.Max(start + 1, j);
            return false;
        }

        j++;
        var seg2Start = j;
        while (j < span.Length && IsBase64UrlChar(span[j]))
        {
            j++;
        }

        var seg2Len = j - seg2Start;
        if (seg2Len < 8 || j >= span.Length || span[j] != '.')
        {
            nextSkip = Math.Max(start + 1, j);
            return false;
        }

        j++;
        var seg3Start = j;
        while (j < span.Length && IsBase64UrlChar(span[j]))
        {
            j++;
        }

        var seg3Len = j - seg3Start;
        if (seg3Len < 8 || (j < span.Length && IsBase64UrlChar(span[j])))
        {
            nextSkip = Math.Max(start + 1, j);
            return false;
        }

        end = j;
        return true;
    }

    private static bool IsBase64UrlChar(char c) =>
        char.IsAsciiLetterOrDigit(c) || c is '-' or '_';

    private static bool IsEmailLocalStart(ReadOnlySpan<char> span, int index)
    {
        var c = span[index];
        if (!IsEmailLocalChar(c) || c == '.')
        {
            return false;
        }

        return index == 0 || !IsEmailLocalChar(span[index - 1]);
    }

    private static bool IsEmailLocalChar(char c) =>
        char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '%' or '+' or '-';

    private static bool TryScanEmail(ReadOnlySpan<char> span, int start, out int end, out int nextSkip)
    {
        end = start;
        var j = start;
        var prevDot = false;
        while (j < span.Length && IsEmailLocalChar(span[j]))
        {
            if (span[j] == '.' && prevDot)
            {
                nextSkip = j + 1;
                return false;
            }

            prevDot = span[j] == '.';
            j++;
        }

        var localLen = j - start;
        if (localLen == 0 || localLen > 64 || prevDot || j >= span.Length || span[j] != '@')
        {
            nextSkip = Math.Max(start + 1, j);
            return false;
        }

        var atIndex = j;
        j++;
        var domainStart = j;
        var labelStart = j;
        var lastLabelStart = j;
        var dotCount = 0;

        while (j < span.Length)
        {
            var ch = span[j];
            if (char.IsAsciiLetterOrDigit(ch) || ch == '-')
            {
                if (ch == '-' && j == labelStart)
                {
                    nextSkip = atIndex + 1;
                    return false;
                }

                if (j - labelStart >= 63)
                {
                    nextSkip = atIndex + 1;
                    return false;
                }

                j++;
                continue;
            }

            if (ch == '.')
            {
                if (j == labelStart || span[j - 1] == '-')
                {
                    nextSkip = atIndex + 1;
                    return false;
                }

                if (j + 1 >= span.Length || !char.IsAsciiLetterOrDigit(span[j + 1]))
                {
                    break;
                }

                dotCount++;
                j++;
                labelStart = j;
                lastLabelStart = j;
                continue;
            }

            break;
        }

        if (dotCount == 0 || j == labelStart || span[j - 1] == '-' || j - domainStart > 253)
        {
            nextSkip = atIndex + 1;
            return false;
        }

        var tldLen = j - lastLabelStart;
        if (tldLen is < 2 or > 24)
        {
            nextSkip = atIndex + 1;
            return false;
        }

        for (var k = lastLabelStart; k < j; k++)
        {
            if (!char.IsAsciiLetter(span[k]))
            {
                nextSkip = atIndex + 1;
                return false;
            }
        }

        if (j < span.Length && span[j] == '@')
        {
            nextSkip = atIndex + 1;
            return false;
        }

        end = j;
        nextSkip = j;
        return true;
    }

}
