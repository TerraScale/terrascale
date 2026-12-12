
namespace TerraScale.Dashboard.Pages.Explorer.Models;

public sealed record ExplorerModel(
    string ProjectId,
    ExplorerState State,
    IReadOnlyList<DatabaseInfo> Databases,
    IReadOnlyList<CollectionDefinition> Collections,
    CollectionDefinition? Definition,
    QueryResponse? Page,
    DashboardError? Error,
    DateTimeOffset RenderedAt,
    DashboardLiveEvent? LastEvent,
    bool Cold = false,
    ExplorerQueryAdvice? Advice = null)
{
    public string ActionUrl(string action) => DashboardTabs.ActionUrl(ExplorerRoutes.Key, action, ProjectId);

    public bool IsLive => Definition is not null && State.IsFirstPage && State.CanQuery;
}

public readonly record struct ExplorerResult(QueryResponse? Page, DashboardError? Error);
