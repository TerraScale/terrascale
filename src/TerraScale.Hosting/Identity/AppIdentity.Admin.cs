using System.Globalization;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;

namespace TerraScale.Hosting;

public sealed record AppUserInfo(
    string Id,
    string Email,
    bool EmailVerified,
    bool Disabled,
    DateTimeOffset CreatedAt,
    DateTimeOffset? DisabledAt,
    DateTimeOffset? LastSignInAt,
    int ActiveSessions)
{
    public override string ToString() => nameof(AppUserInfo);
}

public sealed record AppUserList(IReadOnlyList<AppUserInfo> Items, string? NextCursor);

public sealed record AppUserSession(string Sid, bool Active, DateTimeOffset? AuthTime, DateTimeOffset? ExpiresAt);

public sealed record AppUserSessionList(string UserId, IReadOnlyList<AppUserSession> Items);

public readonly union AppUserInfoResult(AppUserInfo, HostingError);
public readonly union AppUserSessionResult(AppUserSession, HostingError);
public readonly union AppUserSessionListResult(AppUserSessionList, HostingError);
public readonly union AppUserListResult(AppUserList, HostingError);

public sealed partial class AppIdentity
{
    public const int MaxUserPage = 100;
    private const int MaxWriteAttempts = 4;

    private enum Change
    {
        Disable,
        Enable,
        SignOut,
    }

    public async ValueTask<AppUserListResult> ListUsersAsync(AppKey key, int limit, string? cursor, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!ValidKey(key) || limit is < 1 or > MaxUserPage || cursor is { Length: 0 or > 512 })
        {
            return HostingError.Invalid("Use a limit from 1 to 100 and a cursor from a previous page.");
        }

        var query = new QueryRequest(Where: Field("app_id", key.Id), Sort: [new SortSpec("user_id")], Limit: limit, Cursor: cursor, IncludeTotal: false);
        return await engine.QueryAsync(database.DatabaseKey, HostingSchema.Users, query, ct) switch
        {
            QueryResponse page => ReadUsers(key, page),
            EngineValidationFailure => HostingError.Invalid("Use a cursor from a previous page."),
            CollectionNotFound or StorageFailure => HostingError.Storage(),
        };
    }

    public async ValueTask<AppUserInfoResult> GetUserAsync(AppKey key, string userId, CancellationToken ct) =>
        await FindUserAsync(key, userId, ct) switch
        {
            Account account => Describe(account),
            NoAccount => MissingUser,
            HostingError error => error,
        };

    public async ValueTask<AppUserSessionListResult> ListSessionsAsync(AppKey key, string userId, CancellationToken ct) =>
        await FindUserAsync(key, userId, ct) switch
        {
            Account account => new AppUserSessionList(account.User.Id, [.. LiveSessions(account).Select(Status)]),
            NoAccount => MissingUser,
            HostingError error => error,
        };

    public async ValueTask<AppUserSessionResult> GetSessionAsync(AppKey key, string userId, string sid, CancellationToken ct)
    {
        if (sid is not { Length: 32 } || sid.AsSpan().ContainsAnyExcept(Hex))
        {
            return HostingError.Invalid("Use the 32-character sid from an ID token.");
        }

        return await FindUserAsync(key, userId, ct) switch
        {
            Account account => LiveSessions(account).FirstOrDefault(item => SessionId(item) == sid) is { } live
                ? Status(live)
                : new AppUserSession(sid, false, null, null),
            NoAccount => MissingUser,
            HostingError error => error,
        };
    }

    public ValueTask<AppUserInfoResult> DisableUserAsync(AppKey key, string userId, CancellationToken ct) =>
        ChangeUserAsync(key, userId, Change.Disable, ct);

    public ValueTask<AppUserInfoResult> EnableUserAsync(AppKey key, string userId, CancellationToken ct) =>
        ChangeUserAsync(key, userId, Change.Enable, ct);

    public ValueTask<AppUserInfoResult> SignOutUserAsync(AppKey key, string userId, CancellationToken ct) =>
        ChangeUserAsync(key, userId, Change.SignOut, ct);

    public async ValueTask<AppSessionResult> CheckSessionAsync(AppKey key, string account, string userId, string sessionId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!ValidKey(key) || account is not { Length: 64 } || account.AsSpan().ContainsAnyExcept(Hex))
        {
            return new AppSignedOut();
        }

        return await ReadAsync(key, account, ct) switch
        {
            Account found when found.User.Id == userId && found.DisabledAt is null => MatchSession(found, sessionId),
            Account or NoAccount => new AppSignedOut(),
            HostingError error => error,
        };
    }

    public async ValueTask<AppSessionResult> CheckAccountAsync(AppKey key, string account, string userId, string sessionId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!ValidKey(key) || account is not { Length: 64 } || account.AsSpan().ContainsAnyExcept(Hex))
        {
            return new AppSignedOut();
        }

        return await ReadAsync(key, account, ct) switch
        {
            Account found when found.User.Id == userId && found.DisabledAt is null => new AppSession(found.User, found.Id, sessionId, default),
            Account or NoAccount => new AppSignedOut(),
            HostingError error => error,
        };
    }

    private Session[] LiveSessions(Account account)
    {
        var now = time.GetUtcNow();
        return account.DisabledAt is null ? [.. account.Sessions.Where(item => item.ExpiresAt > now)] : [];
    }

    private static AppUserSession Status(Session session) =>
        new(SessionId(session), true, session.ExpiresAt.AddDays(-LifetimeDays), session.ExpiresAt);

    private static readonly HostingError MissingUser = new(404, "app_user_not_found", "The application user was not found.");

    private AppSessionResult MatchSession(Account account, string sessionId)
    {
        var now = time.GetUtcNow();
        foreach (var item in account.Sessions)
        {
            if (item.ExpiresAt > now && string.Equals(SessionId(item), sessionId, StringComparison.Ordinal))
            {
                return new AppSession(account.User, account.Id, sessionId, item.ExpiresAt.AddDays(-LifetimeDays));
            }
        }

        return new AppSignedOut();
    }

    private async ValueTask<AppUserInfoResult> ChangeUserAsync(AppKey key, string userId, Change change, CancellationToken ct)
    {
        for (var attempt = 0; attempt < MaxWriteAttempts; attempt++)
        {
            var found = await FindUserAsync(key, userId, ct);
            var account = found switch
            {
                Account item => item,
                NoAccount or HostingError => null,
            };
            if (account is null)
            {
                return found switch
                {
                    HostingError error => error,
                    Account or NoAccount => MissingUser,
                };
            }

            var result = await WriteChangeAsync(account, change, ct);
            if (result is not HostingError { Code: "app_conflict" })
            {
                return result;
            }
        }

        return HostingError.Conflict();
    }

    private async ValueTask<AppUserInfoResult> WriteChangeAsync(Account account, Change change, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var disabledAt = change == Change.Disable ? account.DisabledAt ?? now : change == Change.Enable ? null : account.DisabledAt;
        var sessions = change == Change.Enable ? account.Sessions.Where(item => item.ExpiresAt > now).ToArray() : [];
        var patch = JsonSerializer.SerializeToElement(new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["disabled_at"] = disabledAt?.ToString("O", CultureInfo.InvariantCulture),
            ["sessions"] = sessions,
        }, HostingJson.Options);
        return await engine.UpdateDocumentConditionalAsync(
            database.DatabaseKey,
            HostingSchema.Users,
            account.Id,
            patch,
            partial: true,
            account.UpdatedAt.ToString("O", CultureInfo.InvariantCulture),
            ct) switch
        {
            StoredDocument => Describe(account with { Sessions = sessions, DisabledAt = disabledAt }),
            PreconditionFailed or DocumentNotFound => HostingError.Conflict(),
            ForeignKeyFailure or UniqueConstraintFailure or CollectionNotFound or EngineValidationFailure or StorageFailure => HostingError.Storage(),
        };
    }

    private async ValueTask<AccountResult> FindUserAsync(AppKey key, string userId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!ValidKey(key) || userId is not { Length: 32 } || userId.AsSpan().ContainsAnyExcept(Hex))
        {
            return new NoAccount();
        }

        var where = new FilterNode(FilterOperator.And, Children: [Field("app_id", key.Id), Field("user_id", userId)]);
        var query = new QueryRequest(Where: where, Limit: 2, IncludeTotal: false);
        return await engine.QueryAsync(database.DatabaseKey, HostingSchema.Users, query, ct) switch
        {
            QueryResponse { Items: [var document] } => ReadAccount(key, document),
            QueryResponse { Items.Count: 0 } => new NoAccount(),
            QueryResponse => HostingError.Storage(),
            CollectionNotFound or EngineValidationFailure or StorageFailure => HostingError.Storage(),
        };
    }

    private AppUserListResult ReadUsers(AppKey key, QueryResponse page)
    {
        var items = new List<AppUserInfo>(page.Items.Count);
        foreach (var document in page.Items)
        {
            var read = ReadAccount(key, document);
            if (read is not Account account)
            {
                return HostingError.Storage();
            }

            items.Add(Describe(account));
        }

        return new AppUserList(items, page.NextCursor);
    }

    private AppUserInfo Describe(Account account)
    {
        var now = time.GetUtcNow();
        var active = account.Sessions.Where(item => item.ExpiresAt > now).ToArray();
        DateTimeOffset? last = account.Sessions.Length == 0 ? null : account.Sessions.Max(item => item.ExpiresAt).AddDays(-LifetimeDays);
        return new AppUserInfo(
            account.User.Id,
            account.User.Email,
            EmailVerified: false,
            account.DisabledAt is not null,
            account.CreatedAt,
            account.DisabledAt,
            last,
            account.DisabledAt is null ? active.Length : 0);
    }

    private static FilterNode Field(string name, string value) =>
        new(FilterOperator.Eq, name, JsonSerializer.SerializeToElement(value, HostingJson.Options));
}
