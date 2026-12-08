using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Tiering;

namespace TerraScale.Server.Infrastructure;

public readonly record struct NoRotatedSecret;

public readonly record struct RotatedSecret(string SecretHash);

public readonly union RotatedSecretOutcome(RotatedSecret, NoRotatedSecret, SystemStorageError);

public sealed partial class AuthLedger
{
    internal const string ClientSecretPrefix = "k_";

    private const string ClientSecretKind = "client_secret";

    public TransactionOperation RotateClientSecret(string clientId, string secretHash, string replacedHash) =>
        Row(
            ClientSecretPrefix + ShortHash(clientId + "|" + secretHash, 40),
            ClientSecretKind,
            ClientFamilyKey(clientId),
            null,
            NeverExpires,
            [
                (CutoffField, NextHlc()),
                (ResultField, secretHash),
                (RetiredField, replacedHash),
            ]);

    public async ValueTask<RotatedSecretOutcome> CurrentClientSecretAsync(string clientId, string documentHash, CancellationToken cancellationToken)
    {
        var rotations = And(Eq(SubjectField, ClientFamilyKey(clientId)), Eq(KindField, ClientSecretKind));
        var known = await QueryAsync(And(rotations, Or(Eq(ResultField, documentHash), Eq(RetiredField, documentHash))), 1, cancellationToken);
        return known switch
        {
            IReadOnlyList<StoredDocument> { Count: > 0 } => await NewestClientSecretAsync(rotations, cancellationToken),
            IReadOnlyList<StoredDocument> => new NoRotatedSecret(),
            SystemStorageError failure => failure,
        };
    }

    private async ValueTask<RotatedSecretOutcome> NewestClientSecretAsync(FilterNode rotations, CancellationToken cancellationToken)
    {
        var newest = await QueryAsync(rotations, 1, [new SortSpec(CutoffField, SortDirection.Desc), new SortSpec("id", SortDirection.Desc)], cancellationToken);
        return newest switch
        {
            IReadOnlyList<StoredDocument> { Count: > 0 } found when SystemDocuments.ReadString(found[0], ResultField) is { Length: > 0 } hash => new RotatedSecret(hash),
            IReadOnlyList<StoredDocument> => new NoRotatedSecret(),
            SystemStorageError failure => failure,
        };
    }

    public async ValueTask<LedgerIdsOutcome> RedeemedAsync(RedemptionKind kind, IReadOnlyCollection<string> tokenHashes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tokenHashes);
        if (tokenHashes.Count == 0)
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }

        var subjects = new FilterNode(FilterOperator.In, SubjectField, JsonSerializer.SerializeToElement(tokenHashes.Distinct(StringComparer.Ordinal).ToArray(), ServerJson.Options));
        var rows = await QueryAsync(And(subjects, Eq(KindField, RedemptionKindPrefix + KindCode(kind))), tokenHashes.Count * MaxRedemptionRows, cancellationToken);
        return rows switch
        {
            IReadOnlyList<StoredDocument> found => found
                .Select(static row => SystemDocuments.ReadRequiredString(row, SubjectField))
                .ToHashSet(StringComparer.Ordinal),
            SystemStorageError failure => failure,
        };
    }
}
