using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Tiering;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Projects.Members;

public readonly record struct NoCredentialAuthor;

public readonly record struct CredentialAuthorDenied(string Message);

public readonly union CredentialAuthorOutcome(CredentialAuthor, NoCredentialAuthor, CredentialAuthorDenied, SystemStorageError);

public sealed class CredentialAuthors(
    DocumentEngine engine,
    ProjectTeamStore team,
    SystemStore systemStore,
    AuthLedger ledger,
    RequestAuth auth)
{
    private const string KeptKeyDeniedMessage = "This API key belonged to a removed project member and cannot create or modify credentials.";

    private const string RemovedMemberDeniedMessage = "This member was removed from the project and cannot create or modify credentials.";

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
            ProjectNonMember => await OfNonMemberCreatorAsync(projectId, userId, actor, RemovedMemberDeniedMessage, cancellationToken),
            SystemStorageError failure => failure,
        };

    private async ValueTask<CredentialAuthorOutcome> OfKeyAsync(string projectId, string actor, StoredDocument key, CancellationToken cancellationToken)
    {
        if (CredentialAuthor.Read(key, CredentialAttribution.Field) is { } keyAuthor)
        {
            if (keyAuthor.GrantId is not { } grant)
            {
                return await OfLegacyKeyCreatorAsync(projectId, keyAuthor.User, actor, cancellationToken);
            }

            return await ledger.DeniedGrantsAsync([grant], cancellationToken) switch
            {
                IReadOnlySet<string> denied when denied.Contains(grant) => new CredentialAuthorDenied(KeptKeyDeniedMessage),
                IReadOnlySet<string> => new CredentialAuthor(actor, keyAuthor.User, grant),
                SystemStorageError failure => failure,
            };
        }

        return SystemDocuments.ReadString(key, CredentialAttribution.Field) is { Length: > 0 } creator
            && !creator.StartsWith(CredentialAttribution.ApiKeyPrefix, StringComparison.Ordinal)
                ? await OfLegacyKeyCreatorAsync(projectId, creator, actor, cancellationToken)
                : new NoCredentialAuthor();
    }

    private async ValueTask<CredentialAuthorOutcome> OfLegacyKeyCreatorAsync(string projectId, string creator, string actor, CancellationToken cancellationToken) =>
        await team.GetMembershipAsync(projectId, creator, cancellationToken) switch
        {
            ProjectMembership membership => new CredentialAuthor(actor, creator, membership.Grant),
            ProjectNonMember => await OfNonMemberCreatorAsync(projectId, creator, actor, KeptKeyDeniedMessage, cancellationToken),
            SystemStorageError failure => failure,
        };

    private async ValueTask<CredentialAuthorOutcome> OfNonMemberCreatorAsync(string projectId, string userId, string actor, string deniedMessage, CancellationToken cancellationToken) =>
        await systemStore.GetProjectAsync(projectId, cancellationToken) switch
        {
            ProjectInfo project when string.Equals(project.OwnerId, userId, StringComparison.Ordinal) => new CredentialAuthor(actor, userId, null),
            ProjectInfo => new CredentialAuthorDenied(deniedMessage),
            SystemNotFound => new NoCredentialAuthor(),
            SystemStorageError failure => failure,
        };
}
