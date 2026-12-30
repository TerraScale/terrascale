using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Observe.Analytics;

internal static class AppAnalyticsMerge
{
    public static AppAnalyticsResponse Merge(
        AppKey key,
        AppAnalyticsWindow window,
        IReadOnlyList<AppAnalyticsPartialResponse> partials,
        AppAnalyticsCoverage coverage,
        int topLimit = AppAnalyticsConfig.DefaultTopItemsLimit)
    {
        var days = new SortedDictionary<string, AppAnalyticsLocalDayBucket>(StringComparer.Ordinal);
        var dims = new Dictionary<(string Kind, string Key), AppAnalyticsLocalDimBucket>();
        var events = new Dictionary<string, AppAnalyticsLocalEventBucket>(StringComparer.Ordinal);

        var totalVisitors = new AppHyperLogLog(AppHyperLogLog.AppPrecision);
        var totalLcp = new AppVitalHistogram(AppVitalHistogram.LcpMaxValue);
        var totalInp = new AppVitalHistogram(AppVitalHistogram.InpMaxValue);
        var totalCls = new AppVitalHistogram(AppVitalHistogram.ClsMaxValue);
        long totalPageViews = 0;
        long totalVisits = 0;
        long totalBounces = 0;
        long totalTimeSumMs = 0;
        long totalTimeSamples = 0;
        long totalEvents = 0;

        for (var p = 0; p < partials.Count; p++)
        {
            var partial = partials[p];
            for (var i = 0; i < partial.Days.Count; i++)
            {
                var d = partial.Days[i];
                if (!days.TryGetValue(d.Day, out var target))
                {
                    target = new AppAnalyticsLocalDayBucket();
                    days[d.Day] = target;
                }

                target.PageViews += d.PageViews;
                target.Visits += d.Visits;
                target.Bounces += d.Bounces;
                target.TimeSumMs += d.TimeSumMs;
                target.TimeSamples += d.TimeSamples;
                target.Events += d.Events;
                target.Visitors.MergeEncoded(d.VisitorHll);
                target.Lcp.MergeEncoded(d.LcpHist);
                target.Inp.MergeEncoded(d.InpHist);
                target.Cls.MergeEncoded(d.ClsHist);
            }

            for (var i = 0; i < partial.Dimensions.Count; i++)
            {
                var dim = partial.Dimensions[i];
                var fullKey = (dim.Kind, dim.Key);
                if (!dims.TryGetValue(fullKey, out var target))
                {
                    target = new AppAnalyticsLocalDimBucket();
                    dims[fullKey] = target;
                }

                target.Count += dim.Count;
                target.Visits += dim.Visits;
                target.TimeSumMs += dim.TimeSumMs;
                target.TimeSamples += dim.TimeSamples;
                target.Visitors.MergeEncoded(dim.VisitorHll);
            }

            for (var i = 0; i < partial.Events.Count; i++)
            {
                var ev = partial.Events[i];
                if (!events.TryGetValue(ev.Name, out var target))
                {
                    target = new AppAnalyticsLocalEventBucket();
                    events[ev.Name] = target;
                }

                target.Count += ev.Count;
                target.Visitors.MergeEncoded(ev.VisitorHll);
            }

            for (var i = 0; i < partial.EventProperties.Count; i++)
            {
                var prop = partial.EventProperties[i];
                if (!events.TryGetValue(prop.EventName, out var target))
                {
                    target = new AppAnalyticsLocalEventBucket();
                    events[prop.EventName] = target;
                }

                var propPair = (prop.PropKey, prop.PropValue);
                target.Properties[propPair] = target.Properties.TryGetValue(propPair, out var existing)
                    ? existing + prop.Count
                    : prop.Count;
            }
        }

        var series = new List<AppAnalyticsPoint>(days.Count);
        foreach (var (day, bucket) in days)
        {
            var dayVisitors = bucket.Visitors.Estimate();
            var dayVisits = Math.Max(0, bucket.Visits);
            var dayBounces = Math.Clamp(bucket.Bounces, 0, dayVisits);
            var bounceRate = dayVisits > 0 ? Math.Round((double)dayBounces / dayVisits, 4) : 0.0;
            var avgTime = bucket.TimeSamples > 0 ? Math.Round((double)bucket.TimeSumMs / bucket.TimeSamples, 1) : 0.0;

            series.Add(new AppAnalyticsPoint(
                day,
                bucket.PageViews,
                dayVisitors,
                dayVisits,
                dayBounces,
                bounceRate,
                avgTime,
                bucket.Events));

            totalPageViews += bucket.PageViews;
            totalVisits += dayVisits;
            totalBounces += dayBounces;
            totalTimeSumMs += bucket.TimeSumMs;
            totalTimeSamples += bucket.TimeSamples;
            totalEvents += bucket.Events;
            if (days.Count == 1)
            {
                totalVisitors.MergeFrom(bucket.Visitors);
            }
            totalLcp.MergeFrom(bucket.Lcp);
            totalInp.MergeFrom(bucket.Inp);
            totalCls.MergeFrom(bucket.Cls);
        }

        var sumDailyVisitors = 0L;
        for (var i = 0; i < series.Count; i++)
        {
            sumDailyVisitors += series[i].Visitors;
        }

        var visitorTotal = days.Count <= 1 ? totalVisitors.Estimate() : sumDailyVisitors;
        var lcpP75 = totalLcp.Percentile(0.75);
        var inpP75 = totalInp.Percentile(0.75);
        var clsP75 = totalCls.Percentile(0.75);

        var totals = new AppAnalyticsTotals(
            totalPageViews,
            visitorTotal,
            totalVisits,
            totalBounces,
            totalVisits > 0 ? Math.Round((double)totalBounces / totalVisits, 4) : 0.0,
            totalTimeSamples > 0 ? Math.Round((double)totalTimeSumMs / totalTimeSamples, 1) : 0.0,
            totalTimeSamples,
            totalEvents,
            lcpP75,
            inpP75,
            clsP75,
            totalLcp.TotalSamples,
            totalInp.TotalSamples,
            totalCls.TotalSamples);

        var webVitals = new AppAnalyticsWebVitals(
            new AppAnalyticsVitalValue(lcpP75, totalLcp.TotalSamples),
            new AppAnalyticsVitalValue(inpP75, totalInp.TotalSamples),
            new AppAnalyticsVitalValue(clsP75, totalCls.TotalSamples));

        return new AppAnalyticsResponse(
            key.ProjectId,
            key.Name,
            window.Range,
            window.StartDay,
            window.EndDay,
            AppAnalyticsConfig.VisitorNoteText,
            AppAnalyticsPrivacy.BotMethodDescription,
            totals,
            series,
            BuildTopPages(dims, topLimit),
            BuildReferrers(dims, topLimit),
            BuildCampaigns(dims, topLimit),
            BuildCountries(dims, topLimit),
            BuildDevices(dims),
            webVitals,
            BuildEvents(events, topLimit),
            coverage);
    }

    private static AppAnalyticsPageRow[] BuildTopPages(
        Dictionary<(string Kind, string Key), AppAnalyticsLocalDimBucket> dims,
        int limit) =>
        dims.Where(static kv => kv.Key.Kind == AppAnalyticsDimKinds.Page)
            .OrderByDescending(static kv => kv.Value.Count)
            .ThenBy(static kv => kv.Key.Key, StringComparer.Ordinal)
            .Take(limit)
            .Select(static kv => new AppAnalyticsPageRow(
                kv.Key.Key,
                kv.Value.Count,
                kv.Value.Visitors.Estimate(),
                kv.Value.TimeSamples > 0 ? Math.Round((double)kv.Value.TimeSumMs / kv.Value.TimeSamples, 1) : 0.0))
            .ToArray();

    private static AppAnalyticsReferrerRow[] BuildReferrers(
        Dictionary<(string Kind, string Key), AppAnalyticsLocalDimBucket> dims,
        int limit) =>
        dims.Where(static kv => kv.Key.Kind == AppAnalyticsDimKinds.Referrer)
            .OrderByDescending(static kv => kv.Value.Visits)
            .ThenBy(static kv => kv.Key.Key, StringComparer.Ordinal)
            .Take(limit)
            .Select(static kv => new AppAnalyticsReferrerRow(kv.Key.Key, kv.Value.Visits, kv.Value.Visitors.Estimate()))
            .ToArray();

    private static AppAnalyticsCampaignRow[] BuildCampaigns(
        Dictionary<(string Kind, string Key), AppAnalyticsLocalDimBucket> dims,
        int limit) =>
        dims.Where(static kv => kv.Key.Kind == AppAnalyticsDimKinds.Campaign)
            .OrderByDescending(static kv => kv.Value.Visits)
            .ThenBy(static kv => kv.Key.Key, StringComparer.Ordinal)
            .Take(limit)
            .Select(static kv =>
            {
                var p = AppAnalyticsCampaignParts.Decode(kv.Key.Key);
                return new AppAnalyticsCampaignRow(p.Source, p.Medium, p.Campaign, p.Term, p.Content, kv.Value.Visits, kv.Value.Visitors.Estimate());
            })
            .ToArray();

    private static AppAnalyticsCountryRow[] BuildCountries(
        Dictionary<(string Kind, string Key), AppAnalyticsLocalDimBucket> dims,
        int limit) =>
        dims.Where(static kv => kv.Key.Kind == AppAnalyticsDimKinds.Country)
            .OrderByDescending(static kv => kv.Value.Visits)
            .ThenBy(static kv => kv.Key.Key, StringComparer.Ordinal)
            .Take(limit)
            .Select(static kv => new AppAnalyticsCountryRow(kv.Key.Key, kv.Value.Visits, kv.Value.Visitors.Estimate()))
            .ToArray();

    private static AppAnalyticsDeviceRow[] BuildDevices(
        Dictionary<(string Kind, string Key), AppAnalyticsLocalDimBucket> dims) =>
        dims.Where(static kv => kv.Key.Kind == AppAnalyticsDimKinds.Device)
            .OrderByDescending(static kv => kv.Value.Visits)
            .ThenBy(static kv => kv.Key.Key, StringComparer.Ordinal)
            .Select(static kv => new AppAnalyticsDeviceRow(kv.Key.Key, kv.Value.Visits, kv.Value.Visitors.Estimate()))
            .ToArray();

    private static AppAnalyticsEventRow[] BuildEvents(
        Dictionary<string, AppAnalyticsLocalEventBucket> events,
        int limit) =>
        events.OrderByDescending(static kv => kv.Value.Count)
            .ThenBy(static kv => kv.Key, StringComparer.Ordinal)
            .Take(limit)
            .Select(static kv =>
            {
                var propRows = kv.Value.Properties
                    .GroupBy(static p => p.Key.Key, StringComparer.Ordinal)
                    .OrderBy(static g => g.Key, StringComparer.Ordinal)
                    .Take(AppAnalyticsConfig.MaxPropKeysPerEvent)
                    .Select(static g => new AppAnalyticsPropRow(
                        g.Key,
                        g.OrderByDescending(static p => p.Value)
                            .ThenBy(static p => p.Key.Value, StringComparer.Ordinal)
                            .Take(AppAnalyticsConfig.MaxPropValuesPerKey)
                            .Select(static p => new AppAnalyticsPropValueRow(p.Key.Value, p.Value))
                            .ToArray()))
                    .ToArray();
                return new AppAnalyticsEventRow(kv.Key, kv.Value.Count, kv.Value.Visitors.Estimate(), propRows);
            })
            .ToArray();
}
