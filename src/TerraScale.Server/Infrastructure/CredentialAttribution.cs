namespace TerraScale.Server.Infrastructure;

public static class CredentialAttribution
{
    public const string Field = "created_by";

    public const string ApiKeyPrefix = "api_key:";

    public static string? Of(CallerIdentity caller) => caller switch
    {
        AuthenticatedUser user => user.UserId,
        AuthenticatedApiKey key => $"{ApiKeyPrefix}{key.KeyId}",
        UnauthorizedCaller => null,
    };

    public static async ValueTask<string?> ResolveAsync(RequestAuth auth, HttpContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(auth);
        return Of(await auth.ResolveCallerAsync(context, cancellationToken));
    }
}
