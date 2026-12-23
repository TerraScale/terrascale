using TerraScale.Functions.Runtime;

namespace TerraScale.Functions.Protocol;

public static class OutcomeCodec
{
    public static (OutcomeWire Outcome, byte[] Payload) Encode(FunctionRunOutcome outcome) => outcome switch
    {
        FunctionCompleted completed => Completed(completed),
        FunctionRejected rejected => (new OutcomeWire("rejected", Code: rejected.Code, Message: rejected.Message, Status: rejected.Status, HostCalls: rejected.Usage.HostCalls, LogBytes: rejected.Usage.LogBytes, PeakMemoryBytes: rejected.Usage.PeakMemoryBytes), []),
        FunctionFailed failed => (Failure(failed.Failure) with { HostCalls = failed.Usage.HostCalls, LogBytes = failed.Usage.LogBytes, PeakMemoryBytes = failed.Usage.PeakMemoryBytes }, []),
        FunctionBusy busy => (new OutcomeWire("busy", RetryAfterMilliseconds: (long)busy.RetryAfter.TotalMilliseconds), []),
        FunctionUnavailable unavailable => (new OutcomeWire("unavailable", Code: unavailable.Code, Message: unavailable.Reason, RetryAfterMilliseconds: (long)unavailable.RetryAfter.TotalMilliseconds), []),
    };

    public static FunctionRunOutcome Decode(OutcomeWire outcome, ReadOnlyMemory<byte> payload, FunctionUsage usage, IReadOnlyList<FunctionLogLine> logs)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        ArgumentNullException.ThrowIfNull(usage);
        usage = usage with { PeakMemoryBytes = outcome.PeakMemoryBytes ?? usage.PeakMemoryBytes };
        var offset = Math.Clamp(outcome.BodyOffset, 0, payload.Length);
        return outcome.Kind switch
        {
            "completed" => new FunctionCompleted(
                payload[..offset],
                outcome.HasHttp ? new FunctionHttpResult(outcome.Status, outcome.Headers ?? [], payload[offset..]) : null,
                usage,
                logs),
            "rejected" => new FunctionRejected(outcome.Code ?? "rejected", outcome.Message ?? string.Empty, outcome.Status, usage, logs),
            "userError" => new FunctionFailed(new UserCodeError(outcome.Name ?? "Error", outcome.Message ?? string.Empty, [.. (outcome.Stack ?? []).Select(static frame => new FunctionStackFrame(frame.Function, frame.Location.FromWire(), frame.IsUserCode))]), usage, logs),
            "limit" => new FunctionFailed(new LimitExceeded(outcome.Code ?? "unknown", outcome.Limit, outcome.Observed), usage, logs),
            "hostCallFailed" => new FunctionFailed(new HostCallFailed(outcome.Name ?? "host", outcome.Code ?? "failed", outcome.Message ?? string.Empty), usage, logs),
            "cancelled" => new FunctionFailed(new Cancelled(outcome.Message ?? "cancelled"), usage, logs),
            "busy" => new FunctionBusy(TimeSpan.FromMilliseconds(outcome.RetryAfterMilliseconds)),
            "unavailable" => new FunctionUnavailable(outcome.Code ?? "functions_unavailable", outcome.Message ?? string.Empty, TimeSpan.FromMilliseconds(outcome.RetryAfterMilliseconds)),
            _ => new FunctionFailed(new EngineFault(outcome.Message ?? $"the runner reported outcome {outcome.Kind}"), usage, logs),
        };
    }

    private static (OutcomeWire, byte[]) Completed(FunctionCompleted completed)
    {
        var result = completed.ResultJson.Span;
        var body = completed.Http is { } http ? http.Body.Span : [];
        var payload = new byte[result.Length + body.Length];
        result.CopyTo(payload);
        body.CopyTo(payload.AsSpan(result.Length));
        return (new OutcomeWire(
            "completed",
            Status: completed.Http?.Status ?? 0,
            Headers: completed.Http?.Headers,
            HasHttp: completed.Http is not null,
            BodyOffset: result.Length,
            HostCalls: completed.Usage.HostCalls,
            LogBytes: completed.Usage.LogBytes,
            PeakMemoryBytes: completed.Usage.PeakMemoryBytes), payload);
    }

    private static OutcomeWire Failure(FunctionFailure failure) => failure switch
    {
        UserCodeError error => new OutcomeWire("userError", Name: error.Name, Message: error.Message, Stack: [.. error.Stack.Select(static frame => new StackFrameWire(frame.Function, frame.Location.ToWire(), frame.IsUserCode))]),
        LimitExceeded limit => new OutcomeWire("limit", Code: limit.Kind, Limit: limit.Limit, Observed: limit.Observed),
        HostCallFailed host => new OutcomeWire("hostCallFailed", Name: host.Capability, Code: host.Code, Message: host.Message),
        EngineFault fault => new OutcomeWire("engineFault", Message: fault.Message),
        Cancelled cancelled => new OutcomeWire("cancelled", Message: cancelled.Reason),
    };
}
