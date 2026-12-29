namespace TerraScale.Server.Features.Functions.Api;

public sealed class ListFunctionsEndpoint(FunctionsAccess access, FunctionService functions, FunctionDeployments deployments, FunctionsView view) : FunctionsEndpoint(access)
{
    public override void Configure()
    {
        Get("/projects/{projectId}/functions");
        Alias("/functions");
        Document("List functions", "Lists the project's functions with their production version, health and the last 24 hours of production invocations, counted on the servers of every region. missingRegions names the regions that did not answer in time; the numbers and the health are then those of the other regions. Filter with health, trigger, q (name contains), includeDeleted and database (functions with a grant on that database in any environment). Requires functions:read for API keys.");
        Produces<WireList<FunctionSummary>>();
    }

    protected override async ValueTask<IResult> RunAsync(FunctionCaller caller, CancellationToken cancellationToken)
    {
        var listed = await functions.ListAsync(caller.ProjectId, Query("includeDeleted") is "true" or "1", cancellationToken);
        if (listed is not IReadOnlyList<FunctionRecord> records)
        {
            return Problem(FunctionProblem.Of(listed));
        }

        if (Query("database") is { } database)
        {
            var environments = await deployments.EnvironmentsAsync(caller.ProjectId, cancellationToken);
            if (environments is not IReadOnlyList<EnvironmentRecord> all)
            {
                return Problem(FunctionProblem.Of(environments));
            }

            records = [.. records.Where(record => record.Grants.Any(grant => grant.Kind is "database" or "queue" && Targets(grant, database, all)))];
        }

        if (Query("q") is { } text)
        {
            records = [.. records.Where(record => record.Name.Contains(text, StringComparison.OrdinalIgnoreCase))];
        }

        var start = Query("cursor") is { } cursor ? records.TakeWhile(record => string.CompareOrdinal(record.Name, cursor) <= 0).Count() : 0;
        var health = Query("health");
        var trigger = Query("trigger");
        var limit = Limit();
        var items = new List<FunctionSummary>(limit);
        var totals = await view.TotalsAsync(caller.ProjectId, null, cancellationToken);
        string? next = null;
        for (var index = start; index < records.Count; index++)
        {
            if (items.Count == limit)
            {
                next = items[^1].Name;
                break;
            }

            var found = await view.SummaryAsync(records[index], totals, cancellationToken);
            if (found is not FunctionSummary summary)
            {
                return Problem(FunctionProblem.Of(found));
            }

            if ((health is null || summary.Health == health) && (trigger is null || summary.Handlers.Any(handler => handler.Trigger == trigger)))
            {
                items.Add(summary);
            }
        }

        return Json(new WireList<FunctionSummary>(items, next, totals.MissingRegions));
    }

    private static bool Targets(GrantRecord grant, string database, IReadOnlyList<EnvironmentRecord> environments)
    {
        var logical = grant.Kind == "queue" ? grant.Name.Split('/')[0] : grant.Name;
        return environments.Any(environment => (environment.Databases.TryGetValue(logical, out var mapped) ? mapped : logical) == database);
    }
}

public sealed class CreateFunctionEndpoint(FunctionsAccess access, FunctionService functions, FunctionsView view) : FunctionsEndpoint(access)
{
    public override void Configure()
    {
        Post("/projects/{projectId}/functions");
        Alias("/functions");
        Document("Create a function", "Creates an empty function with a name and the language javascript. Upload a version and activate it to run code. Answers 402 plan_limit_exceeded when the plan's function count is reached. Requires Admin, or functions:deploy for API keys.");
        Accepts<CreateFunctionRequest>("application/json");
        Produces<FunctionDetail>(StatusCodes.Status201Created);
        Produces<ApiError>(StatusCodes.Status402PaymentRequired);
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    protected override async ValueTask<IResult> RunAsync(FunctionCaller caller, CancellationToken cancellationToken)
    {
        var body = await ReadJsonAsync<CreateFunctionRequest>(cancellationToken);
        if (body is not CreateFunctionRequest request)
        {
            return Refused(body);
        }

        return await functions.CreateAsync(caller, request, cancellationToken) switch
        {
            FunctionRecord created => await view.DetailAsync(created, cancellationToken) switch
            {
                FunctionDetail detail => Json(detail, StatusCodes.Status201Created),
                FunctionProblem problem => Problem(problem),
            },
            FunctionProblem problem => Problem(problem),
        };
    }
}

public sealed class GetFunctionEndpoint(FunctionsAccess access, FunctionService functions, FunctionsView view) : FunctionsEndpoint(access)
{
    public override void Configure()
    {
        Get("/projects/{projectId}/functions/{function}");
        Alias("/functions/{function}");
        Document("Get a function", "Answers the function with its grants, the state of every environment, open issues, the last run of every handler and the last failure. missingRegions names the regions that did not answer in time, whose part is not in the answer. A soft-deleted function is found with includeDeleted=true. Requires functions:read for API keys.");
        Produces<FunctionDetail>();
    }

    protected override async ValueTask<IResult> RunAsync(FunctionCaller caller, CancellationToken cancellationToken) =>
        await FunctionAsync(functions, caller, Query("includeDeleted") is "true" or "1", cancellationToken) switch
        {
            FunctionRecord function => await view.DetailAsync(function, cancellationToken) switch
            {
                FunctionDetail detail => Json(detail),
                FunctionProblem problem => Problem(problem),
            },
            FunctionProblem problem => Problem(problem),
        };
}

public sealed class PatchFunctionEndpoint(FunctionsAccess access, FunctionService functions, FunctionsView view) : FunctionsEndpoint(access)
{
    public override void Configure()
    {
        Patch("/projects/{projectId}/functions/{function}");
        Alias("/functions/{function}");
        Document("Update a function", "Replaces the function's grants (database, bucket and queue read or write, function call) and its description. An API key can only grant what it holds itself; anything more answers 403 grant_exceeds_caller naming the capability, and so does a database or queue grant from a key that is kept out of the project's databases. Grants apply to the next invocation. Requires Admin, or functions:manage for API keys.");
        Accepts<PatchFunctionRequest>("application/json");
        Produces<FunctionDetail>();
    }

    protected override async ValueTask<IResult> RunAsync(FunctionCaller caller, CancellationToken cancellationToken)
    {
        var body = await ReadJsonAsync<PatchFunctionRequest>(cancellationToken);
        if (body is not PatchFunctionRequest request)
        {
            return Refused(body);
        }

        if (request.Description is { Length: > 500 })
        {
            return Problem(FunctionProblem.Invalid("description is at most 500 characters"));
        }

        IReadOnlyList<GrantRecord>? grants = null;
        if (request.Grants is not null)
        {
            var checkedGrants = FunctionGrants.Check(caller, request.Grants);
            if (checkedGrants is not IReadOnlyList<GrantRecord> accepted)
            {
                return Problem(FunctionProblem.Of(checkedGrants));
            }

            grants = accepted;
        }

        var found = await FunctionAsync(functions, caller, false, cancellationToken);
        if (found is not FunctionRecord function)
        {
            return Problem(FunctionProblem.Of(found));
        }

        var updated = await functions.UpdateAsync(function, current => current with
        {
            Grants = grants ?? current.Grants,
            Description = request.Description is null ? current.Description : request.Description.Length == 0 ? null : request.Description,
        }, cancellationToken);
        return updated switch
        {
            FunctionRecord saved => await view.DetailAsync(saved, cancellationToken) switch
            {
                FunctionDetail detail => Json(detail),
                FunctionProblem problem => Problem(problem),
            },
            FunctionProblem problem => Problem(problem),
        };
    }
}

public sealed class DeleteFunctionEndpoint(FunctionsAccess access, FunctionService functions, FunctionsView view) : FunctionsEndpoint(access)
{
    public override void Configure()
    {
        Delete("/projects/{projectId}/functions/{function}");
        Alias("/functions/{function}");
        Document("Delete a function", "Soft-deletes the function: its handlers stop answering and its triggers stop, and it can be restored for 7 days, after which its versions, artifacts, deployments and history are purged. Requires Admin, or functions:manage for API keys.");
        Produces<FunctionSummary>();
    }

    protected override async ValueTask<IResult> RunAsync(FunctionCaller caller, CancellationToken cancellationToken)
    {
        var found = await FunctionAsync(functions, caller, false, cancellationToken);
        if (found is not FunctionRecord function)
        {
            return Problem(FunctionProblem.Of(found));
        }

        return await functions.DeleteAsync(function, cancellationToken) switch
        {
            FunctionRecord deleted => await view.SummaryAsync(deleted, await view.TotalsAsync(caller.ProjectId, deleted.Name, cancellationToken), cancellationToken) switch
            {
                FunctionSummary summary => Json(summary),
                FunctionProblem problem => Problem(problem),
            },
            FunctionProblem problem => Problem(problem),
        };
    }
}

public sealed class RestoreFunctionEndpoint(FunctionsAccess access, FunctionService functions, FunctionsView view) : FunctionsEndpoint(access)
{
    public override void Configure()
    {
        Post("/projects/{projectId}/functions/{function}/restore");
        Alias("/functions/{function}/restore");
        Document("Restore a function", "Restores a soft-deleted function within 7 days of its deletion, with its versions, grants and deployments as they were. Requires Admin, or functions:manage for API keys.");
        Produces<FunctionDetail>();
        Produces<ApiError>(StatusCodes.Status409Conflict);
    }

    protected override async ValueTask<IResult> RunAsync(FunctionCaller caller, CancellationToken cancellationToken)
    {
        var found = await FunctionAsync(functions, caller, true, cancellationToken);
        if (found is not FunctionRecord function)
        {
            return Problem(FunctionProblem.Of(found));
        }

        return await functions.RestoreAsync(function, cancellationToken) switch
        {
            FunctionRecord restored => await view.DetailAsync(restored, cancellationToken) switch
            {
                FunctionDetail detail => Json(detail),
                FunctionProblem problem => Problem(problem),
            },
            FunctionProblem problem => Problem(problem),
        };
    }
}
