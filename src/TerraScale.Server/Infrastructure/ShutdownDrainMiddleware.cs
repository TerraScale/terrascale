namespace TerraScale.Server.Infrastructure;

public sealed class ShutdownDrainMiddleware(RequestDelegate next, IHostApplicationLifetime lifetime, TimeProvider timeProvider)
{
    public static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(8);

    private const int ShardCount = 64;
    private const int ShardMask = ShardCount - 1;

    private readonly DrainState _state = CreateDrain(lifetime, timeProvider);

    public Task InvokeAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (_state.Drained)
        {
            context.Abort();
            return Task.CompletedTask;
        }

        if (!_state.Stopping)
        {
            return next(context);
        }

        var task = next(context);
        return task.IsCompleted ? task : AwaitWithDrainAsync(context, task);
    }

    private async Task AwaitWithDrainAsync(HttpContext context, Task pending)
    {
        var shard = _state.Shards[Environment.CurrentManagedThreadId & ShardMask];
        using var registration = shard.Token.UnsafeRegister(Abort, context);
        await pending;
    }

    private static void Abort(object? state)
    {
        if (state is HttpContext context)
        {
            context.Abort();
        }
    }

    private static DrainState CreateDrain(IHostApplicationLifetime lifetime, TimeProvider timeProvider)
    {
        var state = new DrainState(timeProvider);
        _ = lifetime.ApplicationStopping.Register(StartDrain, state);
        return state;
    }

    private static void StartDrain(object? state)
    {
        if (state is DrainState drain)
        {
            drain.MarkStopping();
            var deadline = new CancellationTokenSource(DrainTimeout, drain.TimeProvider);
            _ = deadline.Token.Register(Cancel, drain);
        }
    }

    private static void Cancel(object? state)
    {
        if (state is DrainState drain)
        {
            drain.CancelAll();
        }
    }

    private sealed class DrainState
    {
        private volatile bool _stopping;
        private volatile bool _drained;

        public DrainState(TimeProvider timeProvider)
        {
            TimeProvider = timeProvider;
            Shards = new CancellationTokenSource[ShardCount];
            for (var i = 0; i < ShardCount; i++)
            {
                Shards[i] = new CancellationTokenSource();
            }
        }

        public TimeProvider TimeProvider { get; }

        public CancellationTokenSource[] Shards { get; }

        public bool Stopping => _stopping;

        public bool Drained => _drained;

        public void MarkStopping() => _stopping = true;

        public void CancelAll()
        {
            _stopping = true;
            _drained = true;
            for (var i = 0; i < Shards.Length; i++)
            {
                Shards[i].Cancel();
            }
        }
    }
}
