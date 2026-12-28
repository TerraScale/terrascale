namespace TerraScale.Server.Features.Functions.Api;

public sealed class EnvironmentsView(FunctionService functions, FunctionDeployments deployments, FunctionSecrets secrets)
{
    public async ValueTask<FunctionResult<IReadOnlyList<EnvironmentInfo>>> InfoAsync(string projectId, IReadOnlyList<EnvironmentRecord> environments, CancellationToken cancellationToken)
    {
        var active = await ActiveAsync(projectId, cancellationToken);
        if (active is not IReadOnlyList<(DeploymentRecord Deployment, VersionRecord Version)> running)
        {
            return FunctionProblem.Of(active);
        }

        var stored = await secrets.ListAsync(projectId, null, cancellationToken);
        if (stored is not IReadOnlyList<SecretRecord> all)
        {
            return FunctionProblem.Of(stored);
        }

        return environments.Select(environment => new EnvironmentInfo(
            environment.Name,
            environment.CreatedAt,
            new EnvironmentSettings(environment.Databases, environment.Settings.Count > 0 ? environment.Settings : null, environment.AllowInsecureHttp ? true : null),
            running.Count(item => item.Deployment.Environment == environment.Name),
            all.Count(secret => secret.Environment == environment.Name))).ToList();
    }

    public async ValueTask<FunctionResult<IReadOnlyList<SecretInfo>>> SecretsAsync(string projectId, IReadOnlyList<SecretRecord> records, CancellationToken cancellationToken)
    {
        var active = await ActiveAsync(projectId, cancellationToken);
        if (active is not IReadOnlyList<(DeploymentRecord Deployment, VersionRecord Version)> running)
        {
            return FunctionProblem.Of(active);
        }

        return records.Select(secret => Info(secret, running)).ToList();
    }

    public static SecretInfo Info(SecretRecord secret, IReadOnlyList<(DeploymentRecord Deployment, VersionRecord Version)> running) =>
        new(
            secret.Name, secret.Environment, secret.UpdatedAt, secret.UpdatedBy,
            [.. running.Where(item => item.Deployment.Environment == secret.Environment && item.Version.Secrets.Contains(secret.Name, StringComparer.Ordinal))
                .Select(static item => item.Deployment.Function).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)],
            secret.LastReadAt);

    public async ValueTask<FunctionResult<IReadOnlyList<(DeploymentRecord Deployment, VersionRecord Version)>>> ActiveAsync(string projectId, CancellationToken cancellationToken)
    {
        var listed = await functions.ListAsync(projectId, false, cancellationToken);
        if (listed is not IReadOnlyList<FunctionRecord> records)
        {
            return FunctionProblem.Of(listed);
        }

        var running = new List<(DeploymentRecord, VersionRecord)>();
        foreach (var function in records)
        {
            var found = await deployments.DeploymentsAsync(projectId, function.Name, cancellationToken);
            if (found is not IReadOnlyList<DeploymentRecord> all)
            {
                return FunctionProblem.Of(found);
            }

            foreach (var deployment in all)
            {
                if (deployment.ActiveVersionId is { } id && await functions.VersionAsync(function, id, cancellationToken) is VersionRecord version)
                {
                    running.Add((deployment, version));
                }
            }
        }

        return running;
    }
}

public sealed class ListEnvironmentsEndpoint(FunctionsAccess access, FunctionDeployments deployments, EnvironmentsView view) : FunctionsEndpoint(access)
{
    public override void Configure()
    {
        Get("/projects/{projectId}/function-environments");
        Alias("/function-environments");
        Document("List function environments", "Lists the project's function environments, production first, with their database mappings and how many functions are active and secrets are set in each. Requires functions:read for API keys.");
        Produces<WireList<EnvironmentInfo>>();
    }

    protected override async ValueTask<IResult> RunAsync(FunctionCaller caller, CancellationToken cancellationToken)
    {
        var listed = await deployments.EnvironmentsAsync(caller.ProjectId, cancellationToken);
        if (listed is not IReadOnlyList<EnvironmentRecord> environments)
        {
            return Problem(FunctionProblem.Of(listed));
        }

        return await view.InfoAsync(caller.ProjectId, environments, cancellationToken) switch
        {
            IReadOnlyList<EnvironmentInfo> items => Json(new WireList<EnvironmentInfo>(items)),
            FunctionProblem problem => Problem(problem),
        };
    }
}

public sealed class CreateEnvironmentEndpoint(FunctionsAccess access, FunctionDeployments deployments, EnvironmentsView view) : FunctionsEndpoint(access)
{
    public override void Configure()
    {
        Post("/projects/{projectId}/function-environments");
        Alias("/function-environments");
        Document("Create a function environment", "Creates an environment such as staging with its own active versions, secrets and database mappings. The plan limits how many environments a project has (Free 1, Hobby 3, Pro 11, Enterprise 50, production included); more answers 402 plan_limit_exceeded. Requires Admin, or functions:manage for API keys.");
        Accepts<CreateEnvironmentRequest>("application/json");
        Produces<EnvironmentInfo>(StatusCodes.Status201Created);
        Produces<ApiError>(StatusCodes.Status402PaymentRequired);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    protected override async ValueTask<IResult> RunAsync(FunctionCaller caller, CancellationToken cancellationToken)
    {
        var body = await ReadJsonAsync<CreateEnvironmentRequest>(cancellationToken);
        if (body is not CreateEnvironmentRequest request)
        {
            return Refused(body);
        }

        return await deployments.CreateEnvironmentAsync(caller.ProjectId, caller.PlanSlug, request.Name, cancellationToken) switch
        {
            EnvironmentRecord created => await view.InfoAsync(caller.ProjectId, [created], cancellationToken) switch
            {
                IReadOnlyList<EnvironmentInfo> items => Json(items[0], StatusCodes.Status201Created),
                FunctionProblem problem => Problem(problem),
            },
            FunctionProblem problem => Problem(problem),
        };
    }
}

public sealed class PatchEnvironmentEndpoint(FunctionsAccess access, FunctionDeployments deployments, EnvironmentsView view) : FunctionsEndpoint(access)
{
    public override void Configure()
    {
        Patch("/projects/{projectId}/function-environments/{environment}");
        Alias("/function-environments/{environment}");
        Document("Change a function environment", "Replaces the environment's settings: databases maps the names functions use to the project's databases (so staging can read a copy), values holds up to 100 plain settings, and allowInsecureHttp lets fetch reach plain http URLs. An API key changes the database mapping only when it can read and write the project's databases itself; otherwise the answer is 403 grant_exceeds_caller. Requires Admin, or functions:manage for API keys.");
        Accepts<PatchEnvironmentRequest>("application/json");
        Produces<EnvironmentInfo>();
    }

    protected override async ValueTask<IResult> RunAsync(FunctionCaller caller, CancellationToken cancellationToken)
    {
        var body = await ReadJsonAsync<PatchEnvironmentRequest>(cancellationToken);
        if (body is not PatchEnvironmentRequest request)
        {
            return Refused(body);
        }

        return await deployments.PatchEnvironmentAsync(caller.ProjectId, RouteValue("environment"), request.Settings, FunctionGrants.MayMapDatabases(caller), cancellationToken) switch
        {
            EnvironmentRecord updated => await view.InfoAsync(caller.ProjectId, [updated], cancellationToken) switch
            {
                IReadOnlyList<EnvironmentInfo> items => Json(items[0]),
                FunctionProblem problem => Problem(problem),
            },
            FunctionProblem problem => Problem(problem),
        };
    }
}

public sealed class DeleteEnvironmentEndpoint(FunctionsAccess access, FunctionDeployments deployments) : FunctionsEndpoint(access)
{
    public override void Configure()
    {
        Delete("/projects/{projectId}/function-environments/{environment}");
        Alias("/function-environments/{environment}");
        Document("Delete a function environment", "Deletes an environment with its deployments and secrets; functions stop running there. Production cannot be deleted and answers 409. An API key deletes an environment with a database mapping only when it can read and write the project's databases itself; otherwise the answer is 403 grant_exceeds_caller. Requires Admin, or functions:manage for API keys.");
        Produces<EnvironmentDeleted>();
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    protected override async ValueTask<IResult> RunAsync(FunctionCaller caller, CancellationToken cancellationToken) =>
        await deployments.DeleteEnvironmentAsync(caller.ProjectId, RouteValue("environment"), FunctionGrants.MayMapDatabases(caller), cancellationToken) switch
        {
            EnvironmentRecord deleted => Json(new EnvironmentDeleted(deleted.Name, true)),
            FunctionProblem problem => Problem(problem),
        };
}

public sealed class ListSecretsEndpoint(FunctionsAccess access, FunctionSecrets secrets, EnvironmentsView view) : FunctionsEndpoint(access)
{
    public override void Configure()
    {
        Get("/projects/{projectId}/function-secrets");
        Alias("/function-secrets");
        Document("List function secrets", "Lists secret names per environment with who set them, when they were last read and which active functions use them. Values are never answered. Filter with environment. Requires Admin, or functions:secrets for API keys.");
        Produces<WireList<SecretInfo>>();
    }

    protected override async ValueTask<IResult> RunAsync(FunctionCaller caller, CancellationToken cancellationToken)
    {
        var listed = await secrets.ListAsync(caller.ProjectId, Query("environment"), cancellationToken);
        if (listed is not IReadOnlyList<SecretRecord> records)
        {
            return Problem(FunctionProblem.Of(listed));
        }

        return await view.SecretsAsync(caller.ProjectId, records, cancellationToken) switch
        {
            IReadOnlyList<SecretInfo> items => Json(new WireList<SecretInfo>(items)),
            FunctionProblem problem => Problem(problem),
        };
    }
}

public sealed class PutSecretEndpoint(FunctionsAccess access, FunctionSecrets secrets, FunctionDeployments deployments, EnvironmentsView view) : FunctionsEndpoint(access)
{
    public override void Configure()
    {
        Put("/projects/{projectId}/function-secrets/{environment}/{name}");
        Alias("/function-secrets/{environment}/{name}");
        Document("Set a function secret", "Sets a secret's value (at most 8 KiB) in one environment, encrypted at rest; a function reads it only when its version declares the name, and the value is redacted as [secret NAME] in logs, events and outputs. An environment holds at most 200 secrets. The value is never answered. Requires Admin, or functions:secrets for API keys.");
        Accepts<PutSecretRequest>("application/json");
        Produces<SecretInfo>();
        Produces<ApiError>(StatusCodes.Status402PaymentRequired);
    }

    protected override async ValueTask<IResult> RunAsync(FunctionCaller caller, CancellationToken cancellationToken)
    {
        var body = await ReadJsonAsync<PutSecretRequest>(cancellationToken);
        if (body is not PutSecretRequest request)
        {
            return Refused(body);
        }

        var environment = await deployments.EnvironmentAsync(caller.ProjectId, RouteValue("environment"), cancellationToken);
        if (environment is not EnvironmentRecord target)
        {
            return Problem(FunctionProblem.Of(environment));
        }

        return await secrets.PutAsync(caller.ProjectId, target.Name, RouteValue("name"), request.Value, caller.Creator, cancellationToken) switch
        {
            SecretRecord saved => await view.SecretsAsync(caller.ProjectId, [saved], cancellationToken) switch
            {
                IReadOnlyList<SecretInfo> items => Json(items[0]),
                FunctionProblem problem => Problem(problem),
            },
            FunctionProblem problem => Problem(problem),
        };
    }
}

public sealed class DeleteSecretEndpoint(FunctionsAccess access, FunctionSecrets secrets) : FunctionsEndpoint(access)
{
    public override void Configure()
    {
        Delete("/projects/{projectId}/function-secrets/{environment}/{name}");
        Alias("/function-secrets/{environment}/{name}");
        Document("Delete a function secret", "Deletes a secret from one environment; functions that read it get secret_missing from then on. Requires Admin, or functions:secrets for API keys.");
        Produces<SecretDeleted>();
    }

    protected override async ValueTask<IResult> RunAsync(FunctionCaller caller, CancellationToken cancellationToken) =>
        await secrets.DeleteAsync(caller.ProjectId, RouteValue("environment"), RouteValue("name"), cancellationToken) switch
        {
            SecretRecord deleted => Json(new SecretDeleted(deleted.Name, deleted.Environment, true)),
            FunctionProblem problem => Problem(problem),
        };
}
