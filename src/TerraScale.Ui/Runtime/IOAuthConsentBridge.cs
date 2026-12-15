namespace TerraScale.Ui.Runtime;

public sealed record OAuthConsentView(
    string ClientName,
    string ClientId,
    string RedirectUri,
    IReadOnlyList<string> Scopes,
    string RequestToken,
    string CsrfToken,
    string AuthorizationUrl);

public readonly record struct OAuthConsentRejected(string Message);

public readonly union OAuthConsentLookup(OAuthConsentView, OAuthConsentRejected);

public interface IOAuthConsentBridge
{
    ValueTask<OAuthConsentLookup> LookupAsync(string userId, string sessionToken, string requestToken, CancellationToken cancellationToken);
}
