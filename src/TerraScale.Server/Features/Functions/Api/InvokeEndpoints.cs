using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using TerraScale.Functions.Runtime;

namespace TerraScale.Server.Features.Functions.Api;

public sealed class InvokeAnswer(IdempotentAnswer answer, bool replayed) : IResult
{
    public const string InvocationHeader = "X-TerraScale-Invocation";
    public const string VersionHeader = "X-TerraScale-Version";

    public static IdempotentAnswer From(InvokeCompleted done)
    {
        ArgumentNullException.ThrowIfNull(done);
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in done.Headers)
        {
            if (!name.Equals("content-type", StringComparison.OrdinalIgnoreCase) && !name.Equals("content-length", StringComparison.OrdinalIgnoreCase))
            {
                headers[name] = value;
            }
        }

        headers[InvocationHeader] = done.Detail.Id;
        headers[VersionHeader] = done.Detail.Version.Number.ToString(CultureInfo.InvariantCulture);
        if (done.Status == StatusCodes.Status503ServiceUnavailable)
        {
            headers["Retry-After"] = "1";
        }

        return new IdempotentAnswer(done.Status, done.ContentType, done.Body, headers);
    }

    public async Task ExecuteAsync(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        var response = httpContext.Response;
        response.StatusCode = answer.Status;
        foreach (var (name, value) in answer.Headers)
        {
            response.Headers[name] = value;
        }

        if (replayed)
        {
            response.Headers[FunctionIdempotency.ReplayedHeader] = "true";
        }

        response.ContentType = answer.ContentType;
        response.ContentLength = answer.Body.Length;
        await response.Body.WriteAsync(answer.Body, httpContext.RequestAborted);
    }
}

public sealed class CallHandlerEndpoint(FunctionsAccess access, FunctionInvoker invoker, FunctionIdempotency idempotency, FunctionPlacement placement) : FunctionsEndpoint(access)
{
    public const int MaxArgsBytes = 1024 * 1024;

    public override void Configure()
    {
        Post("/projects/{projectId}/functions/{function}/handlers/{handler}/call");
        Alias("/functions/{function}/handlers/{handler}/call");
        Document("Call a handler", "Runs a call handler of the active version (or of a gradual rollout candidate for its share of calls) with the JSON body as its arguments, and answers its JSON output with X-TerraScale-Invocation and X-TerraScale-Version. A UserError answers its own 4xx status with { code, message, invocationId }; a crash answers 500 function_failed, a wall clock limit 504 function_limit_exceeded, a runner lost after the call may have had an effect 502 function_outcome_unknown (never retried), a full server 503 functions_busy and a project at its plan concurrency 429 functions_project_busy, both with Retry-After and not billed. With Idempotency-Key the answer is kept for Idempotency-Retention days (1 to 30, default 1): a repeat answers it again with Idempotent-Replayed: true, and the same key with a different body answers 422 idempotency_key_reused. A repeat sent while the first call still runs, to any server, waits for its answer. When the server was lost during the first call, a repeat answers 502 function_outcome_unknown and does not run again. The call runs in a region that holds every database the function was granted, whichever server receives it; when no region holds them all it answers 409 function_databases_apart and does not run. The environment comes from the environment query or X-TerraScale-Environment. A function reads and writes with its own grants, also for a key that cannot reach those databases itself. Requires Member, or functions:invoke for API keys.");
        Produces(StatusCodes.Status200OK);
        Produces<ApiError>(StatusCodes.Status402PaymentRequired);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status422UnprocessableEntity);
        Produces<ApiError>(StatusCodes.Status429TooManyRequests);
        Produces<ApiError>(StatusCodes.Status500InternalServerError);
        Produces<ApiError>(StatusCodes.Status502BadGateway);
        Produces<ApiError>(StatusCodes.Status504GatewayTimeout);
    }

    protected override async ValueTask<IResult> RunAsync(FunctionCaller caller, CancellationToken cancellationToken)
    {
        var read = await ReadBytesAsync(MaxArgsBytes, cancellationToken);
        if (read is not byte[] body)
        {
            return Refused(read);
        }

        JsonElement args;
        try
        {
            args = body.Length == 0 ? JsonElement.Parse("null") : JsonElement.Parse(body, new JsonDocumentOptions { MaxDepth = 32 });
        }
        catch (JsonException)
        {
            return Problem(FunctionProblem.Invalid("The call body must be one JSON value, the handler's arguments."));
        }

        var function = RouteValue("function");
        var handler = RouteValue("handler");
        var environment = EnvironmentName();
        switch (await placement.PlaceAsync(HttpContext, caller.ProjectId, function, environment, body, cancellationToken))
        {
            case RunHere:
                break;
            case AnsweredElsewhere:
                return Results.Empty;
            case FunctionProblem problem:
                return Problem(problem);
        }

        var fingerprint = FunctionIdempotency.Fingerprint("call", function, handler, environment, Convert.ToHexStringLower(SHA256.HashData(body)));
        return await idempotency.BeginAsync(HttpContext, caller.ProjectId, fingerprint, cancellationToken) switch
        {
            FunctionProblem problem => Problem(problem),
            IdempotencyReplay replay => new InvokeAnswer(replay.Answer, true),
            IdempotencyNone => await InvokeAsync(caller, function, handler, environment, body, args, null, cancellationToken),
            IdempotencyClaim claim => await ClaimedAsync(caller, function, handler, environment, body, args, claim, cancellationToken),
        };
    }

    private async ValueTask<IResult> ClaimedAsync(FunctionCaller caller, string function, string handler, string environment, byte[] body, JsonElement args, IdempotencyClaim claim, CancellationToken cancellationToken)
    {
        using (claim)
        {
            try
            {
                return await InvokeAsync(caller, function, handler, environment, body, args, claim, cancellationToken);
            }
            finally
            {
                if (!claim.MayHaveRun)
                {
                    await idempotency.AbandonAsync(claim);
                }
            }
        }
    }

    private async ValueTask<IResult> InvokeAsync(FunctionCaller caller, string function, string handler, string environment, byte[] body, JsonElement args, IdempotencyClaim? claim, CancellationToken cancellationToken)
    {
        var label = caller.Creator.Kind + ":" + caller.Creator.Id;
        var request = new InvokeRequest(
            caller.ProjectId, caller.OwnerId, function, handler, environment, "call",
            new CallEvent(body.Length == 0 ? "null"u8.ToArray() : body, label), args, false, null, 0, label, claim is null ? null : claim.Running);
        var outcome = await invoker.InvokeAsync(request, cancellationToken);
        if (outcome is not InvokeCompleted { Started: true })
        {
            claim?.NothingRan();
        }

        if (outcome is not InvokeCompleted done)
        {
            return outcome switch
            {
                FunctionProblem problem => Problem(problem),
                InvokeCompleted => Problem(FunctionProblem.Invalid("The call could not be answered.")),
            };
        }

        var answer = InvokeAnswer.From(done);
        if (claim is not null && done.Started)
        {
            await idempotency.SaveAsync(claim, answer, done.Detail.Id);
        }

        return new InvokeAnswer(answer, false);
    }
}

public sealed class TestHandlerEndpoint(FunctionsAccess access, FunctionInvoker invoker, FunctionHistory history, FunctionService functions, FunctionPlacement placement) : FunctionsEndpoint(access)
{
    public override void Configure()
    {
        Post("/projects/{projectId}/functions/{function}/handlers/{handler}/test");
        Alias("/functions/{function}/handlers/{handler}/test");
        Document("Test a handler", "Runs any handler once with a test event and answers { invocation, rolledBack } with the full invocation, its logs and timeline. With dryRun (the default) database, queue and job writes are discarded at the end and rolledBack says whether any were, file writes are refused, and fetch runs for real and shows in the timeline. It runs in the same region as a call would. version tests a version that is not active; a key that is kept out of the project's databases cannot name one for a function with database or queue grants. Requires Member, or functions:invoke for API keys.");
        Accepts<TestRequest>("application/json");
        Produces<TestResult>();
        Produces<ApiError>(StatusCodes.Status402PaymentRequired);
        Produces<ApiError>(StatusCodes.Status409Conflict);
        Produces<ApiError>(StatusCodes.Status429TooManyRequests);
    }

    protected override async ValueTask<IResult> RunAsync(FunctionCaller caller, CancellationToken cancellationToken)
    {
        var read = await ReadBytesAsync(MaxJsonBytes, cancellationToken);
        if (read is not byte[] bytes)
        {
            return Refused(read);
        }

        var body = ParseJson<TestRequest>(bytes);
        if (body is not TestRequest test)
        {
            return Refused(body);
        }

        if (test.Version is not null && !caller.ReachesProjectDatabases)
        {
            var found = await FunctionAsync(functions, caller, false, cancellationToken);
            if (found is not FunctionRecord function)
            {
                return Problem(FunctionProblem.Of(found));
            }

            if (FunctionGrants.ChoosingCode(caller, function) is { } denied)
            {
                return Problem(denied);
            }
        }

        var label = caller.Creator.Kind + ":" + caller.Creator.Id;
        var value = test.Event ?? JsonElement.Parse("null");
        var dryRun = test.DryRun ?? true;
        var environment = test.Environment ?? EnvironmentName();
        switch (await placement.PlaceAsync(HttpContext, caller.ProjectId, RouteValue("function"), environment, bytes, cancellationToken))
        {
            case RunHere:
                break;
            case AnsweredElsewhere:
                return Results.Empty;
            case FunctionProblem problem:
                return Problem(problem);
        }

        var request = new InvokeRequest(
            caller.ProjectId, caller.OwnerId, RouteValue("function"), RouteValue("handler"), environment, "test",
            new CallEvent(JsonSerializer.SerializeToUtf8Bytes(value), label), value, dryRun, test.Version, 0, label);
        var outcome = await invoker.InvokeAsync(request, cancellationToken);
        if (outcome is InvokeCompleted)
        {
            await history.WrittenAsync(cancellationToken);
        }

        return outcome switch
        {
            InvokeCompleted done => Json(new TestResult(done.Detail, done.RolledBack)),
            FunctionProblem problem => Problem(problem),
        };
    }
}
