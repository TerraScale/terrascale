namespace TerraScale.Dashboard.Runtime;

public sealed record DatabaseTarget(DatabaseInfo Info, string? TenantDisplayName)
{
    public string Name => Info.Name;

    public string? TenantId => Info.Tenant?.TenantId;

    public bool IsTenant => Info.Tenant is not null;
}

public sealed record DatabaseMissing(string Name, string? TenantId);

public readonly union DatabaseTargetOutcome(DatabaseTarget, DatabaseMissing, ApiFailure);

public sealed record DatabaseChoices(
    IReadOnlyList<DatabaseInfo> Items,
    string Search,
    string? Cursor,
    string? NextCursor,
    long? Total)
{
    public static DatabaseChoices Empty { get; } = new([], string.Empty, null, null, null);

    public IReadOnlyList<TenantInfo> TenantMatches { get; init; } = [];

    public IReadOnlyDictionary<string, string> TenantLabels { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    public bool IsSearch => Search.Length > 0;

    public bool IsFirstPage => Cursor is null;

    public bool HasMore => NextCursor is not null;

    public string CountLabel => Total is { } total
        ? DashboardFormat.Count(total)
        : $"{DashboardFormat.Count(Items.Count)}+";
}

public readonly union DatabaseChoicesOutcome(DatabaseChoices, ApiFailure);

public static class DatabaseTargets
{
    public const int PageSize = 50;
    public const string TenantQuery = "tenant";
    public const string DatabaseQuery = "db";
    public const string SearchQuery = "q";
    public const string CursorQuery = "cursor";
    public const int MaxSearchLength = 128;
    public const int MaxCursorLength = 2048;
    public const int MaxTenantIdLength = 128;

    private const string HandlePrefix = "tsdb_";
    private const int HandleHexLength = 32;
    private static readonly System.Buffers.SearchValues<char> HandleDigits = System.Buffers.SearchValues.Create("0123456789abcdef");

    public static bool IsHandle(string? name) =>
        name is { Length: HandleHexLength + 5 }
        && name.StartsWith(HandlePrefix, StringComparison.Ordinal)
        && !name.AsSpan(HandlePrefix.Length).ContainsAnyExcept(HandleDigits);

    public static bool IsTenantId(string? value) =>
        value is { Length: > 0 and <= MaxTenantIdLength }
        && value.All(static c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');

    public static string? TenantOf(string? raw) => IsTenantId(raw) ? raw : null;

    public static string? TenantOf(WorkspaceView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        return TenantOf(view[TenantQuery]);
    }

    public static string? SearchOf(string? raw) =>
        raw?.Trim() is { Length: > 0 and <= MaxSearchLength } term && !term.Any(char.IsControl) ? term : null;

    public static string? CursorOf(string? raw) =>
        raw is { Length: > 0 and <= MaxCursorLength } cursor && cursor.All(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '=')
            ? cursor
            : null;

    public static DashboardError MissingError(DatabaseMissing missing)
    {
        ArgumentNullException.ThrowIfNull(missing);
        return new DashboardError(
            "Database not found",
            missing.TenantId is null
                ? $"No database named {missing.Name} is available in this project. Choose another database from Databases."
                : $"The database {missing.Name} does not belong to the selected tenant or is not available to you. Open it again from the tenant directory under Databases.",
            StatusCodes.Status404NotFound,
            DashboardTones.Warn,
            ApiErrorCodes.DatabaseNotFound);
    }

    public static async Task<DatabaseChoicesOutcome> ChoicesAsync(
        TerraScaleClient sdk,
        string projectId,
        string? search,
        string? cursor,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentException.ThrowIfNullOrEmpty(projectId);
        var term = SearchOf(search);
        var after = IsHandle(term) ? null : CursorOf(cursor);
        var tenancy = sdk.Tenancy(projectId);
        var listing = tenancy.ListDatabaseDirectoryAsync(
            new DatabaseDirectoryQuery(Search: term, Limit: PageSize, Cursor: after), cancellationToken);
        if (term is null || after is not null || IsHandle(term))
        {
            return ChoicesOf(await listing, term ?? string.Empty, after);
        }

        var matches = tenancy.ListTenantsAsync(new TenantDirectoryQuery(Search: term, Limit: 5), cancellationToken);
        var databases = tenancy.ListDatabaseDirectoryAsync(
            new DatabaseDirectoryQuery(Search: term, Limit: 10, AcrossTenants: true), cancellationToken);
        await Task.WhenAll(listing, matches, databases);
        IReadOnlyList<TenantInfo> tenants = await matches switch
        {
            TenantListResponse found => found.Items,
            ApiFailure => [],
        };
        IReadOnlyList<DatabaseDirectoryEntry> entries = await databases switch
        {
            DatabaseDirectoryPage found => found.Items,
            ApiFailure => [],
        };
        return ChoicesOf(await listing, term, after) switch
        {
            DatabaseChoices choices => choices with
            {
                Items = [.. choices.Items, .. entries.Select(static item => item.Database)],
                Total = entries.Count == 0 ? choices.Total : null,
                TenantMatches = tenants,
                TenantLabels = entries.ToDictionary(
                    static entry => entry.Database.Name,
                    static entry => $"{entry.TenantDisplayName ?? entry.Database.Tenant?.TenantId} · {entry.Database.Tenant?.Name}",
                    StringComparer.Ordinal),
            },
            ApiFailure failure => failure,
        };
    }

    public static async Task<DatabaseTargetOutcome> FirstAsync(
        TerraScaleClient sdk,
        string projectId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentException.ThrowIfNullOrEmpty(projectId);
        var listed = await sdk.Tenancy(projectId).ListDatabaseDirectoryAsync(new DatabaseDirectoryQuery(Limit: 1), cancellationToken);
        return FirstOf(listed);
    }

    public static async Task<DatabaseTargetOutcome> ResolveAsync(
        TerraScaleClient sdk,
        string projectId,
        string name,
        string? tenantId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(sdk);
        ArgumentException.ThrowIfNullOrEmpty(projectId);
        ArgumentNullException.ThrowIfNull(name);
        var requested = tenantId is { Length: > 0 } ? tenantId : null;
        var tenant = TenantOf(requested);
        if (!SchemaForms.IsName(name) || (requested is not null && (tenant is null || !IsHandle(name))))
        {
            return new DatabaseMissing(name, requested);
        }

        var tenancy = sdk.Tenancy(projectId);
        var listed = await tenancy.ListDatabaseDirectoryAsync(
            new DatabaseDirectoryQuery(Search: name, TenantId: tenant, Limit: 1),
            cancellationToken);
        return MatchOf(listed, name, tenant) switch
        {
            DatabaseInfo { Tenant: { } binding } info => TenantTargetOf(
                info,
                await tenancy.GetTenantAsync(binding.TenantId, cancellationToken)),
            DatabaseInfo info => new DatabaseTarget(info, null),
            DatabaseMissing missing => missing,
            ApiFailure failure => failure,
        };
    }

    private static DatabaseChoicesOutcome ChoicesOf(ListDatabaseDirectoryOutcome outcome, string search, string? cursor) => outcome switch
    {
        DatabaseDirectoryPage page => new DatabaseChoices(
            [.. page.Items.Select(static entry => entry.Database)],
            search,
            cursor,
            page.NextCursor is { Length: > 0 } next ? next : null,
            cursor is null && page.NextCursor is not { Length: > 0 } ? page.Total ?? page.Items.Count : null),
        ApiFailure failure => failure,
    };

    private static DatabaseTargetOutcome FirstOf(ListDatabaseDirectoryOutcome outcome) => outcome switch
    {
        DatabaseDirectoryPage { Items: [var first, ..] } => new DatabaseTarget(first.Database, null),
        DatabaseDirectoryPage => new DatabaseMissing(string.Empty, null),
        ApiFailure failure => failure,
    };

    private static DatabaseMatchOutcome MatchOf(ListDatabaseDirectoryOutcome outcome, string name, string? tenantId) => outcome switch
    {
        DatabaseDirectoryPage page => page.Items
            .Select(static entry => entry.Database)
            .FirstOrDefault(info => string.Equals(info.Name, name, StringComparison.Ordinal)
                && (tenantId is null || string.Equals(info.Tenant?.TenantId, tenantId, StringComparison.Ordinal))) is { } found
            ? (DatabaseMatchOutcome)found
            : new DatabaseMissing(name, tenantId),
        ApiFailure failure => failure,
    };

    private static DatabaseTargetOutcome TenantTargetOf(DatabaseInfo info, GetTenantOutcome outcome) => outcome switch
    {
        TenantInfo tenant when string.Equals(tenant.Id, info.Tenant?.TenantId, StringComparison.Ordinal) =>
            new DatabaseTarget(info, tenant.DisplayName.Length > 0 ? tenant.DisplayName : tenant.ExternalId),
        TenantInfo => new DatabaseMissing(info.Name, info.Tenant?.TenantId),
        ApiFailure failure => failure,
    };
}

internal readonly union DatabaseMatchOutcome(DatabaseInfo, DatabaseMissing, ApiFailure);
