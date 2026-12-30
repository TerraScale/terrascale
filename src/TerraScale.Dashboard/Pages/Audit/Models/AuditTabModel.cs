using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Audit.Models;

public sealed record AuditTarget(string Label, string Name, bool Known);

public sealed record AuditTimelineItem(
    AuditLogEntry Entry,
    AuditTarget Target,
    string ActorDisplay,
    string? ActorEmail,
    string Verb,
    string Sentence,
    string NodeIcon,
    string NodeTone,
    string BadgeTone,
    string Categories,
    string FilterText,
    string TimeShort,
    string TimeFullUtc,
    string MetadataJson,
    string Reason);

public sealed record AuditDayGroup(
    string Key,
    string Label,
    IReadOnlyList<AuditTimelineItem> Entries);

public sealed record AuditTabModel(
    string ProjectId,
    string ProjectName,
    IReadOnlyList<AuditLogEntry> Entries,
    IReadOnlyList<AuditDayGroup> DayGroups,
    DashboardError? Error,
    string ActionFilter,
    string CategoryFilter,
    string Cursor,
    string? NextCursor,
    string LiveLabel,
    int DestructiveCount,
    int AccessCount,
    int KeysCount,
    int DataCount)
{
    public bool IsFirstPage => Cursor.Length == 0;

    public bool LinkExpired => !IsFirstPage && Entries.Count == 0 && Error is null or { StatusCode: StatusCodes.Status400BadRequest };

    public string TeamUrl => DashboardTabs.PageUrl(DashboardTabs.Team, ProjectId);

    public string ClearPageUrl => DashboardTabs.PageUrl(AuditRoutes.Key, ProjectId);

    public string ClearFragmentUrl => DashboardTabs.FragmentUrl(AuditRoutes.Key, ProjectId);

    public string PageUrl(string? cursor) =>
        WorkspaceExpressions.WithQuery(
            DashboardTabs.PageUrl(AuditRoutes.Key, ProjectId),
            (AuditRoutes.ActionQuery, ActionFilter),
            (AuditRoutes.CategoryQuery, CategoryFilter == AuditRoutes.CategoryAll ? null : CategoryFilter),
            (AuditRoutes.AuditCursorQuery, cursor));

    public string FragmentUrl(string? cursor) =>
        WorkspaceExpressions.WithQuery(
            ClearFragmentUrl,
            (AuditRoutes.ActionQuery, ActionFilter),
            (AuditRoutes.CategoryQuery, CategoryFilter == AuditRoutes.CategoryAll ? null : CategoryFilter),
            (AuditRoutes.AuditCursorQuery, cursor));

    public int CategoryCount(string category) => category switch
    {
        AuditRoutes.CategoryDestructive => DestructiveCount,
        AuditRoutes.CategoryAccess => AccessCount,
        AuditRoutes.CategoryKeys => KeysCount,
        AuditRoutes.CategoryData => DataCount,
        _ => Entries.Count,
    };
}
