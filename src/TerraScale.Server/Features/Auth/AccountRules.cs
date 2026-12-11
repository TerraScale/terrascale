using System.Collections.Frozen;
using System.Net.Mail;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public static class AccountRules
{
    public const int MaxEmailLength = 254;
    public const int MaxLocalPartLength = 64;
    public const int MinPasswordLength = 8;
    public const int MaxDisplayNameLength = 120;

    private static readonly FrozenSet<string> CommonPasswords = FrozenSet.ToFrozenSet(
    [
        "password", "password1", "password123", "passw0rd", "p@ssw0rd", "p@ssword",
        "12345678", "123456789", "1234567890", "87654321", "00000000", "11111111",
        "qwerty12", "qwerty123", "qwertyui", "letmein1", "welcome1", "admin123",
        "iloveyou", "abc12345", "changeme", "terrascale", "trustno1", "football",
        "baseball", "dragon12", "monkey12", "sunshine", "princess", "starwars",
        "whatever", "qazwsxed", "asdfghjk", "zxcvbnm1",
    ],
    StringComparer.OrdinalIgnoreCase);

    public static string? NormalizeEmail(string? email)
    {
        if (email is null)
        {
            return null;
        }

        var normalized = email.Trim().ToLowerInvariant();
        if (normalized.Length is < 3 or > MaxEmailLength
            || normalized.Any(static c => char.IsWhiteSpace(c) || char.IsControl(c))
            || normalized.Count(static c => c == '@') != 1)
        {
            return null;
        }

        var at = normalized.IndexOf('@', StringComparison.Ordinal);
        var local = normalized[..at];
        var domain = normalized[(at + 1)..];
        if (local.Length is 0 or > MaxLocalPartLength
            || local[0] == '.'
            || local[^1] == '.'
            || local.Contains("..", StringComparison.Ordinal)
            || !IsValidDomain(domain))
        {
            return null;
        }

        return MailAddress.TryCreate(normalized, out var parsed)
            && string.Equals(parsed.Address, normalized, StringComparison.Ordinal)
            && parsed.DisplayName.Length == 0
                ? normalized
                : null;
    }

    public static string NewPasswordError =>
        $"newPassword must be between {MinPasswordLength} and {SystemStore.MaxPasswordLength} characters and not a common or trivial password.";

    public static string? ValidNewPassword(string? password) =>
        password is { Length: >= MinPasswordLength and <= SystemStore.MaxPasswordLength } candidate
        && !IsWeakPassword(candidate)
            ? candidate
            : null;

    public static bool IsWeakPassword(string password)
    {
        if (CommonPasswords.Contains(password))
        {
            return true;
        }

        var allSame = true;
        var ascending = true;
        var descending = true;
        for (var i = 1; i < password.Length; i++)
        {
            if (password[i] != password[0])
            {
                allSame = false;
            }

            if (password[i] != password[i - 1] + 1)
            {
                ascending = false;
            }

            if (password[i] != password[i - 1] - 1)
            {
                descending = false;
            }
        }

        return allSame || ascending || descending;
    }

    public static string? NormalizeDisplayName(string? name)
    {
        if (name is null)
        {
            return null;
        }

        var trimmed = name.Trim();
        return trimmed.Length is >= 1 and <= MaxDisplayNameLength && !trimmed.Any(char.IsControl) ? trimmed : null;
    }

    public static string DefaultDisplayName(string email)
    {
        var local = email.Split('@')[0];
        return local.Length > MaxDisplayNameLength ? local[..MaxDisplayNameLength] : local;
    }

    public static string DisplayNameError =>
        $"Name must be between 1 and {MaxDisplayNameLength} characters without control characters.";

    private static bool IsValidDomain(string domain)
    {
        if (domain.Length is < 3 or > 253 || !domain.Contains('.', StringComparison.Ordinal))
        {
            return false;
        }

        foreach (var label in domain.Split('.'))
        {
            if (label.Length is 0 or > 63
                || label[0] == '-'
                || label[^1] == '-'
                || !label.All(static c => char.IsAsciiLetterOrDigit(c) || c == '-' || c > '\u007f'))
            {
                return false;
            }
        }

        return true;
    }
}
