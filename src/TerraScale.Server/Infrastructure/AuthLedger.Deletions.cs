using TerraScale.Engine.Query;

namespace TerraScale.Server.Infrastructure;

public readonly union DeletedUserIdsOutcome(IReadOnlyList<string>, SystemStorageError);

public sealed partial class AuthLedger
{
    private const int DeletedPageSize = 1000;

    public static string? DeletedUserId(string ledgerDocId) =>
        ledgerDocId.StartsWith(DeletedPrefix, StringComparison.Ordinal) && ledgerDocId.Length > DeletedPrefix.Length
            ? ledgerDocId[DeletedPrefix.Length..]
            : null;

    public async ValueTask<DeletedUserIdsOutcome> DeletedUserIdsAsync(CancellationToken cancellationToken)
    {
        var ids = new List<string>();
        var after = DeletedPrefix;
        var upper = DeletedPrefix[..^1] + (char)(DeletedPrefix[^1] + 1);
        while (true)
        {
            var range = And(IdBound(FilterOperator.Gt, after), IdBound(FilterOperator.Lt, upper));
            var page = await QueryAsync(range, DeletedPageSize, [new SortSpec("id")], cancellationToken);
            switch (page)
            {
                case IReadOnlyList<StoredDocument> rows:
                    ids.AddRange(rows.Select(static row => DeletedUserId(row.Id)).OfType<string>());
                    if (rows.Count < DeletedPageSize)
                    {
                        return ids;
                    }

                    after = rows[^1].Id;
                    break;
                case SystemStorageError failure:
                    return failure;
            }
        }
    }
}
