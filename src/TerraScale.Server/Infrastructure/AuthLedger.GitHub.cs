using System.Security.Cryptography;
using System.Text;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Tiering;

namespace TerraScale.Server.Infrastructure;

public sealed partial class AuthLedger
{
    internal async ValueTask<string?> GitHubGrantAsync(string subject, string token, CancellationToken ct)
    {
        var rows = await QueryAsync(Eq(SubjectField, subject), 2, ct);
        if (rows is not IReadOnlyList<StoredDocument> { Count: 1 } found
            || SystemDocuments.ReadString(found[0], KindField) != RedemptionKindPrefix + KindCode(RedemptionKind.GitHubActions)
            || SystemDocuments.ReadString(found[0], ResultField) is not { Length: 64 } hash
            || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(hash), Encoding.ASCII.GetBytes(TokenKey("github-grant", token))))
        {
            return null;
        }
        return SystemDocuments.ReadString(found[0], DetailField);
    }
}
