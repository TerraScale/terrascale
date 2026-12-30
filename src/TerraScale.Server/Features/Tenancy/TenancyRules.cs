using System.Collections.Frozen;
using System.Globalization;
using System.Net.Mail;
using TerraScale.Engine;
using TerraScale.Server.Features.Consistency;
using TerraScale.Server.Features.Databases;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Tenancy;

public sealed record NormalizedTenant(TenantTypeDefinition Type, TenantRecord Record);

public sealed record TenantDirectoryRequest(string? Search, string? Type, int Limit, string? Cursor);

public readonly union TenancySettingsCheck(TenancySettings, SystemValidation);

public readonly union TenantDatabaseSpecCheck(TenantDatabaseSpec, SystemValidation);

public readonly union TenantRequestCheck(NormalizedTenant, SystemValidation);

public readonly union TenantDirectoryCheck(TenantDirectoryRequest, SystemValidation);

public static class TenancyRules
{
    public const string PersonType = "person";
    public const string OrganizationType = "organization";
    public const string DefaultEnvironment = "production";
    public const string DefaultService = "app";
    public const int MaxTypes = 16;
    public const int MaxFieldsPerType = 32;
    public const int MaxDefaultDatabasesPerType = 8;
    public const int MaxRegionsPerSpec = 16;
    public const int MaxKeyLength = 32;
    public const int MaxLabelLength = 64;
    public const int MaxExternalIdLength = 256;
    public const int MaxDisplayNameLength = 128;
    public const int MaxAttributeLength = 1024;
    public const int MaxSearchLength = MaxExternalIdLength;
    public const int MaxCursorLength = 2048;
    public const int DefaultPageSize = 50;
    public const int MaxPageSize = 200;

    private static readonly FrozenDictionary<string, string> BuiltInLabels = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [PersonType] = "Person",
        [OrganizationType] = "Organization",
    }.ToFrozenDictionary(StringComparer.Ordinal);

    private static readonly FrozenSet<string> FieldTypes =
        new[] { "text", "number", "integer", "boolean", "date", "datetime", "email", "url" }.ToFrozenSet(StringComparer.Ordinal);

    internal static readonly SystemValidation InvalidDisplayName =
        new($"displayName must be 1-{MaxDisplayNameLength} characters without control characters.");

    public static TenancySettingsCheck NormalizeSettings(TenancySettings settings)
    {
        if (settings.Types is not { } types)
        {
            return new SystemValidation("types is required; send an empty list to disable tenancy.");
        }

        if (types.Count > MaxTypes)
        {
            return new SystemValidation($"At most {MaxTypes} tenant types are allowed.");
        }

        var keys = new HashSet<string>(StringComparer.Ordinal);
        List<TenantTypeDefinition> normalized = [];
        foreach (var type in types)
        {
            if (type is null)
            {
                return new SystemValidation("Every tenant type needs a key.");
            }

            var checkedType = NormalizeType(type);
            switch (checkedType)
            {
                case SystemValidation invalid:
                    return invalid;
                case TenantTypeDefinition definition when !keys.Add(definition.Key):
                    return new SystemValidation($"Tenant type '{definition.Key}' is declared more than once.");
                case TenantTypeDefinition { Key: PersonType, Databases.Count: 0 } definition when settings.PersonalDatabases:
                    normalized.Add(definition with { Databases = [new TenantDatabaseSpec("main")] });
                    break;
                case TenantTypeDefinition definition:
                    normalized.Add(definition);
                    break;
            }
        }

        if (settings.PersonalDatabases && !keys.Contains(PersonType))
        {
            return new SystemValidation($"personalDatabases requires a '{PersonType}' tenant type.");
        }

        return new TenancySettings(settings.PersonalDatabases, normalized);
    }

    public static TenantDatabaseSpecCheck NormalizeSpec(TenantDatabaseSpec spec)
    {
        if (Clean(spec.Name) is not { } name || !Identifiers.IsValidName(name))
        {
            return new SystemValidation("Database name must match ^[a-z][a-z0-9_]{0,62}$.");
        }

        var environment = Clean(spec.Environment) ?? DefaultEnvironment;
        if (!IsKey(environment))
        {
            return new SystemValidation($"environment must match ^[a-z][a-z0-9_]{{0,{MaxKeyLength - 1}}}$.");
        }

        var service = Clean(spec.Service) ?? DefaultService;
        if (!IsKey(service))
        {
            return new SystemValidation($"service must match ^[a-z][a-z0-9_]{{0,{MaxKeyLength - 1}}}$.");
        }

        var template = Clean(spec.Template);
        if (template is { } templateName && !Identifiers.IsValidName(templateName))
        {
            return new SystemValidation("template must match ^[a-z][a-z0-9_]{0,62}$.");
        }

        if (template is { } && spec.Version is not >= 1)
        {
            return new SystemValidation("version must be a positive integer when a template is pinned.");
        }

        if (template is null && spec.Version is { })
        {
            return new SystemValidation("version requires a template.");
        }

        var consistency = Clean(spec.Consistency);
        if (consistency is not (null or DatabaseConsistency.Eventual or DatabaseConsistency.Regional))
        {
            return new SystemValidation("consistency of a tenant database must be 'eventual' or 'regional'.");
        }

        var regions = NormalizeRegions(spec.Regions);
        return regions switch
        {
            SystemValidation invalid => invalid,
            RegionList list => new TenantDatabaseSpec(name, environment, service, template, spec.Version, list.Regions, consistency),
        };
    }

    internal static EnsureTenantRequest TrimIdentity(EnsureTenantRequest request) =>
        request with { Type = Clean(request.Type) ?? string.Empty, ExternalId = Clean(request.ExternalId) ?? string.Empty };

    public static TenantRequestCheck NormalizeTenant(string projectId, TenancySettings settings, EnsureTenantRequest request)
    {
        if (Clean(request.Type) is not { } typeKey)
        {
            return new SystemValidation("type is required.");
        }

        if (settings.Types.FirstOrDefault(type => string.Equals(type.Key, typeKey, StringComparison.Ordinal)) is not { } type)
        {
            return new SystemValidation($"Tenant type '{typeKey}' is not enabled for this project.");
        }

        if (Clean(request.ExternalId) is not { Length: <= MaxExternalIdLength } externalId || HasControl(externalId))
        {
            return new SystemValidation($"externalId must be 1-{MaxExternalIdLength} characters without control characters.");
        }

        string? displayName = null;
        if (request.DisplayName is { } requestedName)
        {
            if (Clean(requestedName) is not { Length: <= MaxDisplayNameLength } name || HasControl(name))
            {
                return InvalidDisplayName;
            }

            displayName = name;
        }

        var attributes = NormalizeAttributes(type, request.Attributes);
        return attributes switch
        {
            SystemValidation invalid => invalid,
            AttributeMap map => new NormalizedTenant(
                type,
                new TenantRecord(TenantIdentity.TenantId(projectId, type.Key, externalId), type.Key, externalId, displayName ?? string.Empty, map.Values)),
        };
    }

    public static TenantDirectoryCheck NormalizeDirectory(TenantDirectoryQuery query)
    {
        var search = Clean(query.Search);
        if (search is { Length: > MaxSearchLength })
        {
            return new SystemValidation($"search must be at most {MaxSearchLength} characters.");
        }

        var type = Clean(query.Type);
        if (type is { } typeKey && !IsKey(typeKey))
        {
            return new SystemValidation("type is not a valid tenant type key.");
        }

        if (query.Limit is < 1 or > MaxPageSize)
        {
            return new SystemValidation($"limit must be an integer between 1 and {MaxPageSize}.");
        }

        var cursor = Clean(query.Cursor);
        if (cursor is { Length: > MaxCursorLength })
        {
            return new SystemValidation("cursor is invalid.");
        }

        return new TenantDirectoryRequest(search, type, query.Limit ?? DefaultPageSize, cursor);
    }

    private readonly record struct RegionList(IReadOnlyList<string>? Regions);

    private readonly union RegionCheck(RegionList, SystemValidation);

    private sealed record AttributeMap(IReadOnlyDictionary<string, string> Values);

    private readonly union AttributeCheck(AttributeMap, SystemValidation);

    private readonly union TypeCheck(TenantTypeDefinition, SystemValidation);

    private readonly union FieldCheck(TenantFieldDefinition, SystemValidation);

    private static TypeCheck NormalizeType(TenantTypeDefinition type)
    {
        if (Clean(type.Key) is not { } key || !IsKey(key))
        {
            return new SystemValidation($"Tenant type key must match ^[a-z][a-z0-9_]{{0,{MaxKeyLength - 1}}}$.");
        }

        var label = Clean(type.Label) ?? BuiltInLabels.GetValueOrDefault(key);
        if (label is not { Length: <= MaxLabelLength } || HasControl(label))
        {
            return new SystemValidation($"Tenant type '{key}' needs a label of 1-{MaxLabelLength} characters.");
        }

        var fields = type.Fields ?? [];
        if (fields.Count > MaxFieldsPerType)
        {
            return new SystemValidation($"Tenant type '{key}' allows at most {MaxFieldsPerType} fields.");
        }

        var fieldNames = new HashSet<string>(StringComparer.Ordinal);
        List<TenantFieldDefinition> normalizedFields = [];
        foreach (var field in fields)
        {
            if (field is null)
            {
                return new SystemValidation($"Tenant type '{key}' contains an empty field definition.");
            }

            var checkedField = NormalizeField(key, field);
            switch (checkedField)
            {
                case SystemValidation invalid:
                    return invalid;
                case TenantFieldDefinition definition when !fieldNames.Add(definition.Name):
                    return new SystemValidation($"Tenant type '{key}' declares field '{definition.Name}' more than once.");
                case TenantFieldDefinition definition:
                    normalizedFields.Add(definition);
                    break;
            }
        }

        var databases = type.Databases ?? [];
        if (databases.Count > MaxDefaultDatabasesPerType)
        {
            return new SystemValidation($"Tenant type '{key}' allows at most {MaxDefaultDatabasesPerType} default databases.");
        }

        var identities = new HashSet<(string, string, string)>();
        List<TenantDatabaseSpec> normalizedDatabases = [];
        foreach (var database in databases)
        {
            if (database is null)
            {
                return new SystemValidation($"Tenant type '{key}' contains an empty database definition.");
            }

            var checkedSpec = NormalizeSpec(database);
            switch (checkedSpec)
            {
                case SystemValidation invalid:
                    return new SystemValidation($"Tenant type '{key}': {invalid.Message}");
                case TenantDatabaseSpec spec when !identities.Add((spec.Environment, spec.Service, spec.Name)):
                    return new SystemValidation($"Tenant type '{key}' declares database '{spec.Environment}/{spec.Service}/{spec.Name}' more than once.");
                case TenantDatabaseSpec spec:
                    normalizedDatabases.Add(spec);
                    break;
            }
        }

        return new TenantTypeDefinition(key, label, normalizedFields, normalizedDatabases);
    }

    private static FieldCheck NormalizeField(string typeKey, TenantFieldDefinition field)
    {
        if (Clean(field.Name) is not { } name || !Identifiers.IsValidName(name))
        {
            return new SystemValidation($"Tenant type '{typeKey}' has a field name that does not match ^[a-z][a-z0-9_]{{0,62}}$.");
        }

        if (Clean(field.Type)?.ToLowerInvariant() is not { } fieldType || !FieldTypes.Contains(fieldType))
        {
            return new SystemValidation($"Field '{name}' on tenant type '{typeKey}' must use one of: {string.Join(", ", FieldTypes.Order(StringComparer.Ordinal))}.");
        }

        return new TenantFieldDefinition(name, fieldType, field.Required);
    }

    private static RegionCheck NormalizeRegions(IReadOnlyList<string>? regions)
    {
        if (regions is not { } requested)
        {
            return new RegionList(null);
        }

        if (requested.Count is 0 or > MaxRegionsPerSpec)
        {
            return new SystemValidation($"regions must list 1-{MaxRegionsPerSpec} region IDs when provided.");
        }

        var set = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var region in requested)
        {
            if (DatabaseRegions.NormalizeRegion(region) is not { } normalized)
            {
                return new SystemValidation($"Region '{region}' is not a valid region ID.");
            }

            set.Add(normalized);
        }

        return new RegionList([.. set]);
    }

    private static AttributeCheck NormalizeAttributes(TenantTypeDefinition type, IReadOnlyDictionary<string, string>? attributes)
    {
        var fields = type.Fields ?? [];
        var provided = attributes ?? new Dictionary<string, string>(StringComparer.Ordinal);
        if (provided.Count > MaxFieldsPerType)
        {
            return new SystemValidation($"At most {MaxFieldsPerType} attributes are allowed.");
        }

        var declared = fields.ToDictionary(static field => field.Name, StringComparer.Ordinal);
        var values = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, raw) in provided)
        {
            if (!declared.TryGetValue(key, out var field))
            {
                return new SystemValidation($"Attribute '{key}' is not declared on tenant type '{type.Key}'.");
            }

            if (Clean(raw) is not { } value)
            {
                continue;
            }

            if (value.Length > MaxAttributeLength || HasControl(value))
            {
                return new SystemValidation($"Attribute '{key}' must be at most {MaxAttributeLength} characters without control characters.");
            }

            if (NormalizeValue(field.Type, value) is not { } typed)
            {
                return new SystemValidation($"Attribute '{key}' must be a valid {field.Type}.");
            }

            values[key] = typed;
        }

        foreach (var field in fields)
        {
            if (field.Required && !values.ContainsKey(field.Name))
            {
                return new SystemValidation($"Attribute '{field.Name}' is required for tenant type '{type.Key}'.");
            }
        }

        return new AttributeMap(values);
    }

    private static string? NormalizeValue(string type, string value) => type switch
    {
        "number" => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number)
            ? value
            : null,
        "integer" => long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var whole)
            ? whole.ToString(CultureInfo.InvariantCulture)
            : null,
        "boolean" => value.ToLowerInvariant() is "true" or "false" ? value.ToLowerInvariant() : null,
        "date" => DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            : null,
        "datetime" => DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var moment)
            ? moment.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)
            : null,
        "email" => MailAddress.TryCreate(value, out var address) && string.Equals(address.Address, value, StringComparison.Ordinal)
            ? value
            : null,
        "url" => Uri.TryCreate(value, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            ? value
            : null,
        "text" => value,
        _ => null,
    };

    internal static bool IsKey(string value) => value.Length <= MaxKeyLength && Identifiers.IsValidName(value);

    private static bool HasControl(string value) => value.AsSpan().ContainsAnyInRange('\u0000', '\u001f') || value.Contains('\u007f');

    private static string? Clean(string? value) => value?.Trim() is { Length: > 0 } trimmed ? trimmed : null;
}
