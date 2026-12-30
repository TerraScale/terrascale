namespace TerraScale.Hosting;

public static partial class AppLogScrubber
{
    private static readonly int[] CnpjWeights1 = [5, 4, 3, 2, 9, 8, 7, 6, 5, 4, 3, 2];
    private static readonly int[] CnpjWeights2 = [6, 5, 4, 3, 2, 9, 8, 7, 6, 5, 4, 3, 2];

    private static bool TryScanNumericSecret(
        ReadOnlySpan<char> span,
        int start,
        out int end,
        out string tag,
        out int nextSkip)
    {
        end = start;
        tag = string.Empty;
        nextSkip = start + 1;

        var runEnd = start;
        while (runEnd < span.Length && span[runEnd] is >= '0' and <= '9')
        {
            runEnd++;
        }

        var digitCount = runEnd - start;
        if (runEnd < span.Length)
        {
            var sep = span[runEnd];
            if (sep == '.')
            {
                if (digitCount == 2 && TryScanFormattedCnpj(span, start, out var fCnpjEnd))
                {
                    end = fCnpjEnd;
                    tag = "[cnpj]";
                    return true;
                }

                if (digitCount == 3 && TryScanFormattedCpf(span, start, out var fCpfEnd))
                {
                    end = fCpfEnd;
                    tag = "[cpf]";
                    return true;
                }

                nextSkip = runEnd;
                return false;
            }

            if (sep is ' ' or '-' && digitCount is 4 or 5 or 6 && TryScanSeparatedCard(span, start, sep, out var spCardEnd))
            {
                end = spCardEnd;
                tag = "[card]";
                return true;
            }
        }

        if (!IsIdentifierBoundary(span, runEnd))
        {
            nextSkip = runEnd;
            return false;
        }

        if (digitCount == 14 && IsValidCnpj(span.Slice(start, 14)))
        {
            end = runEnd;
            tag = "[cnpj]";
            return true;
        }

        if (digitCount is >= 13 and <= 19 && IsValidLuhn(span.Slice(start, digitCount)))
        {
            end = runEnd;
            tag = "[card]";
            return true;
        }

        if (digitCount == 11 && IsValidCpf(span.Slice(start, 11)))
        {
            end = runEnd;
            tag = "[cpf]";
            return true;
        }

        nextSkip = runEnd;
        return false;
    }

    private static bool TryScanFormattedCnpj(ReadOnlySpan<char> span, int start, out int end)
    {
        end = start;
        if (start + 18 > span.Length || !IsIdentifierBoundary(span, start + 18))
        {
            return false;
        }

        var s = span.Slice(start, 18);
        if (s[2] != '.' || s[6] != '.' || s[10] != '/' || s[15] != '-')
        {
            return false;
        }

        Span<char> digits = stackalloc char[14];
        var d = 0;
        for (var i = 0; i < 18; i++)
        {
            if (i is 2 or 6 or 10 or 15)
            {
                continue;
            }

            if (!char.IsAsciiDigit(s[i]))
            {
                return false;
            }

            digits[d++] = s[i];
        }

        if (!IsValidCnpj(digits))
        {
            return false;
        }

        end = start + 18;
        return true;
    }

    private static bool TryScanFormattedCpf(ReadOnlySpan<char> span, int start, out int end)
    {
        end = start;
        if (start + 14 > span.Length || !IsIdentifierBoundary(span, start + 14))
        {
            return false;
        }

        var s = span.Slice(start, 14);
        if (s[3] != '.' || s[7] != '.' || s[11] != '-')
        {
            return false;
        }

        Span<char> digits = stackalloc char[11];
        var d = 0;
        for (var i = 0; i < 14; i++)
        {
            if (i is 3 or 7 or 11)
            {
                continue;
            }

            if (!char.IsAsciiDigit(s[i]))
            {
                return false;
            }

            digits[d++] = s[i];
        }

        if (!IsValidCpf(digits))
        {
            return false;
        }

        end = start + 14;
        return true;
    }

    private static bool TryScanSeparatedCard(ReadOnlySpan<char> span, int start, char separator, out int end)
    {
        end = start;
        Span<char> digits = stackalloc char[19];
        var d = 0;
        var groups = 0;
        var j = start;
        var groupStart = j;

        while (j < span.Length && d <= 19)
        {
            var ch = span[j];
            if (char.IsAsciiDigit(ch))
            {
                if (d == 19)
                {
                    return false;
                }

                digits[d++] = ch;
                j++;
                continue;
            }

            if (ch == separator)
            {
                var groupLen = j - groupStart;
                if (groupLen is not (4 or 5 or 6))
                {
                    return false;
                }

                groups++;
                if (j + 1 >= span.Length || !char.IsAsciiDigit(span[j + 1]))
                {
                    break;
                }

                j++;
                groupStart = j;
                continue;
            }

            break;
        }

        var lastGroupLen = j - groupStart;
        if (groups < 2 || lastGroupLen is < 1 or > 6 || !IsIdentifierBoundary(span, j))
        {
            return false;
        }

        if (d is < 13 or > 19 || !IsValidLuhn(digits[..d]))
        {
            return false;
        }

        end = j;
        return true;
    }

    private static bool AllSameDigit(ReadOnlySpan<char> digits)
    {
        var first = digits[0];
        for (var i = 1; i < digits.Length; i++)
        {
            if (digits[i] != first)
            {
                return false;
            }
        }

        return true;
    }

    internal static bool IsValidCpf(ReadOnlySpan<char> digits)
    {
        if (digits.Length != 11 || AllSameDigit(digits))
        {
            return false;
        }

        var sum1 = 0;
        for (var i = 0; i < 9; i++)
        {
            sum1 += (digits[i] - '0') * (10 - i);
        }

        var check1 = (sum1 * 10) % 11;
        if (check1 == 10)
        {
            check1 = 0;
        }

        if (check1 != digits[9] - '0')
        {
            return false;
        }

        var sum2 = 0;
        for (var i = 0; i < 10; i++)
        {
            sum2 += (digits[i] - '0') * (11 - i);
        }

        var check2 = (sum2 * 10) % 11;
        if (check2 == 10)
        {
            check2 = 0;
        }

        return check2 == digits[10] - '0';
    }

    internal static bool IsValidCnpj(ReadOnlySpan<char> digits)
    {
        if (digits.Length != 14 || AllSameDigit(digits))
        {
            return false;
        }

        var sum1 = 0;
        for (var i = 0; i < 12; i++)
        {
            sum1 += (digits[i] - '0') * CnpjWeights1[i];
        }

        var rem1 = sum1 % 11;
        var check1 = rem1 < 2 ? 0 : 11 - rem1;
        if (check1 != digits[12] - '0')
        {
            return false;
        }

        var sum2 = 0;
        for (var i = 0; i < 13; i++)
        {
            sum2 += (digits[i] - '0') * CnpjWeights2[i];
        }

        var rem2 = sum2 % 11;
        var check2 = rem2 < 2 ? 0 : 11 - rem2;
        return check2 == digits[13] - '0';
    }

    internal static bool IsValidLuhn(ReadOnlySpan<char> digits)
    {
        if (digits.Length is < 13 or > 19 || AllSameDigit(digits))
        {
            return false;
        }

        var sum = 0;
        var doubleDigit = false;
        for (var i = digits.Length - 1; i >= 0; i--)
        {
            var value = digits[i] - '0';
            if (doubleDigit)
            {
                value *= 2;
                if (value > 9)
                {
                    value -= 9;
                }
            }

            sum += value;
            doubleDigit = !doubleDigit;
        }

        return sum % 10 == 0;
    }
}
