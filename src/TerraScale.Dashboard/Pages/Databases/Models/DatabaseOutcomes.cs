using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Databases.Models;

public sealed record CreateDatabaseInput(
    string Name,
    string SelectedDatabase,
    IReadOnlyList<string>? Regions = null,
    bool RegionsSpecified = false);

public sealed record CreateBackupInput(string Database, string Label);

public sealed record BackupTargetInput(string Database, string BackupId);

public sealed record CreateCollectionInput(string Database, string Collection, DashboardForm Form);

public sealed record AddFieldInput(string Database, string Collection, DashboardForm Form);

public sealed record DropFieldInput(string Database, string Collection, string Field);

public sealed record AddRelationInput(
    string Database,
    string Collection,
    string Name,
    string Target,
    string LocalField,
    string TargetField,
    bool Many);

public sealed record DropRelationInput(string Database, string Collection, string Relation);

public sealed record CreateIndexInput(string Database, string Collection, string Name, string FieldsRaw, bool Unique);

public sealed record DropIndexInput(string Database, string Collection, string Index);

public readonly record struct DatabaseRedirected(string Url);

public readonly record struct DatabaseMutated(string SelectedDatabase, string Title, string Message, string? ResetFormId = null);

public readonly record struct DatabaseValidationFailed(string Message);

public readonly record struct DatabaseApiFailed(string SelectedDatabase, ApiFailure Failure);

public readonly union DatabaseCommandOutcome(DatabaseRedirected, DatabaseMutated, DatabaseValidationFailed, DatabaseApiFailed);
