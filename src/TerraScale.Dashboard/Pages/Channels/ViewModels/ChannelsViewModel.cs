using TerraScale.Dashboard.Pages.Channels.Models;
using TerraScale.Dashboard.Pages.Databases.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Channels.ViewModels;

public sealed class ChannelsViewModel(TimeProvider timeProvider)
{
    public async ValueTask<ChannelsTabModel> LoadAsync(
        DashboardTabScope scope,
        string? database,
        string? range,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var projectId = scope.RequireProjectId;
        var normalizedRange = ChannelsRoutes.NormalizeRange(range);
        var now = timeProvider.GetUtcNow();
        var dbList = await scope.Client.Projects.ListDatabasesAsync(projectId, cancellationToken) switch
        {
            IReadOnlyList<DatabaseInfo> list => list
                .Where(static db => !string.Equals(db.Name, "_system", StringComparison.Ordinal))
                .Select(static db => db.Name)
                .OrderBy(static name => name, StringComparer.Ordinal)
                .ToArray(),
            ApiFailure => [],
        };

        var dbFilter = database is { Length: > 0 } d && dbList.Contains(d, StringComparer.Ordinal) ? d : null;
        var targets = dbFilter is not null ? [dbFilter] : dbList;

        var analyticsTask = scope.Client.Analytics.GetAnalyticsAsync(
            projectId,
            new AnalyticsRange(normalizedRange),
            dbFilter,
            cancellationToken);

        var rows = new List<ChannelDirectoryRow>();
        DashboardError? firstError = null;
        foreach (var dbName in targets)
        {
            switch (await scope.Client.Database(projectId, dbName).ListChannelsAsync(cancellationToken))
            {
                case ChannelListResponse listed:
                    foreach (var channel in listed.Channels)
                    {
                        rows.Add(new ChannelDirectoryRow(dbName, channel.Name, channel.Subscribers, channel.Present, channel.Published));
                    }
                    break;
                case ApiFailure { StatusCode: StatusCodes.Status404NotFound }:
                    break;
                case ApiFailure failure:
                    firstError ??= DashboardErrorMapper.Map(failure);
                    break;
            }
        }

        rows.Sort(static (a, b) =>
        {
            var activeCmp = b.Active.CompareTo(a.Active);
            if (activeCmp != 0)
            {
                return activeCmp;
            }

            var subCmp = b.Subscribers.CompareTo(a.Subscribers);
            if (subCmp != 0)
            {
                return subCmp;
            }

            var dbCmp = string.CompareOrdinal(a.Database, b.Database);
            return dbCmp != 0 ? dbCmp : string.CompareOrdinal(a.Name, b.Name);
        });

        ChannelsTrafficSummary? traffic = null;
        switch (await analyticsTask)
        {
            case ProjectAnalytics analytics:
                var rt = MessagingText.EndpointTraffic(analytics, MessagingText.RealtimeEndpointGroup);
                if (rt is not null)
                {
                    traffic = new ChannelsTrafficSummary(rt.Requests, rt.Errors, rt.BytesOut);
                }
                else
                {
                    traffic = new ChannelsTrafficSummary(0, 0, 0);
                }
                break;
            case ApiFailure failure:
                firstError ??= DashboardErrorMapper.Map(failure);
                break;
        }

        return new ChannelsTabModel(projectId, normalizedRange, dbFilter, dbList, rows, traffic, rows.Count == 0 ? firstError : null, now);
    }
}
