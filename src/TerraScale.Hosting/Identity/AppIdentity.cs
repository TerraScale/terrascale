using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;

namespace TerraScale.Hosting;

public sealed record AppUser(string Id, string Email)
{
    public override string ToString() => nameof(AppUser);
}

public sealed record AppLogin(AppUser User, string Token, IReadOnlyList<string> Ended)
{
    public override string ToString() => nameof(AppLogin);
}

public sealed record AppSession(AppUser User, string Account, string SessionId, DateTimeOffset AuthTime)
{
    public override string ToString() => nameof(AppSession);
}

public readonly record struct AppSignedOut;

public readonly union AppLoginResult(AppLogin, HostingError);
public readonly union AppUserResult(AppUser, HostingError);
public readonly union AppSessionResult(AppSession, AppSignedOut, HostingError);

public delegate void AppUserSignedIn(AppKey key, AppUser user);

public delegate ValueTask<TransactionOperation?> AppRegistrationJob(AppKey key, AppUser user, CancellationToken cancellationToken);

public sealed partial class AppIdentity(
    DocumentEngine engine,
    HostingDatabase database,
    PasswordHasher hasher,
    TimeProvider time,
    AppUserSignedIn? signedIn = null,
    AppRegistrationJob? registrationJob = null)
{
    public const int LifetimeDays = 7;
    public const int MinPasswordLength = 12;
    private const int MaxSessions = 5;
    private static readonly AppUser Anonymous = new("", "");
    private static readonly HostingError Rejected = new(401, "invalid_credentials", "Could not sign in with those credentials.");
    private static readonly SearchValues<char> Hex = SearchValues.Create("0123456789abcdef");
    private static readonly SearchValues<char> LocalCharacters = SearchValues.Create(
        "abcdefghijklmnopqrstuvwxyz0123456789.!#$%&'*+/=?^_`{|}~-");

    private sealed record Session(byte[] Digest, DateTimeOffset ExpiresAt);
    private sealed record Account(
        string Id, AppUser User, string PasswordHash, Session[] Sessions, DateTimeOffset UpdatedAt, DateTimeOffset CreatedAt, DateTimeOffset? DisabledAt)
    {
        public override string ToString() => nameof(Account);
    }

    private readonly record struct NoAccount;
    private readonly union AccountResult(Account, NoAccount, HostingError);

    internal async ValueTask<AppLoginResult> LoginAsync(AppKey key, string email, string password, bool register, string? tenantId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!ValidKey(key))
        {
            return HostingError.Invalid("Invalid application key.");
        }

        if (NormalizeEmail(email) is not { } normalized)
        {
            return Rejected;
        }

        var id = AccountId(key, normalized);
        if (register)
        {
            if (!ValidPassword(password, normalized))
            {
                return HostingError.Invalid("Use 12 to 256 characters. Avoid your email, repeated characters and simple sequences.");
            }

            return await hasher.HashAsync(password, ct) switch
            {
                string hash => await RegisterAsync(key, id, normalized, hash, tenantId, ct),
                HostingError error => error,
            };
        }

        if (password is not { Length: > 0 and <= 256 })
        {
            return Rejected;
        }

        return await ReadAsync(key, id, ct) switch
        {
            Account account => await VerifyAsync(key, account, password, ct),
            NoAccount => await VerifyAsync(key, null, password, ct),
            HostingError error => error,
        };
    }

    public ValueTask<AppUserResult> ResolveAsync(AppKey key, string token, CancellationToken ct) =>
        SessionAsync(key, token, revoke: false, ct);

    public async ValueTask<AppSessionResult> ResolveSessionAsync(AppKey key, string token, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!ValidKey(key) || !ValidToken(token))
        {
            return new AppSignedOut();
        }

        return await ReadAsync(key, token[..64], ct) switch
        {
            Account account => FindSession(account, Digest(token)),
            NoAccount => new AppSignedOut(),
            HostingError error => error,
        };
    }

    public async ValueTask<HostingResult> LogoutAsync(AppKey key, string token, CancellationToken ct) =>
        await SessionAsync(key, token, revoke: true, ct) switch
        {
            AppUser => new HostingSuccess(),
            HostingError error => error,
        };

    private const string TerraScaleLogin = "terrascale";

    internal async ValueTask<AppLoginResult> LoginTerraScaleAsync(AppKey key, string subject, string? tenantId, CancellationToken ct)
    {
        if (!ValidKey(key) || string.IsNullOrEmpty(subject))
        {
            return Rejected;
        }

        var userId = AccountId(key, $"terrascale:{subject}")[..32];
        var id = AccountId(key, $"provider:terrascale:{userId}");
        return await ReadAsync(key, id, ct) switch
        {
            Account account when account.DisabledAt is null && account.PasswordHash == TerraScaleLogin => await SignInAsync(key, account, ct),
            Account => Rejected,
            NoAccount => await RegisterAsync(key, id, "", TerraScaleLogin, tenantId, ct, userId),
            HostingError error => error,
        };
    }

    private async ValueTask<AppLoginResult> RegisterAsync(AppKey key, string id, string email, string hash, string? tenantId, CancellationToken ct, string? userId = null)
    {
        var user = new AppUser(userId ?? RandomNumberGenerator.GetHexString(32, lowercase: true), email);
        var login = Issue(id, user, time.GetUtcNow(), out var session);
        var payload = JsonSerializer.SerializeToElement(new
        {
            project_id = key.ProjectId,
            app_id = key.Id,
            user_id = user.Id,
            email,
            tenant_id = tenantId,
            password_hash = hash,
            sessions = new[] { session },
        }, HostingJson.Options);

        if (registrationJob is not null && await registrationJob(key, user, ct) is { } job)
        {
            var account = new TransactionOperation(TransactionOpKind.Create, HostingSchema.Users, id, payload);
            return await engine.ExecuteTransactionAsync(database.DatabaseKey, new TransactionRequest([account, job]), ct) switch
            {
                TransactionResponse => Announce(key, login),
                UniqueConstraintFailure => Rejected,
                ForeignKeyFailure => HostingError.Missing(),
                CollectionNotFound or DocumentNotFound or EngineValidationFailure or StorageFailure => HostingError.Storage(),
            };
        }

        return await engine.InsertDocumentAsync(database.DatabaseKey, HostingSchema.Users, payload, id, ct) switch
        {
            StoredDocument => Announce(key, login),
            UniqueConstraintFailure => Rejected,
            ForeignKeyFailure => HostingError.Missing(),
            CollectionNotFound or DocumentNotFound or EngineValidationFailure or StorageFailure => HostingError.Storage(),
        };
    }

    private async ValueTask<AppLoginResult> VerifyAsync(AppKey key, Account? account, string password, CancellationToken ct) =>
        await hasher.VerifyAsync(account?.PasswordHash ?? string.Empty, password, ct) switch
        {
            true when account is { DisabledAt: null } => await SignInAsync(key, account, ct),
            bool => Rejected,
            HostingError error => error,
        };

    private async ValueTask<AppLoginResult> SignInAsync(AppKey key, Account account, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var login = Issue(account.Id, account.User, now, out var session);
        var live = account.Sessions.Where(item => item.ExpiresAt > now).ToArray();
        var kept = live.TakeLast(MaxSessions - 1).ToArray();
        var ended = live.Except(kept).Select(SessionId).ToArray();
        return await SaveSessionsAsync(account, [.. kept, session], ct) switch
        {
            HostingSuccess => Announce(key, login with { Ended = ended }),
            HostingError error => error,
        };
    }

    private AppLogin Announce(AppKey key, AppLogin login)
    {
        signedIn?.Invoke(key, login.User);
        return login;
    }

    private static AppLogin Issue(string id, AppUser user, DateTimeOffset now, out Session session)
    {
        var token = $"{id}.{RandomNumberGenerator.GetHexString(64, lowercase: true)}";
        session = new Session(Digest(token), now.AddDays(LifetimeDays));
        return new AppLogin(user, token, []);
    }

    private async ValueTask<AppUserResult> SessionAsync(AppKey key, string token, bool revoke, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (!ValidKey(key))
        {
            return HostingError.Invalid("Invalid application key.");
        }

        if (!ValidToken(token))
        {
            return Anonymous;
        }

        return await ReadAsync(key, token[..64], ct) switch
        {
            Account account => await CheckSessionAsync(account, Digest(token), revoke, ct),
            NoAccount => Anonymous,
            HostingError error => error,
        };
    }

    private async ValueTask<AppUserResult> CheckSessionAsync(Account account, byte[] digest, bool revoke, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var matched = false;
        foreach (var item in account.Sessions)
        {
            matched |= CryptographicOperations.FixedTimeEquals(item.Digest, digest) && item.ExpiresAt > now;
        }

        matched &= account.DisabledAt is null;
        if (!matched || !revoke)
        {
            return matched ? account.User : Anonymous;
        }

        var remaining = account.Sessions.Where(item =>
            item.ExpiresAt > now && !CryptographicOperations.FixedTimeEquals(item.Digest, digest)).ToArray();
        return await SaveSessionsAsync(account, remaining, ct) switch
        {
            HostingSuccess => Anonymous,
            HostingError error => error,
        };
    }

    private async ValueTask<HostingResult> SaveSessionsAsync(Account account, Session[] sessions, CancellationToken ct) =>
        await engine.UpdateDocumentConditionalAsync(
            database.DatabaseKey,
            HostingSchema.Users,
            account.Id,
            JsonSerializer.SerializeToElement(new { sessions }, HostingJson.Options),
            partial: true,
            account.UpdatedAt.ToString("O", CultureInfo.InvariantCulture),
            ct) switch
        {
            StoredDocument => new HostingSuccess(),
            PreconditionFailed or DocumentNotFound => HostingError.Conflict(),
            ForeignKeyFailure or UniqueConstraintFailure or CollectionNotFound or EngineValidationFailure or StorageFailure => HostingError.Storage(),
        };

    private async ValueTask<AccountResult> ReadAsync(AppKey key, string id, CancellationToken ct) =>
        await engine.GetDocumentAsync(database.DatabaseKey, HostingSchema.Users, id, cancellationToken: ct) switch
        {
            StoredDocument document => ReadAccount(key, document),
            DocumentNotFound => new NoAccount(),
            CollectionNotFound or EngineValidationFailure or StorageFailure => HostingError.Storage(),
        };

    private static AccountResult ReadAccount(AppKey key, StoredDocument document)
    {
        var data = document.Data;
        if (Text(data, "project_id") != key.ProjectId || Text(data, "app_id") != key.Id)
        {
            return new NoAccount();
        }

        if (Text(data, "user_id") is not { Length: 32 } userId || userId.AsSpan().ContainsAnyExcept(Hex)
            || Text(data, "email") is not { } email
            || Text(data, "password_hash") is not { Length: > 0 } hash || document.UpdatedAt == default
            || (hash == TerraScaleLogin
                ? email.Length != 0 || AccountId(key, $"provider:terrascale:{userId}") != document.Id
                : NormalizeEmail(email) != email || AccountId(key, email) != document.Id)
            || !data.TryGetValue("sessions", out var json) || json.ValueKind != JsonValueKind.Array
            || json.GetArrayLength() > MaxSessions)
        {
            return HostingError.Storage();
        }

        try
        {
            var sessions = json.Deserialize<Session[]>(HostingJson.Options);
            if (sessions is null || sessions.Any(static item => item?.Digest is not { Length: 32 } || item.ExpiresAt == default))
            {
                return HostingError.Storage();
            }

            DateTimeOffset? disabledAt = Text(data, "disabled_at") is { } disabled
                ? DateTimeOffset.TryParse(disabled, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) ? at : DateTimeOffset.MinValue
                : null;
            return new Account(document.Id, new AppUser(userId, email), hash, sessions, document.UpdatedAt, document.CreatedAt, disabledAt);
        }
        catch (JsonException)
        {
            return HostingError.Storage();
        }
    }

    private static bool ValidToken(string? token) =>
        token is { Length: 129 } && token[64] == '.'
        && !token.AsSpan(0, 64).ContainsAnyExcept(Hex) && !token.AsSpan(65).ContainsAnyExcept(Hex);

    private AppSessionResult FindSession(Account account, byte[] digest)
    {
        var now = time.GetUtcNow();
        if (account.DisabledAt is not null)
        {
            return new AppSignedOut();
        }

        foreach (var item in account.Sessions)
        {
            if (CryptographicOperations.FixedTimeEquals(item.Digest, digest) && item.ExpiresAt > now)
            {
                return new AppSession(account.User, account.Id, SessionId(item), item.ExpiresAt.AddDays(-LifetimeDays));
            }
        }

        return new AppSignedOut();
    }

    private static string SessionId(Session session) => Convert.ToHexStringLower(session.Digest.AsSpan(0, 16));

    private static string? Text(IReadOnlyDictionary<string, JsonElement> data, string field) =>
        data.TryGetValue(field, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool ValidKey(AppKey key) =>
        Identifiers.IsValidDocumentId(key.ProjectId) && AppOrigins.IsValidName(key.Name) && Identifiers.IsValidDocumentId(key.Id);

    private static string AccountId(AppKey key, string email) => Convert.ToHexStringLower(Digest($"{key.Id}:{email}"));

    private static byte[] Digest(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));

    private static bool ValidPassword(string? password, string email)
    {
        if (password is not { Length: >= MinPasswordLength and <= 256 } || string.IsNullOrWhiteSpace(password)
            || password.Equals(email, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var step = password[1] - password[0];
        if (step is < -1 or > 1)
        {
            return true;
        }

        for (var i = 2; i < password.Length; i++)
        {
            if (password[i] - password[i - 1] != step)
            {
                return true;
            }
        }

        return false;
    }

    private static string? NormalizeEmail(string? email)
    {
        var value = email?.Trim().ToLowerInvariant();
        if (value is not { Length: <= 254 })
        {
            return null;
        }

        var at = value.IndexOf('@', StringComparison.Ordinal);
        if (at is < 1 or > 64 || value[0] == '.' || value[at - 1] == '.' || value.Contains("..", StringComparison.Ordinal)
            || value.AsSpan(0, at).ContainsAnyExcept(LocalCharacters))
        {
            return null;
        }

        var domain = value[(at + 1)..];
        return domain.Contains('.') && !domain.EndsWith('.') && !domain.Any(char.IsWhiteSpace)
            && AppOrigins.IsValidDomain(domain) ? value : null;
    }
}
