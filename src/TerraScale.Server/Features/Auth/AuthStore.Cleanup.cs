using System.Globalization;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public readonly record struct AuthCleanupReport(int Sessions, int AuthCodes, int SocialStates, int ConsumedConsents, int RefreshTokens);

public readonly union AuthCleanupOutcome(AuthCleanupReport, SystemStorageError);

public sealed partial class AuthStore
{
    private const string EngineTimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffffffZ";

    public async ValueTask<AuthCleanupOutcome> PruneExpiredAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        var expired = new FilterNode(
            FilterOperator.Lt,
            "expires_at",
            JsonSerializer.SerializeToElement(now.UtcDateTime.ToString(EngineTimestampFormat, CultureInfo.InvariantCulture), ServerJson.Options));
        string[] collections = [SessionsCol, OAuthCodesCol, SocialStatesCol, ConsumedConsentsCol, RefreshTokensCol];
        var counts = new int[collections.Length];
        for (var i = 0; i < collections.Length; i++)
        {
            var purged = await PurgeByFilterAsync(collections[i], expired, cancellationToken);
            switch (purged)
            {
                case int count:
                    counts[i] = count;
                    break;
                case SystemStorageError failure:
                    return failure;
            }
        }

        return new AuthCleanupReport(counts[0], counts[1], counts[2], counts[3], counts[4]);
    }
}
