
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
    DashboardLiveEvent? LastEvent)
{
    public string ActionUrl(string action) => DashboardTabs.ActionUrl(ExplorerRoutes.Key, action, ProjectId);

    public bool IsLive => Definition is not null && State.IsFirstPage;
}

public readonly record struct ExplorerResult(QueryResponse? Page, DashboardError? Error);

public readonly record struct ExplorerLiveQueryTarget(DatabaseClient Database, CollectionDefinition? Definition);
