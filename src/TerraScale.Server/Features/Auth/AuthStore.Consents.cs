using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public readonly union ConsentConsumedOutcome(bool, SystemStorageError);

public sealed partial class AuthStore
{
    public async ValueTask<ConsentConsumedOutcome> IsConsentConsumedAsync(string jti, CancellationToken cancellationToken)
    {
        var found = await FindOneAsync(ConsumedConsentsCol, Eq("jti", jti), cancellationToken);
        return found switch
        {
            StoredDocument => true,
            NoMatchingDocument => false,
            SystemStorageError s => s,
        };
    }

    public async ValueTask<ConsentConsumedOutcome> TryConsumeConsentAsync(string jti, DateTimeOffset expiresAt, CancellationToken cancellationToken)
    {
        var payload = Payload(writer =>
        {
            writer.WriteString("jti", jti);
            writer.WriteString("expires_at", FormatTimestamp(expiresAt));
        });
        var inserted = await InsertAsync(ConsumedConsentsCol, payload, cancellationToken);
        return inserted switch
        {
            StoredDocument => true,
            UniqueConstraintFailure => false,
            SystemStorageError s => s,
        };
    }
}
