using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Tiering;

namespace TerraScale.Server.Infrastructure;

public readonly record struct SingleRedemption;

public readonly record struct ReuseDetected(int Redemptions, bool Revoked);

public readonly union ReuseCheckOutcome(SingleRedemption, ReuseDetected, SystemStorageError);

public readonly record struct RedemptionScan(IReadOnlyList<string> Reused, bool Capped, int ScannedRows);

public readonly union RedemptionScanOutcome(RedemptionScan, SystemStorageError);

public sealed partial class AuthLedger
{
    private const int MaxRedemptionRows = 64;
    private const int ScanPageSize = 1000;
    private const int MaxScanPages = 1000;

    public async ValueTask<ReuseCheckOutcome> CheckAllAsync(IEnumerable<string> tokenHashes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tokenHashes);
        var redemptions = 0;
        var revoked = false;
        foreach (var tokenHash in tokenHashes.Distinct(StringComparer.Ordinal))
        {
            var checkedHash = await ResolveReuseAsync(tokenHash, cancellationToken);
            switch (checkedHash)
            {
                case SystemStorageError failure:
                    return failure;
                case ReuseDetected reuse:
                    redemptions += reuse.Redemptions;
                    revoked |= reuse.Revoked;
                    break;
                case SingleRedemption:
                    break;
            }
        }

        return redemptions > 0 ? new ReuseDetected(redemptions, revoked) : new SingleRedemption();
    }

    public async ValueTask<ReuseCheckOutcome> ResolveReuseAsync(string tokenHash, CancellationToken cancellationToken)
    {
        var rows = await QueryAsync(Eq(SubjectField, tokenHash), MaxRedemptionRows, cancellationToken);
        if (rows is SystemStorageError failure)
        {
            return failure;
        }

        var redemptions = rows is IReadOnlyList<StoredDocument> found
            ? found.Where(static row => row.Id.StartsWith(RedemptionPrefix, StringComparison.Ordinal)).ToArray()
            : [];
        if (redemptions.Length < 2)
        {
            return new SingleRedemption();
        }

        var denials = ReuseDenials(tokenHash, redemptions);
        var written = await WriteMissingAsync(denials, cancellationToken);
        return written is { } writeFailure ? writeFailure : new ReuseDetected(redemptions.Length, denials.Count > 0);
    }

    public async ValueTask<RedemptionScanOutcome> ReusedTokenHashesAsync(CancellationToken cancellationToken)
    {
        var reused = new List<string>();
        string? previous = null;
        string? cursor = null;
        for (var page = 0; page < MaxScanPages; page++)
        {
            var found = await engine.QueryAsync(
                AuthDb,
                Collection,
                new QueryRequest(
                    Where: new FilterNode(FilterOperator.StartsWith, KindField, SystemDocuments.ToElement(RedemptionKindPrefix)),
                    Sort: [new SortSpec(SubjectField), new SortSpec("id")],
                    Limit: ScanPageSize,
                    Cursor: cursor,
                    IncludeTotal: false),
                cancellationToken);
            switch (found)
            {
                case QueryResponse response:
                    foreach (var row in response.Items)
                    {
                        var subject = SystemDocuments.ReadRequiredString(row, SubjectField);
                        if (string.Equals(subject, previous, StringComparison.Ordinal) && (reused.Count == 0 || !string.Equals(reused[^1], subject, StringComparison.Ordinal)))
                        {
                            reused.Add(subject);
                        }

                        previous = subject;
                    }

                    if (response.NextCursor is not { Length: > 0 } next || response.Items.Count < ScanPageSize)
                    {
                        return new RedemptionScan(reused, false, (page * ScanPageSize) + response.Items.Count);
                    }

                    cursor = next;
                    break;
                case CollectionNotFound nf:
                    return new SystemStorageError($"Collection '{nf.Name}' not found.");
                case EngineValidationFailure v:
                    return new SystemStorageError(v.Message);
                case StorageFailure s:
                    return new SystemStorageError(s.Detail);
            }
        }

        return new RedemptionScan(reused, true, MaxScanPages * ScanPageSize);
    }

    private List<TransactionOperation> ReuseDenials(string tokenHash, IReadOnlyList<StoredDocument> redemptions)
    {
        var denials = new List<TransactionOperation>();
        var acceptors = redemptions
            .Select(static row => SystemDocuments.ReadString(row, DetailField) ?? string.Empty)
            .Distinct(StringComparer.Ordinal)
            .Count();
        foreach (var row in redemptions)
        {
            var kind = ParseKindCode(SystemDocuments.ReadString(row, KindField) is { Length: > 7 } stored ? stored[RedemptionKindPrefix.Length..] : null);
            var userId = SystemDocuments.ReadRequiredString(row, UserIdField);
            var result = SystemDocuments.ReadRequiredString(row, ResultField);
            var detail = SystemDocuments.ReadString(row, DetailField);
            if (kind is RedemptionKind.AuthCode or RedemptionKind.RefreshToken or RedemptionKind.Consent && result.Length > 0)
            {
                denials.Add(DenyFamily(result, userId));
            }
            else if (kind is RedemptionKind.MfaChallenge or RedemptionKind.MfaFactor or RedemptionKind.SocialState or RedemptionKind.EmailLoginCode or RedemptionKind.MagicLink or RedemptionKind.PasskeyChallenge or RedemptionKind.DeviceCode && result.Length > 0)
            {
                denials.Add(DenySession(result, userId, Now().Add(SystemStore.SessionLifetime)));
            }
            else if (kind is RedemptionKind.PasswordReset)
            {
                denials.Add(CutUserCredentials(userId, null, detail, "reuse|" + tokenHash + "|" + (detail ?? string.Empty)));
            }
            else if (kind is RedemptionKind.ProjectInvite && acceptors > 1 && result.Length > 0)
            {
                denials.Add(DenyMembership(result, userId));
            }
        }

        return denials;
    }

    private async ValueTask<SystemStorageError?> WriteMissingAsync(List<TransactionOperation> operations, CancellationToken cancellationToken)
    {
        if (operations.Count == 0)
        {
            return null;
        }

        var ids = operations.Select(static operation => operation.Id ?? string.Empty).Distinct(StringComparer.Ordinal).ToArray();
        var existing = await QueryAsync(IdIn(ids), ids.Length, cancellationToken);
        return existing switch
        {
            IReadOnlyList<StoredDocument> found => await WriteAsync(
                [.. operations
                    .Where(operation => !found.Any(row => string.Equals(row.Id, operation.Id, StringComparison.Ordinal)))
                    .DistinctBy(static operation => operation.Id, StringComparer.Ordinal)],
                cancellationToken),
            SystemStorageError failure => failure,
        };
    }
}
