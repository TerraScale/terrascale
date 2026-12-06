using System.Net.Mail;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public static class AccountRules
{
    public const int MaxEmailLength = 254;
    public const int MaxLocalPartLength = 64;
    public const int MinPasswordLength = 8;
    public const int MaxDisplayNameLength = 120;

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
        $"newPassword must be between {MinPasswordLength} and {SystemStore.MaxPasswordLength} characters.";

    public static string? ValidNewPassword(string? password) =>
        password is { Length: >= MinPasswordLength and <= SystemStore.MaxPasswordLength } ? password : null;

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
