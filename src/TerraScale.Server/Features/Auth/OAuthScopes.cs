namespace TerraScale.Server.Features.Auth;

public static class OAuthScopes
{
    public const string OpenId = "openid";
    public const string Profile = "profile";
    public const string Email = "email";
    public const string OfflineAccess = "offline_access";
    public const string Default = "openid profile email offline_access";

    private static readonly string[] SupportedValues = ["openid", "profile", "email", "offline_access"];

    public static IReadOnlyList<string> Supported => SupportedValues;

    public static string[] Parse(string value) =>
        value.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    public static bool AreSupported(string[] scopes) =>
        scopes.Length > 0 && scopes.All(scope => SupportedValues.Contains(scope, StringComparer.Ordinal));

    public static bool IsSubset(string[] requested, string[] allowed) =>
        requested.All(scope => allowed.Contains(scope, StringComparer.Ordinal));

    public static bool Includes(string scopes, string scope) =>
        Parse(scopes).Contains(scope, StringComparer.Ordinal);

    public static string Join(string[] scopes) => string.Join(' ', scopes);
}
