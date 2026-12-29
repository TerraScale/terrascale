namespace TerraScale.Server.Features.Functions.Api;

public abstract class FunctionEnvironmentEndpoint(FunctionsAccess access, FunctionService functions, FunctionDeployments deployments) : FunctionsEndpoint(access)
{
    protected FunctionDeployments Deployments => deployments;

    protected sealed override async ValueTask<IResult> RunAsync(FunctionCaller caller, CancellationToken cancellationToken)
    {
        var found = await FunctionAsync(functions, caller, false, cancellationToken);
        if (found is not FunctionRecord function)
        {
            return Problem(FunctionProblem.Of(found));
        }

        return await deployments.EnvironmentAsync(caller.ProjectId, RouteValue("environment"), cancellationToken) switch
        {
            EnvironmentRecord environment => await RunAsync(caller, function, environment, cancellationToken),
            FunctionProblem problem => Problem(problem),
        };
    }

    protected abstract ValueTask<IResult> RunAsync(FunctionCaller caller, FunctionRecord target, EnvironmentRecord environment, CancellationToken cancellationToken);
}

public sealed class GetEnvironmentStateEndpoint(FunctionsAccess access, FunctionService functions, FunctionDeployments deployments, FunctionsView view)
    : FunctionEnvironmentEndpoint(access, functions, deployments)
{
    public override void Configure()
    {
        Get("/projects/{projectId}/functions/{function}/environments/{environment}");
        Alias("/functions/{function}/environments/{environment}");
        Document("Get a function's environment", "Answers the active version, any gradual rollout candidate and the state and last run of every handler of the function in one environment, with missingRegions naming the regions that did not answer in time, with the http url when TS_FUNCTIONS_DOMAIN is set and the call name for call handlers. Requires functions:read for API keys.");
        Produces<EnvironmentState>();
    }

    protected override async ValueTask<IResult> RunAsync(FunctionCaller caller, FunctionRecord target, EnvironmentRecord environment, CancellationToken cancellationToken) =>
        await view.StateAsync(target, environment, cancellationToken) switch
        {
            EnvironmentState state => Json(state),
            FunctionProblem problem => Problem(problem),
        };
}

public sealed class ActivateVersionEndpoint(FunctionsAccess access, FunctionService functions, FunctionDeployments deployments, FunctionsView view)
    : FunctionEnvironmentEndpoint(access, functions, deployments)
{
    public override void Configure()
    {
        Post("/projects/{projectId}/functions/{function}/environments/{environment}/activate");
        Alias("/functions/{function}/environments/{environment}/activate");
        Document("Activate a version", "Makes a ready version the active version of the environment, ending any gradual rollout; activating an older version is a rollback and is recorded as one. A version that is preparing or rejected answers 409 version_not_ready. An API key that is kept out of the project's databases cannot choose the version of a function with database or queue grants and gets 403 grant_exceeds_caller. Requires Admin, or functions:deploy for API keys.");
        Accepts<ActivateRequest>("application/json");
        Produces<EnvironmentState>();
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    protected override async ValueTask<IResult> RunAsync(FunctionCaller caller, FunctionRecord target, EnvironmentRecord environment, CancellationToken cancellationToken)
    {
        var body = await ReadJsonAsync<ActivateRequest>(cancellationToken);
        if (body is not ActivateRequest request)
        {
            return Refused(body);
        }

        if (FunctionGrants.ChoosingCode(caller, target) is { } denied)
        {
            return Problem(denied);
        }

        if (request.Reason is { Length: > 500 })
        {
            return Problem(FunctionProblem.Invalid("reason is at most 500 characters"));
        }

        return await Deployments.ActivateAsync(target, environment, request.Version, request.Reason, caller.Creator, cancellationToken) switch
        {
            DeploymentRecord deployment => await view.StateAsync(target, environment, cancellationToken) switch
            {
                EnvironmentState state => Json(state),
                FunctionProblem problem => Problem(problem),
            },
            FunctionProblem problem => Problem(problem),
        };
    }
}

public sealed class PatchEnvironmentStateEndpoint(FunctionsAccess access, FunctionService functions, FunctionDeployments deployments, FunctionsView view)
    : FunctionEnvironmentEndpoint(access, functions, deployments)
{
    public override void Configure()
    {
        Patch("/projects/{projectId}/functions/{function}/environments/{environment}");
        Alias("/functions/{function}/environments/{environment}");
        Document("Change a rollout or pause triggers", "Starts or changes a gradual rollout with candidate { version, percent } (1 to 99, a ready version that is not active), stops it with endCandidate, and pauses or resumes triggers with triggersPaused or triggers [{ id, paused }]. A rollout halts by itself when the candidate's error rate passes the active version's by 5 points over 5 minutes. Requires Admin, or functions:deploy for API keys.");
        Accepts<EnvironmentPatchRequest>("application/json");
        Produces<EnvironmentState>();
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    protected override async ValueTask<IResult> RunAsync(FunctionCaller caller, FunctionRecord target, EnvironmentRecord environment, CancellationToken cancellationToken)
    {
        var body = await ReadJsonAsync<EnvironmentPatchRequest>(cancellationToken);
        if (body is not EnvironmentPatchRequest request)
        {
            return Refused(body);
        }

        if (request.Candidate is not null && FunctionGrants.ChoosingCode(caller, target) is { } denied)
        {
            return Problem(denied);
        }

        return await Deployments.PatchAsync(target, environment, request, caller.Creator, cancellationToken) switch
        {
            DeploymentRecord => await view.StateAsync(target, environment, cancellationToken) switch
            {
                EnvironmentState state => Json(state),
                FunctionProblem problem => Problem(problem),
            },
            FunctionProblem problem => Problem(problem),
        };
    }
}
