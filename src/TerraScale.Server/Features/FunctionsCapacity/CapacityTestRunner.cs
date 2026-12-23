using System.Collections.Concurrent;
using System.Security.Cryptography;
using TerraScale.Functions.Capacity;
using TerraScale.Functions.Runner;
using TerraScale.Functions.Runtime;

namespace TerraScale.Server.Features.FunctionsCapacity;

public sealed record CapacityTestInvocation(string ProjectId, string? Plan, AdmissionLane Lane, string Handler, int WallMs, long? MemoryBytes);

public sealed record CapacityTestResult(int HttpStatus, string Status, string? Reason, double WaitedMs, int QueuePosition, double RetryAfterSeconds, string? Outcome, int Attempt);

public sealed record CapacityTestDelivery(
    string Id,
    string ProjectId,
    string State,
    int Attempt,
    int Deferrals,
    IReadOnlyList<string> DeferredFor,
    DateTimeOffset CreatedAt,
    DateTimeOffset? RanAt,
    string? Outcome);

public sealed class CapacityTestRunner(FunctionAdmission admission, IServiceProvider services, TimeProvider time) : IDisposable
{
    private static readonly FunctionArtifact Artifact = FunctionArtifact.Create(
        FunctionLanguage.JavaScript,
        [FunctionArtifact.Part("capacity.js", FunctionArtifactRole.Module, "export const roundTrip = call(() => null);\n"u8.ToArray())],
        ["roundTrip", "whoami", "spin", "sleep"]);

    private readonly ConcurrentDictionary<string, PreparedFunction> prepared = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DeliveryState> deliveries = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource stopping = new();
    private readonly Lazy<RunnerFunctionEngine> engine = new(() => new RunnerFunctionEngine(
        FunctionLanguage.JavaScript,
        new FunctionEngineDescription(4, "not mapped", "process memory", false, "capacity test"),
        services.GetRequiredService<IRunnerPool>(),
        time));

    public async ValueTask<CapacityTestResult> RunAsync(CapacityTestInvocation request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var invocationId = NewId();
        var outcome = await admission.AdmitAsync(Admission(request, invocationId, null), cancellationToken);
        return outcome switch
        {
            AdmissionTicket ticket => await RanAsync(ticket, request, invocationId, cancellationToken),
            AdmissionBusy busy => new CapacityTestResult(busy.Reason == AdmissionBusyReason.ProjectConcurrency ? 429 : 503, "busy", ReasonName(busy.Reason), 0, busy.QueuePosition, busy.RetryAfter.TotalSeconds, null, 0),
            AdmissionDeferred deferred => new CapacityTestResult(202, "deferred", ReasonName(deferred.Reason), 0, 0, deferred.RetryAfter.TotalSeconds, null, 0),
            AdmissionUnavailable unavailable => new CapacityTestResult(503, "unavailable", ReasonName(unavailable.Reason), 0, 0, unavailable.RetryAfter.TotalSeconds, null, 0),
        };
    }

    private async ValueTask<CapacityTestResult> RanAsync(AdmissionTicket ticket, CapacityTestInvocation request, string invocationId, CancellationToken cancellationToken)
    {
        using (ticket)
        {
            var ran = await InvokeAsync(request, invocationId, 1, request.Lane == AdmissionLane.Background, cancellationToken);
            return new CapacityTestResult(200, "ran", null, ticket.Waited.TotalMilliseconds, 0, 0, ran, 1);
        }
    }

    public CapacityTestDelivery Deliver(CapacityTestInvocation request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var state = new DeliveryState(NewId(), request with { Lane = AdmissionLane.Background }, time.GetUtcNow());
        deliveries[state.Id] = state;
        _ = Task.Run(() => DeliverAsync(state, stopping.Token));
        return state.View();
    }

    public CapacityTestDelivery? Delivery(string id) => deliveries.TryGetValue(id, out var state) ? state.View() : null;

    public void Dispose()
    {
        stopping.Cancel();
        stopping.Dispose();
        foreach (var function in prepared.Values)
        {
            function.Dispose();
        }
    }

    internal static string ReasonName(AdmissionBusyReason reason) => reason switch
    {
        AdmissionBusyReason.ServerFull => "server_full",
        AdmissionBusyReason.ProjectConcurrency => "project_concurrency",
        AdmissionBusyReason.GuardStopped => "guard_stopped",
        _ => throw new ArgumentOutOfRangeException(nameof(reason)),
    };

    internal static string ReasonName(AdmissionDeferredReason reason) => reason switch
    {
        AdmissionDeferredReason.ServerFull => "server_full",
        AdmissionDeferredReason.ProjectConcurrency => "project_concurrency",
        AdmissionDeferredReason.GuardHalved => "guard_halved",
        AdmissionDeferredReason.GuardStopped => "guard_stopped",
        _ => throw new ArgumentOutOfRangeException(nameof(reason)),
    };

    internal static string ReasonName(AdmissionUnavailableReason reason) => reason switch
    {
        AdmissionUnavailableReason.FunctionsOff => "functions_off",
        AdmissionUnavailableReason.NotStarted => "not_started",
        _ => throw new ArgumentOutOfRangeException(nameof(reason)),
    };

    private async Task DeliverAsync(DeliveryState state, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var invocationId = NewId();
                var outcome = await admission.AdmitAsync(Admission(state.Request, invocationId, state.CreatedAt), cancellationToken);
                var retryAfter = TimeSpan.Zero;
                switch (outcome)
                {
                    case AdmissionTicket ticket:
                        using (ticket)
                        {
                            state.Running();
                            var ran = await InvokeAsync(state.Request, invocationId, 1, true, cancellationToken);
                            if (ran != "cancelled_deferred")
                            {
                                state.Ran(time.GetUtcNow(), ran);
                                return;
                            }

                            state.Deferred("frozen");
                            retryAfter = TimeSpan.FromSeconds(1);
                        }

                        break;
                    case AdmissionDeferred deferred:
                        state.Deferred(ReasonName(deferred.Reason));
                        retryAfter = deferred.RetryAfter;
                        break;
                    case AdmissionBusy busy:
                        state.Deferred(ReasonName(busy.Reason));
                        retryAfter = busy.RetryAfter;
                        break;
                    case AdmissionUnavailable unavailable:
                        state.Deferred(ReasonName(unavailable.Reason));
                        retryAfter = unavailable.RetryAfter;
                        break;
                }

                await Task.Delay(retryAfter, time, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static AdmissionRequest Admission(CapacityTestInvocation request, string invocationId, DateTimeOffset? enqueuedAt) =>
        new(invocationId, request.ProjectId, FunctionPlans.FromSlug(request.Plan), request.Lane, request.MemoryBytes ?? (64L << 20), request.Lane == AdmissionLane.Background ? enqueuedAt : null);

    private async ValueTask<string> InvokeAsync(CapacityTestInvocation request, string invocationId, int attempt, bool background, CancellationToken cancellationToken)
    {
        var budget = Budget(request);
        var current = engine.Value;
        if (!prepared.TryGetValue(request.ProjectId, out var function))
        {
            switch (await current.PrepareAsync(Artifact, request.ProjectId, budget, cancellationToken))
            {
                case PreparedFunction ready:
                    function = prepared.GetOrAdd(request.ProjectId, ready);
                    break;
                case FunctionBuildFailed failed:
                    return "build_failed: " + string.Join("; ", failed.Diagnostics.Select(static diagnostic => diagnostic.Message));
                case FunctionBusy:
                    return "busy";
                case FunctionPrepareUnavailable unavailable:
                    return "prepare_unavailable: " + unavailable.Code + ": " + unavailable.Reason;
            }
        }

        if (function is null)
        {
            return "not_prepared";
        }

        var now = time.GetUtcNow();
        FunctionEvent value = background
            ? new JobEvent(invocationId, "{}"u8.ToArray())
            : new CallEvent("{}"u8.ToArray(), null);
        var invocation = new FunctionInvocation(invocationId, request.ProjectId, "capacity", "v1", request.Handler, attempt, 0, now, value, new Dictionary<string, string>());
        var outcome = await current.RunAsync(function, invocation, new TestHost(time), budget, cancellationToken);
        return outcome switch
        {
            FunctionCompleted => "completed",
            FunctionRejected rejected => "rejected: " + rejected.Code,
            FunctionFailed { Failure: Cancelled cancelled } when cancelled.IsDeferred => "cancelled_deferred",
            FunctionFailed { Failure: LimitExceeded limit } => "limit_" + limit.Kind,
            FunctionFailed failed => "failed: " + failed.Failure.GetType().Name,
            FunctionBusy => "busy",
            FunctionUnavailable unavailable => "unavailable: " + unavailable.Code,
        };
    }

    private static FunctionBudget Budget(CapacityTestInvocation request)
    {
        var wall = TimeSpan.FromMilliseconds(Math.Clamp(request.WallMs, 50, 120_000));
        return new FunctionBudget(wall, wall, request.MemoryBytes ?? (64L << 20), 1L << 20, 1L << 20, 100, 4, 100, 1024, TimeSpan.FromSeconds(30));
    }

    private static string NewId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(12));

    private sealed class TestHost(TimeProvider time) : IFunctionHost
    {
        public ValueTask<HostCallResult> CallAsync(string op, ReadOnlyMemory<byte> requestJson, bool synchronous, CancellationToken cancellationToken) =>
            ValueTask.FromResult<HostCallResult>(new HostCallRefused(false, "unavailable", "the capacity test host has no capabilities"));

        public void Log(FunctionLogLine line)
        {
        }

        public DateTimeOffset Now() => time.GetUtcNow();

        public void Random(Span<byte> destination) => RandomNumberGenerator.Fill(destination);
    }

    private sealed class DeliveryState(string id, CapacityTestInvocation request, DateTimeOffset createdAt)
    {
        private readonly Lock gate = new();
        private readonly List<string> deferredFor = [];
        private string state = "pending";
        private DateTimeOffset? ranAt;
        private string? outcome;

        public string Id { get; } = id;

        public CapacityTestInvocation Request { get; } = request;

        public DateTimeOffset CreatedAt { get; } = createdAt;

        public void Running()
        {
            lock (gate)
            {
                state = "running";
            }
        }

        public void Deferred(string reason)
        {
            lock (gate)
            {
                state = "deferred";
                deferredFor.Add(reason);
            }
        }

        public void Ran(DateTimeOffset at, string result)
        {
            lock (gate)
            {
                state = "ran";
                ranAt = at;
                outcome = result;
            }
        }

        public CapacityTestDelivery View()
        {
            lock (gate)
            {
                return new CapacityTestDelivery(Id, Request.ProjectId, state, 1, deferredFor.Count, [.. deferredFor], CreatedAt, ranAt, outcome);
            }
        }
    }
}
