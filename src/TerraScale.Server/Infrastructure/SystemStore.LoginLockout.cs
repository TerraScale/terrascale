using System.Globalization;
using System.Text.Json;
using TerraScale.Engine;
using TerraScale.Engine.Query;
using TerraScale.Server.Features.Auth;

namespace TerraScale.Server.Infrastructure;

public sealed partial class SystemStore
{
    public const int MaxFailedLogins = 10;

    public const int MaxLoginFailureRetries = 8;

    public static readonly TimeSpan LoginLockoutBaseDelay = TimeSpan.FromMinutes(15);

    public static readonly TimeSpan LoginLockoutMaxDelay = TimeSpan.FromHours(24);

    internal const string FailedLoginAttemptsField = "failed_login_attempts";

    internal const string LoginLockedUntilField = "login_locked_until";

    public static TimeSpan LoginLockoutDelay(long failures)
    {
        var exponent = Math.Clamp(failures - MaxFailedLogins, 0, 16);
        var seconds = LoginLockoutBaseDelay.TotalSeconds * Math.Pow(2, exponent);
        return TimeSpan.FromSeconds(Math.Min(seconds, LoginLockoutMaxDelay.TotalSeconds));
    }

    private DateTimeOffset? LoginLockRetryAt(StoredDocument userDoc) =>
        OptionalInstant(userDoc, LoginLockedUntilField) is { } until && until > timeProvider.GetUtcNow() ? until : null;

    private static bool HasLoginGuards(StoredDocument userDoc) =>
        OptionalLong(userDoc, FailedLoginAttemptsField) > 0 || OptionalInstant(userDoc, LoginLockedUntilField) is { };

    private static long OptionalLong(StoredDocument doc, string field) =>
        doc.Data.TryGetValue(field, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out var value) ? value : 0L;

    private async ValueTask<AccountLoginOutcome> ClearLoginFailuresAsync(StoredDocument userDoc, CancellationToken cancellationToken)
    {
        if (!HasLoginGuards(userDoc))
        {
            return ToUserInfo(userDoc);
        }

        var cleared = await engine.UpdateDocumentAsync(
            SystemDb,
            UsersCol,
            userDoc.Id,
            BuildJson(new Dictionary<string, object?> { [FailedLoginAttemptsField] = 0L, [LoginLockedUntilField] = null }),
            partial: true,
            cancellationToken: cancellationToken);
        return cleared switch
        {
            StoredDocument doc => ToUserInfo(doc),
            DocumentNotFound => new SystemValidation("Invalid email or password."),
            CollectionNotFound nf => new SystemStorageError(nf.Name),
            EngineValidationFailure v => new SystemStorageError(v.Message),
            UniqueConstraintFailure u => new SystemStorageError(u.Detail),
            ForeignKeyFailure fk => new SystemStorageError(fk.Detail),
            StorageFailure s => new SystemStorageError(s.Detail),
        };
    }

    private async ValueTask<AccountLoginOutcome> RegisterLoginFailureAsync(StoredDocument userDoc, CancellationToken cancellationToken)
    {
        for (var attempt = 0; attempt < MaxLoginFailureRetries; attempt++)
        {
            var failures = OptionalLong(userDoc, FailedLoginAttemptsField) + 1;
            var lockedUntil = timeProvider.GetUtcNow().Add(LoginLockoutDelay(failures));
            var fields = new Dictionary<string, object?> { [FailedLoginAttemptsField] = failures };
            if (failures >= MaxFailedLogins)
            {
                fields[LoginLockedUntilField] = FormatInstant(lockedUntil);
            }

            var updated = await engine.UpdateDocumentConditionalAsync(
                SystemDb,
                UsersCol,
                userDoc.Id,
                BuildJson(fields),
                partial: true,
                userDoc.UpdatedAt.ToString("O", CultureInfo.InvariantCulture),
                cancellationToken);
            switch (updated)
            {
                case StoredDocument:
                    return failures >= MaxFailedLogins ? new AccountLocked(lockedUntil) : new SystemValidation("Invalid email or password.");
                case PreconditionFailed:
                case DocumentNotFound:
                    var fresh = await engine.GetDocumentAsync(SystemDb, UsersCol, userDoc.Id, cancellationToken: cancellationToken);
                    if (fresh is not StoredDocument current)
                    {
                        return new SystemValidation("Invalid email or password.");
                    }

                    userDoc = current;
                    break;
                case CollectionNotFound nf:
                    return new SystemStorageError(nf.Name);
                case EngineValidationFailure v:
                    return new SystemStorageError(v.Message);
                case UniqueConstraintFailure u:
                    return new SystemStorageError(u.Detail);
                case ForeignKeyFailure fk:
                    return new SystemStorageError(fk.Detail);
                case StorageFailure s:
                    return new SystemStorageError(s.Detail);
            }
        }

        return new SystemValidation("Invalid email or password.");
    }
}
