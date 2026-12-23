using TerraScale.Functions.Protocol;

namespace TerraScale.Functions.Runner.Launcher;

internal static class SignalProof
{
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan Sample = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan ReapWait = TimeSpan.FromSeconds(3);
    private const long TickNanoseconds = 10_000_000;

    public static async Task<IReadOnlyList<CanaryProbe>> RunAsync(RunnerProcess runner, Action<RunnerProcess> kill, TimeProvider time)
    {
        var who = runner.Uid > 0 ? $"the canary runner under uid {runner.Uid}" : "the canary runner";
        var probes = new List<CanaryProbe>();
        var start = ProcessClock.ProcessCpuNanoseconds(runner.Pid);
        await Task.Delay(Sample, time).ConfigureAwait(false);
        var spun = ProcessClock.ProcessCpuNanoseconds(runner.Pid);
        var spinning = start >= 0 && spun - start > TickNanoseconds;
        probes.Add(new CanaryProbe("spin " + who, spinning, $"{Milliseconds(spun - start)} ms of CPU in {Sample.TotalMilliseconds:0} ms"));

        var stopError = runner.Signal(PosixSpawn.SignalStop);
        await Task.Delay(Settle, time).ConfigureAwait(false);
        var stoppedState = ProcessClock.State(runner.Pid);
        var before = ProcessClock.ProcessCpuNanoseconds(runner.Pid);
        await Task.Delay(Sample, time).ConfigureAwait(false);
        var after = ProcessClock.ProcessCpuNanoseconds(runner.Pid);
        var stopped = stopError == 0 && stoppedState is 'T' or 't' && before >= 0 && after - before <= TickNanoseconds;
        probes.Add(new CanaryProbe("stop " + who, stopped, $"errno {stopError}, state {stoppedState}, {Milliseconds(after - before)} ms of CPU while stopped"));

        var continueError = runner.Signal(PosixSpawn.SignalContinue);
        await Task.Delay(Settle, time).ConfigureAwait(false);
        var resumed = ProcessClock.ProcessCpuNanoseconds(runner.Pid);
        await Task.Delay(Sample, time).ConfigureAwait(false);
        var ran = ProcessClock.ProcessCpuNanoseconds(runner.Pid);
        var runningState = ProcessClock.State(runner.Pid);
        var continued = continueError == 0 && runningState is not ('T' or 't') && ran - resumed > TickNanoseconds;
        probes.Add(new CanaryProbe("continue " + who, continued, $"errno {continueError}, state {runningState}, {Milliseconds(ran - resumed)} ms of CPU after continue"));

        kill(runner);
        var deadline = time.GetTimestamp();
        while (runner.State != RunnerState.Gone && time.GetElapsedTime(deadline) < ReapWait)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), time).ConfigureAwait(false);
        }

        var reaped = runner.State == RunnerState.Gone;
        probes.Add(new CanaryProbe("kill and reap " + who, reaped, reaped ? $"reaped within {time.GetElapsedTime(deadline).TotalMilliseconds:0} ms" : $"not reaped after {ReapWait.TotalSeconds:0} s"));
        return probes;
    }

    private static long Milliseconds(long nanoseconds) => Math.Max(0, nanoseconds) / 1_000_000;
}
