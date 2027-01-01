using TerraScale.Dashboard.Pages.Databases.ViewModels;
using TerraScale.Dashboard.Pages.Queues.Models;
using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Queues.ViewModels;

public sealed partial class QueuesViewModel(TimeProvider timeProvider)
{
    public async ValueTask<QueuesTabModel> LoadAsync(
        DashboardTabScope scope,
        DashboardTabScopes scopes,
        QueuesQuery query,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(scopes);
        ArgumentNullException.ThrowIfNull(query);
        var projectId = scope.RequireProjectId;
        var now = timeProvider.GetUtcNow();
        var rateCache = QueueRateCache.For(scopes);
        var databasesTask = LoadDatabasesAsync(scope.Client, projectId, cancellationToken);
        var roleTask = ResolveRoleAsync(scope.Client, projectId, cancellationToken);

        var sessionId = scope.User.Info.Id;
        QueuesContent content = query.IsDetail
            ? await LoadDetailAsync(scope.Client, sessionId, projectId, query, rateCache, now, cancellationToken)
            : await LoadProjectAsync(scope.Client, sessionId, projectId, query, rateCache, now, cancellationToken);

        return new QueuesTabModel(projectId, query, await databasesTask, content, now, await roleTask);
    }

    private static async Task<IReadOnlyList<DatabaseChoice>> LoadDatabasesAsync(TerraScaleClient sdk, string projectId, CancellationToken cancellationToken) =>
        await sdk.Projects.ListDatabasesAsync(projectId, cancellationToken) switch
        {
            IReadOnlyList<DatabaseInfo> list => [.. list
                .Where(static db => !string.Equals(db.Name, "_system", StringComparison.Ordinal))
                .OrderBy(static db => db.Name, StringComparer.Ordinal)
                .Select(static db => new DatabaseChoice(db.Name, false))],
            ApiFailure => [],
        };

    private static async Task<string?> ResolveRoleAsync(TerraScaleClient sdk, string projectId, CancellationToken cancellationToken) =>
        await sdk.Projects.GetProjectAsync(projectId, cancellationToken) switch
        {
            ProjectInfo info => info.Role,
            ApiFailure => ProjectRoles.Viewer,
        };

    private static async Task<QueuesContent> LoadProjectAsync(
        TerraScaleClient sdk,
        string sessionId,
        string projectId,
        QueuesQuery query,
        QueueRateCache rateCache,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var dbFilter = query.Database.Length > 0 ? query.Database : null;
        var searchFilter = query.Search.Length > 0 ? query.Search : null;
        var cursorFilter = query.Cursor.Length > 0 ? query.Cursor : null;
        var sort = query.Sort switch
        {
            "depth" => ProjectQueueSort.Depth,
            "throughput" => ProjectQueueSort.Throughput,
            "failures" => ProjectQueueSort.Failures,
            "name" => ProjectQueueSort.Name,
            _ => ProjectQueueSort.Problems,
        };

        if (dbFilter is not null)
        {
            if (await DatabaseTiers.ProbeAsync(sdk.Database(projectId, dbFilter), cancellationToken) is DatabaseCold)
            {
                return new ProjectQueuesContent([], null, null, [], null, null, false, null, null, ColdDatabase: true);
            }
        }

        var listTask = sdk.Projects.ListQueuesAsync(
            projectId,
            new ProjectQueueListOptions(QueuesRoutes.PageSize, cursorFilter, dbFilter, searchFilter, sort),
            cancellationToken);
        var metricsTask = sdk.Projects.GetQueueMetricsAsync(
            projectId,
            new AnalyticsRange(query.Range),
            dbFilter,
            cancellationToken);

        var (metrics, metricsUnavailable, metricsError) = await metricsTask switch
        {
            ProjectQueueMetricsResponse m => (MapProjectMetrics(m), false, (DashboardError?)null),
            ApiFailure { StatusCode: StatusCodes.Status404NotFound or StatusCodes.Status501NotImplemented } => (null, true, (DashboardError?)null),
            ApiFailure f => (null, false, DashboardErrorMapper.Map(f)),
            _ => (null, true, (DashboardError?)null),
        };

        switch (await listTask)
        {
            case ProjectQueuesResponse response:
                var rows = response.Queues.Select(entry => new QueueRow(
                    entry.Database,
                    entry.Name,
                    entry.Ready,
                    entry.Delayed,
                    entry.InFlight,
                    entry.Dead,
                    entry.ExpiredLeases ?? 0,
                    entry.OldestReadyAgeMs is { } ageMs ? now - TimeSpan.FromMilliseconds(ageMs) : null,
                    entry.OldestExpiredLeaseAt,
                    entry.LastReceivedAt,
                    entry.MaxAttempts ?? QueueText.DefaultMaxAttempts,
                    entry.VisibilitySeconds ?? QueueText.DefaultVisibilitySeconds,
                    entry.Sent24h,
                    entry.Acknowledged24h,
                    entry.Sent24h,
                    entry.DeadLettered24h,
                    entry.WaitP95Ms,
                    entry.ProcessP95Ms,
                    entry.ObservedAt,
                    MapSparkline(entry.SentHourly24h),
                    rateCache.Record(sessionId, projectId, entry.Database, entry.Name, entry.Sent24h, entry.Acknowledged24h, now))).ToList();
                var other = response.Other is { } o
                    ? new QueueOtherSummary(o.Sent24h, o.Acknowledged24h, o.DeadLettered24h, o.Ready, o.Delayed, o.InFlight, o.Dead)
                    : null;
                var missing = response.Coverage?.Missing.Where(static m => m.Reason != FirstPaint.PendingReason).Select(static m => m.Region).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() ?? [];
                return new ProjectQueuesContent(rows, response.NextCursor, response.ObservedAt, missing, other, metrics, metricsUnavailable, null, metricsError);

            case ApiFailure { StatusCode: StatusCodes.Status404NotFound or StatusCodes.Status501NotImplemented }:
                return await FallbackProjectListAsync(sdk, sessionId, projectId, query, dbFilter, searchFilter, rateCache, now, metrics, metricsUnavailable, metricsError, cancellationToken);

            case ApiFailure failure:
                return new ProjectQueuesContent([], null, null, [], null, metrics, metricsUnavailable, DashboardErrorMapper.Map(failure), metricsError);
        }

        return new ProjectQueuesContent([], null, null, [], null, metrics, metricsUnavailable, null, metricsError);
    }

    private static async Task<ProjectQueuesContent> FallbackProjectListAsync(
        TerraScaleClient sdk,
        string sessionId,
        string projectId,
        QueuesQuery query,
        string? dbFilter,
        string? searchFilter,
        QueueRateCache rateCache,
        DateTimeOffset now,
        QueueMetricsView? metrics,
        bool metricsUnavailable,
        DashboardError? metricsError,
        CancellationToken cancellationToken)
    {
        var (dbItems, dbListError) = await sdk.Projects.ListDatabasesAsync(projectId, cancellationToken) switch
        {
            IReadOnlyList<DatabaseInfo> list => (list, (DashboardError?)null),
            ApiFailure dbFailure => ((IReadOnlyList<DatabaseInfo>)[], DashboardErrorMapper.Map(dbFailure)),
            _ => ((IReadOnlyList<DatabaseInfo>)[], new DashboardError("Unavailable", "Databases could not be loaded.", StatusCodes.Status502BadGateway, DashboardTones.Danger, string.Empty)),
        };
        if (dbListError is not null)
        {
            return new ProjectQueuesContent([], null, null, [], null, metrics, metricsUnavailable, dbListError, metricsError, UsedFallback: true);
        }

        var dbs = dbItems
            .Where(d => !string.Equals(d.Name, "_system", StringComparison.Ordinal) && (dbFilter is null || string.Equals(d.Name, dbFilter, StringComparison.Ordinal)))
            .ToArray();

        var rows = new List<QueueRow>();
        DashboardError? firstError = null;
        foreach (var dbInfo in dbs)
        {
            var db = sdk.Database(projectId, dbInfo.Name);
            if (await DatabaseTiers.ProbeAsync(db, cancellationToken) is DatabaseCold)
            {
                if (dbFilter is not null)
                {
                    return new ProjectQueuesContent([], null, null, [], null, metrics, metricsUnavailable, null, metricsError, ColdDatabase: true, UsedFallback: true);
                }

                continue;
            }

            switch (await db.ListQueuesAsync(new QueueListOptions(QueuesRoutes.PageSize), cancellationToken))
            {
                case QueueListResponse qList:
                    foreach (var q in qList.Queues)
                    {
                        if (searchFilter is not null && !q.Name.Contains(searchFilter, StringComparison.OrdinalIgnoreCase) && !dbInfo.Name.Contains(searchFilter, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        rows.Add(new QueueRow(
                            dbInfo.Name,
                            q.Name,
                            q.Ready,
                            q.Delayed,
                            q.InFlight,
                            q.Dead,
                            q.ExpiredLeases,
                            q.OldestReadyAt,
                            q.OldestExpiredLeaseAt,
                            q.LastReceivedAt,
                            q.MaxAttempts,
                            q.VisibilitySeconds,
                            q.Enqueued,
                            q.Acknowledged,
                            q.Enqueued,
                            q.Dead,
                            null,
                            null,
                            now,
                            [],
                            rateCache.Record(sessionId, projectId, dbInfo.Name, q.Name, q.Enqueued, q.Acknowledged, now)));
                    }

                    break;
                case ApiFailure f:
                    firstError ??= DashboardErrorMapper.Map(f);
                    break;
            }
        }

        IReadOnlyList<QueueRow> sorted = query.Sort switch
        {
            "depth" => [.. rows.OrderByDescending(static r => r.Ready + r.Delayed + r.InFlight).ThenBy(static r => r.Name, StringComparer.Ordinal)],
            "throughput" => [.. rows.OrderByDescending(static r => r.Sent24h).ThenBy(static r => r.Name, StringComparer.Ordinal)],
            "failures" => [.. rows.OrderByDescending(static r => r.Dead).ThenBy(static r => r.Name, StringComparer.Ordinal)],
            "name" => [.. rows.OrderBy(static r => r.Name, StringComparer.Ordinal).ThenBy(static r => r.Database, StringComparer.Ordinal)],
            _ => [.. rows.OrderBy(r => QueueText.HealthRank(r, now)).ThenByDescending(static r => r.Dead).ThenByDescending(static r => r.ExpiredLeases).ThenByDescending(static r => r.Ready).ThenBy(static r => r.Name, StringComparer.Ordinal)],
        };

        return new ProjectQueuesContent(sorted, null, now, [], null, metrics, metricsUnavailable, rows.Count == 0 ? firstError : null, metricsError, UsedFallback: true);
    }

    private static async Task<QueuesContent> LoadDetailAsync(
        TerraScaleClient sdk,
        string sessionId,
        string projectId,
        QueuesQuery query,
        QueueRateCache rateCache,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var db = sdk.Database(projectId, query.Database);
        if (await DatabaseTiers.ProbeAsync(db, cancellationToken) is DatabaseCold)
        {
            var emptyStats = new QueueStats(query.Queue, 0, 0, 0, 0, 0, null, null, null, QueueText.DefaultMaxAttempts, QueueText.DefaultVisibilitySeconds, 0, 0);
            return new QueueDetailContent(emptyStats, null, null, false, null, [], null, null, null, null, new QueueErrorsView(0, false, []), ColdDatabase: true);
        }

        var queueClient = db.Queue(query.Queue);
        var statsTask = query.Tab == QueuesRoutes.DeadTab
            ? queueClient.GetWithDeadReasonsAsync(cancellationToken)
            : queueClient.GetAsync(cancellationToken);
        var metricsTask = queueClient.GetMetricsAsync(new AnalyticsRange(query.Range), cancellationToken);
        var errorsTask = queueClient.GetErrorsAsync(cancellationToken);
        var listState = query.Tab == QueuesRoutes.DeadTab ? QueueText.DeadState : query.State;
        var listTask = queueClient.ListMessagesAsync(
            new QueueBrowseOptions(listState, QueuesRoutes.PageSize, query.Cursor.Length > 0 ? query.Cursor : null),
            cancellationToken);
        var topicsTask = query.Tab == QueuesRoutes.TopicsTab ? db.ListTopicsAsync(cancellationToken) : null;
        var inspectTask = query.Message.Length > 0
            ? queueClient.GetMessageAsync(query.Message, cancellationToken)
            : null;

        var (loadedStats, statsError) = await statsTask switch
        {
            QueueStats loaded => (loaded, (DashboardError?)null),
            ApiFailure statsFailure => ((QueueStats?)null, DashboardErrorMapper.Map(statsFailure)),
            _ => ((QueueStats?)null, new DashboardError("Unavailable", "Queue details could not be loaded.", StatusCodes.Status502BadGateway, DashboardTones.Danger, string.Empty)),
        };
        if (loadedStats is not { } stats)
        {
            var emptyStats = new QueueStats(query.Queue, 0, 0, 0, 0, 0, null, null, null, QueueText.DefaultMaxAttempts, QueueText.DefaultVisibilitySeconds, 0, 0);
            return new QueueDetailContent(emptyStats, null, null, false, null, [], null, null, null, null, new QueueErrorsView(0, false, []), Error: statsError);
        }

        var rate = rateCache.Record(sessionId, projectId, query.Database, query.Queue, stats.Enqueued, stats.Acknowledged, now);

        var (metrics, metricsUnavailable, metricsError) = await metricsTask switch
        {
            QueueMetricsResponse m => (MapQueueMetrics(m), false, (DashboardError?)null),
            ApiFailure { StatusCode: StatusCodes.Status404NotFound or StatusCodes.Status501NotImplemented } => (null, true, (DashboardError?)null),
            ApiFailure f => (null, false, DashboardErrorMapper.Map(f)),
            _ => (null, true, (DashboardError?)null),
        };

        var (messages, nextCursor, messagesError) = await listTask switch
        {
            QueueMessagesResponse page => (page.Messages, page.NextCursor, (DashboardError?)null),
            ApiFailure f => ((IReadOnlyList<QueueMessageInfo>)[], (string?)null, DashboardErrorMapper.Map(f)),
            _ => ((IReadOnlyList<QueueMessageInfo>)[], (string?)null, (DashboardError?)null),
        };

        var errors = await errorsTask switch
        {
            QueueErrorsResponse e => await MapErrorsAsync(queueClient, e, messages, cancellationToken),
            ApiFailure { StatusCode: StatusCodes.Status404NotFound or StatusCodes.Status501NotImplemented } => new QueueErrorsView(0, false, []),
            ApiFailure f => new QueueErrorsView(0, false, [], DashboardErrorMapper.Map(f)),
            _ => new QueueErrorsView(0, false, []),
        };

        var (topics, topicsError) = topicsTask is null ? (null, null) : await topicsTask switch
        {
            TopicList list => (list.Topics, (DashboardError?)null),
            ApiFailure f => ((IReadOnlyList<QueueTopic>?)null, DashboardErrorMapper.Map(f)),
            _ => ((IReadOnlyList<QueueTopic>?)null, (DashboardError?)null),
        };

        QueueMessageInfo? inspected = null;
        string? notFoundId = null;
        if (inspectTask is not null)
        {
            switch (await inspectTask)
            {
                case QueueMessageInfo found:
                    inspected = found;
                    break;
                case ApiFailure { StatusCode: StatusCodes.Status404NotFound }:
                    notFoundId = query.Message;
                    break;
                case ApiFailure f:
                    messagesError ??= DashboardErrorMapper.Map(f);
                    break;
            }
        }

        return new QueueDetailContent(stats, rate, metrics, metricsUnavailable, metricsError, messages, nextCursor, messagesError, inspected, notFoundId, errors, Topics: topics, TopicsError: topicsError);
    }

    private static async Task<QueueErrorsView> MapErrorsAsync(
        NativeQueueClient queueClient,
        QueueErrorsResponse response,
        IReadOnlyList<QueueMessageInfo> loadedMessages,
        CancellationToken cancellationToken)
    {
        var byId = new Dictionary<string, QueueMessageInfo>(loadedMessages.Count, StringComparer.Ordinal);
        foreach (var msg in loadedMessages)
        {
            byId.TryAdd(msg.Id, msg);
        }

        var missingIds = response.Groups
            .Where(static g => string.IsNullOrWhiteSpace(g.ExampleError))
            .Select(static g => g.ExampleMessageId)
            .Where(id => id.Length > 0 && !byId.ContainsKey(id))
            .Distinct(StringComparer.Ordinal)
            .Take(5)
            .ToArray();

        if (missingIds.Length > 0)
        {
            var fetched = await Task.WhenAll(missingIds.Select(async id =>
            {
                var outcome = await queueClient.GetMessageAsync(id, cancellationToken);
                return outcome switch
                {
                    QueueMessageInfo found => found,
                    ApiFailure => (QueueMessageInfo?)null,
                    _ => (QueueMessageInfo?)null,
                };
            }));
            foreach (var msg in fetched)
            {
                if (msg is not null)
                {
                    byId.TryAdd(msg.Id, msg);
                }
            }
        }

        var groups = response.Groups.Select(g =>
        {
            var exampleText = !string.IsNullOrWhiteSpace(g.ExampleError)
                ? (string.Equals(g.ExampleError.Trim(), "max_attempts", StringComparison.OrdinalIgnoreCase)
                    ? QueueText.DeadReasonLabel(g.ExampleError)
                    : QueueText.ErrorPreview(g.ExampleError))
                : string.Empty;
            if (exampleText.Length == 0 && byId.TryGetValue(g.ExampleMessageId, out var example))
            {
                exampleText = !string.IsNullOrWhiteSpace(example.LastError)
                    ? QueueText.ErrorPreview(example.LastError)
                    : QueueText.DeadReasonLabel(example.DeadReason);
            }

            if (exampleText.Length == 0)
            {
                exampleText = QueueText.DeadReasonLabel(g.Signature);
            }

            var hasDifferentTexts = false;
            if (g.Count > 1)
            {
                var matchingTexts = new HashSet<string>(StringComparer.Ordinal);
                var matchedCount = 0;
                foreach (var msg in loadedMessages)
                {
                    if (MatchesErrorSignature(msg.LastError, msg.DeadReason, g.Signature))
                    {
                        matchedCount++;
                        var text = !string.IsNullOrWhiteSpace(msg.LastError)
                            ? QueueText.ErrorPreview(msg.LastError)
                            : QueueText.DeadReasonLabel(msg.DeadReason);
                        if (text.Length > 0)
                        {
                            matchingTexts.Add(text);
                        }
                    }
                }

                var hasPlaceholder = g.Signature.Contains("<num>", StringComparison.Ordinal)
                    || g.Signature.Contains("<ip>", StringComparison.Ordinal)
                    || g.Signature.Contains("<ts>", StringComparison.Ordinal)
                    || g.Signature.Contains("<email>", StringComparison.Ordinal)
                    || g.Signature.Contains("<id>", StringComparison.Ordinal);
                hasDifferentTexts = matchingTexts.Count > 1 || (hasPlaceholder && g.Count > matchedCount);
            }

            return new QueueErrorGroupView(g.Signature, exampleText, hasDifferentTexts, g.Count, g.FirstSeenAt, g.LastSeenAt, g.ExampleMessageId);
        }).ToList();

        return new QueueErrorsView(response.Scanned, response.Truncated, groups);
    }

    private static double?[] MapSparkline(IReadOnlyList<long>? hourly)
    {
        if (hourly is not { Count: > 0 })
        {
            return [];
        }

        var anyPositive = false;
        var result = new double?[hourly.Count];
        for (var i = 0; i < hourly.Count; i++)
        {
            var v = Math.Max(0L, hourly[i]);
            if (v > 0)
            {
                anyPositive = true;
            }

            result[i] = v;
        }

        return anyPositive ? result : [];
    }

    private static QueueMetricsView MapProjectMetrics(ProjectQueueMetricsResponse m) => new(
        m.Range,
        m.ObservedAt,
        MapTotals(m.Totals),
        MapTotals(m.PreviousTotals),
        [.. m.Series.Select(MapPoint)],
        [.. m.TopByVolume.Select(MapRanking)],
        [.. m.TopByFailures.Select(MapRanking)],
        [.. m.TopByWaitingTime.Select(MapRanking)],
        m.Coverage?.Missing.Where(static x => x.Reason != FirstPaint.PendingReason).Select(static x => x.Region).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() ?? []);

    private static QueueMetricsView MapQueueMetrics(QueueMetricsResponse m) => new(
        m.Range,
        m.ObservedAt,
        MapTotals(m.Totals),
        MapTotals(m.PreviousTotals),
        [.. m.Series.Select(MapPoint)],
        [],
        [],
        [],
        m.Coverage?.Missing.Where(static x => x.Reason != FirstPaint.PendingReason).Select(static x => x.Region).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() ?? []);

    private static QueueTotalsView MapTotals(QueueMetricTotals t) => new(
        t.Sent,
        t.Received,
        t.Acknowledged,
        t.Retried,
        t.LeasesExpired,
        t.DeadLettered,
        t.Replayed,
        t.Purged,
        t.WaitMs.P50Ms,
        t.WaitMs.P95Ms,
        t.WaitMs.P99Ms,
        t.ProcessMs.P50Ms,
        t.ProcessMs.P95Ms,
        t.ProcessMs.P99Ms);

    private static QueuePointView MapPoint(QueueMetricsSeriesPoint p) => new(
        p.BucketStart,
        p.Sent,
        p.Received,
        p.Acknowledged,
        p.Retried,
        p.LeasesExpired,
        p.DeadLettered,
        p.Ready,
        p.Delayed,
        p.InFlight,
        p.Dead,
        p.WaitMs.P95Ms,
        p.ProcessMs.P95Ms,
        p.HasGauge ?? true);

    private static QueueRankingRow MapRanking(QueueRankingItem r) => new(
        r.Database,
        r.Name,
        r.Sent,
        r.Acknowledged,
        r.Retried,
        r.LeasesExpired,
        r.DeadLettered,
        r.WaitP95Ms,
        r.ProcessP95Ms,
        r.Ready,
        r.Dead);
}
