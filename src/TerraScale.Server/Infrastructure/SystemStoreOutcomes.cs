namespace TerraScale.Server.Infrastructure;

public readonly record struct SystemConflict(string Message, string Code = SystemConflict.GeneralCode)
{
    public const string GeneralCode = "conflict";
}

public readonly record struct SystemNotFound(string Message);

public readonly record struct SystemValidation(string Message);

public readonly record struct SystemStorageError(string Message);

public readonly record struct SystemBusy(string Message);

public readonly union RegisterOutcome(AuthResponse, SystemConflict, SystemValidation, SystemStorageError);

public readonly union LoginOutcome(AuthResponse, SystemValidation, SystemStorageError);

public readonly union ProjectCreateOutcome(ProjectInfo, SystemConflict, SystemValidation, SystemStorageError);

public readonly union ProjectLookupOutcome(ProjectInfo, SystemNotFound, SystemStorageError);

public readonly union ProjectCountOutcome(int, SystemStorageError);

public readonly record struct KeyLimitsUnavailable(string Message);

public readonly union ApiKeyCreateOutcome(CreatedApiKeyResponse, SystemValidation, KeyLimitsUnavailable, SystemStorageError);

public readonly union ApiKeyListOutcome(IReadOnlyList<ApiKeyInfo>, SystemStorageError);

public readonly union DatabaseCreateOutcome(DatabaseInfo, SystemConflict, SystemValidation, SystemStorageError);

public readonly union DatabaseLookupOutcome(DatabaseInfo, SystemNotFound, SystemStorageError);

public readonly union DatabaseListOutcome(IReadOnlyList<DatabaseInfo>, SystemStorageError);

public readonly record struct ApiKeyRevoked(string Name, string Prefix);

public readonly union ApiKeyRevokeOutcome(ApiKeyRevoked, SystemNotFound, SystemStorageError);

public readonly union DeleteRecordOutcome(bool, SystemNotFound, SystemStorageError);

public readonly union ProjectDeleteOutcome(bool, SystemNotFound, SystemConflict, SystemBusy, SystemStorageError);

public readonly union PendingProjectDeletionsOutcome(IReadOnlyList<string>, SystemStorageError);

public readonly union ApiKeyUpdateOutcome(ApiKeyInfo, SystemNotFound, SystemValidation, KeyLimitsUnavailable, SystemStorageError);
