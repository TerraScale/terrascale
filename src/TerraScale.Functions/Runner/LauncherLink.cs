using System.Collections.Concurrent;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using TerraScale.Functions.Protocol;
using TerraScale.Functions.Runtime;

namespace TerraScale.Functions.Runner;

public sealed partial class LauncherLink(string? socketPath, string? socketProblem, Func<string?> launcherProblem, bool production, TimeProvider time, ILogger<LauncherLink> logger) : IAsyncDisposable
{
    private static readonly TimeSpan MinimumBackoff = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan MaximumBackoff = TimeSpan.FromSeconds(5);

    private readonly ConcurrentDictionary<uint, RemoteRunner> runners = new();
    private readonly ConcurrentDictionary<long, TaskCompletionSource<Frame?>> pending = new();
    private readonly CancellationTokenSource stopping = new();
    private FrameChannel? channel;
    private long nextRequest;
    private long generation;
    private long retired;
    private string? lastRetireReason;
    private Task? loop;

    public bool Connected => channel is not null;

    public long Generation => Interlocked.Read(ref generation);

    public string? Problem { get; private set; } = "the functions launcher has not connected yet";

    public StatusMessage? LastStatus { get; private set; }

    public DateTimeOffset? LastStatusAt { get; private set; }

    public long RetiredRunners => Interlocked.Read(ref retired);

    public string? LastRetireReason => Volatile.Read(ref lastRetireReason);

    public void Start() => loop ??= Task.Run(() => RunAsync(stopping.Token));

    public async ValueTask DisposeAsync()
    {
        await stopping.CancelAsync().ConfigureAwait(false);
        if (loop is not null)
        {
            try
            {
                await loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }

        channel?.Dispose();
        stopping.Dispose();
    }

    public async ValueTask<bool> SendAsync(Frame frame, CancellationToken cancellationToken) =>
        channel is { } current && await current.WriteAsync(frame, cancellationToken).ConfigureAwait(false);

    public ValueTask<bool> SendLimitsAsync(LimitsMessage limits, CancellationToken cancellationToken) =>
        SendAsync(Frame.Create(FrameKind.Limits, 0, 0, limits), cancellationToken);

    public async ValueTask<SpawnOutcome> SpawnAsync(string projectId, FunctionLanguage language, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var reply = await RequestAsync(Frame.Create(FrameKind.Spawn, 0, Interlocked.Increment(ref nextRequest), new SpawnMessage(language)), timeout, cancellationToken).ConfigureAwait(false);
        if (reply is null)
        {
            return new RunnerUnavailable("functions_unavailable", Problem ?? "the functions launcher did not answer in time", TimeSpan.FromSeconds(2));
        }

        if (reply.Read<SpawnedMessage>() is not FrameHeaderValue<SpawnedMessage> { Value.Started: true } || reply.Runner == 0)
        {
            var refused = reply.Read<SpawnedMessage>() is FrameHeaderValue<SpawnedMessage> answer ? answer.Value : null;
            return refused is { Unavailable: true }
                ? new RunnerUnavailable("functions_unavailable", refused.Problem ?? "the functions launcher takes no more work", TimeSpan.FromSeconds(5))
                : new RunnerUnavailable("functions_busy", refused?.Problem ?? "no runner could be started", TimeSpan.FromSeconds(1));
        }

        var runner = new RemoteRunner(this, reply.Runner, projectId, language);
        if (!runners.TryAdd(reply.Runner, runner))
        {
            return new RunnerUnavailable("functions_unavailable", "the functions launcher assigned a runner id twice", TimeSpan.FromSeconds(2));
        }

        return runner;
    }

    public async ValueTask<CanaryResultMessage?> CanaryAsync(CanaryMessage targets, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var reply = await RequestAsync(Frame.Create(FrameKind.Canary, 0, Interlocked.Increment(ref nextRequest), targets), timeout, cancellationToken).ConfigureAwait(false);
        return reply?.Read<CanaryResultMessage>() is FrameHeaderValue<CanaryResultMessage> result ? result.Value : null;
    }

    private async ValueTask<Frame?> RequestAsync(Frame request, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var waiter = new TaskCompletionSource<Frame?>(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[request.Id] = waiter;
        try
        {
            if (!await SendAsync(request, cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            return await waiter.Task.WaitAsync(timeout, time, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            return null;
        }
        finally
        {
            _ = pending.TryRemove(request.Id, out _);
        }
    }

    private async Task RunAsync(CancellationToken token)
    {
        var backoff = MinimumBackoff;
        while (!token.IsCancellationRequested)
        {
            var connected = await ConnectAsync(token).ConfigureAwait(false);
            if (connected is null)
            {
                try
                {
                    await Task.Delay(backoff, time, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                backoff = TimeSpan.FromTicks(Math.Min(MaximumBackoff.Ticks, backoff.Ticks * 2));
                continue;
            }

            backoff = MinimumBackoff;
            _ = Interlocked.Increment(ref generation);
            channel = connected;
            Problem = null;
            LogConnected(logger);
            await ReadLoopAsync(connected, token).ConfigureAwait(false);
            channel = null;
            connected.Dispose();
            Problem = "the functions launcher disconnected";
            LogDisconnected(logger);
            foreach (var runner in runners.Values)
            {
                runner.Deliver(Frame.Create(FrameKind.Exited, runner.Id, 0, new ExitedMessage("the functions launcher disconnected", null, null, 0, 0)));
            }

            runners.Clear();
            foreach (var waiter in pending.Values)
            {
                _ = waiter.TrySetResult(null);
            }
        }
    }

    private async Task<FrameChannel?> ConnectAsync(CancellationToken token)
    {
        if (socketPath is null)
        {
            Problem = socketProblem ?? "the functions socket folder is missing";
            return null;
        }

        if (SocketOwner.Problem(socketPath, SocketOwner.EffectiveUid()) is { } ownership)
        {
            Problem = launcherProblem() ?? ownership;
            return null;
        }

        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), token).ConfigureAwait(false);
        }
        catch (SocketException error)
        {
            socket.Dispose();
            Problem = launcherProblem() ?? $"the functions launcher is not reachable at {socketPath} ({error.SocketErrorCode})";
            return null;
        }
        catch (OperationCanceledException)
        {
            socket.Dispose();
            return null;
        }

        var candidate = new FrameChannel(new NetworkStream(socket, true));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            if (await candidate.WriteAsync(Frame.Create(FrameKind.Hello, 0, 0, new HelloMessage(FrameLimits.ProtocolVersion, "server", BuildIdentity.Current)), timeout.Token).ConfigureAwait(false)
                && await candidate.ReadAsync(timeout.Token).ConfigureAwait(false) is Frame { Kind: FrameKind.Hello } reply
                && reply.Read<HelloMessage>() is FrameHeaderValue<HelloMessage> { Value: { Version: FrameLimits.ProtocolVersion, Role: "launcher" } hello })
            {
                var refusal = Refusal(hello);
                if (refusal is null)
                {
                    return candidate;
                }

                candidate.Dispose();
                Problem = refusal;
                return null;
            }
        }
        catch (OperationCanceledException)
        {
        }

        candidate.Dispose();
        Problem = "the functions launcher did not answer the hello";
        return null;
    }

    private string? Refusal(HelloMessage hello)
    {
        if (!string.Equals(hello.Build, BuildIdentity.Current, StringComparison.Ordinal))
        {
            return $"the functions launcher runs build {hello.Build} and this server runs build {BuildIdentity.Current}; functions stay unavailable until both run the same build";
        }

        if (!production)
        {
            return null;
        }

        if (hello.TestEngine)
        {
            return "the functions launcher runs the test engine, which a production server refuses";
        }

        return hello.Isolation == HelloMessage.KernelIsolation
            ? null
            : $"the functions launcher runs with {hello.Isolation ?? "unknown"} isolation; a production server needs kernel isolation";
    }

    private async Task ReadLoopAsync(FrameChannel current, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            FrameRead read;
            try
            {
                read = await current.ReadAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            switch (read)
            {
                case Frame frame:
                    Route(frame);
                    break;
                case FrameClosed:
                    return;
                case FrameViolation violation:
                    Violation(logger, violation.Reason);
                    return;
            }
        }
    }

    private void Route(Frame frame)
    {
        switch (frame.Kind)
        {
            case FrameKind.Spawned or FrameKind.CanaryResult:
                if (pending.TryGetValue(frame.Id, out var waiter))
                {
                    _ = waiter.TrySetResult(frame);
                }
                else if (frame.Kind == FrameKind.Spawned && frame.Runner != 0)
                {
                    _ = SendAsync(Frame.Create(FrameKind.Stop, frame.Runner, 0, new StopMessage("nobody waits for this runner")), CancellationToken.None).AsTask();
                }

                return;
            case FrameKind.Status:
                if (frame.Read<StatusMessage>() is FrameHeaderValue<StatusMessage> status)
                {
                    LastStatus = status.Value;
                    LastStatusAt = time.GetUtcNow();
                }

                return;
            case FrameKind.Exited:
                if (runners.TryRemove(frame.Runner, out var gone))
                {
                    if (frame.Read<ExitedMessage>() is FrameHeaderValue<ExitedMessage> { Value.ExitCode: FrameLimits.SystemCallSignalExit })
                    {
                        LogSystemCallKill(logger, frame.Runner, gone.ProjectId);
                    }

                    gone.Deliver(frame);
                }

                return;
            case FrameKind.Retiring:
                var reason = frame.Read<RetiringMessage>() is FrameHeaderValue<RetiringMessage> retiring ? retiring.Value.Reason : "no reason given";
                _ = Interlocked.Increment(ref retired);
                Volatile.Write(ref lastRetireReason, reason);
                LogRetiring(logger, frame.Runner, reason);
                if (runners.TryGetValue(frame.Runner, out var leaving))
                {
                    leaving.Deliver(frame);
                }

                return;
            case FrameKind.Measured or FrameKind.HostCall or FrameKind.Log or FrameKind.Done or FrameKind.Prepared:
                if (runners.TryGetValue(frame.Runner, out var runner))
                {
                    runner.Deliver(frame);
                }

                return;
            case FrameKind.Hello or FrameKind.Spawn or FrameKind.Ready or FrameKind.Load or FrameKind.Prepare or FrameKind.Run
                or FrameKind.HostReply or FrameKind.Cancel or FrameKind.Canary or FrameKind.Stop or FrameKind.Limits:
                UnexpectedFrame(logger, frame.Kind);
                return;
            default:
                UnexpectedFrame(logger, frame.Kind);
                return;
        }
    }

    [LoggerMessage(EventId = 8501, Level = LogLevel.Information, Message = "Functions launcher connected")]
    private static partial void LogConnected(ILogger logger);

    [LoggerMessage(EventId = 8502, Level = LogLevel.Warning, Message = "Functions launcher disconnected; calls answer functions_unavailable until it is back")]
    private static partial void LogDisconnected(ILogger logger);

    [LoggerMessage(EventId = 8503, Level = LogLevel.Error, Message = "Functions launcher sent a malformed frame: {Reason}")]
    private static partial void Violation(ILogger logger, string reason);

    [LoggerMessage(EventId = 8504, Level = LogLevel.Warning, Message = "Functions launcher sent an unexpected {Kind} frame")]
    private static partial void UnexpectedFrame(ILogger logger, FrameKind kind);

    [LoggerMessage(EventId = 8506, Level = LogLevel.Error, Message = "Security: functions runner {Runner} of project {ProjectId} was killed by its system call filter")]
    private static partial void LogSystemCallKill(ILogger logger, uint runner, string projectId);

    [LoggerMessage(EventId = 8505, Level = LogLevel.Information, Message = "Functions runner {Runner} retires: {Reason}")]
    private static partial void LogRetiring(ILogger logger, uint runner, string reason);
}

public readonly union SpawnOutcome(RemoteRunner, RunnerUnavailable);
