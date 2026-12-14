using System.Security.Cryptography;
using System.Text;
using TerraScale.Engine;
using TerraScale.Engine.Schema;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.DashboardPreferences;

public static class DashboardPreferencesSchema
{
    public const string ViewsCollection = "directory_views";
    public const string DefaultsCollection = "directory_defaults";
    public const string PinsCollection = "pins";
    public const string RecentsCollection = "recents";
    public const string FiltersCollection = "filters";

    public const int MaxViews = 50;
    public const int MaxPins = 50;
    public const int MaxRecents = 10;
    public const int MaxViewName = 80;
    public const int MaxSearch = DatabaseDirectoryQueryParser.MaxSearchLength;
    public const int MaxTenantId = 128;
    public const int MaxScopeLength = DatabaseDirectoryQueryParser.MaxKeyLength;

    internal const string ProjectField = "project_id";
    internal const string NameField = "name";
    internal const string SearchField = "search";
    internal const string TenantField = "tenant_id";
    internal const string EnvironmentField = "environment";
    internal const string ServiceField = "service";
    internal const string CreatedByField = "created_by";
    internal const string UpdatedByField = "updated_by";
    internal const string ViewField = "view_id";
    internal const string DatabaseField = "database";
    internal const string PinnedAtField = "pinned_at";
    internal const string SelectedAtField = "selected_at";

    internal const string PersonTenantType = "person";
    internal const string ConsoleAppId = "console";

    internal static readonly TenantDatabaseSpec PersonalSpec = new("preferences", "production", "dashboard");

    internal static IReadOnlyList<CreateCollectionRequest> Shared { get; } =
    [
        new(
            ViewsCollection,
            CollectionMode.Schema,
            [
                new FieldDefinition(ProjectField, FieldType.Text, Required: true, MinLength: 1, MaxLength: 64),
                new FieldDefinition(NameField, FieldType.Text, Required: true, MinLength: 1, MaxLength: MaxViewName),
                .. FilterFields(),
                new FieldDefinition(CreatedByField, FieldType.Text, Required: true, MinLength: 1, MaxLength: 64),
                new FieldDefinition(UpdatedByField, FieldType.Text, Required: true, MinLength: 1, MaxLength: 64),
            ],
            [new IndexDefinition("project_view_name", [ProjectField, NameField], Unique: true)]),
        new(
            DefaultsCollection,
            CollectionMode.Schema,
            [
                new FieldDefinition(ProjectField, FieldType.Text, Required: true, Unique: true, MinLength: 1, MaxLength: 64),
                new FieldDefinition(ViewField, FieldType.Text, Required: true, MinLength: 1, MaxLength: 128),
                new FieldDefinition(UpdatedByField, FieldType.Text, Required: true, MinLength: 1, MaxLength: 64),
            ]),
    ];

    internal static IReadOnlyList<CreateCollectionRequest> Personal { get; } =
    [
        new(
            PinsCollection,
            CollectionMode.Schema,
            [
                new FieldDefinition(ProjectField, FieldType.Text, Required: true, MinLength: 1, MaxLength: 64),
                new FieldDefinition(DatabaseField, FieldType.Text, Required: true, MinLength: 1, MaxLength: 63),
                new FieldDefinition(PinnedAtField, FieldType.DateTime, Required: true),
            ],
            [new IndexDefinition("project_pin", [ProjectField, DatabaseField], Unique: true)]),
        new(
            RecentsCollection,
            CollectionMode.Schema,
            [
                new FieldDefinition(ProjectField, FieldType.Text, Required: true, MinLength: 1, MaxLength: 64),
                new FieldDefinition(DatabaseField, FieldType.Text, Required: true, MinLength: 1, MaxLength: 63),
                new FieldDefinition(SelectedAtField, FieldType.DateTime, Required: true),
            ],
            [
                new IndexDefinition("project_recent", [ProjectField, DatabaseField], Unique: true),
                new IndexDefinition("project_recent_time", [ProjectField, SelectedAtField]),
            ]),
        new(
            FiltersCollection,
            CollectionMode.Schema,
            [
                new FieldDefinition(ProjectField, FieldType.Text, Required: true, Unique: true, MinLength: 1, MaxLength: 64),
                .. FilterFields(),
            ]),
    ];

    internal static string PersonalTenantId(string userId) =>
        TenantIdentity.TenantId(
            PlatformIdentity.ProjectId,
            PersonTenantType,
            TenantIdentity.PersonalExternalId(ConsoleAppId, userId));

    internal static string PersonalHandle(string tenantId) =>
        TenantIdentity.DatabaseName(TenantIdentity.DatabaseId(PlatformIdentity.ProjectId, tenantId, PersonalSpec));

    internal static bool IsPersonalReservation(DatabaseInfo info, string tenantId) =>
        string.Equals(info.ProjectId, PlatformIdentity.ProjectId, StringComparison.Ordinal)
        && info.Tenant is { State: SystemStore.TenantReadyState } tenant
        && string.Equals(tenant.TenantId, tenantId, StringComparison.Ordinal)
        && string.Equals(tenant.Name, PersonalSpec.Name, StringComparison.Ordinal)
        && string.Equals(tenant.Environment, PersonalSpec.Environment, StringComparison.Ordinal)
        && string.Equals(tenant.Service, PersonalSpec.Service, StringComparison.Ordinal);

    internal static string ScopedId(string projectId, string database) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(projectId + "/" + database)).AsSpan(0, 16));

    internal static ValidatedViewOutcome ValidateView(SaveDirectoryViewRequest? request)
    {
        var name = request?.Name?.Trim();
        if (name is not { Length: > 0 and <= MaxViewName } || name.Any(char.IsControl))
        {
            return new SystemValidation($"View name must be 1-{MaxViewName} characters without control characters.");
        }

        var filter = ValidateFilter(request?.Filter);
        return filter switch
        {
            DirectoryViewFilter valid => new ValidatedView(name, valid),
            SystemValidation invalid => invalid,
        };
    }

    internal static ValidatedFilterOutcome ValidateFilter(DirectoryViewFilter? filter)
    {
        var search = Clean(filter?.Search);
        if (search is { Length: > MaxSearch } || (search is not null && search.Any(char.IsControl)))
        {
            return new SystemValidation($"search must be at most {MaxSearch} characters without control characters.");
        }

        var tenantId = Clean(filter?.TenantId);
        if (tenantId is not null && (tenantId.Length > MaxTenantId || !tenantId.All(IsTenantChar)))
        {
            return new SystemValidation($"tenantId must be at most {MaxTenantId} ASCII letters, digits, dots, underscores, hyphens or colons.");
        }

        var environment = Clean(filter?.Environment)?.ToLowerInvariant();
        if (environment is not null && !IsScope(environment))
        {
            return new SystemValidation($"Use a valid environment name with at most {MaxScopeLength} characters.");
        }

        var service = Clean(filter?.Service)?.ToLowerInvariant();
        if (service is not null && !IsScope(service))
        {
            return new SystemValidation($"Use a valid service name with at most {MaxScopeLength} characters.");
        }

        if (tenantId is null && (environment is not null || service is not null))
        {
            return new SystemValidation("Choose a tenant before filtering by environment or service.");
        }

        return new DirectoryViewFilter(search, tenantId, environment, service);
    }

    internal static bool IsEmpty(DirectoryViewFilter filter) =>
        filter.Search is null && filter.TenantId is null && filter.Environment is null && filter.Service is null;

    internal static SystemValidation? ValidateDatabaseName(string database) =>
        Identifiers.IsValidName(database)
            ? null
            : new SystemValidation("Database name must match ^[a-z][a-z0-9_]{0,62}$.");

    internal static Dictionary<string, object?> FilterValues(DirectoryViewFilter filter) => new()
    {
        [SearchField] = filter.Search,
        [TenantField] = filter.TenantId,
        [EnvironmentField] = filter.Environment,
        [ServiceField] = filter.Service,
    };

    private static FieldDefinition[] FilterFields() =>
    [
        new(SearchField, FieldType.Text, MaxLength: MaxSearch),
        new(TenantField, FieldType.Text, MaxLength: MaxTenantId),
        new(EnvironmentField, FieldType.Text, MaxLength: MaxScopeLength),
        new(ServiceField, FieldType.Text, MaxLength: MaxScopeLength),
    ];

    private static string? Clean(string? value) =>
        value?.Trim() is { Length: > 0 } trimmed ? trimmed : null;

    private static bool IsTenantChar(char value) =>
        char.IsAsciiLetterOrDigit(value) || value is '.' or '_' or '-' or ':';

    private static bool IsScope(string value) =>
        value.Length <= MaxScopeLength
        && Identifiers.IsValidName(value);
}
