using TerraScale.Server.Infrastructure;
using static OpenIddict.Abstractions.OpenIddictExceptions;

namespace TerraScale.Server.Features.Auth.OAuth;

public sealed class OAuthStorageException(string message) : InvalidOperationException(message);

internal static class OAuthStoreResults
{
    public static OAuthApplication? Application(OAuthClientLookupOutcome outcome) => outcome switch
    {
        OAuthClientRecord client => new OAuthApplication(client),
        OAuthClientNotFound => null,
        SystemStorageError failure => throw new OAuthStorageException(failure.Message),
    };

    public static OAuthAuthorization? Authorization(OAuthAuthorizationLookup outcome) => outcome switch
    {
        OAuthAuthorization authorization => authorization,
        OAuthGrantMissing => null,
        SystemStorageError failure => throw new OAuthStorageException(failure.Message),
    };

    public static IReadOnlyList<OAuthAuthorization> Authorizations(OAuthAuthorizationsOutcome outcome) => outcome switch
    {
        IReadOnlyList<OAuthAuthorization> authorizations => authorizations,
        SystemStorageError failure => throw new OAuthStorageException(failure.Message),
    };

    public static OAuthToken? Token(OAuthTokenLookup outcome) => outcome switch
    {
        OAuthToken token => token,
        OAuthGrantMissing => null,
        SystemStorageError failure => throw new OAuthStorageException(failure.Message),
    };

    public static IReadOnlyList<OAuthToken> Tokens(OAuthTokensOutcome outcome) => outcome switch
    {
        IReadOnlyList<OAuthToken> tokens => tokens,
        SystemStorageError failure => throw new OAuthStorageException(failure.Message),
    };

    public static long Count(OAuthGrantCountOutcome outcome) => outcome switch
    {
        long count => count,
        SystemStorageError failure => throw new OAuthStorageException(failure.Message),
    };

    public static void Saved(OAuthGrantSaveOutcome outcome)
    {
        _ = outcome switch
        {
            OAuthGrantSaved saved => saved,
            OAuthGrantMissing missing => throw new ConcurrencyException($"OAuth grant '{missing.Id}' no longer exists."),
            OAuthGrantStale stale => throw new ConcurrencyException($"OAuth grant '{stale.Id}' was changed concurrently."),
            SystemStorageError failure => throw new OAuthStorageException(failure.Message),
        };
    }

    public static void Deleted(OAuthGrantDeleteOutcome outcome)
    {
        _ = outcome switch
        {
            OAuthGrantSaved saved => saved,
            OAuthGrantMissing missing => throw new ConcurrencyException($"OAuth grant '{missing.Id}' no longer exists."),
            SystemStorageError failure => throw new OAuthStorageException(failure.Message),
        };
    }
}
