using System.Text;
using TerraScale.Endpoints.Binding;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public readonly record struct OAuthClientCredentials(string ClientId, string? ClientSecret, bool FromBasic);

public readonly record struct OAuthClientCredentialsInvalid(bool UsedBasic);

public readonly record struct OAuthClientCredentialsConflict(string Reason);

public readonly union OAuthClientCredentialsOutcome(OAuthClientCredentials, OAuthClientCredentialsInvalid, OAuthClientCredentialsConflict);

public readonly record struct OAuthClientAuthenticated(OAuthClientInfo Client);

public readonly record struct OAuthClientRejected(bool UsedBasic);

public readonly union OAuthClientAuthOutcome(OAuthClientAuthenticated, OAuthClientRejected, OAuthClientCredentialsConflict, SystemStorageError);

public readonly record struct OAuthForm(IFormCollection Values);

public readonly union OAuthFormOutcome(OAuthForm, Validation);

public static class OAuthClientAuth
{
    private const string BasicScheme = "Basic ";
    internal const int MaxFormValueLength = 8192;

    public static async ValueTask<OAuthClientAuthOutcome> AuthenticateAsync(
        HttpContext context,
        AuthStore authStore,
        string? bodyClientId,
        string? bodyClientSecret,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(authStore);
        var credentials = Resolve(context.Request.Headers.Authorization.ToString(), bodyClientId, bodyClientSecret);
        return credentials switch
        {
            OAuthClientCredentials valid => await VerifyAsync(authStore, valid, cancellationToken),
            OAuthClientCredentialsInvalid invalid => new OAuthClientRejected(invalid.UsedBasic),
            OAuthClientCredentialsConflict conflict => conflict,
        };
    }

    public static IResult InvalidClient(HttpContext context, bool usedBasic)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (usedBasic)
        {
            context.Response.Headers.WWWAuthenticate = "Basic realm=\"terrascale\"";
        }

        return AuthHttp.OAuthError(StatusCodes.Status401Unauthorized, "invalid_client", "Client authentication failed.");
    }

    public static async ValueTask<OAuthFormOutcome> ReadFormAsync(HttpContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        try
        {
            return new OAuthForm(await context.Request.ReadFormAsync(cancellationToken));
        }
        catch (InvalidDataException)
        {
            return new Validation("The form body is malformed or too large.");
        }
    }

    public static string? FormValue(IFormCollection form, string key) =>
        form.TryGetValue(key, out var values) && values.Count == 1 && values[0] is { Length: > 0 and <= MaxFormValueLength } value ? value : null;

    private static async ValueTask<OAuthClientAuthOutcome> VerifyAsync(
        AuthStore authStore,
        OAuthClientCredentials credentials,
        CancellationToken cancellationToken)
    {
        var lookup = await authStore.GetOAuthClientByClientIdAsync(credentials.ClientId, cancellationToken);
        return lookup switch
        {
            OAuthClientRecord client when client.Info.IsPublic => new OAuthClientAuthenticated(client.Info),
            OAuthClientRecord client when credentials.ClientSecret is { Length: > 0 } secret => await VerifySecretAsync(authStore, client, secret, credentials.FromBasic, cancellationToken),
            OAuthClientRecord => new OAuthClientRejected(credentials.FromBasic),
            OAuthClientNotFound => new OAuthClientRejected(credentials.FromBasic),
            SystemStorageError s => s,
        };
    }

    private static async ValueTask<OAuthClientAuthOutcome> VerifySecretAsync(
        AuthStore authStore,
        OAuthClientRecord client,
        string secret,
        bool fromBasic,
        CancellationToken cancellationToken)
    {
        var verified = await authStore.VerifyClientSecretAsync(client, secret, cancellationToken);
        return verified switch
        {
            bool matched when matched => new OAuthClientAuthenticated(client.Info),
            bool => new OAuthClientRejected(fromBasic),
            SystemStorageError s => s,
        };
    }

    private static OAuthClientCredentialsOutcome Resolve(string authorization, string? bodyClientId, string? bodyClientSecret)
    {
        if (!authorization.StartsWith(BasicScheme, StringComparison.OrdinalIgnoreCase))
        {
            return bodyClientId is { Length: > 0 } clientId
                ? new OAuthClientCredentials(clientId, bodyClientSecret, FromBasic: false)
                : new OAuthClientCredentialsInvalid(UsedBasic: false);
        }

        if (bodyClientSecret is not null)
        {
            return new OAuthClientCredentialsConflict("Use either HTTP Basic or client_secret in the body, not both.");
        }

        return ParseBasic(authorization) is { } basic
            && (bodyClientId is null || string.Equals(bodyClientId, basic.ClientId, StringComparison.Ordinal))
                ? basic
                : new OAuthClientCredentialsInvalid(UsedBasic: true);
    }

    private static OAuthClientCredentials? ParseBasic(string authorization)
    {
        var encoded = authorization[BasicScheme.Length..].Trim();
        if (encoded.Length > MaxFormValueLength)
        {
            return null;
        }

        var buffer = new byte[encoded.Length];
        if (!Convert.TryFromBase64String(encoded, buffer, out var written))
        {
            return null;
        }

        var decoded = Encoding.UTF8.GetString(buffer, 0, written);
        var separator = decoded.IndexOf(':', StringComparison.Ordinal);
        if (separator <= 0
            || FormUnescape(decoded[..separator]) is not { Length: > 0 } clientId
            || FormUnescape(decoded[(separator + 1)..]) is not { } clientSecret)
        {
            return null;
        }

        return new OAuthClientCredentials(clientId, clientSecret, FromBasic: true);
    }

    private static string? FormUnescape(string value)
    {
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] != '%')
            {
                continue;
            }
            if (i + 2 >= value.Length || !char.IsAsciiHexDigit(value[i + 1]) || !char.IsAsciiHexDigit(value[i + 2]))
            {
                return null;
            }
        }

        try
        {
            return Uri.UnescapeDataString(value.Replace('+', ' '));
        }
        catch (UriFormatException)
        {
            return null;
        }
    }
}
