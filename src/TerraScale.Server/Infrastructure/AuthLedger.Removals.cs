using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Tiering;

namespace TerraScale.Server.Infrastructure;

public sealed record MemberRemovalRecord(string ProjectId, string UserId, IReadOnlySet<string> Keep);

public readonly record struct MemberRemovalAbsent;

public readonly union MemberRemovalLookupOutcome(MemberRemovalRecord, MemberRemovalAbsent, SystemStorageError);

public sealed partial class AuthLedger
{
    public const string RemovalPrefix = "o_";

    private const string RemovalKind = "removal";
    private const char KeepSeparator = ',';
    private const int RemovalPageSize = 1000;

    public static bool IsRemovalRecord(string docId) => docId.StartsWith(RemovalPrefix, StringComparison.Ordinal);

    public static string RemovalId(string projectId, string userId) => RemovalPrefix + ShortHash(projectId + ":" + userId, 40);

    public TransactionOperation RecordRemoval(string projectId, string userId, IReadOnlyCollection<string> keep)
    {
        ArgumentNullException.ThrowIfNull(keep);
        return Row(
            RemovalId(projectId, userId),
            RemovalKind,
            userId,
            userId,
            NeverExpires,
            [
                (DetailField, projectId),
                (KeepField, keep.Count > 0 ? string.Join(KeepSeparator, keep.Order(StringComparer.Ordinal)) : null),
            ]);
    }

    public ValueTask<MemberRemovalLookupOutcome> RemovalAsync(string projectId, string userId, CancellationToken cancellationToken) =>
        RemovalByIdAsync(RemovalId(projectId, userId), cancellationToken);

    public async ValueTask<MemberRemovalLookupOutcome> RemovalByIdAsync(string docId, CancellationToken cancellationToken)
    {
        var found = await engine.GetDocumentAsync(SystemDb, Collection, docId, cancellationToken: cancellationToken);
        return found switch
        {
            StoredDocument row => ToRemoval(row),
            DocumentNotFound => new MemberRemovalAbsent(),
            CollectionNotFound => new MemberRemovalAbsent(),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    public async ValueTask<LedgerIdsOutcome> RemovalIdsAsync(CancellationToken cancellationToken)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var after = RemovalPrefix;
        var upper = RemovalPrefix[..^1] + (char)(RemovalPrefix[^1] + 1);
        while (true)
        {
            var range = And(IdBound(FilterOperator.Gt, after), IdBound(FilterOperator.Lt, upper));
            var page = await engine.QueryAsync(
                SystemDb,
                Collection,
                new QueryRequest(Where: range, Sort: [new SortSpec("id")], Limit: RemovalPageSize, IncludeTotal: false),
                cancellationToken);
            switch (page)
            {
                case QueryResponse response:
                    ids.UnionWith(response.Items.Select(static row => row.Id).Where(IsRemovalRecord));
                    if (response.Items.Count < RemovalPageSize)
                    {
                        return ids;
                    }

                    after = response.Items[^1].Id;
                    break;
                case CollectionNotFound:
                    return ids;
                case EngineValidationFailure v:
                    return new SystemStorageError(v.Message);
                case StorageFailure s:
                    return new SystemStorageError(s.Detail);
            }
        }
    }

    private static MemberRemovalLookupOutcome ToRemoval(StoredDocument row)
    {
        var projectId = SystemDocuments.ReadString(row, DetailField);
        var userId = SystemDocuments.ReadString(row, UserIdField);
        if (projectId is not { Length: > 0 } || userId is not { Length: > 0 })
        {
            return new MemberRemovalAbsent();
        }

        var keep = (SystemDocuments.ReadString(row, KeepField) ?? string.Empty)
            .Split(KeepSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.Ordinal);
        return new MemberRemovalRecord(projectId, userId, keep);
    }

    private static FilterNode IdBound(FilterOperator op, string value) =>
        new(op, "id", SystemDocuments.ToElement(value));
}
