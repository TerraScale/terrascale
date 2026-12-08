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
            var step = page switch
            {
                IReadOnlyList<StoredDocument> rows => AppendDeletedIds(ids, rows, out after),
                SystemStorageError failure => (DeletedUserIdsOutcome?)failure,
            };
            if (step is { } done)
            {
                return done;
            }
        }
    }

    private static DeletedUserIdsOutcome? AppendDeletedIds(List<string> ids, IReadOnlyList<StoredDocument> rows, out string nextAfter)
    {
        ids.AddRange(rows.Select(static row => DeletedUserId(row.Id)).OfType<string>());
        nextAfter = rows.Count > 0 ? rows[^1].Id : string.Empty;
        return rows.Count < DeletedPageSize ? (DeletedUserIdsOutcome)ids : null;
    }
}
