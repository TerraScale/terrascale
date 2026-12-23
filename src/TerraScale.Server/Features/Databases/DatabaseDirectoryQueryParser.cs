using System.Buffers;
using TerraScale.Engine;
using TerraScale.Server.Features.Databases.SchemaVersions;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Databases;

public sealed record ParsedDatabaseDirectoryQuery(
    DatabaseDirectoryMode Mode,
    string? Search,
    int Limit,
    string? Cursor);

public readonly union DatabaseDirectoryQueryOutcome(ParsedDatabaseDirectoryQuery, SystemValidation);

public static class DatabaseDirectoryQueryParser
{
    public const int DefaultLimit = 50;
    public const int MaxLimit = 200;
    public const int MaxSearchLength = 128;
    public const int MaxKeyLength = 32;
    public const int MaxCursorLength = 2048;

    private const int CanonicalHandleHexLength = 32;

    private static readonly SearchValues<char> LowerHexChars = SearchValues.Create("0123456789abcdef");

    public static bool HasTenantFilter(DatabaseDirectoryQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        return query.AcrossTenants
            || Clean(query.TenantId) is not null
            || Clean(query.Environment) is not null
            || Clean(query.Service) is not null
            || Clean(query.Template) is not null
            || query.Version is not null
            || Clean(query.State) is not null;
    }

    public static bool IsCanonicalHandle(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return value.Length == TenantIdentity.DatabasePrefix.Length + CanonicalHandleHexLength
            && value.StartsWith(TenantIdentity.DatabasePrefix, StringComparison.Ordinal)
            && value.AsSpan(TenantIdentity.DatabasePrefix.Length).IndexOfAnyExcept(LowerHexChars) < 0;
    }

    public static DatabaseDirectoryQueryOutcome Parse(DatabaseDirectoryQuery query, bool allowTenantSelection)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Limit is < 1 or > MaxLimit)
        {
            return new SystemValidation($"limit must be an integer between 1 and {MaxLimit}.");
        }

        var cursor = Clean(query.Cursor);
        if (cursor is { Length: > MaxCursorLength })
        {
            return new SystemValidation("cursor is invalid.");
        }

        var tenantId = Clean(query.TenantId);
        if (tenantId is not null && !Identifiers.IsValidDocumentId(tenantId))
        {
            return new SystemValidation("tenantId is not a valid tenant identifier.");
        }

        if (query.AcrossTenants && tenantId is not null)
        {
            return new SystemValidation("acrossTenants cannot be combined with tenantId.");
        }

        var environment = Clean(query.Environment)?.ToLowerInvariant();
        if (environment is not null && !IsScopeKey(environment))
        {
            return new SystemValidation($"environment must match ^[a-z][a-z0-9_]{{0,{MaxKeyLength - 1}}}$.");
        }

        var service = Clean(query.Service)?.ToLowerInvariant();
        if (service is not null && !IsScopeKey(service))
        {
            return new SystemValidation($"service must match ^[a-z][a-z0-9_]{{0,{MaxKeyLength - 1}}}$.");
        }

        var template = Clean(query.Template)?.ToLowerInvariant();
        if (template is not null && !Identifiers.IsValidName(template))
        {
            return new SystemValidation("template must match ^[a-z][a-z0-9_]{0,62}$.");
        }

        if (query.Version is < 1 or > SchemaTemplateValidator.MaxVersion)
        {
            return new SystemValidation($"version must be an integer between 1 and {SchemaTemplateValidator.MaxVersion}.");
        }

        var state = Clean(query.State)?.ToLowerInvariant();
        if (state is not null && !IsValidTenantState(state))
        {
            return new SystemValidation("state must be one of ready, pending, blocked or failed.");
        }

        if (!query.AcrossTenants
            && tenantId is null
            && (environment is not null || service is not null || template is not null || query.Version is not null || state is not null))
        {
            return new SystemValidation("tenantId or acrossTenants=true is required when filtering by environment, service, template, version or state.");
        }

        var rawSearch = Clean(query.Search);
        if (rawSearch is not null && (rawSearch.Length > MaxSearchLength || HasControl(rawSearch)))
        {
            return new SystemValidation($"search must be 1-{MaxSearchLength} characters without control characters.");
        }

        var search = rawSearch?.ToLowerInvariant();
        var limit = query.Limit ?? DefaultLimit;

        if (search is not null && IsCanonicalHandle(search) && (allowTenantSelection || tenantId is not null || query.AcrossTenants))
        {
            return new ParsedDatabaseDirectoryQuery(
                new ExactHandleDirectoryMode(search, tenantId, environment, service, query.AcrossTenants, template, query.Version, state),
                Search: null,
                limit,
                cursor);
        }

        if (query.AcrossTenants)
        {
            return new ParsedDatabaseDirectoryQuery(
                new CrossTenantDirectoryMode(environment, service, template, query.Version, state),
                search,
                limit,
                cursor);
        }

        if (tenantId is not null)
        {
            return new ParsedDatabaseDirectoryQuery(
                new TenantDirectoryMode(tenantId, environment, service, template, query.Version, state),
                search,
                limit,
                cursor);
        }

        return new ParsedDatabaseDirectoryQuery(
            new OrdinaryDirectoryMode(),
            search,
            limit,
            cursor);
    }

    private static bool IsScopeKey(string value) =>
        value.Length <= MaxKeyLength && Identifiers.IsValidName(value);

    private static bool IsValidTenantState(string value) =>
        value is SystemStore.TenantReadyState
            or SystemStore.TenantPendingState
            or SystemStore.TenantBlockedState
            or SystemStore.TenantFailedState;

    private static bool HasControl(string value) =>
        value.AsSpan().ContainsAnyInRange('\u0000', '\u001f') || value.Contains('\u007f');

    internal static string? Clean(string? value) =>
        value?.Trim() is { Length: > 0 } trimmed ? trimmed : null;
}
