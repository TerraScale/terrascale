using System.Globalization;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Auth;

public readonly record struct AuthCleanupReport(int Sessions, int AuthCodes, int SocialStates, int ConsumedConsents, int RefreshTokens, int MailTokens, int LedgerRows);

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
        var expiredOrUsed = new FilterNode(
            FilterOperator.Or,
            Children: [expired, new FilterNode(FilterOperator.IsNull, UsedAtField, JsonSerializer.SerializeToElement(false, ServerJson.Options))]);
        (string Collection, FilterNode Filter)[] targets =
        [
            (SessionsCol, expired),
            (OAuthCodesCol, expired),
            (SocialStatesCol, expired),
            (ConsumedConsentsCol, expired),
            (RefreshTokensCol, expired),
            (EmailVerificationTokensCol, expiredOrUsed),
            (PasswordResetTokensCol, expiredOrUsed),
            (LoginCodesCol, expiredOrUsed),
            (MagicLinkTokensCol, expiredOrUsed),
            (EmailChangeTokensCol, expiredOrUsed),
            (AuthLedger.Collection, expired),
        ];
        var counts = new int[targets.Length];
        for (var i = 0; i < targets.Length; i++)
        {
            var purged = await PurgeByFilterAsync(targets[i].Collection, targets[i].Filter, cancellationToken);
            switch (purged)
            {
                case int count:
                    counts[i] = count;
                    break;
                case SystemStorageError failure:
                    return failure;
            }
        }

        return new AuthCleanupReport(counts[0], counts[1], counts[2], counts[3], counts[4], counts[5] + counts[6] + counts[7] + counts[8] + counts[9], counts[10]);
    }
}
