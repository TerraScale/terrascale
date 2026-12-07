using System.Net;
using System.Text;

namespace TerraScale.Server.Infrastructure.Mail;

public static class MailHeaders
{
    public const int MaxAddressLength = 254;
    public const int MaxSubjectLength = 200;
    public const int MaxHeaderTokenLength = 128;

    private const int EncodedWordPayloadBytes = 45;

    public static string? ValidateAddress(string? address)
    {
        if (address is not { Length: > 0 and <= MaxAddressLength })
        {
            return "address must be 1 to 254 characters";
        }

        if (HasInjection(address))
        {
            return "address must not contain CR, LF or NUL";
        }

        if (address.Any(static c => char.IsWhiteSpace(c) || char.IsControl(c) || c is '<' or '>' or '"' or ',' or ';' or '(' or ')' or '\\'))
        {
            return "address contains characters that are not allowed";
        }

        var at = address.IndexOf('@', StringComparison.Ordinal);
        return at <= 0 || at != address.LastIndexOf('@') || at == address.Length - 1 || !address[(at + 1)..].Contains('.', StringComparison.Ordinal)
            ? "address must be local@domain"
            : null;
    }

    public static string? ValidateText(string? text) =>
        text switch
        {
            null => "text is required",
            { Length: > MaxSubjectLength } => $"text must be at most {MaxSubjectLength} characters",
            _ when HasInjection(text) => "text must not contain CR, LF or NUL",
            _ when text.Any(char.IsControl) => "text must not contain control characters",
            _ => null,
        };

    public static bool HasInjection(string value) => value.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0;

    public static bool IsAscii(string value) => Ascii.IsValid(value);

    public static bool IsSafeHeaderToken(string? value) =>
        value is { Length: > 0 and <= MaxHeaderTokenLength }
        && value.AsSpan().IndexOfAnyExceptInRange('!', '~') < 0;

    public static string EncodeText(string text)
    {
        if (IsAscii(text))
        {
            return text;
        }

        var words = new List<string>();
        var chunk = new StringBuilder();
        var chunkBytes = 0;
        Span<char> units = stackalloc char[2];
        foreach (var rune in text.EnumerateRunes())
        {
            var size = rune.Utf8SequenceLength;
            if (chunkBytes + size > EncodedWordPayloadBytes && chunk.Length > 0)
            {
                words.Add(EncodedWord(chunk.ToString()));
                chunk.Clear();
                chunkBytes = 0;
            }

            chunk.Append(units[..rune.EncodeToUtf16(units)]);
            chunkBytes += size;
        }

        if (chunk.Length > 0)
        {
            words.Add(EncodedWord(chunk.ToString()));
        }

        return string.Join("\r\n ", words);
    }

    public static string EncodeDisplayName(string name)
    {
        if (!IsAscii(name))
        {
            return EncodeText(name);
        }

        var escaped = name.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
        return $"\"{escaped}\"";
    }

    public static string DomainOf(string address)
    {
        var at = address.LastIndexOf('@');
        return at >= 0 && at < address.Length - 1 ? address[(at + 1)..] : "localhost";
    }

    public static bool IsLoopbackHost(string host) =>
        string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
        || (IPAddress.TryParse(host.Trim('[', ']'), out var address) && IPAddress.IsLoopback(address));

    public static string Sanitize(string text, string? secret)
    {
        ArgumentNullException.ThrowIfNull(text);
        var builder = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (!char.IsControl(ch))
            {
                builder.Append(ch);
            }
        }

        var cleaned = builder.ToString().Trim();
        return secret is { Length: > 0 }
            ? cleaned.Replace(secret, "[redacted]", StringComparison.OrdinalIgnoreCase)
            : cleaned;
    }

    private static string EncodedWord(string text) => $"=?utf-8?B?{Convert.ToBase64String(Encoding.UTF8.GetBytes(text))}?=";
}
