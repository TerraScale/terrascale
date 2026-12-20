using System.Collections.Immutable;
using System.Security.Claims;
using OpenIddict.Abstractions;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace TerraScale.Server.Features.Auth.OAuth;

public static class OAuthPrincipals
{
    private static readonly string[] ProfileClaims = [Claims.Name, Claims.Email, Claims.EmailVerified];

    public static ClaimsIdentity Create(UserInfo user, ImmutableArray<string> scopes, string audience)
    {
        ArgumentNullException.ThrowIfNull(user);
        var identity = new ClaimsIdentity(OAuthServerSetup.Scheme, Claims.Name, Claims.Role);
        identity.SetClaim(Claims.Subject, user.Id);
        identity.SetScopes(scopes);
        identity.SetResources(audience);
        return WithProfile(identity, user, scopes);
    }

    public static ClaimsIdentity Refresh(ClaimsPrincipal principal, UserInfo user, ImmutableArray<string> requested)
    {
        ArgumentNullException.ThrowIfNull(principal);
        ArgumentNullException.ThrowIfNull(user);
        var identity = new ClaimsIdentity(
            principal.Claims.Where(static claim => !ProfileClaims.Contains(claim.Type, StringComparer.Ordinal)),
            OAuthServerSetup.Scheme,
            Claims.Name,
            Claims.Role);
        var granted = principal.GetScopes();
        var effective = requested.IsDefaultOrEmpty ? granted : [.. granted.Intersect(requested, StringComparer.Ordinal)];
        identity.SetScopes(effective);
        return WithProfile(identity, user, effective);
    }

    private static ClaimsIdentity WithProfile(ClaimsIdentity identity, UserInfo user, ImmutableArray<string> scopes)
    {
        if (scopes.Contains(Scopes.Email, StringComparer.Ordinal))
        {
            identity.SetClaim(Claims.Email, user.Email);
            identity.AddClaim(new Claim(Claims.EmailVerified, user.EmailVerified ? "true" : "false", ClaimValueTypes.Boolean));
        }
        if (scopes.Contains(Scopes.Profile, StringComparer.Ordinal))
        {
            identity.SetClaim(Claims.Name, user.Name);
        }

        return identity.SetDestinations(static claim => claim.Type switch
        {
            Claims.Name or Claims.Email or Claims.EmailVerified => [Destinations.AccessToken, Destinations.IdentityToken],
            _ => [Destinations.AccessToken],
        });
    }
}
