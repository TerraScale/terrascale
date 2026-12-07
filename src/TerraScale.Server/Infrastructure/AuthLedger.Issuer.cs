using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Tiering;

namespace TerraScale.Server.Infrastructure;

public readonly record struct IssuerConsistent;

public readonly record struct IssuerConflict(bool OwnNewer, string OtherIssuer, string OtherNode);

public readonly union IssuerVerdict(IssuerConsistent, IssuerConflict, SystemStorageError);

public sealed partial class AuthLedger
{
    public static readonly TimeSpan IssuerRefreshInterval = TimeSpan.FromHours(12);

    private static readonly TimeSpan IssuerLiveWindow = IssuerRefreshInterval * 2;

    private const int MaxIssuerRows = 256;

    private volatile bool _issuerBlocksReadiness;

    public bool IssuerBlocksReadiness => _issuerBlocksReadiness;

    public static bool IsIssuerDeclaration(string docId) => docId.StartsWith(IssuerPrefix, StringComparison.Ordinal);

    public async ValueTask<SystemStorageError?> DeclareIssuerAsync(CancellationToken cancellationToken)
    {
        var id = IssuerPrefix + ShortHash(NodeId, 16);
        var own = await QueryAsync(IdIn([id]), 1, cancellationToken);
        if (own is SystemStorageError failure)
        {
            return failure;
        }

        var kept = own is IReadOnlyList<StoredDocument> { Count: 1 } rows
            && string.Equals(SystemDocuments.ReadString(rows[0], SubjectField), config.Oidc.Issuer, StringComparison.Ordinal)
            && SystemDocuments.ReadLong(rows[0], CutoffField) is > 0 and var declared
                ? declared
                : NextHlc();
        return await WriteAsync([Row(id, IssuerKind, config.Oidc.Issuer, null, Now().Add(IssuerLiveWindow), [(CutoffField, kept)])], cancellationToken);
    }

    public async ValueTask<IssuerVerdict> EvaluateIssuerAsync(CancellationToken cancellationToken)
    {
        var rows = await QueryAsync(Eq(KindField, IssuerKind), MaxIssuerRows, cancellationToken);
        if (rows is SystemStorageError failure)
        {
            return failure;
        }

        var declared = rows is IReadOnlyList<StoredDocument> found ? found : [];
        var liveSince = Now().Subtract(IssuerLiveWindow);
        var own = declared.FirstOrDefault(row => string.Equals(SystemDocuments.ReadString(row, NodeField), NodeId, StringComparison.Ordinal));
        var ownHlc = own is null ? long.MaxValue : SystemDocuments.ReadLong(own, CutoffField);
        var conflicts = declared
            .Where(row => !string.Equals(SystemDocuments.ReadString(row, NodeField), NodeId, StringComparison.Ordinal)
                && SystemDocuments.ReadTimestamp(row, CreatedAtField) is { } refreshed && refreshed >= liveSince
                && !string.Equals(SystemDocuments.ReadString(row, SubjectField), config.Oidc.Issuer, StringComparison.Ordinal))
            .ToArray();
        if (conflicts.Length == 0)
        {
            _issuerBlocksReadiness = false;
            return new IssuerConsistent();
        }

        var older = conflicts.FirstOrDefault(row => OwnDeclarationNewer(ownHlc, row));
        var shown = older ?? conflicts[0];
        _issuerBlocksReadiness = older is not null;
        return new IssuerConflict(
            older is not null,
            SystemDocuments.ReadRequiredString(shown, SubjectField),
            SystemDocuments.ReadRequiredString(shown, NodeField));
    }

    private bool OwnDeclarationNewer(long ownHlc, StoredDocument other)
    {
        var otherHlc = SystemDocuments.ReadLong(other, CutoffField);
        return ownHlc != otherHlc
            ? ownHlc > otherHlc
            : string.CompareOrdinal(NodeId, SystemDocuments.ReadRequiredString(other, NodeField)) > 0;
    }
}
