using System.Text.Json;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Tiering;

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

    public static ValueTask<string?> ResolveAsync(RequestAuth auth, HttpContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(auth);
        var callerTask = auth.ResolveCallerAsync(context, cancellationToken);
        return callerTask.IsCompletedSuccessfully
            ? ValueTask.FromResult(Of(callerTask.Result))
            : FinishResolveAsync(callerTask);
    }

    private static async ValueTask<string?> FinishResolveAsync(ValueTask<CallerIdentity> pending) =>
        Of(await pending);
}

public sealed record CredentialAuthor(string Actor, string User, string? GrantId)
{
    public const string UserField = "grant_user";
    public const string GrantField = "grant_id";
    public const string ActorField = "grant_actor";

    public static IReadOnlyList<string> Fields { get; } = [UserField, GrantField, ActorField];

    public void WriteTo(IDictionary<string, object?> fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        fields[UserField] = User;
        fields[GrantField] = GrantId ?? string.Empty;
        fields[ActorField] = Actor;
    }

    public void WriteTo(Utf8JsonWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteString(UserField, User);
        writer.WriteString(GrantField, GrantId ?? string.Empty);
        writer.WriteString(ActorField, Actor);
    }

    public static CredentialAuthor? Read(StoredDocument document, string actorField)
    {
        ArgumentNullException.ThrowIfNull(document);
        var actor = SystemDocuments.ReadString(document, actorField);
        return actor is { Length: > 0 }
            && string.Equals(actor, SystemDocuments.ReadString(document, ActorField), StringComparison.Ordinal)
            && SystemDocuments.ReadString(document, UserField) is { Length: > 0 } user
                ? new CredentialAuthor(actor, user, SystemDocuments.ReadString(document, GrantField) is { Length: > 0 } grant ? grant : null)
                : null;
    }
}
