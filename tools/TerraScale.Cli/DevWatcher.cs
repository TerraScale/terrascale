namespace TerraScale.Cli;

internal static class DevWatcher
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(200);

    internal static async Task WatchAsync(string directory, bool rebuildFirst, Func<CancellationToken, Task<bool>> rebuild, CancellationToken ct)
    {
        var root = Path.GetFullPath(directory);
        try
        {
            ct.ThrowIfCancellationRequested();
            var previous = AppSources.Scan(root, ct);
            var pending = rebuildFirst;
            using var timer = new PeriodicTimer(Interval, TimeProvider.System);
            while (await timer.WaitForNextTickAsync(ct))
            {
                var current = AppSources.Scan(root, ct);
                if (current is null)
                {
                    continue;
                }

                var changed = previous is not null && !current.SetEquals(previous);
                previous = current;
                var needsRebuild = false;
                if (pending && !changed)
                {
                    ct.ThrowIfCancellationRequested();
                    needsRebuild = await rebuild(ct);
                }

                pending = changed || needsRebuild;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }
}
