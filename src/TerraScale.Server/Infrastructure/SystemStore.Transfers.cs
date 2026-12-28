using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Auth;

namespace TerraScale.Server.Infrastructure;

public readonly union AccountChangeOutcome(DateTimeOffset, UserNotFound, SystemStorageError);

public sealed partial class SystemStore
{
    public async ValueTask<AccountChangeOutcome> LastAccountChangeAsync(string userId, CancellationToken cancellationToken) =>
        await LoadUserDocAsync(userId, cancellationToken) switch
        {
            StoredDocument doc => doc.UpdatedAt,
            UserNotFound missing => missing,
            SystemStorageError s => s,
        };

    public async ValueTask<bool> IsProjectMarkedDeletedAsync(string projectId, CancellationToken cancellationToken) =>
        await engine.HasDeleteMarkAsync(SystemDb, ProjectsCol, projectId, cancellationToken) is true;

    public async ValueTask<ProjectLookupOutcome> GetProjectFreshAsync(string projectId, CancellationToken cancellationToken)
    {
        var res = await engine.GetDocumentAsync(SystemDb, ProjectsCol, projectId, cancellationToken: cancellationToken);
        return res switch
        {
            StoredDocument doc when IsMarkedForDeletion(doc) => new SystemNotFound($"Project '{projectId}' not found."),
            StoredDocument doc => ToProjectInfo(doc),
            DocumentNotFound => new SystemNotFound($"Project '{projectId}' not found."),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure => new SystemNotFound($"Project '{projectId}' not found."),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<bool?> OwnerHasProjectNamedAsync(string ownerId, string name, CancellationToken cancellationToken)
    {
        var filter = new FilterNode(FilterOperator.And, Children:
        [
            new FilterNode(FilterOperator.Eq, "owner_id", ToElement(ownerId)),
            new FilterNode(FilterOperator.Eq, "name", ToElement(name)),
        ]);
        var counted = await engine.CountDocumentsAsync(SystemDb, ProjectsCol, Unmarked(filter), cancellationToken);
        return counted switch
        {
            long total => total > 0,
            CollectionNotFound => false,
            EngineValidationFailure => null,
            StorageFailure => null,
        };
    }

    public async ValueTask<long?> CountTenantsAsync(string projectId, CancellationToken cancellationToken) =>
        await engine.CountDocumentsAsync(SystemDb, TenantsCol, new FilterNode(FilterOperator.Eq, "project_id", ToElement(projectId)), cancellationToken) switch
        {
            long total => total,
            CollectionNotFound => 0L,
            EngineValidationFailure => null,
            StorageFailure => null,
        };

    public static TransactionOperation ProjectOwnerOperation(string projectId, string ownerId, string? newName, bool clearPersonal)
    {
        var patch = new Dictionary<string, object?> { ["owner_id"] = ownerId };
        if (newName is { Length: > 0 })
        {
            patch["name"] = newName;
        }

        if (clearPersonal)
        {
            patch["personal_owner"] = null;
        }

        return new TransactionOperation(TransactionOpKind.Update, ProjectsCol, projectId, BuildJson(patch));
    }

    public static TransactionOperation PersonalProjectOperation(string ownerId, string name) =>
        new(TransactionOpKind.Create, ProjectsCol, Data: BuildJson(new Dictionary<string, object?>
        {
            ["owner_id"] = ownerId,
            ["personal_owner"] = ownerId,
            ["name"] = name,
        }));

}
