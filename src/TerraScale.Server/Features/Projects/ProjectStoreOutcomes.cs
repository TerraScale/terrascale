namespace TerraScale.Server.Infrastructure;

public readonly union ProjectUpdateOutcome(ProjectInfo, SystemNotFound, SystemConflict, SystemValidation, SystemStorageError);

public readonly union ProjectPageOutcome(ItemPage<ProjectInfo>, SystemStorageError);

public readonly union ApiKeyPageOutcome(ItemPage<ApiKeyInfo>, SystemStorageError);

public readonly union DatabasePageOutcome(ItemPage<DatabaseInfo>, SystemStorageError);

public readonly union ApiKeyRotateOutcome(CreatedApiKeyResponse, SystemNotFound, SystemConflict, SystemStorageError);

public readonly union DatabaseDeleteOutcome(bool, SystemNotFound, SystemConflict, SystemBusy, SystemStorageError);
