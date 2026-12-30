using System.Globalization;
using System.Text.Json;
using TerraScale.Dashboard.Pages.Audit.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Audit.ViewModels;

public sealed class AuditViewModel(TimeProvider timeProvider)
{
    public async ValueTask<AuditTabModel> LoadAsync(
        DashboardTabScope scope,
        string projectId,
        string action,
        string category,
        string cursor,
        DashboardLiveEvent? trigger,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(category);
        ArgumentNullException.ThrowIfNull(cursor);

        var sdk = scope.Client;
        var initialProject = trigger is null && scope.InitialProject is { } active && active.Id == projectId ? active : null;
        var projectTask = initialProject is null ? sdk.Projects.GetProjectAsync(projectId, cancellationToken) : null;
        var auditTask = sdk.Projects.ListAuditLogsAsync(
            projectId,
            new PageOptions(AuditRoutes.AuditPageSize, cursor.Length > 0 ? cursor : null),
            action.Length > 0 ? action : null,
            cancellationToken);
        var membersTask = sdk.Projects.ListMembersAsync(projectId, cancellationToken);
        await Task.WhenAll(new Task?[] { auditTask, membersTask, projectTask }.OfType<Task>());

        var projectName = initialProject is not null
            ? initialProject.Name
            : await projectTask! switch
            {
                ProjectInfo project => project.Name,
                ApiFailure => string.Empty,
                null => string.Empty,
            };

        var (entries, nextCursor, error) = AuditOf(await auditTask);
        var membersById = MembersOf(await membersTask);
        var names = await AuditNames.LoadAsync(sdk, projectId, entries, membersById.Values, cancellationToken);
        var now = timeProvider.GetUtcNow();
        var (dayGroups, destructiveCount, accessCount, keysCount, dataCount) = BuildTimeline(entries, membersById, names, now);

        return new AuditTabModel(
            projectId,
            projectName,
            entries,
            dayGroups,
            error,
            action,
            category,
            cursor,
            nextCursor,
            ConsoleActions.LiveLabel(trigger, now),
            destructiveCount,
            accessCount,
            keysCount,
            dataCount);
    }

    private static (IReadOnlyList<AuditLogEntry> Items, string? NextCursor, DashboardError? Error) AuditOf(ListPageOutcome<AuditLogEntry> outcome) => outcome switch
    {
        ItemPage<AuditLogEntry> page => (page.Items, page.NextCursor, null),
        ApiFailure failure => ([], null, DashboardErrorMapper.Map(failure)),
    };

    private static Dictionary<string, ProjectMemberInfo> MembersOf(ListMembersOutcome outcome)
    {
        if (outcome is not ProjectMembersResponse response)
        {
            return new Dictionary<string, ProjectMemberInfo>(StringComparer.Ordinal);
        }

        var map = new Dictionary<string, ProjectMemberInfo>(response.Members.Count, StringComparer.Ordinal);
        foreach (var member in response.Members)
        {
            map[member.UserId] = member;
        }

        return map;
    }

    private static (IReadOnlyList<AuditDayGroup> Groups, int Destructive, int Access, int Keys, int Data) BuildTimeline(
        IReadOnlyList<AuditLogEntry> entries,
        Dictionary<string, ProjectMemberInfo> membersById,
        AuditNames names,
        DateTimeOffset now)
    {
        if (entries.Count == 0)
        {
            return ([], 0, 0, 0, 0);
        }

        var today = now.UtcDateTime.Date;
        var yesterday = today.AddDays(-1);
        var groups = new List<AuditDayGroup>();
        string? currentKey = null;
        string? currentLabel = null;
        List<AuditTimelineItem>? currentItems = null;

        var destructive = 0;
        var access = 0;
        var keys = 0;
        var data = 0;

        foreach (var entry in entries)
        {
            var item = CreateTimelineItem(entry, membersById, names);
            var categories = item.Categories.Split(' ');
            if (categories.Contains(AuditRoutes.CategoryDestructive, StringComparer.Ordinal))
            {
                destructive++;
            }

            if (categories.Contains(AuditRoutes.CategoryAccess, StringComparer.Ordinal))
            {
                access++;
            }

            if (categories.Contains(AuditRoutes.CategoryKeys, StringComparer.Ordinal))
            {
                keys++;
            }

            if (categories.Contains(AuditRoutes.CategoryData, StringComparer.Ordinal))
            {
                data++;
            }

            var utcDate = entry.CreatedAt.UtcDateTime.Date;
            var dayKey = utcDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            if (!string.Equals(dayKey, currentKey, StringComparison.Ordinal))
            {
                if (currentItems is not null && currentKey is not null && currentLabel is not null)
                {
                    groups.Add(new AuditDayGroup(currentKey, currentLabel, currentItems));
                }

                currentKey = dayKey;
                currentLabel = FormatDayLabel(utcDate, today, yesterday);
                currentItems = [];
            }

            currentItems!.Add(item);
        }

        if (currentItems is not null && currentKey is not null && currentLabel is not null)
        {
            groups.Add(new AuditDayGroup(currentKey, currentLabel, currentItems));
        }

        return (groups, destructive, access, keys, data);
    }

    private static AuditTimelineItem CreateTimelineItem(AuditLogEntry entry, Dictionary<string, ProjectMemberInfo> membersById, AuditNames names)
    {
        var actorDisplay = names.ActorOf(entry);
        var actorEmail = membersById.TryGetValue(entry.ActorId, out var member) && !string.Equals(actorDisplay, member.Email, StringComparison.OrdinalIgnoreCase)
            ? member.Email
            : null;

        var verb = AuditRoutes.VerbFor(entry.Action);
        var target = names.TargetOf(entry);
        var sentence = string.Join(' ', new[] { actorDisplay, verb, target.Label, target.Name }.Where(static part => part.Length > 0));
        var (nodeIcon, nodeTone, badgeTone) = AuditRoutes.VisualFor(entry.Action);
        var categories = AuditRoutes.CategoriesFor(entry.Action);
        var utc = entry.CreatedAt.ToUniversalTime();
        var timeShort = utc.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        var timeFullUtc = utc.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture);
        IReadOnlyDictionary<string, string>? shown = entry.TargetType == "api_key" ? entry.Metadata?.Where(static pair => pair.Key != "prefix").ToDictionary(StringComparer.Ordinal) : entry.Metadata;
        var metadataJson = shown is { Count: > 0 }
            ? JsonSerializer.Serialize(shown, DashboardJson.Options)
            : string.Empty;
        var reason = AuditReasons.Describe(entry) ?? string.Empty;
        var filterText = DashboardFilter.Text(
            actorDisplay,
            actorEmail,
            entry.ActorLabel,
            entry.ActorType,
            entry.ActorId,
            entry.Action,
            verb,
            target.Label,
            target.Name,
            entry.TargetType,
            entry.TargetId,
            entry.Id,
            entry.IpAddress,
            reason,
            metadataJson);

        return new AuditTimelineItem(
            entry,
            target,
            actorDisplay,
            actorEmail,
            verb,
            sentence,
            nodeIcon,
            nodeTone,
            badgeTone,
            categories,
            filterText,
            timeShort,
            timeFullUtc,
            metadataJson,
            reason);
    }

    private static string FormatDayLabel(DateTime utcDate, DateTime today, DateTime yesterday)
    {
        var formatted = utcDate.ToString("MMM d, yyyy", CultureInfo.InvariantCulture);
        if (utcDate == today)
        {
            return $"Today — {formatted}";
        }

        if (utcDate == yesterday)
        {
            return $"Yesterday — {formatted}";
        }

        return formatted;
    }
}
