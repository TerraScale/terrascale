using TerraScale.Dashboard.Runtime;


namespace TerraScale.Dashboard.Pages.Explorer.Models;

public sealed record ExplorerModel(
    string ProjectId,
    ExplorerState State,
    DatabaseTarget? Target,
    IReadOnlyList<CollectionDefinition> Collections,
    CollectionDefinition? Definition,
    QueryResponse? Page,
    DashboardError? Error,
    DateTimeOffset RenderedAt,
    DashboardLiveEvent? LastEvent,
    bool Cold = false,
    ExplorerQueryAdvice? Advice = null)
{
    public IReadOnlyList<DatabaseInfo> Databases { get; init; } = [];

    public string ActionUrl(string action) => DashboardTabs.ActionUrl(ExplorerRoutes.Key, action, ProjectId);

    public bool HasDatabase => Target is not null;

    public DatabaseInfo? Info => Target?.Info;

    public string? TenantDisplayName => Target?.TenantDisplayName;

    public bool IsMissingDatabase => Target is null && Error is { Code: ApiErrorCodes.DatabaseNotFound };

    public bool IsLive => Definition is not null && State.IsFirstPage && State.CanQuery;

    public bool IsPlatform { get; init; }

    public bool CanCreateDatabase { get; init; } = true;

    public bool CanSeed => !IsPlatform && CanCreateDatabase;
}

public readonly record struct ExplorerResult(QueryResponse? Page, DashboardError? Error);
