using System.Text.Json;
using System.Text.Json.Serialization;
using TerraScale.Server.Features.Tenancy;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server;

public sealed record ApiKeyTenantsRequest(
    string? Mode,
    IReadOnlyList<string>? Ids = null,
    IReadOnlyList<string>? Types = null,
    IReadOnlyList<string>? ExternalIdPrefixes = null);

public sealed record ApiKeyTenantsInfo(
    string Mode,
    IReadOnlyList<string> Ids,
    IReadOnlyList<string> Types,
    IReadOnlyList<string> ExternalIdPrefixes,
    bool Derived);

public readonly record struct ApiKeyTenantsParsed(ApiKeyTenantAccess Access);

public readonly record struct ApiKeyTenantsInvalid(string Message);

public readonly union ApiKeyTenantsParseOutcome(ApiKeyTenantsParsed, ApiKeyTenantsInvalid);

public enum TenantAccessMode
{
    None = 0,
    All = 1,
    Selected = 2,
}

public sealed record ApiKeyTenantAccess(
    TenantAccessMode Mode,
    IReadOnlyList<string> TenantIds,
    IReadOnlyList<string> Types,
    IReadOnlyList<string> ExternalIdPrefixes,
    bool Derived)
{
    public const string AllMode = "all";
    public const string NoneMode = "none";
    public const string SelectedMode = "selected";
    public const int MaxTenantIds = 100;
    public const int MaxTypes = 16;
    public const int MaxPrefixes = 20;
    public const int MaxPrefixLength = 128;

    public static readonly ApiKeyTenantAccess DerivedAll = new(TenantAccessMode.All, [], [], [], Derived: true);

    public static readonly ApiKeyTenantAccess DerivedNone = new(TenantAccessMode.None, [], [], [], Derived: true);

    public static readonly ApiKeyTenantAccess ExplicitAll = new(TenantAccessMode.All, [], [], [], Derived: false);

    public static readonly ApiKeyTenantAccess ExplicitNone = new(TenantAccessMode.None, [], [], [], Derived: false);

    public bool IsAll => Mode == TenantAccessMode.All;

    public bool IsNone => Mode == TenantAccessMode.None;

    public static ApiKeyTenantAccess Derive(ApiKeyScopes scopes) =>
        (scopes & ApiKeyScopes.TenancyManage) == ApiKeyScopes.TenancyManage ? DerivedAll : DerivedNone;

    public static ApiKeyTenantAccess Resolve(string? stored, ApiKeyScopes scopes) =>
        stored is { Length: > 0 } && FromStored(stored) is { } explicitAccess ? explicitAccess : Derive(scopes);

    public bool MayMatchTenantId(string tenantId) =>
        IsAll || (!IsNone && (Types.Count > 0 || ExternalIdPrefixes.Count > 0 || Contains(TenantIds, tenantId)));

    public bool Matches(TenantInfo tenant)
    {
        ArgumentNullException.ThrowIfNull(tenant);
        return Matches(tenant.Id, tenant.Type, tenant.ExternalId);
    }

    public bool Matches(string tenantId, string type, string externalId) =>
        IsAll || (!IsNone && (Contains(TenantIds, tenantId) || Contains(Types, type) || HasPrefix(externalId)));

    public bool MatchesName(string type, string externalId) =>
        IsAll || (!IsNone && (Contains(Types, type) || HasPrefix(externalId)));

    public bool Within(ApiKeyTenantAccess outer)
    {
        ArgumentNullException.ThrowIfNull(outer);
        if (outer.IsAll || IsNone)
        {
            return true;
        }

        return !outer.IsNone && !IsAll
            && TenantIds.All(id => Contains(outer.TenantIds, id))
            && Types.All(type => Contains(outer.Types, type))
            && ExternalIdPrefixes.All(prefix => outer.ExternalIdPrefixes.Any(o => prefix.StartsWith(o, StringComparison.Ordinal)));
    }

    public ApiKeyTenantsInfo ToInfo() => new(
        IsAll ? AllMode : IsNone ? NoneMode : SelectedMode,
        TenantIds,
        Types,
        ExternalIdPrefixes,
        Derived);

    public string? ToStored() => Derived
        ? null
        : JsonSerializer.Serialize(new StoredTenantAccess(ToInfo().Mode, TenantIds, Types, ExternalIdPrefixes), ServerJson.Options);

    public static ApiKeyTenantsParseOutcome Parse(ApiKeyTenantsRequest? request, ApiKeyScopes scopes)
    {
        if (request is null)
        {
            return new ApiKeyTenantsParsed(Derive(scopes));
        }

        var mode = request.Mode?.Trim().ToLowerInvariant();
        var ids = Clean(request.Ids);
        var types = Clean(request.Types);
        var prefixes = Exact(request.ExternalIdPrefixes);
        var listed = ids.Length + types.Length + prefixes.Length;
        switch (mode)
        {
            case AllMode when listed == 0:
                return new ApiKeyTenantsParsed(ExplicitAll);
            case NoneMode when listed == 0:
                return new ApiKeyTenantsParsed(ExplicitNone);
            case AllMode or NoneMode:
                return new ApiKeyTenantsInvalid($"tenants.mode '{mode}' takes no ids, types or externalIdPrefixes; use mode 'selected' to list them.");
            case SelectedMode:
                break;
            default:
                return new ApiKeyTenantsInvalid("tenants.mode must be 'all', 'none' or 'selected'.");
        }

        if (listed == 0)
        {
            return new ApiKeyTenantsInvalid("tenants.mode 'selected' needs at least one tenant id, tenant type or externalId prefix.");
        }

        if (ids.Length > MaxTenantIds || types.Length > MaxTypes || prefixes.Length > MaxPrefixes)
        {
            return new ApiKeyTenantsInvalid($"tenants allows at most {MaxTenantIds} ids, {MaxTypes} types and {MaxPrefixes} externalIdPrefixes.");
        }

        if (ids.FirstOrDefault(static id => !IsTenantId(id)) is { } badId)
        {
            return new ApiKeyTenantsInvalid($"tenants.ids contains '{badId}', which is not a tenant id (32 lowercase hex characters).");
        }

        if (types.FirstOrDefault(static type => !TenancyRules.IsKey(type)) is { } badType)
        {
            return new ApiKeyTenantsInvalid($"tenants.types contains '{badType}', which is not a tenant type key.");
        }

        if (prefixes.FirstOrDefault(static p => p.Length > MaxPrefixLength || p.Any(char.IsControl)) is { } badPrefix)
        {
            return new ApiKeyTenantsInvalid($"tenants.externalIdPrefixes entries must be 1-{MaxPrefixLength} characters without control characters; '{badPrefix}' is not.");
        }

        return new ApiKeyTenantsParsed(new ApiKeyTenantAccess(TenantAccessMode.Selected, ids, types, prefixes, Derived: false));
    }

    public static bool IsTenantId(string value) =>
        value.Length == 32 && value.All(static c => char.IsAsciiDigit(c) || c is >= 'a' and <= 'f');

    private static ApiKeyTenantAccess? FromStored(string stored)
    {
        try
        {
            var parsed = JsonSerializer.Deserialize<StoredTenantAccess>(stored, ServerJson.Options);
            return parsed?.Mode switch
            {
                AllMode => ExplicitAll,
                NoneMode => ExplicitNone,
                SelectedMode => new ApiKeyTenantAccess(
                    TenantAccessMode.Selected,
                    Clean(parsed.Ids),
                    Clean(parsed.Types),
                    Exact(parsed.ExternalIdPrefixes),
                    Derived: false),
                _ => ExplicitNone,
            };
        }
        catch (JsonException)
        {
            return ExplicitNone;
        }
    }

    private static string[] Clean(IReadOnlyList<string>? values) =>
        values is null
            ? []
            : [.. values.Where(static v => !string.IsNullOrWhiteSpace(v)).Select(static v => v.Trim()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    private static string[] Exact(IReadOnlyList<string>? values) =>
        values is null
            ? []
            : [.. values.Where(static v => !string.IsNullOrWhiteSpace(v)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];

    private static bool Contains(IReadOnlyList<string> values, string value)
    {
        for (var i = 0; i < values.Count; i++)
        {
            if (string.Equals(values[i], value, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private bool HasPrefix(string externalId)
    {
        for (var i = 0; i < ExternalIdPrefixes.Count; i++)
        {
            if (externalId.StartsWith(ExternalIdPrefixes[i], StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record StoredTenantAccess(
        [property: JsonPropertyName("mode")] string Mode,
        [property: JsonPropertyName("ids")] IReadOnlyList<string>? Ids,
        [property: JsonPropertyName("types")] IReadOnlyList<string>? Types,
        [property: JsonPropertyName("externalIdPrefixes")] IReadOnlyList<string>? ExternalIdPrefixes);
}
