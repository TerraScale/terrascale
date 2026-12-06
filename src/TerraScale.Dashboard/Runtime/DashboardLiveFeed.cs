using System.Threading.Channels;
using TerraScale.Endpoints.Datastar;

namespace TerraScale.Dashboard.Runtime;

public delegate ValueTask DashboardLiveRender(DatastarWriter writer, DashboardLiveEvent? trigger, CancellationToken cancellationToken);

public sealed class DashboardLiveFeed(IDashboardLiveSource source, TimeProvider timeProvider)
{
    public static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(250);

    public static readonly TimeSpan Heartbeat = TimeSpan.FromSeconds(15);

    public DatastarResponse Stream(DashboardTabScope scope, DashboardLiveRender render, Func<DashboardLiveEvent, bool>? filter = null)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(render);
        return DatastarResults.Stream((writer, cancellationToken) => RunAsync(writer, scope.ProjectId, scope.User.Info.Id, render, filter, true, cancellationToken));
    }

    public ValueTask FollowAsync(
        DatastarWriter writer,
        DashboardTabScope scope,
        DashboardLiveRender render,
        Func<DashboardLiveEvent, bool>? filter,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(render);
        return RunAsync(writer, scope.ProjectId, scope.User.Info.Id, render, filter, false, cancellationToken);
    }

    public DatastarResponse Periodic(TimeSpan interval, DashboardLiveRender render)
    {
        ArgumentNullException.ThrowIfNull(render);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(interval, TimeSpan.Zero);
        return DatastarResults.Stream((writer, cancellationToken) => RunPeriodicAsync(writer, interval, render, cancellationToken));
    }

    private async ValueTask RunAsync(
        DatastarWriter writer,
        string? projectId,
        string userId,
        DashboardLiveRender render,
        Func<DashboardLiveEvent, bool>? filter,
        bool tab,
        CancellationToken cancellationToken)
    {
        var pending = Channel.CreateBounded<DashboardLiveEvent>(new BoundedChannelOptions(1)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false,
        });
        using var subscription = source.Subscribe(projectId, userId, live =>
        {
            if (filter is null || filter(live))
            {
                pending.Writer.TryWrite(live);
            }
        });
        try
        {
            if (tab)
            {
                await MarkLiveAsync(writer, cancellationToken);
            }

            await render(writer, null, cancellationToken);
            if (tab)
            {
                await MarkRenderedAsync(writer, cancellationToken);
            }

            while (!cancellationToken.IsCancellationRequested)
            {
                using var heartbeat = new CancellationTokenSource(Heartbeat, timeProvider);
                using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, heartbeat.Token);
                var signalled = await WaitAsync(pending.Reader, wait.Token, cancellationToken);
                if (!signalled)
                {
                    await writer.HeartbeatAsync(cancellationToken);
                    continue;
                }

                await Task.Delay(Debounce, timeProvider, cancellationToken);
                DashboardLiveEvent? latest = null;
                while (pending.Reader.TryRead(out var next))
                {
                    latest = next;
                }

                await render(writer, latest, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
    }

    private async ValueTask RunPeriodicAsync(
        DatastarWriter writer,
        TimeSpan interval,
        DashboardLiveRender render,
        CancellationToken cancellationToken)
    {
        try
        {
            await MarkLiveAsync(writer, cancellationToken);
            await render(writer, null, cancellationToken);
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

    public static ValueTask MarkRenderedAsync(DatastarWriter writer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(writer);
        return writer.PatchSignalsAsync(RenderedSignals, cancellationToken: cancellationToken);
    }

    private static readonly string LiveSignals = $"{{\"{DashboardTabs.LiveSignal}\":true}}";

    private static readonly string RenderedSignals = $"{{\"{DashboardTabs.LoadingSignal}\":false}}";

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
