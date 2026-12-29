using TerraScale.Hosting;

namespace TerraScale.Server.Features.Hosting.Observe.CustomMetrics;

internal static class CustomMetricsMerge
{
    public static AppCustomMetricsResponse Merge(
        AppKey key,
        CustomMetricsWindow window,
        IReadOnlyList<CustomMetricsPartialResponse> partials,
        IReadOnlyList<KeyValuePair<string, string>> tagFilters,
        AppCustomMetricsCoverage coverage)
    {
        var merged = new Dictionary<CustomMetricSeriesKey, Dictionary<long, CustomMetricTotals>>();

        for (var p = 0; p < partials.Count; p++)
        {
            var partial = partials[p];
            for (var s = 0; s < partial.Series.Count; s++)
            {
                var item = partial.Series[s];
                if (!CustomMetricKindCodec.TryParse(item.Kind, out var kind))
                {
                    continue;
                }

                var tags = CustomMetricValidation.DecodeTagsKey(item.TagsKey);
                if (tagFilters.Count > 0 && !CustomMetricValidation.MatchesTagFilters(tags, tagFilters))
                {
                    continue;
                }

                var seriesKey = new CustomMetricSeriesKey(item.Name, kind, item.TagsKey);
                if (!merged.TryGetValue(seriesKey, out var buckets))
                {
                    merged[seriesKey] = buckets = [];
                }

                for (var b = 0; b < item.Buckets.Count; b++)
                {
                    var bucket = item.Buckets[b];
                    if (bucket.Bucket < window.StartEpoch || bucket.Bucket >= window.EndEpoch)
                    {
                        continue;
                    }

                    var floored = window.Floor(bucket.Bucket);
                    if (!buckets.TryGetValue(floored, out var target))
                    {
                        buckets[floored] = target = new CustomMetricTotals();
                    }

                    target.MergeFrom(CustomMetricTotals.FromPartialBucket(bucket, kind), kind);
                }
            }
        }

        var groupsByMetric = new Dictionary<(string Name, CustomMetricKind Kind), List<AppCustomMetricSeries>>();
        var pointCount = (int)Math.Max(0, (window.EndEpoch - window.StartEpoch) / window.StepSeconds);

        foreach (var (seriesKey, buckets) in merged)
        {
            var overall = new CustomMetricTotals();
            var points = new List<AppCustomMetricPoint>(pointCount);
            for (var epoch = window.StartEpoch; epoch < window.EndEpoch; epoch += window.StepSeconds)
            {
                if (buckets.TryGetValue(epoch, out var bucketTotals))
                {
                    overall.MergeFrom(bucketTotals, seriesKey.Kind);
                    points.Add(bucketTotals.ToApiPoint(epoch, seriesKey.Kind));
                }
                else
                {
                    points.Add(new AppCustomMetricPoint(
                        DateTimeOffset.FromUnixTimeSeconds(epoch),
                        0, 0, 0, 0, 0, 0, 0, 0, 0, 0));
                }
            }

            var tags = CustomMetricValidation.DecodeTagsKey(seriesKey.TagsKey);
            var seriesView = new AppCustomMetricSeries(tags, overall.ToApiTotals(seriesKey.Kind), points);
            var groupKey = (seriesKey.Name, seriesKey.Kind);
            if (!groupsByMetric.TryGetValue(groupKey, out var list))
            {
                groupsByMetric[groupKey] = list = [];
            }

            list.Add(seriesView);
        }

        var metrics = new List<AppCustomMetricGroup>(groupsByMetric.Count);
        foreach (var ((name, kind), seriesList) in groupsByMetric)
        {
            seriesList.Sort(static (a, b) => CompareTags(a.Tags, b.Tags));
            metrics.Add(new AppCustomMetricGroup(name, CustomMetricKindCodec.ToWire(kind), seriesList));
        }

        metrics.Sort(static (a, b) =>
        {
            var cmp = string.CompareOrdinal(a.Name, b.Name);
            return cmp != 0 ? cmp : string.CompareOrdinal(a.Kind, b.Kind);
        });

        return new AppCustomMetricsResponse(
            key.ProjectId,
            key.Name,
            window.Range,
            DateTimeOffset.FromUnixTimeSeconds(window.StartEpoch),
            DateTimeOffset.FromUnixTimeSeconds(window.EndEpoch),
            window.StepSeconds,
            metrics,
            coverage);
    }

    private static int CompareTags(
        IReadOnlyDictionary<string, string> a,
        IReadOnlyDictionary<string, string> b)
    {
        var cmp = a.Count.CompareTo(b.Count);
        if (cmp != 0)
        {
            return cmp;
        }

        var keysA = a.Keys.OrderBy(static k => k, StringComparer.Ordinal).ToArray();
        var keysB = b.Keys.OrderBy(static k => k, StringComparer.Ordinal).ToArray();
        for (var i = 0; i < keysA.Length; i++)
        {
            cmp = string.CompareOrdinal(keysA[i], keysB[i]);
            if (cmp != 0)
            {
                return cmp;
            }

            cmp = string.CompareOrdinal(a[keysA[i]], b[keysB[i]]);
            if (cmp != 0)
            {
                return cmp;
            }
        }

        return 0;
    }
}
