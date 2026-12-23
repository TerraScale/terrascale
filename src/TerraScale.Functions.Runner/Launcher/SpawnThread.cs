using System.Collections.Concurrent;

namespace TerraScale.Functions.Runner.Launcher;

internal sealed class SpawnThread : IDisposable
{
    private readonly BlockingCollection<(Func<SpawnResult> Start, TaskCompletionSource<SpawnResult> Done)> queue = [];
    private readonly Thread thread;

    public SpawnThread()
    {
        thread = new Thread(Loop) { IsBackground = true, Name = "runner spawner" };
        thread.Start();
    }

    public Task<SpawnResult> StartAsync(Func<SpawnResult> start)
    {
        var done = new TaskCompletionSource<SpawnResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!queue.TryAdd((start, done)))
        {
            done.SetResult(new SpawnFailed("the launcher is stopping"));
        }

        return done.Task;
    }

    public void Dispose()
    {
        queue.CompleteAdding();
        _ = thread.Join(TimeSpan.FromSeconds(2));
        queue.Dispose();
    }

    private void Loop()
    {
        foreach (var (start, done) in queue.GetConsumingEnumerable())
        {
            try
            {
                done.SetResult(start());
            }
            catch (InvalidOperationException error)
            {
                done.SetResult(new SpawnFailed(error.Message));
            }
        }
    }
}
