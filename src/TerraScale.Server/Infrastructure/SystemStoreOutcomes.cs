namespace TerraScale.Server.Infrastructure;

public readonly record struct SystemConflict(string Message);

public readonly record struct SystemNotFound(string Message);

public readonly record struct SystemValidation(string Message);

public readonly record struct SystemStorageError(string Message);

public readonly record struct SystemBusy(string Message);

public readonly union RegisterOutcome(AuthResponse, SystemConflict, SystemValidation, SystemStorageError);

public readonly union LoginOutcome(AuthResponse, SystemValidation, SystemStorageError);

public readonly union ProjectCreateOutcome(ProjectInfo, SystemConflict, SystemValidation, SystemStorageError);

public readonly union ProjectLookupOutcome(ProjectInfo, SystemNotFound, SystemStorageError);

public readonly union ProjectListOutcome(IReadOnlyList<ProjectInfo>, SystemStorageError);

public readonly union ApiKeyCreateOutcome(CreatedApiKeyResponse, SystemValidation, SystemStorageError);

public readonly union ApiKeyListOutcome(IReadOnlyList<ApiKeyInfo>, SystemStorageError);

public readonly union DatabaseCreateOutcome(DatabaseInfo, SystemConflict, SystemValidation, SystemStorageError);

public readonly union DatabaseLookupOutcome(DatabaseInfo, SystemNotFound, SystemStorageError);

public readonly union DatabaseListOutcome(IReadOnlyList<DatabaseInfo>, SystemStorageError);

public readonly union BucketCreateOutcome(BucketInfo, SystemConflict, SystemValidation, SystemStorageError);

public readonly union BucketLookupOutcome(BucketInfo, SystemNotFound, SystemStorageError);

public readonly union BucketListOutcome(IReadOnlyList<BucketInfo>, SystemStorageError);

public readonly union ObjectRecordOutcome(ObjectInfo, SystemStorageError);

public readonly union ObjectListOutcome(IReadOnlyList<ObjectInfo>, SystemStorageError);

public readonly union DeleteRecordOutcome(bool, SystemNotFound, SystemStorageError);

public readonly union ProjectDeleteOutcome(bool, SystemNotFound, SystemBusy, SystemStorageError);
