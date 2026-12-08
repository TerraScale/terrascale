using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects.Members;

public readonly record struct NoCredentialAuthor;

public readonly union CredentialAuthorOutcome(CredentialAuthor, NoCredentialAuthor, SystemStorageError);

public sealed class CredentialAuthors(DocumentEngine engine, ProjectTeamStore team, RequestAuth auth)
{
    public async ValueTask<CredentialAuthorOutcome> OfCallerAsync(HttpContext context, string projectId, CancellationToken cancellationToken) =>
        await CredentialAttribution.ResolveAsync(auth, context, cancellationToken) is { Length: > 0 } actor
            ? await OfActorAsync(projectId, actor, cancellationToken)
            : new NoCredentialAuthor();

    public async ValueTask<CredentialAuthorOutcome> OfActorAsync(string projectId, string actor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(actor);
        if (!actor.StartsWith(CredentialAttribution.ApiKeyPrefix, StringComparison.Ordinal))
        {
            return await OfUserAsync(projectId, actor, actor, cancellationToken);
        }

        var key = await engine.GetDocumentAsync(SystemStore.SystemDb, SystemStore.ApiKeysCol, actor[CredentialAttribution.ApiKeyPrefix.Length..], cancellationToken: cancellationToken);
        return key switch
        {
            StoredDocument document => await OfKeyAsync(projectId, actor, document, cancellationToken),
            DocumentNotFound => new NoCredentialAuthor(),
            CollectionNotFound => new NoCredentialAuthor(),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<CredentialAuthorOutcome> OfUserAsync(string projectId, string userId, string actor, CancellationToken cancellationToken) =>
        await team.GetMembershipAsync(projectId, userId, cancellationToken) switch
        {
            ProjectMembership membership => new CredentialAuthor(actor, userId, membership.Grant),
            ProjectNonMember => new CredentialAuthor(actor, userId, null),
            SystemStorageError failure => failure,
        };

    public static CredentialAuthor? Of(CredentialAuthorOutcome outcome) => outcome switch
    {
        CredentialAuthor author => author,
        NoCredentialAuthor => null,
        SystemStorageError => null,
    };

    private async ValueTask<CredentialAuthorOutcome> OfKeyAsync(string projectId, string actor, StoredDocument key, CancellationToken cancellationToken)
    {
        if (CredentialAuthor.Read(key, CredentialAttribution.Field) is { } keyAuthor)
        {
            return new CredentialAuthor(actor, keyAuthor.User, keyAuthor.GrantId);
        }

        return SystemDocuments.ReadString(key, CredentialAttribution.Field) is { Length: > 0 } creator
            && !creator.StartsWith(CredentialAttribution.ApiKeyPrefix, StringComparison.Ordinal)
                ? await OfUserAsync(projectId, creator, actor, cancellationToken)
                : new NoCredentialAuthor();
    }
}
