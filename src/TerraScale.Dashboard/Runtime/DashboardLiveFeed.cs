using System.Globalization;
using System.Threading.Channels;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Runtime;

public delegate ValueTask DashboardLiveRender(DatastarWriter writer, DashboardLiveEvent? trigger, CancellationToken cancellationToken);

public sealed class DashboardLiveFeed(DashboardLiveShare share, TimeProvider timeProvider)
{
    public const string RenderedQuery = DashboardTabs.RenderedQuery;

    public const string PausedSignal = "_tsLivePaused";

    public static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(250);

    public static readonly TimeSpan MinRenderInterval = TimeSpan.FromSeconds(2);

    public static readonly TimeSpan Heartbeat = TimeSpan.FromSeconds(15);

    public string RenderMark() => share.RenderMark();

    public string? PrimeRenderMark(DashboardTabScope scope, bool includeProjectDocuments = false)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return share.Prime(scope.User.Info.Id, scope.ProjectId, includeProjectDocuments);
    }

    public static string WithRenderMark(string streamUrl, string mark) => DashboardUrls.Append(streamUrl, RenderedQuery, mark);

    public DatastarResponse Stream(
        DashboardTabScope scope,
        DashboardLiveRender render,
        Func<DashboardLiveEvent, bool>? filter = null,
        string? rendered = null,
        bool includeProjectDocuments = false)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(render);
        return DatastarResults.Stream((writer, cancellationToken) =>
            RunAsync(writer, scope.ProjectId, scope.User.Info.Id, includeProjectDocuments, render, filter, tab: true, rendered, cancellationToken));
    }

    public ValueTask FollowAsync(
        DatastarWriter writer,
        DashboardTabScope scope,
        DashboardLiveRender render,
        Func<DashboardLiveEvent, bool>? filter,
        bool includeProjectDocuments,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(render);
        return RunAsync(writer, scope.ProjectId, scope.User.Info.Id, includeProjectDocuments, render, filter, tab: false, rendered: null, cancellationToken);
    }

    public DatastarResponse Periodic(TimeSpan interval, DashboardLiveRender render, string? rendered = null)
    {
        ArgumentNullException.ThrowIfNull(render);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(interval, TimeSpan.Zero);
        return DatastarResults.Stream((writer, cancellationToken) => RunPeriodicAsync(writer, interval, render, rendered, cancellationToken));
    }

    private async ValueTask RunAsync(
        DatastarWriter writer,
        string? projectId,
        string userId,
        bool includeProjectDocuments,
        DashboardLiveRender render,
        Func<DashboardLiveEvent, bool>? filter,
        bool tab,
        string? rendered,
        CancellationToken cancellationToken)
    {
        var pending = Channel.CreateBounded<DashboardLiveEvent>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
        });
        var acquired = share.Acquire(userId, projectId, includeProjectDocuments, live =>
        {
            if (filter is null || filter(live))
            {
                pending.Writer.TryWrite(live);
            }
        });
        try
        {
            await (acquired switch
            {
                DashboardLiveLease lease => FollowLeaseAsync(writer, lease, pending.Reader, render, tab, rendered, cancellationToken),
                DashboardLiveLimitReached limit => PausedAsync(
                    writer,
                    string.Create(
                        CultureInfo.InvariantCulture,
                        $"This view is not updating live: your account already has {limit.MaxStreams} live console views open. Close console tabs you no longer need, then reload this one."),
                    render,
                    tab,
                    cancellationToken),
                DashboardLiveUnavailable => PausedAsync(
                    writer,
                    "Live updates are unavailable. Reload in a moment to try again.",
                    render,
                    tab,
                    cancellationToken),
            });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
    }

    private async ValueTask FollowLeaseAsync(
        DatastarWriter writer,
        DashboardLiveLease lease,
        ChannelReader<DashboardLiveEvent> pending,
        DashboardLiveRender render,
        bool tab,
        string? rendered,
        CancellationToken cancellationToken)
    {
        using (lease)
        {
            if (tab)
            {
                await MarkLiveAsync(writer, cancellationToken);
            }

            var renderedAt = timeProvider.GetTimestamp();
            if (!share.RenderedSince(rendered, lease))
            {
                await render(writer, null, cancellationToken);
            }

            if (tab)
            {
                await MarkRenderedAsync(writer, cancellationToken);
            }

            while (!cancellationToken.IsCancellationRequested)
            {
                using var heartbeat = new CancellationTokenSource(Heartbeat, timeProvider);
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, heartbeat.Token);
                var signalled = await WaitAsync(pending, wait.Token, cancellationToken);
                if (!signalled)
                {
                    await writer.HeartbeatAsync(cancellationToken);
                    continue;
                }

                var since = timeProvider.GetElapsedTime(renderedAt);
                await Task.Delay(since + Debounce < MinRenderInterval ? MinRenderInterval - since : Debounce, timeProvider, cancellationToken);
                DashboardLiveEvent? latest = null;
                while (pending.TryRead(out var next))
                {
                    latest = next;
                }

                renderedAt = timeProvider.GetTimestamp();
                await render(writer, latest, cancellationToken);
            }
        }
    }

    private async ValueTask PausedAsync(
        DatastarWriter writer,
        string message,
        DashboardLiveRender render,
        bool tab,
        CancellationToken cancellationToken)
    {
        await render(writer, null, cancellationToken);
        if (tab)
        {
            await MarkRenderedAsync(writer, cancellationToken);
        }

        await writer.PatchSignalsAsync(PausedSignals, cancellationToken: cancellationToken);
        await DashboardResponses.PatchToastAsync(
            writer,
            DashboardTones.Warn,
            message,
            "Live updates paused",
            cancellationToken);
        while (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(Heartbeat, timeProvider, cancellationToken);
            await writer.HeartbeatAsync(cancellationToken);
        }
    }

    private async ValueTask RunPeriodicAsync(
        DatastarWriter writer,
        TimeSpan interval,
        DashboardLiveRender render,
        string? rendered,
        CancellationToken cancellationToken)
    {
        try
        {
            await MarkLiveAsync(writer, cancellationToken);
            if (!share.RenderedRecently(rendered, interval, out _))
            {
                await render(writer, null, cancellationToken);
            }
            await MarkRenderedAsync(writer, cancellationToken);
            using var timer = new PeriodicTimer(interval, timeProvider);
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                await render(writer, null, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
    }

    public static ValueTask MarkLiveAsync(DatastarWriter writer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(writer);
        return writer.PatchSignalsAsync(LiveSignals, cancellationToken: cancellationToken);
    }

    public static ValueTask MarkRenderedAsync(DatastarWriter writer, CancellationToken cancellationToken) =>
        DashboardResponses.TabLoadedAsync(writer, cancellationToken);

    private static readonly string LiveSignals = $"{{\"{DashboardTabs.LiveSignal}\":true,\"{PausedSignal}\":false}}";

    private static readonly string PausedSignals = $"{{\"{DashboardTabs.LiveSignal}\":false,\"{PausedSignal}\":true}}";

    private static async ValueTask<bool> WaitAsync(ChannelReader<DashboardLiveEvent> reader, CancellationToken wait, CancellationToken request)
    {
        try
        {
            return await reader.WaitToReadAsync(wait);
        }
        catch (OperationCanceledException) when (!request.IsCancellationRequested)
        {
            return false;
        }
    }
}
