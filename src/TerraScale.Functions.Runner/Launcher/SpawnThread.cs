using System.Collections.Concurrent;

namespace TerraScale.Functions.Runner.Launcher;

internal sealed class SpawnThread : IDisposable
{
    private readonly BlockingCollection<(Func<SpawnResult> Start, TaskCompletionSource<SpawnResult> Done)> queue = [];
    private readonly Thread thread;

    private readonly Func<string?> prepare;
    private readonly TaskCompletionSource<string?> prepared = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public SpawnThread(Func<string?> prepare)
    {
        this.prepare = prepare;
        thread = new Thread(Loop) { IsBackground = true, Name = "runner spawner" };
        thread.Start();
    }

    public Task<string?> Prepared => prepared.Task;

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
        var problem = prepare();
        _ = prepared.TrySetResult(problem);
        foreach (var (start, done) in queue.GetConsumingEnumerable())
        {
            if (problem is not null)
            {
                done.SetResult(new SpawnFailed(problem));
                continue;
            }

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
