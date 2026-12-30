using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Databases.Models;

public sealed record CreateDatabaseInput(
    string Name,
    string SelectedDatabase,
    IReadOnlyList<string>? Regions = null,
    string Consistency = DatabaseConsistency.Eventual);

public sealed record CreateBackupInput(string Database, string Label);

public sealed record BackupTargetInput(string Database, string BackupId);

public sealed record CreateCollectionInput(string Database, string Collection, DashboardForm Form);

public sealed record TenancyOptInInput(bool Enabled, bool PersonalDatabases);

public sealed record TenantTypeInput(string OriginalKey, string Key, string Label, string FieldsRaw, string DatabasesRaw);

public sealed record EnsureTenantInput(
    string Type,
    string ExternalId,
    string DisplayName,
    IReadOnlyDictionary<string, string> Attributes);

public sealed record TenantDatabaseInput(
    string TenantId,
    string Name,
    string Environment,
    string Service,
    string TemplateRaw,
    IReadOnlyList<string>? Regions = null,
    string? Consistency = null);

public sealed record SavedViewInput(string Name, string Search, string TenantId, bool MakeDefault);

public readonly record struct DatabaseRedirected(string Url);

public readonly record struct DatabaseMutated(string SelectedDatabase, string Title, string Message, string? ResetFormId = null);

public readonly record struct DatabaseValidationFailed(string Message);

public readonly record struct DatabaseApiFailed(string SelectedDatabase, ApiFailure Failure);

public readonly union DatabaseCommandOutcome(DatabaseRedirected, DatabaseMutated, DatabaseValidationFailed, DatabaseApiFailed);
