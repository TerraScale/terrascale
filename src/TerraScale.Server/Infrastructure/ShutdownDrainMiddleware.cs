namespace TerraScale.Server.Infrastructure;

public sealed class ShutdownDrainMiddleware(RequestDelegate next, IHostApplicationLifetime lifetime, TimeProvider timeProvider)
{
    public static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(8);

    private readonly CancellationTokenSource _drain = CreateDrain(lifetime, timeProvider);

    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (_drain.IsCancellationRequested)
        {
            context.Abort();
            return Task.CompletedTask;
        }

        var task = next(context);
        return task.IsCompleted ? task : AwaitWithDrainAsync(context, task);
    }

    private async Task AwaitWithDrainAsync(HttpContext context, Task pending)
    {
        using var registration = _drain.Token.UnsafeRegister(Abort, context);
        await pending;
    }

    private static void Abort(object? state)
    {
        if (state is HttpContext context)
        {
            context.Abort();
        }
    }

    private static CancellationTokenSource CreateDrain(IHostApplicationLifetime lifetime, TimeProvider timeProvider)
    {
        var drain = new CancellationTokenSource();
        _ = lifetime.ApplicationStopping.Register(StartDrain, (drain, timeProvider));
        return drain;
    }

    private static void StartDrain(object? state)
    {
        var (drain, timeProvider) = ((CancellationTokenSource, TimeProvider))state!;
        var deadline = new CancellationTokenSource(DrainTimeout, timeProvider);
        _ = deadline.Token.Register(Cancel, drain);
    }

    private static void Cancel(object? state)
    {
        if (state is CancellationTokenSource drain)
        {
            drain.Cancel();
        }
    }
}
