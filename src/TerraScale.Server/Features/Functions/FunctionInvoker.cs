using System.Text;
using System.Text.Json;
using TerraScale.Functions.Host;
using TerraScale.Functions.Runtime;
using TerraScale.Server.Features.Analytics;
using TerraScale.Server.Features.Billing;
using TerraScale.Functions.Capacity;
using TerraScale.Server.Features.Functions.Host;
using TerraScale.Server.Infrastructure;

namespace TerraScale.Server.Features.Functions;

public sealed record ParentInvocation(AdmissionTicket Ticket, HostContext Context);

public sealed record InvokeRequest(
    string ProjectId,
    string OwnerId,
    string Function,
    string Handler,
    string Environment,
    string Trigger,
    FunctionEvent Event,
    JsonElement EventJson,
    bool DryRun,
    string? Version,
    int CallDepth,
    string? Caller,
    Action? Running = null,
    ParentInvocation? Parent = null,
    AdmissionLane Lane = AdmissionLane.Interactive,
    AdmissionTicket? Ticket = null);

public sealed record InvokeCompleted(
    InvocationDetail Detail,
    int Status,
    string ContentType,
    ReadOnlyMemory<byte> Body,
    IReadOnlyList<KeyValuePair<string, string>> Headers,
    bool RolledBack,
    bool FetchHappened,
    bool Started);

public readonly union InvokeOutcome(InvokeCompleted, FunctionProblem);

public sealed partial class FunctionInvoker(
    FunctionService functions,
    FunctionDeployments deployments,
    FunctionPreparation preparation,
    FunctionEngines engines,
    FunctionHistory history,
    IFunctionAdmission admission,
    BillingStore billing,
    MetricsAggregator metrics,
    HostServices hostServices,
    ServerConfig server,
    TimeProvider time,
    IHostApplicationLifetime lifetime,
    IServiceProvider services,
    ILogger<FunctionInvoker> logger)
{
    public const int MaxOutputBytes = 64 * 1024;
    public const string MeterGroup = EndpointGroups.Functions;

    public const string CallRoute = "/functions/{function}/handlers/{handler}/call";

    private static readonly string CallEndpoint = EndpointNames.KeyOf(MeterGroup, HttpMethods.Post, CallRoute);

    public async ValueTask<InvokeOutcome> InvokeAsync(InvokeRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var function = await functions.FindAsync(request.ProjectId, request.Function, false, cancellationToken);
        if (function is not FunctionRecord record)
        {
            return FunctionProblem.Of(function);
        }

        var environment = await deployments.EnvironmentAsync(request.ProjectId, request.Environment, cancellationToken);
        if (environment is not EnvironmentRecord env)
        {
            return FunctionProblem.Of(environment);
        }

        var deployed = await deployments.DeploymentAsync(request.ProjectId, request.Function, env.Name, cancellationToken);
        if (deployed is not DeploymentRecord deployment)
        {
            return FunctionProblem.Of(deployed);
        }

        var invocationId = history.NewInvocationId();
        var candidate = request.Version is null && DeploymentChoice(deployment, invocationId);
        var versionId = request.Version ?? (candidate ? deployment.Candidate!.VersionId : deployment.ActiveVersionId);
        if (versionId is null)
        {
            return FunctionProblem.NotFound("handler_not_found", $"The function {record.Name} has no active version in {env.Name}; activate one first.");
        }

        var found = await functions.VersionAsync(record, versionId, cancellationToken);
        if (found is not VersionRecord version)
        {
            return FunctionProblem.Of(found);
        }

        var handler = version.Handlers.FirstOrDefault(item => item.Name == request.Handler);
        var wanted = request.Trigger == "test" ? null : request.Trigger;
        if (handler is null || (wanted is not null && handler.Trigger != wanted))
        {
            return FunctionProblem.HandlerMissing(request.Handler);
        }

        var functionEvent = request.Event;
        if (request.Trigger == "test")
        {
            var inner = TestEvents.For(handler, request.EventJson, request.Caller, invocationId, time.GetUtcNow());
            if (inner is not FunctionEvent built)
            {
                return FunctionProblem.Of(inner);
            }

            functionEvent = new TestEvent(built, request.DryRun);
        }

        var quota = await billing.CheckMonthlyRequestQuotaAsync(request.OwnerId, request.ProjectId, cancellationToken);
        var denied = quota switch
        {
            QuotaAvailable => null,
            PlanLimitExceeded exceeded => new FunctionProblem(StatusCodes.Status402PaymentRequired, "plan_limit_exceeded", $"The project used its {exceeded.Limit} monthly requests on the {exceeded.PlanSlug} plan."),
            BillingStorageError => new FunctionProblem(StatusCodes.Status503ServiceUnavailable, "quota_unavailable", "The request quota could not be checked right now.", TimeSpan.FromSeconds(5)),
        };
        if (denied is not null || quota is not QuotaAvailable available)
        {
            return denied ?? new FunctionProblem(StatusCodes.Status503ServiceUnavailable, "quota_unavailable", "The request quota could not be checked right now.", TimeSpan.FromSeconds(5));
        }

        var plan = available.PlanSlug;
        var abuse = services.GetService<FunctionAbuseControl>();
        if (abuse?.IsKillSwitchActive == true)
        {
            return Unavailable("functions are temporarily stopped on this server", TimeSpan.FromSeconds(30));
        }

        var language = FunctionNames.Language(version.Language) ?? FunctionLanguage.JavaScript;
        if (engines.For(language) is not { } engine)
        {
            return Unavailable("functions are not running on this server");
        }

        if (services.GetService<TerraScale.Functions.Hosting.FunctionsSupervisor>() is { } supervisor
            && await supervisor.WaitReadyAsync(TimeSpan.FromSeconds(15), cancellationToken))
        {
            services.GetService<CapacityController>()?.RefreshNow();
        }

        var budget = FunctionBudgets.Interactive(plan);
        AdmissionTicket? ownedTicket = null;
        AdmissionTicket ticket;
        if (request.Parent is { } parent)
        {
            ticket = parent.Ticket;
            var remaining = parent.Context.SharedBudget is { } parentBudget
                ? parentBudget.Deadline - time.GetUtcNow()
                : budget.WallClock;
            if (remaining <= TimeSpan.Zero)
            {
                return new FunctionProblem(StatusCodes.Status504GatewayTimeout, "function_limit_exceeded", "The nested function call had no wall clock time left.");
            }

            if (remaining < budget.WallClock)
            {
                budget = budget with { WallClock = remaining };
            }
        }
        else if (request.Ticket is { } preAcquired)
        {
            ticket = preAcquired;
        }
        else
        {
            var admitted = await admission.AdmitAsync(new AdmissionRequest(invocationId, request.ProjectId, FunctionPlans.FromSlug(plan), request.Lane, budget.MemoryBytes, null), cancellationToken);
            if (admitted is not AdmissionTicket granted)
            {
                return admitted switch
                {
                    AdmissionBusy { Reason: AdmissionBusyReason.ProjectConcurrency } busy => Rejected(abuse, request.ProjectId, request.OwnerId, new FunctionProblem(StatusCodes.Status429TooManyRequests, "functions_project_busy", "This project is already running as many functions as its plan allows on this server.", busy.RetryAfter)),
                    AdmissionBusy busy => Rejected(abuse, request.ProjectId, request.OwnerId, Busy(busy.RetryAfter)),
                    AdmissionDeferred deferred => Rejected(abuse, request.ProjectId, request.OwnerId, Busy(deferred.RetryAfter)),
                    AdmissionUnavailable unavailable => Unavailable("the functions service is not ready", unavailable.RetryAfter),
                    AdmissionTicket => Busy(TimeSpan.FromSeconds(1)),
                };
            }

            ownedTicket = granted;
            ticket = granted;
        }

        using (ownedTicket)
        {
            var prepared = await preparation.PreparedAsync(version, cancellationToken);
            if (prepared is not PreparedFunction ready)
            {
                return FunctionProblem.Of(prepared);
            }

            var started = time.GetUtcNow();
            var sharedBudget = request.Parent?.Context.SharedBudget ?? new SharedInvocationBudget(budget.WallClock, time);
            var context = new HostContext(request.ProjectId, request.OwnerId, plan, record, version, env, invocationId, request.CallDepth, request.DryRun, sharedBudget);
            var host = new FunctionHost(hostServices, context, (call, token) => NestedAsync(request, context, ticket, call, token));
            using var gate = new FunctionHostGate(host, budget, engine.Describe().MaxConcurrentHostCalls);
            var invocation = new FunctionInvocation(invocationId, request.ProjectId, record.Name, version.Id, handler.Name, 1, request.CallDepth, started, functionEvent, env.Settings);
            request.Running?.Invoke();
            using var scope = abuse?.Enter(invocationId, request.OwnerId, request.ProjectId, record.Name, cancellationToken);
            var callToken = scope?.Token ?? cancellationToken;
            var outcome = await engine.RunAsync(ready, invocation, gate, budget, callToken);
            request.Parent?.Context.PropagateFrom(context);
            var completed = await FinishAsync(request, record, version, deployment, candidate, env, plan, context, host, outcome, started, scope?.StoppedByControl == true ? CancellationToken.None : callToken);
            if (completed is InvokeCompleted done)
            {
                abuse?.RecordOutcome(request.ProjectId, request.OwnerId, done.Detail.Status, done.Detail.CpuMs, done.Detail.Usage.EgressBytes);
            }

            return completed;
        }
    }

    private static bool DeploymentChoice(DeploymentRecord deployment, string invocationId) => FunctionDeployments.ChoosesCandidate(deployment, invocationId);

    private static FunctionProblem Rejected(FunctionAbuseControl? abuse, string projectId, string ownerId, FunctionProblem problem)
    {
        abuse?.RecordLimitRejection(projectId, ownerId);
        return problem;
    }

    private static FunctionProblem Busy(TimeSpan retryAfter) =>
        new(StatusCodes.Status503ServiceUnavailable, "functions_busy", "The server is running as many functions as it can; retry shortly.", retryAfter);

    private static FunctionProblem Unavailable(string reason, TimeSpan? retryAfter = null) =>
        new(StatusCodes.Status503ServiceUnavailable, "functions_unavailable", "Functions are unavailable on this server: " + reason, retryAfter ?? TimeSpan.FromSeconds(5));

    private async ValueTask<HostCallResult> NestedAsync(InvokeRequest parent, HostContext context, AdmissionTicket ticket, NestedCall call, CancellationToken cancellationToken)
    {
        var maxRunners = services.GetService<TerraScale.Functions.Hosting.FunctionsSettings>()?.MaxRunners ?? HostContext.MaxCallDepth;
        var depthLimit = Math.Min(HostContext.MaxCallDepth, Math.Max(1, maxRunners - 1));
        if (context.CallDepth + 1 > depthLimit)
        {
            return HostAnswers.Invalid($"Function calls can nest at most {depthLimit} deep on this server.");
        }

        var target = await functions.FindAsync(parent.ProjectId, call.Function, false, cancellationToken);
        if (target is not FunctionRecord callee)
        {
            return HostAnswers.NotFound();
        }

        var handler = call.Handler;
        if (handler is null)
        {
            var deployed = await deployments.DeploymentAsync(parent.ProjectId, callee.Name, context.Environment.Name, cancellationToken);
            if (deployed is DeploymentRecord { ActiveVersionId: { } active } && await functions.VersionAsync(callee, active, cancellationToken) is VersionRecord version)
            {
                var calls = version.Handlers.Where(static item => item.Trigger == "call").ToList();
                if (calls.Count != 1)
                {
                    return HostAnswers.Invalid($"The function {callee.Name} has {calls.Count} call handlers; name one as {callee.Name}.handler.");
                }

                handler = calls[0].Name;
            }
            else
            {
                return HostAnswers.Invalid($"The function {callee.Name} has no active version in {context.Environment.Name}.");
            }
        }

        var args = Encoding.UTF8.GetBytes(call.Args.GetRawText());
        var outcome = await InvokeAsync(
            parent with
            {
                Function = callee.Name,
                Handler = handler,
                Trigger = "call",
                Event = new CallEvent(args, $"function:{context.Function.Name}"),
                EventJson = call.Args,
                Version = null,
                CallDepth = context.CallDepth + 1,
                Caller = $"function:{context.Function.Name}",
                Parent = new ParentInvocation(ticket, context),
            },
            cancellationToken);
        return outcome switch
        {
            InvokeCompleted { Status: 200 } done => HostAnswers.Raw("value", Json(done.Body)),
            InvokeCompleted done => HostAnswers.Write(writer =>
            {
                writer.WriteString("kind", "invalid");
                writer.WriteNumber("status", done.Status);
                if (done.Detail.Error is { } error)
                {
                    writer.WriteString("code", error.Type);
                    writer.WriteString("message", error.Message);
                }

                writer.WriteString("invocationId", done.Detail.Id);
            }),
            FunctionProblem problem when problem.Status is 429 or 503 => HostAnswers.Unavailable(problem.Message),
            FunctionProblem problem => HostAnswers.Invalid(problem.Message),
        };
    }

    private static JsonElement Json(ReadOnlyMemory<byte> body)
    {
        try
        {
            using var document = JsonDocument.Parse(body.Length == 0 ? "null"u8.ToArray() : body);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return JsonSerializer.SerializeToElement(Encoding.UTF8.GetString(body.Span));
        }
    }

    private async ValueTask<InvokeOutcome> FinishAsync(
        InvokeRequest request,
        FunctionRecord function,
        VersionRecord version,
        DeploymentRecord deployment,
        bool candidate,
        EnvironmentRecord environment,
        string plan,
        HostContext context,
        FunctionHost host,
        FunctionRunOutcome outcome,
        DateTimeOffset started,
        CancellationToken cancellationToken)
    {
        switch (outcome)
        {
            case FunctionBusy busy:
                return Busy(busy.RetryAfter);
            case FunctionUnavailable unavailable:
                return Unavailable(unavailable.Reason, unavailable.RetryAfter);
            case FunctionFailed { Failure: EngineFault { EscapeAttempt: true } }:
                LogEscapeAttempt(logger, request.ProjectId, function.Name, request.Handler);
                break;
            case FunctionCompleted or FunctionRejected or FunctionFailed:
                break;
        }

        var (usage, logs) = outcome switch
        {
            FunctionCompleted done => (done.Usage, done.Logs),
            FunctionRejected rejected => (rejected.Usage, rejected.Logs),
            FunctionFailed failed => (failed.Usage, failed.Logs),
            FunctionBusy or FunctionUnavailable => (FunctionUsage.None, (IReadOnlyList<FunctionLogLine>)[]),
        };
        var lines = (logs.Count > 0 ? logs : host.Logs).Select(line => new LogLine(line.At, line.Level, context.Redact(line.Message), null, line.Location?.File, line.Location?.Line)).ToList();
        var status = "ok";
        var httpStatus = StatusCodes.Status200OK;
        InvocationError? error = null;
        ReadOnlyMemory<byte> body = ReadOnlyMemory<byte>.Empty;
        var contentType = "application/json";
        IReadOnlyList<KeyValuePair<string, string>> headers = [];
        var billed = true;
        switch (outcome)
        {
            case FunctionCompleted done when done.Http is { } http:
                httpStatus = http.Status;
                body = http.Body;
                headers = http.Headers;
                contentType = http.Headers.FirstOrDefault(static header => header.Key.Equals("content-type", StringComparison.OrdinalIgnoreCase)).Value ?? "application/octet-stream";
                break;
            case FunctionCompleted done:
                body = done.ResultJson.Length == 0 ? "null"u8.ToArray() : done.ResultJson;
                break;
            case FunctionRejected rejected:
                status = "user_error";
                httpStatus = rejected.Status is >= 400 and <= 499 ? rejected.Status : StatusCodes.Status400BadRequest;
                error = new InvocationError(rejected.Code, context.Redact(rejected.Message), []);
                body = ErrorBody(rejected.Code, context.Redact(rejected.Message), context.InvocationId);
                break;
            case FunctionFailed failed:
                (status, httpStatus, error, billed) = Failure(failed.Failure, context, context.MayHaveWritten, cancellationToken.IsCancellationRequested && !lifetime.ApplicationStopping.IsCancellationRequested);
                body = ErrorBody(ErrorCode(failed.Failure, httpStatus), error.Message, context.InvocationId);
                break;
        }

        var cpuMs = (long)usage.Cpu.TotalMilliseconds;
        (JsonElement? Value, bool Truncated) output = status == "ok" && request.Trigger != "http" ? Output(body) : (null, false);
        var detail = new InvocationDetail(
            context.InvocationId, function.Name, request.Handler, new VersionRef(version.Id, version.Number), environment.Name, request.Trigger, null, 1, status, started,
            (long)usage.Wall.TotalMilliseconds, cpuMs, usage.PeakMemoryBytes ?? 0, usage.HostCalls, error?.Message,
            Redacted(request.EventJson, context), output.Value is { } value ? Redacted(value, context) : null, output.Truncated, lines, context.Timeline, error,
            new InvocationUsage(context.ReadUnits, context.WriteUnits, context.EgressBytes));
        var requests = (billed ? 1 + Math.Max(0, (cpuMs - 100 + 99) / 100) : 0) + context.EgressRequests;
        if (requests > 0)
        {
            metrics.Record(request.ProjectId, null, MeterGroup, CallEndpoint, server.Region, httpStatus, (long)usage.Wall.TotalMicroseconds, request.EventJson.GetRawText().Length, body.Length, 0, 0, requests, request.OwnerId);
        }

        history.Record(request.ProjectId, plan, detail);
        if (request.Trigger is "call" or "http")
        {
            await deployments.ObserveAsync(deployment, candidate, status is "failed" or "limit_exceeded", lifetime.ApplicationStopping);
        }

        return new InvokeCompleted(detail, httpStatus, contentType, body, headers, context.WritesDiscarded, context.FetchHappened, billed);
    }

    private static string ErrorCode(FunctionFailure failure, int httpStatus) => failure switch
    {
        LimitExceeded => "function_limit_exceeded",
        EngineFault { EscapeAttempt: true } => "function_failed",
        EngineFault or Cancelled when httpStatus == StatusCodes.Status502BadGateway => "function_outcome_unknown",
        EngineFault or Cancelled => "functions_unavailable",
        UserCodeError or HostCallFailed => "function_failed",
    };

    private static (string Status, int Http, InvocationError Error, bool Billed) Failure(FunctionFailure failure, HostContext context, bool hadEffects, bool callerCancelled) => failure switch
    {
        UserCodeError crash => ("failed", 500, new InvocationError(crash.Name, context.Redact(crash.Message), [.. crash.Stack.Select(static frame => new ErrorFrame(frame.Function, frame.Location?.File, frame.Location?.Line, frame.Location?.Column, frame.IsUserCode))]), true),
        LimitExceeded { Kind: "wall_clock" } limit => ("limit_exceeded", 504, new InvocationError("LimitExceeded", $"The function ran longer than its wall clock limit of {limit.Limit} ms.", []), true),
        LimitExceeded limit => ("limit_exceeded", 500, new InvocationError("LimitExceeded", $"The function exceeded its {limit.Kind} limit of {limit.Limit} (observed {limit.Observed}).", []), true),
        HostCallFailed host => ("failed", 500, new InvocationError("HostCallFailed", context.Redact($"{host.Capability}: {host.Message}"), []), true),
        EngineFault { EscapeAttempt: true } => ("failed", 500, new InvocationError("EscapeAttempt", "The function tried to reach something outside its sandbox and was stopped. Check the code and its packages.", []), true),
        EngineFault fault when fault.OutcomeUnknown || hadEffects => ("failed", 502, new InvocationError("OutcomeUnknown", "The function runtime was lost after the function had started working, so it may have had an effect. It was not run again; check its effects before you retry.", []), true),
        EngineFault => ("failed", 503, new InvocationError("EngineFault", "The function runtime failed; this is not a fault in the code. Retry shortly.", []), false),
        Cancelled when hadEffects => ("cancelled", 502, new InvocationError("OutcomeUnknown", "The invocation was cut off after the function had started working, so it may have had an effect. It was not run again; check its effects before you retry.", []), true),
        Cancelled { IsDeferred: true } => ("cancelled", 503, new InvocationError("Cancelled", "The invocation was deferred by the server.", []), false),
        Cancelled => ("cancelled", 503, new InvocationError("Cancelled", callerCancelled ? "The caller cancelled the invocation before it finished." : "The server cancelled the invocation before it finished.", []), callerCancelled),
    };

    private static byte[] ErrorBody(string code, string message, string invocationId) =>
        JsonSerializer.SerializeToUtf8Bytes(new { code, message, invocationId }, ServerJson.Options);

    private static (JsonElement? Value, bool Truncated) Output(ReadOnlyMemory<byte> body)
    {
        if (body.Length > MaxOutputBytes)
        {
            return (JsonSerializer.SerializeToElement(Encoding.UTF8.GetString(body.Span[..MaxOutputBytes])), true);
        }

        return (Json(body), false);
    }

    private static JsonElement Redacted(JsonElement value, HostContext context)
    {
        var text = value.ValueKind == JsonValueKind.Undefined ? "null" : value.GetRawText();
        var redacted = context.Redact(text);
        return ReferenceEquals(redacted, text) || redacted == text ? value.Clone() : JsonSerializer.SerializeToElement(redacted);
    }

    [LoggerMessage(EventId = 9411, Level = LogLevel.Error, Message = "A function runner reported an escape attempt in project {ProjectId}, function {Function}, handler {Handler}")]
    private static partial void LogEscapeAttempt(ILogger logger, string projectId, string function, string handler);
}
