using System.Security.Cryptography;
using System.Text;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Auth;

namespace TerraScale.Server.Infrastructure;

public sealed partial class SystemStore
{
    internal async ValueTask<AuthUserByEmailOutcome> EnsurePlatformOwnerAsync(CancellationToken cancellationToken)
    {
        if (AccountRules.NormalizeEmail(config.PlatformOwnerEmail) is not { } email)
        {
            return new SystemStorageError("TS_PLATFORM_OWNER_EMAIL is invalid.");
        }

        var existing = await FindUserByEmailAsync(email, cancellationToken);
        if (existing is SystemStorageError error)
        {
            return error;
        }

        var id = existing is UserInfo user ? user.Id : PlatformOwnerId(email);
        var deleted = await authLedger.IsUserDeletedAsync(id, cancellationToken);
        return deleted switch
        {
            bool gone when gone => new SystemStorageError("The configured platform owner account has been deleted."),
            bool when existing is UserNotFound => await InsertPlatformOwnerAsync(email, id, cancellationToken),
            bool => existing,
            SystemStorageError failure => failure,
        };
    }

    private static string PlatformOwnerId(string email)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"platform-owner:{email}"));
        hash.AsSpan(0, 6).Clear();
        return new Ulid(hash.AsSpan(0, 16)).ToString();
    }

    private async ValueTask<AuthUserByEmailOutcome> InsertPlatformOwnerAsync(string email, string id, CancellationToken cancellationToken)
    {
        var payload = BuildJson(new Dictionary<string, object?>
        {
            ["email"] = email,
            ["name"] = AccountRules.DefaultDisplayName(email),
            ["password_hash"] = string.Empty,
            [EmailVerifiedField] = true,
        });
        var inserted = await engine.InsertDocumentAsync(SystemDb, UsersCol, payload, id, cancellationToken);
        return inserted switch
        {
            StoredDocument doc => ToUserInfo(doc),
            UniqueConstraintFailure => await FindUserByEmailAsync(email, cancellationToken),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            DocumentNotFound dnf => new SystemStorageError(dnf.Id),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }
}
