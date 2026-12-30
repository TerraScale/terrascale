using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Jint;
using Jint.Native;
using Jint.Native.Promise;
using Jint.Runtime;
using TerraScale.Functions.Runtime;

namespace TerraScale.Functions.JavaScript;

internal readonly record struct Completion(long Call, HostCallResult? Result, bool Cancelled);

internal sealed class RunState(IFunctionHost? host, FunctionBudget budget, LoadedModule module, CancellationToken cancellation) : IDisposable
{
    public const int MaxTimers = 256;
    public const int MaxConcurrentHostCalls = 16;

    private static readonly HashSet<string> AsyncOps =
    [
        "db.get", "db.query", "db.search", "db.vector", "db.aggregate", "db.write",
        "tx.begin", "tx.get", "tx.query", "tx.commit",
        "files.get", "files.put", "files.delete", "files.list", "files.signed-url",
        "fetch", "functions.call", "queue.enqueue",
    ];

    private static readonly HashSet<string> SyncOps = ["tx.write", "tx.enqueue", "tx.abort", "secrets.get"];

    private readonly BlockingCollection<Completion> completions = new();
    private readonly Dictionary<long, (ManualPromise Promise, string Op)> pending = [];
    private readonly Queue<(long Call, string Op, ReadOnlyMemory<byte> Json)> waiting = new();
    private readonly PriorityQueue<long, (double Due, long Order)> timerQueue = new();
    private readonly Dictionary<long, Timer> timers = [];
    private readonly long started = Stopwatch.GetTimestamp();
    private readonly int concurrency = Math.Clamp(budget.MaxConcurrentHostCalls, 1, MaxConcurrentHostCalls);
    private long nextCall;
    private long nextTimer;
    private long timerOrder;
    private int inFlight;
    private int droppedLogs;

    private sealed record Timer(JsValue Callback, double Interval, bool Repeat, JsValue[] Arguments);

    public Engine? Engine { get; set; }

    public int HostCalls { get; private set; }

    public long LogBytes { get; private set; }

    public int LogLines { get; private set; }

    public bool HasPendingWork => pending.Count > 0 || timers.Count > 0;

    public double ElapsedMilliseconds => Stopwatch.GetElapsedTime(started).TotalMilliseconds;

    public double TimeOrigin { get; } = (host?.Now() ?? TimeProvider.System.GetUtcNow()).ToUnixTimeMilliseconds();

    public DateTimeOffset Now() => host?.Now() ?? TimeProvider.System.GetUtcNow();

    public void Random(Span<byte> destination)
    {
        if (host is null)
        {
            System.Security.Cryptography.RandomNumberGenerator.Fill(destination);
            return;
        }

        host.Random(destination);
    }

    public void Close() => completions.CompleteAdding();

    public void Dispose() => completions.Dispose();

    public JsValue HostCall(string op, JsValue request)
    {
        var engine = Engine!;
        var target = Host(engine, op, AsyncOps);
        var json = Admit(op, request);
        var call = ++nextCall;
        var promise = engine.Advanced.RegisterPromise();
        pending[call] = (promise, op);
        if (inFlight >= concurrency)
        {
            waiting.Enqueue((call, op, json));
        }
        else
        {
            Start(target, call, op, json);
        }

        return promise.Promise;
    }

    public JsValue HostSync(string op, JsValue request)
    {
        var engine = Engine!;
        var target = Host(engine, op, SyncOps);
        var json = Admit(op, request);
        HostCallResult result;
        try
        {
            result = target.CallAsync(op, json, true, cancellation).AsTask().GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            throw new OperationCanceledException(cancellation);
        }

        return Settle(result, engine);
    }

    public void Pump()
    {
        var engine = Engine!;
        var due = NextTimerDue();
        var wait = due is { } next ? TimeSpan.FromMilliseconds(Math.Max(0, next - ElapsedMilliseconds)) : Timeout.InfiniteTimeSpan;
        if (pending.Count > 0)
        {
            if (completions.TryTake(out var completion, wait == Timeout.InfiniteTimeSpan ? -1 : (int)Math.Ceiling(wait.TotalMilliseconds), cancellation))
            {
                Apply(completion, engine);
                while (completions.TryTake(out completion))
                {
                    Apply(completion, engine);
                }
            }
        }
        else if (wait > TimeSpan.Zero)
        {
            _ = cancellation.WaitHandle.WaitOne(wait);
        }

        cancellation.ThrowIfCancellationRequested();
        RunDueTimers(engine);
    }

    public JsValue AddTimer(JsValue callback, double delay, bool repeat, JsValue arguments)
    {
        var engine = Engine!;
        if (host is null)
        {
            throw new JavaScriptException(engine.Intrinsics.TypeError, "timers are not available while the function is loaded: start them inside a handler");
        }

        if (callback is not Jint.Native.Function.Function)
        {
            throw new JavaScriptException(engine.Intrinsics.TypeError, "the timer callback must be a function");
        }

        if (timers.Count >= MaxTimers)
        {
            throw new LimitBreach("timers", MaxTimers, timers.Count + 1);
        }

        var interval = double.IsFinite(delay) ? Math.Clamp(delay, repeat ? 1 : 0, int.MaxValue) : 0;
        var args = arguments is JsArray array ? [.. Enumerable.Range(0, (int)array.Length).Select(index => array[(uint)index])] : Array.Empty<JsValue>();
        var timerId = ++nextTimer;
        timers[timerId] = new Timer(callback, interval, repeat, args);
        timerQueue.Enqueue(timerId, (ElapsedMilliseconds + interval, ++timerOrder));
        return timerId;
    }

    public void ClearTimer(long timerId) => timers.Remove(timerId);

    public void Log(string level, string message, string stack)
    {
        if (host is null)
        {
            return;
        }

        if (LogLines >= budget.MaxLogLines)
        {
            droppedLogs++;
            return;
        }

        if (Encoding.UTF8.GetByteCount(message) > budget.MaxLogLineBytes)
        {
            message = Truncate(message, budget.MaxLogLineBytes);
        }

        LogLines++;
        LogBytes += Encoding.UTF8.GetByteCount(message);
        host.Log(new FunctionLogLine(host.Now(), level, message, ErrorMapper.CallerLocation(stack, module)));
    }

    public void FlushDroppedLogs()
    {
        if (host is not null && droppedLogs > 0)
        {
            host.Log(new FunctionLogLine(host.Now(), "warn", $"{droppedLogs} log lines were dropped (limit {budget.MaxLogLines})", null));
        }
    }

    private IFunctionHost Host(Engine engine, string op, HashSet<string> allowed)
    {
        if (host is null)
        {
            throw new JavaScriptException(engine.Intrinsics.TypeError, $"{op} is not available while the function is loaded: call it inside a handler");
        }

        if (!allowed.Contains(op))
        {
            throw new JavaScriptException(engine.Intrinsics.TypeError, $"the host operation {op} is not available");
        }

        return host;
    }

    private ReadOnlyMemory<byte> Admit(string op, JsValue request)
    {
        if (HostCalls >= budget.MaxHostCalls)
        {
            throw new LimitBreach("host_calls", budget.MaxHostCalls, HostCalls + 1);
        }

        HostCalls++;
        return Natives.ToJson(Engine!, request);
    }

    private void Start(IFunctionHost target, long call, string op, ReadOnlyMemory<byte> json)
    {
        inFlight++;
        ValueTask<HostCallResult> answer;
        try
        {
            answer = target.CallAsync(op, json, false, cancellation);
        }
        catch (OperationCanceledException)
        {
            Post(new Completion(call, null, true));
            return;
        }

        if (answer.IsCompletedSuccessfully)
        {
            Post(new Completion(call, answer.Result, false));
            return;
        }

        _ = answer.AsTask().ContinueWith(
            task => Post(task.IsCompletedSuccessfully ? new Completion(call, task.Result, false) : new Completion(call, null, true)),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void Post(Completion completion)
    {
        try
        {
            completions.Add(completion);
        }
        catch (InvalidOperationException)
        {
        }
    }

    private void Apply(Completion completion, Engine engine)
    {
        if (!pending.Remove(completion.Call, out var entry))
        {
            return;
        }

        inFlight--;
        if (waiting.TryDequeue(out var next))
        {
            Start(host!, next.Call, next.Op, next.Json);
        }

        if (completion.Cancelled || completion.Result is not { } result)
        {
            throw new OperationCanceledException(cancellation);
        }

        JsValue value;
        try
        {
            value = Settle(result, engine);
        }
        catch (JavaScriptException rejected)
        {
            entry.Promise.Reject(rejected.Error);
            return;
        }

        entry.Promise.Resolve(value);
    }

    private JsValue Settle(HostCallResult result, Engine engine) => result switch
    {
        HostCallAnswer answer => answer.Json.IsEmpty ? JsValue.Null : Natives.FromJson(engine, answer.Json.Span),
        HostCallRefused { LimitExceeded: true } refused => throw new LimitBreach(refused.Kind, Limit(refused.Kind), Limit(refused.Kind) + 1),
        HostCallRefused refused => Refusal(engine, refused),
    };

    private long Limit(string kind) => kind switch
    {
        "host_calls" => budget.MaxHostCalls,
        "concurrent_host_calls" => budget.MaxConcurrentHostCalls,
        "log_lines" => budget.MaxLogLines,
        _ => 0,
    };

    private static JsObject Refusal(Engine engine, HostCallRefused refused)
    {
        var answer = new JsObject(engine);
        answer.Set("kind", refused.Kind);
        answer.Set("message", ErrorMapper.Clip(refused.Message));
        return answer;
    }

    private double? NextTimerDue()
    {
        while (timerQueue.TryPeek(out var timerId, out var priority))
        {
            if (timers.ContainsKey(timerId))
            {
                return priority.Due;
            }

            _ = timerQueue.Dequeue();
        }

        return null;
    }

    private void RunDueTimers(Engine engine)
    {
        var now = ElapsedMilliseconds;
        while (timerQueue.TryPeek(out var timerId, out var priority) && priority.Due <= now)
        {
            _ = timerQueue.Dequeue();
            if (!timers.TryGetValue(timerId, out var timer))
            {
                continue;
            }

            if (timer.Repeat)
            {
                timerQueue.Enqueue(timerId, (now + timer.Interval, ++timerOrder));
            }
            else
            {
                _ = timers.Remove(timerId);
            }

            _ = engine.Invoke(timer.Callback, JsValue.Undefined, timer.Arguments);
            engine.Advanced.ProcessTasks();
        }
    }

    private static string Truncate(string message, int maxBytes)
    {
        var length = Math.Min(message.Length, maxBytes);
        while (length > 0 && Encoding.UTF8.GetByteCount(message.AsSpan(0, length)) > maxBytes - 3)
        {
            length = Math.Max(0, length - Math.Max(1, length / 8));
        }

        return message[..length] + "…";
    }
}
