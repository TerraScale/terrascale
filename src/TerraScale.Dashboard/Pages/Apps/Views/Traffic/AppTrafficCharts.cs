using TerraScale.Dashboard.Runtime;

namespace TerraScale.Dashboard.Pages.Apps.Views.Traffic;

public sealed record AppTrafficChartData(
    IReadOnlyList<string> Labels,
    IReadOnlyList<string> Times,
    IReadOnlyList<ChartSeries> Requests,
    IReadOnlyList<ChartSeries> ErrorsByKind,
    IReadOnlyList<BreakdownBarItem> ErrorBreakdown,
    IReadOnlyList<ChartSeries> Latency,
    IReadOnlyList<ChartSeries> ProcessorTime,
    IReadOnlyList<ChartSeries> Bytes,
    IReadOnlyList<ChartSeries> Connections,
    IReadOnlyList<ChartSeries> BackgroundRuns,
    long PeakRequests,
    string PeakTime,
    bool HasLatencySamples,
    bool HasAnyLatency);

public static class AppTrafficCharts
{
    public static AppTrafficChartData Build(AppMetricsResponse metrics)
    {
        var series = metrics.Series;
        var count = series.Count;
        var labels = new string[count];
        var times = new string[count];

        var requests = new double[count];
        var errClient = new double[count];
        var errServer = new double[count];
        var errTimeout = new double[count];
        var errLimit = new double[count];
        var errFault = new double[count];
        var errOther = new double[count];

        var p50 = new double[count];
        var p95 = new double[count];
        var p99 = new double[count];
        var cpu = new double[count];
        var bytesIn = new double[count];
        var bytesOut = new double[count];
        var streams = new double[count];
        var sockets = new double[count];
        var bgOk = new double[count];
        var bgFail = new double[count];

        var peakRequests = 0L;
        var peakTime = string.Empty;
        var hasLatency = false;
        var anyLatencySamples = false;

        for (var i = 0; i < count; i++)
        {
            var pt = series[i];
            labels[i] = AppDisplayFormat.ShortClock(pt.BucketStart, metrics.Range);
            times[i] = AppDisplayFormat.Exact(pt.BucketStart);
            requests[i] = pt.Requests;
            if (pt.Requests > peakRequests)
            {
                peakRequests = pt.Requests;
                peakTime = times[i];
            }

            errClient[i] = pt.ErrorsByKind.Client;
            errServer[i] = pt.ErrorsByKind.Server;
            errTimeout[i] = pt.ErrorsByKind.Timeout;
            errLimit[i] = pt.ErrorsByKind.Limit;
            errFault[i] = pt.ErrorsByKind.Fault;
            errOther[i] = pt.ErrorsByKind.Other;

            if (pt.LatencySamples > 0)
            {
                anyLatencySamples = true;
            }

            if (pt.LatencySamples >= AppTrafficRoutes.MinLatencySamples)
            {
                hasLatency = true;
                p50[i] = pt.P50Ms;
                p95[i] = pt.P95Ms;
                p99[i] = pt.P99Ms;
            }
            else
            {
                p50[i] = double.NaN;
                p95[i] = double.NaN;
                p99[i] = double.NaN;
            }

            if (pt.Requests > 0)
            {
                cpu[i] = pt.ProcessorMs;
                bytesIn[i] = pt.BytesIn;
                bytesOut[i] = pt.BytesOut;
            }
            else
            {
                cpu[i] = double.NaN;
                bytesIn[i] = double.NaN;
                bytesOut[i] = double.NaN;
            }

            streams[i] = pt.PeakActiveStreams;
            sockets[i] = pt.PeakActiveSockets;

            var ok = Math.Max(0L, pt.BackgroundRuns - pt.BackgroundFailures);
            bgOk[i] = ok;
            bgFail[i] = pt.BackgroundFailures;
        }

        var totals = metrics.Totals.ErrorsByKind;
        var errorTotal = Math.Max(1L, metrics.Totals.Errors);
        IReadOnlyList<BreakdownBarItem> errorBreakdown = metrics.Totals.Errors == 0
            ? []
            :
            [
                Item("Client (4xx)", totals.Client, errorTotal, DashboardTones.Warn),
                Item("Server (5xx)", totals.Server, errorTotal, DashboardTones.Danger),
                Item("Timeout", totals.Timeout, errorTotal, "teal"),
                Item("Limit", totals.Limit, errorTotal, "sky"),
                Item("Fault", totals.Fault, errorTotal, "slate"),
                Item("Other", totals.Other, errorTotal, DashboardTones.Muted),
            ];

        return new AppTrafficChartData(
            labels,
            times,
            [new ChartSeries("Requests", requests, DashboardTones.Accent)],
            [
                new ChartSeries("Client (4xx)", errClient, DashboardTones.Warn),
                new ChartSeries("Server (5xx)", errServer, DashboardTones.Danger),
                new ChartSeries("Timeout", errTimeout, "teal"),
                new ChartSeries("Limit", errLimit, "sky"),
                new ChartSeries("Fault", errFault, "slate"),
                new ChartSeries("Other", errOther, DashboardTones.Muted),
            ],
            errorBreakdown,
            [
                new ChartSeries("p50", p50, "emerald"),
                new ChartSeries("p95", p95, "sky"),
                new ChartSeries("p99", p99, "slate"),
            ],
            [new ChartSeries("Processor time", cpu, "teal")],
            [
                new ChartSeries("Received", bytesIn, "sky"),
                new ChartSeries("Sent", bytesOut, DashboardTones.Accent),
            ],
            [
                new ChartSeries("Peak streams", streams, "emerald"),
                new ChartSeries("Peak sockets", sockets, "sky"),
            ],
            [
                new ChartSeries("Succeeded", bgOk, "emerald"),
                new ChartSeries("Failed", bgFail, DashboardTones.Danger),
            ],
            peakRequests,
            peakTime,
            hasLatency,
            anyLatencySamples);
    }

    public static string LatencyGapMessage(long samples) => samples switch
    {
        0 => "No timed requests in this range",
        < AppTrafficRoutes.MinLatencySamples => $"Only {DashboardFormat.Count(samples)} timed {(samples == 1 ? "request" : "requests")} (need {AppTrafficRoutes.MinLatencySamples} for percentiles)",
        _ => "Percentiles appear for buckets with 20 or more requests",
    };

    private static BreakdownBarItem Item(string label, long count, long total, string tone)
    {
        var share = Math.Clamp((double)count / total * 100d, 0d, 100d);
        return new BreakdownBarItem(label, DashboardFormat.Count(count), share, DashboardFormat.Percent(share / 100d), tone);
    }
}
