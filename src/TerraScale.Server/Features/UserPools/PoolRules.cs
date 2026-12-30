using System.Text;
using System.Text.Json;

namespace TerraScale.Server.Features.UserPools;

internal static class PoolRules
{
    internal const int MaxAccessTokenSeconds = 3600;
    internal const int MaxSigningKeys = 6;
    internal const int MaxMetadataBytes = 16 * 1024;
    private const int MaxRedirectUris = 50;
    private const int MaxOrigins = 20;

    internal static PoolSettings Merge(PoolSettings settings, PoolSettingsInput input)
    {
        return settings with
        {
            DisplayName = input.DisplayName?.Trim() ?? settings.DisplayName,
            SignUpEnabled = input.SignUpEnabled ?? settings.SignUpEnabled,
            RequireVerifiedEmail = input.RequireVerifiedEmail ?? settings.RequireVerifiedEmail,
            EmailSignInEnabled = input.EmailSignInEnabled ?? settings.EmailSignInEnabled,
            MinPasswordLength = input.MinPasswordLength ?? settings.MinPasswordLength,
            AccessTokenSeconds = input.AccessTokenSeconds ?? settings.AccessTokenSeconds,
            SessionIdleSeconds = input.SessionIdleSeconds ?? settings.SessionIdleSeconds,
            SessionMaxSeconds = input.SessionMaxSeconds ?? settings.SessionMaxSeconds,
            MaxSessionsPerUser = input.MaxSessionsPerUser ?? settings.MaxSessionsPerUser,
            Passkeys = input.Passkeys ?? settings.Passkeys,
            RedirectUris = input.RedirectUris ?? settings.RedirectUris,
        };
    }

    internal static string? Problem(PoolSettings settings, IReadOnlyDictionary<string, PoolProviderInput?>? providers)
    {
        if (settings.DisplayName is { Length: > 80 } || settings.DisplayName?.Any(char.IsControl) == true)
        {
            return "displayName has at most 80 characters.";
        }

        if (settings.MinPasswordLength is < 8 or > 128)
        {
            return "minPasswordLength must be from 8 to 128.";
        }

        if (settings.AccessTokenSeconds is < 60 or > MaxAccessTokenSeconds)
        {
            return "accessTokenSeconds must be from 60 to 3600.";
        }

        if (settings.SessionIdleSeconds is < 300 or > 365 * 86400 || settings.SessionMaxSeconds < settings.SessionIdleSeconds || settings.SessionMaxSeconds > 730 * 86400)
        {
            return "sessionIdleSeconds must be from 300 to 31536000, and sessionMaxSeconds from sessionIdleSeconds to 63072000.";
        }

        if (settings.MaxSessionsPerUser is < 1 or > 100)
        {
            return "maxSessionsPerUser must be from 1 to 100.";
        }

        if (settings.RedirectUris.Count > MaxRedirectUris || !settings.RedirectUris.All(IsRedirect))
        {
            return "redirectUris must be at most 50 absolute https URLs without a fragment; http is accepted for localhost.";
        }

        if (settings.Passkeys is { } passkeys && !IsPasskeySetup(passkeys))
        {
            return "passkeys needs " + PasskeySetupRule;
        }

        return providers?.Any(static pair => pair.Key is not (Auth.SocialAuthAdapter.Google or Auth.SocialAuthAdapter.GitHub)
            || pair.Value is { } value && (value.ClientId is not { Length: > 0 and <= 512 } || value.ClientSecret is not { Length: > 0 and <= 2048 })) == true
                ? "providers may hold google and github, each with a clientId and a clientSecret, or null to remove it."
                : null;
    }

    internal static string? Email(string? value)
    {
        var email = value?.Trim().Normalize(NormalizationForm.FormC).ToLowerInvariant();
        if (email is not { Length: >= 3 and <= 254 } || email.Any(static c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            return null;
        }

        var at = email.IndexOf('@', StringComparison.Ordinal);
        return at is > 0 and <= 64 && at == email.LastIndexOf('@') && at < email.Length - 1 && email[^1] != '.' ? email : null;
    }

    internal static string? Username(string? value)
    {
        var username = value?.Trim().Normalize(NormalizationForm.FormC).ToLowerInvariant();
        return username is { Length: >= 1 and <= 128 } && !username.Any(static c => c == '@' || char.IsWhiteSpace(c) || char.IsControl(c)) ? username : null;
    }

    internal static bool IsName(string? value) => value is null || value.Length <= 200 && !value.Any(char.IsControl);

    internal static bool IsMetadata(JsonElement? value) =>
        value is null || value.Value.ValueKind == JsonValueKind.Object && Encoding.UTF8.GetByteCount(value.Value.GetRawText()) <= MaxMetadataBytes;

    internal static bool IsUserId(string? value) => TerraScale.Engine.Identifiers.IsValidDocumentId(value);

    private static bool IsRedirect(string value) =>
        value is { Length: <= 2048 } && Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Fragment.Length == 0 && uri.UserInfo.Length == 0 && IsSecure(uri);

    internal const string PasskeySetupRule = "an rpId that is a domain, an rpName, and 1 to 20 origins on that domain; http is accepted for localhost.";

    internal static bool IsPasskeySetup(PoolPasskeySettings passkeys) =>
        IsDomain(passkeys.RpId) && passkeys.RpId is var rp
        && passkeys.RpName is { Length: > 0 and <= 80 }
        && passkeys.Origins is { Count: >= 1 and <= MaxOrigins } origins
        && origins.All(origin => Uri.TryCreate(origin, UriKind.Absolute, out var uri) && uri.GetLeftPart(UriPartial.Authority) == origin
            && IsSecure(uri) && (uri.Host == rp || uri.Host.EndsWith("." + rp, StringComparison.Ordinal)));

    internal static bool IsDomain(string? value) =>
        value is { Length: > 0 and <= 253 } && Uri.CheckHostName(value) == UriHostNameType.Dns && !value.Any(char.IsAsciiLetterUpper);

    private static bool IsSecure(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp && uri.Host == "localhost";
}
