using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Auth;

namespace TerraScale.Server.Infrastructure;

public sealed record ConsoleUserPage(IReadOnlyList<UserInfo> Users, string? NextCursor);

public readonly union ConsoleUserPageOutcome(ConsoleUserPage, SystemStorageError);

public readonly union AccountLookupOutcome(List<UserInfo>, SystemStorageError);

public sealed partial class SystemStore
{
    internal async ValueTask<AuthUserByEmailOutcome> GetConsoleUserAsync(string userId, CancellationToken cancellationToken)
    {
        var found = await LoadUserDocAsync(userId, cancellationToken);
        return found switch
        {
            StoredDocument doc => ToUserInfo(doc),
            UserNotFound missing => missing,
            SystemStorageError error => error,
        };
    }

    internal async ValueTask<AccountLookupOutcome> FindAccountsAsync(IReadOnlyList<string> accounts, CancellationToken cancellationToken)
    {
        var emails = accounts.Select(AccountRules.NormalizeEmail).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
        var ids = accounts.Where(static item => Identifiers.IsValidDocumentId(item)).Distinct(StringComparer.Ordinal).ToArray();
        var found = new Dictionary<string, UserInfo>(StringComparer.Ordinal);
        foreach (var (field, batch) in emails.Chunk(ExistingUsersBatch).Select(static batch => ("email", batch))
            .Concat(ids.Chunk(ExistingUsersBatch).Select(static batch => ("id", batch))))
        {
            var result = await engine.QueryAsync(
                AuthDb,
                UsersCol,
                new QueryRequest(
                    Where: new FilterNode(FilterOperator.In, field, JsonSerializer.SerializeToElement(batch, ServerJson.Options)),
                    Select: UserProfileFields,
                    Limit: batch.Length,
                    IncludeTotal: false),
                cancellationToken);
            var error = result switch
            {
                QueryResponse page => CollectAccounts(found, page),
                CollectionNotFound nf => new SystemStorageError(nf.Name),
                EngineValidationFailure v => new SystemStorageError(v.Message),
                StorageFailure s => new SystemStorageError(s.Detail),
            };
            if (error is { } failure)
            {
                return failure;
            }
        }

        return found.Values.ToList();
    }

    private static SystemStorageError? CollectAccounts(Dictionary<string, UserInfo> found, QueryResponse page)
    {
        foreach (var user in page.Items.Select(ToUserInfo))
        {
            found[user.Id] = user;
        }

        return null;
    }

    internal async ValueTask<ConsoleUserPageOutcome> ListConsoleUsersAsync(string? cursor, int limit, CancellationToken cancellationToken)
    {
        var found = await engine.QueryAsync(
            AuthDb,
            UsersCol,
            new QueryRequest(Sort: [new SortSpec("id")], Limit: limit, Cursor: cursor, IncludeTotal: false),
            cancellationToken);
        return found switch
        {
            QueryResponse page => new ConsoleUserPage(
                [.. page.Items.Select(ToUserInfo)],
                page.Items.Count == limit ? page.NextCursor : null),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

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
        var inserted = await engine.InsertDocumentAsync(AuthDb, UsersCol, payload, id, cancellationToken);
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
